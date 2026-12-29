using Godot;
using AssetStudio;
using System.Linq;
using RustBuild.Core;
using RustBuild.MapIO;
using System.Xml.Linq;
using ASM = AssetStudio.Mesh;
using ASM2D = AssetStudio.Texture2D;
using ASMTEX = AssetStudio.Texture;
using ASMMat = AssetStudio.Material;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using GAABB = Godot.Aabb; // Godot's type is `Aabb`; AssetStudio.AABB (m_Center/m_Extent) is also in scope via `using AssetStudio;`
using GTransform = Godot.Transform3D; // `Transform` alone binds to AssetStudio.Transform (Unity component)

namespace RustBuild;

public partial class Main
{
    // ---- Play mode: walk the map like the game (Tools > Play Mode / Ctrl+P) -----------------------------
    // First-person character on the terrain (height-map collision patch that follows the player) and the
    // prefabs' REAL Rust colliders (box/sphere/capsule/mesh, triggers skipped) streamed in around the player.
    // E opens/closes doors (any node named *door*/gate/hatch/shutter, swung about its hinge edge).
    bool _playMode;
    CharacterBody3D _player;
    Node3D _playRoot;
    StaticBody3D _terrainBody;
    Vector2 _terrPatchCenter = new Vector2(float.MaxValue, float.MaxValue);
    float _pYaw, _pPitch;
    double _playRefresh;
    bool _playCrouch;
    bool _playNoclip; ulong _lastShiftTapMs;   // noclip fly mode: N or double-tap Shift
    readonly Dictionary<(int, int), List<VolSpec>> _specGrid = new();
    readonly Dictionary<VolSpec, StaticBody3D> _playBodies = new();
    readonly Dictionary<(Mesh, Vector3), Shape3D> _trimeshCache = new();
    readonly Dictionary<Node3D, GTransform> _doorClosed = new();
    readonly List<(Node3D node, GTransform from, GTransform to, float t)> _doorAnims = new();
    readonly HashSet<CanvasLayer> _playHiddenLayers = new();
    CanvasLayer _playHud; Label _playHint;
    Vector3 _playCamPos; float _playCamYaw, _playCamPitch;
    const float PlayCell = 32f, PlayEye = 1.62f, PlayCrouchEye = 1.0f;

    void TogglePlayMode() { if (_playMode) ExitPlayMode(); else EnterPlayMode(); }

    // Free-fly noclip for faster exploring in play mode: N or double-tap Shift.
    void TogglePlayNoclip()
    {
        if (!_playMode || _player == null) return;
        _playNoclip = !_playNoclip;
        _player.CollisionMask = _playNoclip ? 0u : 1u;   // noclip: collide with nothing
        _player.Velocity = Vector3.Zero;
        GD.Print($"[play] noclip={_playNoclip}");
    }

    void EnterPlayMode()
    {
        if (_playMode || _cam == null || _world == null) return;
        if (StartMenuVisible) return;
        CancelPlace();
        _playMode = true;
        _playCamPos = _cam.GlobalPosition; _playCamYaw = _yaw; _playCamPitch = _pitch;
        // spawn: on the floor under the camera (PlayStart.cs, after the colliders exist)
        _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
        var spawn = _cam.GlobalPosition;
        spawn.Y = Mathf.Max(SampleTerrain(spawn.X, spawn.Z), -1f) + 1.2f;
        _playRoot = new Node3D { Name = "PlayMode" };
        AddChild(_playRoot);
        _player = new CharacterBody3D { Name = "Player", FloorMaxAngle = Mathf.DegToRad(52f), FloorSnapLength = 0.6f, SafeMargin = 0.02f };
        _player.AddChild(new CollisionShape3D { Shape = new CapsuleShape3D { Radius = 0.35f, Height = 1.8f }, Position = new Vector3(0, 0.9f, 0) });
        _playRoot.AddChild(_player);
        _player.GlobalPosition = spawn;
        _pYaw = _yaw; _pPitch = 0f;
        _playNoclip = false; _lastShiftTapMs = 0;
        BuildSpecGrid();
        _terrPatchCenter = new Vector2(float.MaxValue, float.MaxValue);
        UpdateTerrainPatch(true);
        RefreshPlayBodies(true);
        PlayStartPlace();   // PlayStart.cs
        PlayExtrasEnter();
        // hide editor UI, show the play HUD
        _playHiddenLayers.Clear();
        foreach (var c in GetChildren())
            if (c is CanvasLayer cl && cl.Visible && cl.Layer < 9) { cl.Visible = false; _playHiddenLayers.Add(cl); }
        if (_playHud == null)
        {
            _playHud = new CanvasLayer { Name = "PlayHud", Layer = 8 };
            AddChild(_playHud);
            var cross = new Label { Text = "+", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            cross.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            cross.AddThemeFontSizeOverride("font_size", 22);
            _playHud.AddChild(cross);
            _playHint = new Label { Position = new Vector2(16, 12), Modulate = new Color(1, 1, 1, 0.85f) };
            _playHint.AddThemeFontSizeOverride("font_size", 14);
            _playHint.AddThemeConstantOverride("outline_size", 4);
            _playHint.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.8f));
            _playHud.AddChild(_playHint);
        }
        _playHud.Visible = true;
        _captured = true;
        Input.MouseMode = Input.MouseModeEnum.Captured;
        GD.Print($"[play] entered at {spawn} specs={_specGrid.Sum(k => k.Value.Count)}");
    }

    void ExitPlayMode()
    {
        if (!_playMode) return;
        _playMode = false;
        _playNoclip = false;
        foreach (var kv in _doorClosed) if (GodotObject.IsInstanceValid(kv.Key)) kv.Key.Transform = kv.Value;   // doors back to their saved pose
        _doorClosed.Clear(); _doorAnims.Clear(); PlayExtrasExit();
        _playBodies.Clear();
        _specGrid.Clear();
        PlayTrimShapes();   // FerriteMem.cs
        if (_playRoot != null) { _playRoot.QueueFree(); _playRoot = null; }
        _player = null; _terrainBody = null;
        foreach (var cl in _playHiddenLayers) if (GodotObject.IsInstanceValid(cl)) cl.Visible = true;
        _playHiddenLayers.Clear();
        if (_playHud != null) _playHud.Visible = false;
        _cam.GlobalPosition = _playCamPos; _yaw = _playCamYaw; _pitch = _playCamPitch;
        _captured = false;
        Input.MouseMode = Input.MouseModeEnum.Visible;
        GD.Print("[play] exited");
    }

    void BuildSpecGrid()
    {
        _specGrid.Clear();
        foreach (var s in _volSpecs)
        {
            if (s.Trigger || !s.Enabled || s.Host == null || !GodotObject.IsInstanceValid(s.Host) || !s.Host.IsInsideTree() || !s.Host.IsVisibleInTree() || !PlayCollides(s)) continue;
            var p = s.Host.GlobalTransform * s.Center;
            var key = ((int)Mathf.Floor(p.X / PlayCell), (int)Mathf.Floor(p.Z / PlayCell));
            if (!_specGrid.TryGetValue(key, out var l)) _specGrid[key] = l = new List<VolSpec>();
            l.Add(s);
        }
    }

    // Height-map collision patch (1 m spacing, 257x257) recentred whenever the player wanders 64 m off it.
    void UpdateTerrainPatch(bool force)
    {
        var p = _player.GlobalPosition;
        if (!force && Mathf.Abs(p.X - _terrPatchCenter.X) < 64f && Mathf.Abs(p.Z - _terrPatchCenter.Y) < 64f) return;
        float cx = Mathf.Round(p.X), cz = Mathf.Round(p.Z);
        const int N = 257;
        var data = new float[N * N];
        for (int j = 0; j < N; j++)
            for (int i = 0; i < N; i++)
                data[j * N + i] = SampleTerrain(cx + i - (N - 1) / 2, cz + j - (N - 1) / 2);
        var shape = new HeightMapShape3D { MapWidth = N, MapDepth = N, MapData = data };
        if (_terrainBody == null)
        {
            _terrainBody = new StaticBody3D { Name = "TerrainCollision" };
            _terrainBody.AddChild(new CollisionShape3D { Shape = shape });
            _playRoot.AddChild(_terrainBody);
        }
        else ((CollisionShape3D)_terrainBody.GetChild(0)).Shape = shape;
        _terrainBody.GlobalPosition = new Vector3(cx, 0f, cz);
        _terrPatchCenter = new Vector2(cx, cz);
    }

    // Stream prefab colliders within ~100 m; free the ones that fall out of range.
    void RefreshPlayBodies(bool force)
    {
        var p = _player.GlobalPosition;
        int pcx = (int)Mathf.Floor(p.X / PlayCell), pcz = (int)Mathf.Floor(p.Z / PlayCell);
        const int R = 3;
        var keep = new HashSet<VolSpec>();
        for (int dz = -R; dz <= R; dz++)
            for (int dx = -R; dx <= R; dx++)
                if (_specGrid.TryGetValue((pcx + dx, pcz + dz), out var list))
                    foreach (var s in list)
                    {
                        keep.Add(s);
                        if (_playBodies.ContainsKey(s)) continue;
                        var b = MakeSpecBody(s);
                        _playBodies[s] = b;
                        if (b != null) _playRoot.AddChild(b);
                    }
        var drop = _playBodies.Keys.Where(s => !keep.Contains(s)).ToList();
        foreach (var s in drop) { var b = _playBodies[s]; if (b != null && GodotObject.IsInstanceValid(b)) b.QueueFree(); _playBodies.Remove(s); }
    }

    StaticBody3D MakeSpecBody(VolSpec s)
    {
        if (!GodotObject.IsInstanceValid(s.Host) || !s.Host.IsInsideTree()) return null;
        var gt = s.Host.GlobalTransform;
        var scale = gt.Basis.Scale;
        var abs = new Vector3(Mathf.Abs(scale.X), Mathf.Abs(scale.Y), Mathf.Abs(scale.Z));
        Shape3D shape;
        var local = GTransform.Identity;
        switch (s.Kind)
        {
            case 0: shape = new BoxShape3D { Size = (s.Size * abs).Abs() }; break;
            case 1: shape = new SphereShape3D { Radius = Mathf.Max(0.01f, s.Radius * Mathf.Max(abs.X, Mathf.Max(abs.Y, abs.Z))) }; break;
            case 2:
            {
                float sAxis = s.Dir == 0 ? abs.X : s.Dir == 2 ? abs.Z : abs.Y;
                float sRad = s.Dir == 0 ? Mathf.Max(abs.Y, abs.Z) : s.Dir == 2 ? Mathf.Max(abs.X, abs.Y) : Mathf.Max(abs.X, abs.Z);
                float r = Mathf.Max(0.01f, s.Radius * sRad);
                shape = new CapsuleShape3D { Radius = r, Height = Mathf.Max(2f * r, s.Height * sAxis) };
                if (s.Dir == 0) local = new GTransform(new Basis(Vector3.Back, Mathf.Pi / 2f), Vector3.Zero);
                else if (s.Dir == 2) local = new GTransform(new Basis(Vector3.Right, Mathf.Pi / 2f), Vector3.Zero);
                break;
            }
            default:
            {
                Mesh m = s.Mesh;
                if (s.ColMesh != null && ColMeshOf(s.ColMesh) is { } cm) { m = cm; s.Mesh = m; s.ColMesh = null; }
                if (m == null || m.GetSurfaceCount() == 0) return null;
                var key = (m, new Vector3(Mathf.Snapped(abs.X, 0.01f), Mathf.Snapped(abs.Y, 0.01f), Mathf.Snapped(abs.Z, 0.01f)));
                if (!_trimeshCache.TryGetValue(key, out shape))
                {
                    var faces = MeshFacesOf(m);   // FerriteMem.cs
                    if (faces.Length == 0) return null;
                    for (int i = 0; i < faces.Length; i++) faces[i] *= key.Item2;
                    shape = new ConcavePolygonShape3D { Data = faces, BackfaceCollision = true };
                    _trimeshCache[key] = shape;
                }
                break;
            }
        }
        var body = new StaticBody3D();
        body.AddChild(new CollisionShape3D { Shape = shape, Transform = local });
        body.SetMeta("hostPath", s.Host.GetPath());
        var rot = gt.Basis.Orthonormalized();
        body.TopLevel = true;
        body.Transform = new GTransform(rot, gt * s.Center);
        return body;
    }

    void PlayInput(InputEvent e)
    {
        if (PlayComputerInput(e)) return;   // PlayComputer.cs: computer stations
        if (PlayItemsInput(e)) return;   // PlayItems.cs: hotbar, LMB, E on IO / loot / spawns
        if (e is InputEventMouseMotion mm && Input.MouseMode == Input.MouseModeEnum.Captured)
        {
            _pYaw -= mm.Relative.X * 0.0025f;
            _pPitch = Mathf.Clamp(_pPitch - mm.Relative.Y * 0.0025f, -1.5f, 1.5f);
        }
        else if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (KB("play.exit", k) || KB("tool.play", k)) ExitPlayMode();
            else if (KB("play.interact", k)) PlayInteract();
            else if (KB("play.flashlight", k)) PlayToggleFlashlight();   // PlayLights.cs: the game's flashlight beam
            else if (KB("play.time", k)) { _timeOfDay += 1f; ApplyTimeOfDay(); }
            else if (KB("play.noclip", k)) TogglePlayNoclip();
            else if (KB("play.thirdperson", k)) PlayToggleThirdPerson();
            else if (KB("play.sprint", k))
            {
                ulong now = Time.GetTicksMsec();
                if (now - _lastShiftTapMs < 280u) TogglePlayNoclip();
                _lastShiftTapMs = now;
            }
        }
        else if (e is InputEventMouseButton mb && mb.Pressed && Input.MouseMode != Input.MouseModeEnum.Captured)
            Input.MouseMode = Input.MouseModeEnum.Captured;
    }

    void PlayProcess(float dt)
    {
        if (_player == null || !GodotObject.IsInstanceValid(_player)) { ExitPlayMode(); return; }
        _playRefresh -= dt;
        if (_playRefresh <= 0) { _playRefresh = 0.25; UpdateTerrainPatch(false); RefreshPlayBodies(false); }
        // movement
        PlayExtrasTick(dt);
        bool inWater = _player.GlobalPosition.Y < -1.0f && !PlayUnderground(_player.GlobalPosition) && !_envWaterTrig;   // nzlink28: dry inside water triggers (sea tunnels)
        var basis = new Basis(Vector3.Up, _pYaw);
        Vector3 wish = Vector3.Zero;
        if (KBHeld("play.fwd")) wish -= basis.Z;
        if (KBHeld("play.back")) wish += basis.Z;
        if (KBHeld("play.left")) wish -= basis.X;
        if (KBHeld("play.right")) wish += basis.X;
        if (wish != Vector3.Zero) wish = wish.Normalized();
        _playCrouch = KBHeld("play.crouch") || KBHeld("play.crouch2");
        var v = _player.Velocity;
        if (_playNoclip)
        {
            // Free-fly: no gravity, no floors. Space up, C/Ctrl down, Shift boosts.
            float fly = KBHeld("play.sprint") ? 45f : 14f;
            float vy = (KBHeld("play.jump") ? 1f : 0f) - (_playCrouch ? 1f : 0f);
            v.X = Mathf.Lerp(v.X, wish.X * fly, Mathf.Min(1f, 14f * dt));
            v.Y = Mathf.Lerp(v.Y, vy * fly, Mathf.Min(1f, 14f * dt));
            v.Z = Mathf.Lerp(v.Z, wish.Z * fly, Mathf.Min(1f, 14f * dt));
            _player.Velocity = v;
            _player.MoveAndSlide();   // CollisionMask 0 → passes straight through everything
        }
        else
        {
        float speed = inWater ? 2.6f : _playCrouch ? 1.7f : KBHeld("play.sprint") ? 5.5f : 3.0f;
        float accel = _player.IsOnFloor() ? 12f : 3f;
        v.X = Mathf.Lerp(v.X, wish.X * speed, Mathf.Min(1f, accel * dt));
        v.Z = Mathf.Lerp(v.Z, wish.Z * speed, Mathf.Min(1f, accel * dt));
        if (_playLadder != null) PlayLadderMove(ref v, dt);
        else if (inWater)
        {
            v.Y = Mathf.Lerp(v.Y, KBHeld("play.jump") ? 2.5f : -0.6f, Mathf.Min(1f, 3f * dt));
        }
        else
        {
            v.Y -= 20f * dt;
            if (_player.IsOnFloor() && KBHeld("play.jump")) v.Y = _playJumpSpeed;   // PlayJump.cs
        }
        _player.Velocity = v;
        // step up small ledges / stairs (Rust stairs are ~0.3 m steps)
        var horiz = new Vector3(v.X, 0, v.Z) * dt;
        if (_player.IsOnFloor() && horiz.LengthSquared() > 1e-6f && _player.TestMove(_player.GlobalTransform, horiz))
        {
            var up = _player.GlobalTransform.Translated(new Vector3(0, 0.45f, 0));
            if (!_player.TestMove(_player.GlobalTransform, new Vector3(0, 0.45f, 0)) && !_player.TestMove(up, horiz))
                _player.GlobalPosition += new Vector3(0, 0.45f, 0);
        }
        _player.MoveAndSlide();
        // never fall through the world
        float ground = SampleTerrain(_player.GlobalPosition.X, _player.GlobalPosition.Z);
        if (_player.GlobalPosition.Y < ground - 4f && PlayRescueOk()) { var gp = _player.GlobalPosition; gp.Y = ground + 0.5f; _player.GlobalPosition = gp; _player.Velocity = Vector3.Zero; }
        }
        // doors
        for (int i = _doorAnims.Count - 1; i >= 0; i--)
        {
            var a = _doorAnims[i];
            a.t = Mathf.Min(1f, a.t + dt / 0.45f);
            if (GodotObject.IsInstanceValid(a.node)) { a.node.Transform = a.from.InterpolateWith(a.to, Mathf.SmoothStep(0f, 1f, a.t)); SyncBodiesUnder(a.node); }
            if (a.t >= 1f) _doorAnims.RemoveAt(i); else _doorAnims[i] = a;
        }
        // camera
        float eye = _playCrouch ? PlayCrouchEye : PlayEye;
        _cam.GlobalPosition = _player.GlobalPosition + new Vector3(0, eye, 0);
        _cam.GlobalRotation = new Vector3(_pPitch, _pYaw, 0f);
        PlayAvatarTick(dt, inWater);
        PlayComputerTick(dt);   // PlayComputer.cs: CCTV view while mounted
        if (_playHint != null)
            _playHint.Text = $"PLAY MODE{(_playNoclip ? " · NOCLIP" : "")}   WASD move · Shift run · Space jump/swim · C crouch · E open/close door · F flashlight · T time +1h · N / double-Shift noclip · Esc exit\n{_player.GlobalPosition.X:F0}, {_player.GlobalPosition.Y:F1}, {-_player.GlobalPosition.Z:F0}   colliders {_playBodies.Count}{(inWater && !_playNoclip ? "   (swimming)" : "")}{(_playNoclip ? "   (noclip — fly through, Space up / C down)" : "")}";
    }

    // Keep streamed collider bodies glued to moving (door) nodes.
    void SyncBodiesUnder(Node3D node)
    {
        foreach (var kv in _playBodies)
        {
            var s = kv.Key; var b = kv.Value;
            if (b == null || !GodotObject.IsInstanceValid(b) || !GodotObject.IsInstanceValid(s.Host)) continue;
            if (s.Host != node && !node.IsAncestorOf(s.Host)) continue;
            var gt = s.Host.GlobalTransform;
            b.Transform = new GTransform(gt.Basis.Orthonormalized(), gt * s.Center);
        }
    }

    static bool IsDoorName(string n)
    {
        n = n.ToLowerInvariant();
        if (n.Contains("frame") || n.Contains("doorway") || n.Contains("door_way") || n.Contains("trim") || n.Contains("handle")) return false;
        return n.Contains("door") || n.Contains("gate") || n.Contains("hatch") || n.Contains("shutter");
    }

    // E: ray from the eye; toggle the door node that owns the hit collider (or the nearest door mesh in front).
    void PlayInteract()
    {
        var from = _cam.GlobalPosition; var dir = -_cam.GlobalTransform.Basis.Z;
        var q = PhysicsRayQueryParameters3D.Create(from, from + dir * 3.5f);
        q.Exclude = new Godot.Collections.Array<Rid> { _player.GetRid() };
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(q);
        if (TryToggleAnimDoor(hit, from, dir)) return;
        Node3D door = null;
        if (hit.Count > 0 && hit["collider"].AsGodotObject() is Node col && col.HasMeta("hostPath"))
        {
            var host = GetNodeOrNull<Node3D>(col.GetMeta("hostPath").AsNodePath());
            for (Node n = host; n != null && n != world; n = n.GetParent())
                if (n is Node3D n3 && IsDoorName(n3.Name) && InDoorEntity(n3)) { door = n3; break; }
        }
        if (door == null) door = NearestDoorInFront(from, dir, 3.0f);
        if (door == null) { GD.Print("[play] nothing to open here"); return; }
        ToggleDoor(door, from);
    }

    Node3D NearestDoorInFront(Vector3 from, Vector3 dir, float maxDist)
    {
        Node3D best = null; float bestD = maxDist;
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || ins.Node.GlobalPosition.DistanceTo(from) > 60f) continue;
            var stack = new Stack<Node>(); stack.Push(ins.Node);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n is MeshInstance3D mi && IsDoorName(mi.Name) && InDoorEntity(mi))
                {
                    var c = mi.GlobalTransform * mi.GetAabb().GetCenter();
                    var to = c - from; float along = to.Dot(dir);
                    if (along > 0 && along < bestD && (to - dir * along).Length() < 1.0f) { bestD = along; best = mi; }
                }
                foreach (var ch in n.GetChildren()) stack.Push(ch);
            }
        }
        return best;
    }

    void ToggleDoor(Node3D door, Vector3 viewer)
    {
        if (LockGate(door)) return;   // DoorLocks.cs: locked door
        bool isOpen = _doorClosed.ContainsKey(door) && !door.Transform.IsEqualApprox(_doorClosed[door]);
        if (!_doorClosed.ContainsKey(door)) _doorClosed[door] = door.Transform;
        var closed = _doorClosed[door];
        GTransform target;
        if (isOpen) target = closed;
        else
        {
            // hinge: the door's own origin if it sits at an edge of the leaf, else the leaf's min-X edge
            GAABB box = default; bool hasBox = false;
            if (door is MeshInstance3D dm) { box = dm.GetAabb(); hasBox = true; }
            else foreach (var ch in door.GetChildren()) if (ch is MeshInstance3D cmi) { var b = cmi.Transform * cmi.GetAabb(); box = hasBox ? box.Merge(b) : b; hasBox = true; }
            Vector3 pivot = Vector3.Zero;
            if (hasBox && Mathf.Abs(box.GetCenter().X) < box.Size.X * 0.25f) pivot = new Vector3(box.Position.X, 0f, box.GetCenter().Z);
            // swing away from the viewer
            var leafCenter = door.GlobalTransform * (hasBox ? box.GetCenter() : Vector3.Zero);
            var leafNormal = door.GlobalTransform.Basis.Z.Normalized();
            float sign = (viewer - leafCenter).Dot(leafNormal) > 0 ? -1f : 1f;
            var swing = new GTransform(Basis.Identity, pivot) * new GTransform(new Basis(Vector3.Up, sign * Mathf.Pi / 2f), Vector3.Zero) * new GTransform(Basis.Identity, -pivot);
            target = closed * swing;
        }
        _doorAnims.RemoveAll(a => a.node == door);
        _doorAnims.Add((door, door.Transform, target, 0f));
        // handles/locks are often separate sibling meshes: swing them with the leaf (same parent-space rotation)
        var swingParent = target * closed.AffineInverse();
        if (door.GetParent() is Node3D par)
        {
            GAABB leaf = default; bool have = false;
            foreach (var mi in door.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Prepend(door as MeshInstance3D).Where(m => m != null))
            { var b = mi.GlobalTransform * mi.GetAabb(); leaf = have ? leaf.Merge(b) : b; have = true; }
            if (have)
            {
                leaf = leaf.Grow(0.3f);
                foreach (var ch in par.GetChildren())
                {
                    if (ch is not Node3D sib || sib == door) continue;
                    string sn = sib.Name.ToString().ToLowerInvariant();
                    if (!(sn.Contains("handle") || sn.Contains("lock") || sn.Contains("knob") || sn.Contains("latch"))) continue;
                    if (!leaf.HasPoint(sib.GlobalPosition)) continue;
                    if (!_doorClosed.ContainsKey(sib)) _doorClosed[sib] = sib.Transform;
                    var sc = _doorClosed[sib];
                    _doorAnims.RemoveAll(a => a.node == sib);
                    _doorAnims.Add((sib, sib.Transform, isOpen ? sc : swingParent * sc, 0f));
                }
            }
        }
        GD.Print($"[play] door '{door.Name}' {(isOpen ? "closing" : "opening")}");
        if (!isOpen) TpDoorOpened(door, null);   // TeleportDoors.cs: a linked door teleports the player
    }

    // Verifier helper (eval): enter play mode standing at (x, z) facing yaw (radians, 0 = -Z).
    public void DebugEnterPlayAt(float x, float z, float yaw)
    {
        _cam.GlobalPosition = new Vector3(x, SampleTerrain(x, z) + 15f, z);
        _yaw = yaw; _pitch = -1.56f;
        EnterPlayMode();
        _pYaw = yaw; _pPitch = 0f;
    }


    public override void _Process(double delta)
    {
        if (_cam == null) return;
        FerriteTexDrainTick();   // FerriteAssets.cs: swap decoded ferrite textures in even while a worker holds the map (grid test, map loads)
        if (_busyExclusive) { BusyCamTick(delta); return; }   // ProgressUI.cs: a worker is using the map / bundle caches; the camera still flies
        PpBegin();
        DrainNormalDecodes(); PpLap(0);
        ZipTick(); PpLap(1);
        PathEdTick(); PpLap(2);   // PathEditor.cs: node gizmo / labels / throttled mesh + powerline wires
        CircuitSimTick((float)delta); PpLap(3);   // CircuitSim.cs: rebuild after wiring edits / play mode
        CoopTick(); PpLap(4);
        WaterViewsTick(); PpLap(5);   // LayerOverlay.cs / VolumeViews.cs
        TickTerrainStrokes((float)delta); PpLap(6);
        UpdateTerrainPanels(); PpLap(7);
        SelectionToolsTick(); PpLap(8);
        InspectorModernTick(); PpLap(9);   // InspectorModern.cs
        IOEditTick(delta); PpLap(10);
        EntTick(); PpLap(11);   // NPC / vehicle proxies → records (EntityProxies.cs)
        AniTick(); PpLap(12);   // Animals.cs: labels over placed animals
        PftGhostTick(); PpLap(13);   // prefab terrain height preview (PrefabTerrainGhost.cs)
        FxTick((float)delta); PpLap(14);   // effect particles + sounds (ParticleFx.cs)
        EnvFxTick((float)delta); PpLap(15);   // EnvFx.cs: environment volumes, underwater, Show Gizmos layer
        BpTick(); PpLap(16);   // building planner ghost (BuildingPlannerUi.cs)
        UiStartAndCameraTick((float)delta); PpLap(17);   // Space/Ctrl camera, inspector title, FPS, grid labels (UiStartAndCamera.cs)
        PerfTick(delta); PpLap(18);   // PerfModes.cs: occlusion, ranges of new prefabs, benchmark
        MapExtTick((float)delta); PpLap(19);   // MapExt.cs: sign GIF preview, Entity Data window
        SimTick((float)delta); PpLap(20);   // Sim.cs: cargo ship / CH47 simulations, oil rig crates
        ServerDataTick((float)delta); PpLap(21);   // ServerOccNav.cs: server occlusion grid / nav mesh views, probe
        CustomPrefabCreateTick((float)delta); PpLap(22);   // CustomPrefabCreateUi.cs / PrefabBrush.cs: region drawing, placement window, brush ring
        RelayTick(delta); PpLap(23);   // RelayServer.cs: relay receiver / RCON / live world (before DemoTick: sets the live view time)
        if (CinemaTick(delta)) return;   // CinemaPlay.cs: cinematic preview / recording drives the camera
        if (SceneCamTick()) return;   // SceneCreatorPlay.cs: seeing through the camera of a cut scene
        if (DemoTick(delta)) return;   // DemoPlayer.cs: demo playback camera
        PpLap(36);
        if (_playMode) { PlayProcess((float)delta); return; }
        float dt = (float)delta;
        // orientation from yaw/pitch (YXZ euler)
        var basis = Basis.FromEuler(new Vector3(_pitch, _yaw, 0f));
        _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
        if (_captured)
        {
            Vector3 dir = Vector3.Zero;
            if (KBHeld("cam.fwd")) dir += -basis.Z;   // Keybinds.cs
            if (KBHeld("cam.back")) dir += basis.Z;
            if (KBHeld("cam.left")) dir += -basis.X;
            if (KBHeld("cam.right")) dir += basis.X;
            if (KBHeld("cam.flyup")) dir += Vector3.Up;
            if (KBHeld("cam.flydown")) dir += Vector3.Down;
            if (dir != Vector3.Zero) dir = dir.Normalized();
            float spd = _moveSpeed * (KBHeld("cam.fast") ? _camFastMult : 1f);
            _cam.GlobalPosition += dir * spd * dt;
        }
        if (_autosaveOn && _world != null)
        {
            _autosaveTimer += delta;
            if (_autosaveTimer >= _autosaveMinutes * 60.0)
            {
                if (BusyActive || MapLoading) _autosaveTimer = _autosaveMinutes * 60.0 - 15.0;   // never mid-load / mid-operation; retry in 15 s
                else { _autosaveTimer = 0; SlowOp("Autosaving", AutoSaveNow); }
            }
        }
        if (_progressTime)
        {
            _timeOfDay += (float)delta * 0.06f;   // TOD_Time.ProgressTime analogue: 1 day = 6.7 min
            ApplyTimeOfDay();                     // wraps + re-lights + syncs panel (guarded)
        }
        UpdateCompass(); PpLap(24);
        UpdateBrushCursor(); PpLap(25);
        UpdateGhost(); PpLap(26);
        UpdateCustomGhost(); PpLap(27);
        LibTick(); PpLap(28);   // Library.cs: library drag & drop ghost, box selection
        UpdateCoord(); PpLap(29);
        UpdateMinimap(); PpLap(30);
        UpdateToolbar(); PpLap(31);
        UpdateGizmo(); PpLap(32);
        UpdateTransformGizmo(); PpLap(33);
        ViewOptionsTick(); PpLap(34);   // ViewOptions.cs: powerline path toggle
        UiFloatingPanelsTick(); PpLap(35);
        if (_menuBar != null && _topBarBg == null) _menuBar.Size = new Vector2(GetViewport().GetVisibleRect().Size.X, 0);   // TopBar.cs sizes it (centred group)
        if (_hud != null) _hud.Visible = !_hudHidden;
        if (_minimapPanel != null && _minimapHidden && _minimapPanel.Visible) _minimapPanel.Visible = false;
        if (_hud != null && !_hudHidden)   // hidden (Tools ▸ Show Info Text off): nothing to build
        {
            var p = _cam.GlobalPosition;
            string sel = _selected != null && !_selected.Deleted
                ? $"  SEL #{_selected.MapIndex} {System.IO.Path.GetFileName(pool.TryGet(_selected.Id) ?? "?")}" + (_selected.GroupId != 0 ? $"  GRP#{_selected.GroupId}" : "") + (_selection.Count > 1 ? $"  (x{_selection.Count})" : "")
                : "";
            string sculpt = _sculptMode ? $"  [SCULPT {SculptOpNames[_sculptOp]} r={_sculptRadius:F0}m shape={BrushShapeNames[_brushShape]} LMB apply, Shift+LMB lower, 1-0/E/Q op, [ ] size, autoAdj={(_autoAdjustPrefab ? "on" : "off")}{(_sculptOp == 10 ? (_cloneSourceSet ? $", src=({_cloneSource.X:F0},{_cloneSource.Y:F0}) Alt+LMB re-set" : ", Alt+LMB set source") : "")}{(_sculptOp == 11 ? (_bridgeASet ? $", A=({_bridgeA.X:F0},{_bridgeA.Y:F0}) click B" : ", click A to start bridge") : "")}, T off]" : "";
            string paint = _paintMode ? (_paintReplace
                ? $"  [REPLACE {PaintLayerTypeNames[_paintLayerType]} {PaintChannelNames(_paintLayerType)[System.Math.Min(_replaceSource, PaintChannelNames(_paintLayerType).Length - 1)]}→{PaintChannelLabel()} r={_paintRadius:F0}m op={_paintOpacity:F2} LMB paint, 1-8 target, [ ] size, G off]"
                : $"  [PAINT {PaintLayerTypeNames[_paintLayerType]}/{PaintChannelLabel()} r={_paintRadius:F0}m shape={BrushShapeNames[_brushShape]} op={_paintOpacity:F2} LMB paint, 1-8 layer, [ ] size, G off]") : "";
            string scatter = _scatterMode ? $"  [SCATTER {(_placeGo != null ? System.IO.Path.GetFileName(_placePath) : "ARM via browser")} n={_scatterCount} r={_scatterRadius:F0}m s=[{_scatterMinScale:F1},{_scatterMaxScale:F1}] LMB stamp, F9 off]" : "";
            string fill = _fillMode ? $"  [FILL {FillAlgoNames[_fillAlgo]} {(_placeGo != null ? System.IO.Path.GetFileName(_placePath) : "ARM via browser")} {(_fillAlgo == 0 ? $"sp={_fillSpacing:F0}m dith={_fillDither:F2}" : $"dens={_fillDensity:F0}/Mm² oct={_fillOctaves} fq={_fillFreq:F2} amp={_fillAmp:F2} off={_fillOffset:F2}")} h>={_fillMinH:F0} slope<={_fillMaxSlope:F0}° {(_fillPending ? "click corner B" : "click corner A")}, Home off]" : "";
            string cust = _customMode ? $"  [CUSTOM GROUP {(_customGroup?.Count ?? 0)} prefabs — LMB place, Insert off]" : "";
            string autotex = _autoTexMode ? $"  [AUTO-TEXTURE BRUSH r={_paintRadius:F0}m op={_paintOpacity:F2} snow>{(_atSnowLine != null ? (float)_atSnowLine.Value : 110f):F0}m — LMB paint, F20 off]" : "";
            string pf2Hud = HudKeysText() +   // Keybinds.cs
                        $"pos ({p.X:F1}, {p.Y:F1}, {-p.Z:F1})  placed={placed}  meshes={meshCache.Count}  deleted={deletedMapIndices.Count}  undo={_undoTop}/{_undoStack.Count}  time={_timeOfDay:F1}h  {WeatherNames[_weather]}{sel}{sculpt}{paint}{scatter}{fill}{cust}{autotex}";
            if (pf2Hud != _pf2HudText) { _pf2HudText = pf2Hud; _hud.Text = pf2Hud; }   // the only writer of _hud.Text
            // Bottom-left anchor: the top bar spans the window now, so the help/status text
            // lives at the bottom where it can never hide under the menu buttons.
            var vsH = GetViewport().GetVisibleRect().Size;
            _hud.CustomMinimumSize = new Vector2(vsH.X - 24, 0);   // autowrap width so long help wraps, never clips
            _hud.Position = new Vector2(12, vsH.Y - _hud.GetMinimumSize().Y - 8);
        }
        PpLap(37);
        if (_insp != null && _inspLabel != null)
        {
            if (_selected != null && !_selected.Deleted && _selected.Node.IsInsideTree() && !SavProxySet.Contains(_selected))   // server save entities: their own window (SaveEditUi.cs)
            {
                var xf = _selected.Node.GlobalTransform;
                DecomposeTRS(xf, out var pos, out var e, out var scl);
                string path = _selected.IsNew ? _selected.NewPath : pool.TryGet(_selected.Id);
                InspSetSummary(path);   // InspectorWin.cs: compact summary; the component tree has its own window
                _insp.Visible = true;
                // keep the numeric fields in sync with the selection, but never clobber a field the user is editing
                bool anyFocus = (_inspX != null && _inspX.HasFocus()) || (_inspY != null && _inspY.HasFocus())
                             || (_inspZ != null && _inspZ.HasFocus()) || (_inspRotX != null && _inspRotX.HasFocus())
                             || (_inspRotY != null && _inspRotY.HasFocus()) || (_inspRotZ != null && _inspRotZ.HasFocus())
                             || (_inspScaleX != null && _inspScaleX.HasFocus()) || (_inspScaleY != null && _inspScaleY.HasFocus())
                             || (_inspScaleZ != null && _inspScaleZ.HasFocus());
                if (anyFocus && _inspFieldsFor != _selected) InspDropEdit();   // InspectorSelectionSync.cs
                else if (!anyFocus && _inspPopulatedFor != _selected) PopulateInspectorFields();
                else InspLiveTick();   // GameCoordinates.cs: follow gizmo / nudge / undo / co-op moves
            }
            else _insp.Visible = false;
        }
        PpLap(38);
    }

    static int CountMeshes(Node n)
    {
        int c = 0;
        foreach (var ch in n.GetChildren())
        {
            if (ch is MeshInstance3D) c++;
            c += CountMeshes(ch);
        }
        return c;
    }

    static IEnumerable<MeshInstance3D> FindMeshInstances(Node n)
    {
        foreach (var c in n.GetChildren())
        {
            if (c is MeshInstance3D mi) yield return mi;
            foreach (var d in FindMeshInstances(c)) yield return d;
        }
    }
}
