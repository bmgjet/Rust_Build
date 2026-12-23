using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// What co-op editors see of each other (presence, 10 Hz):
//   • an avatar at each editor's camera: the Rust player model in the outfit they picked in Preferences ▸ Appearance
//     (Outfit.cs), a view cone for where they look and their name;
//   • their tool: transform gizmo (mode, axes, dragged handle), terrain / paint / prefab brush ring with its label,
//     prefab placement and building-planner ghost (green / red);
//   • an arrow + name per editor on the minimap;
//   • a popup when an editor joins or leaves (and when the session ends).
public partial class Main
{
    static readonly (string name, string path)[] CoopSuits =
    {
        ("Hazmat Suit", "assets/prefabs/clothes/suit.hazmat/hazmat_suit.prefab"),
        ("Arctic Hazmat Suit", "assets/prefabs/clothes/suit.hazmat/arctic/hazmat_suit_arctic.prefab"),
        ("Nomad Suit", "assets/prefabs/clothes/suit.hazmat/nomad/hazmat_suit_nomadsuit.prefab"),
        ("Space Suit", "assets/prefabs/clothes/suit.hazmat/spacesuit/hazmat_suit_spacesuit.prefab"),
        ("Lumberjack Hazmat", "assets/prefabs/clothes/suit.hazmat/lumberjack/lumberjack_hazmat.prefab"),
        ("Frontier Hazmat", "assets/prefabs/clothes/suit.hazmat/frontier/frontier_hazmat.prefab"),
        ("Diving Hazmat", "assets/prefabs/clothes/suit.hazmat/diver/divingsuit_hazmat.prefab"),
        ("Pilot Hazmat", "assets/prefabs/clothes/suit.hazmat/pilot/pilot.hazmat.prefab"),
        ("Plague Doctor", "assets/prefabs/clothes/suit.hazmat/plague/plague.hazmat.prefab"),
        ("Twitch Rivals Hazmat", "assets/prefabs/clothes/suit.hazmat/twitch/hazmat_suit_twitch.prefab"),
        ("Krieg Hazmat", "assets/prefabs/clothes/suit.hazmat/warhammer/krieg.hazmat.prefab"),
        ("Kick Hazmat", "assets/prefabs/clothes/suit.hazmat/kick/kick.hazmat.prefab"),
        ("Scientist Suit", "assets/prefabs/clothes/suit.hazmat/scientist/scientistsuitwearable.prefab"),
        ("Peacekeeper Scientist", "assets/prefabs/clothes/suit.hazmat/scientist/scientistsuitpeacekeeper.prefab"),
        ("Arctic Scientist", "assets/prefabs/clothes/suit.hazmat/scientist/scientistsuitarctic.prefab"),
        ("Naval Scientist", "assets/prefabs/clothes/suit.hazmat/scientist/scientistsuitnaval.prefab"),
        ("Heavy Scientist", "assets/prefabs/clothes/suit.heavyscientist/suit_heavyscientist.wearable.prefab"),
    };
    string _coopAvatar = OutfitDefaultSpec;   // Outfit.cs
    const float CoopEye = 1.62f;   // camera = the avatar's eyes

    static Color CoopPeerColor(int id) => Color.FromHsv((id * 0.37f) % 1f, 0.7f, 1f);

    sealed class CoopPeerViz
    {
        public bool Has; public Vector3 Target, Pos; public float TYaw, Yaw, TPitch, Pitch;
        public string Avatar = "", Built; public Node3D Root, Body, Look; public Label3D Name;
        public byte Tool, GzMode, GzDrag; public Vector3 Pivot, BrushPos; public Basis Axes = Basis.Identity;
        public float BrushR; public string Label = ""; public Color BrushCol;
        public string GhostPath = ""; public int GhostGrade; public GTransform GhostXf; public bool GhostOk;
        public Node3D ToolRoot, Gizmo, Ghost; public int GizmoKey = -1; public string GhostKey; public int GhostState = -1;
        public MeshInstance3D Ring; public Label3D ToolLabel; public StandardMaterial3D RingMat;
        public bool Mini;
        public Vector3 RPivot, RBrush; public Basis RAxes = Basis.Identity; public GTransform RGhost;   // CoopInterp.cs: what is drawn this frame
        public Vector3 MiniPos = new(float.NaN, 0, 0); public float MiniYaw; public string MiniName; public double NameAt;
        public bool LodBody = true, LodName = true; public float Dist, NameAlpha = 1f, AnimAcc; public double MiniAt;   // CoopScale.cs: level of detail
    }
    readonly Dictionary<int, CoopPeerViz> _coopViz = new();

    // ---------------------------------------------------------------- presence out
    byte[] CoopPresencePayload()
    {
        var p = _cam.GlobalPosition;
        return Bytes(w =>
        {
            w.Write(_coopPeerId); w.Write(CoopNow);   // protocol 7: sender clock, so the receiver can play samples at their real spacing (CoopInterp.cs)
            w.Write(p.X); w.Write(p.Y); w.Write(p.Z); w.Write(CoopLookYaw); w.Write(CoopLookPitch);   // CoopLook.cs: play mode sends the player's look. protocol 8: suit in the player list, selection as its own message (CoopScale.cs)
            if (CoopViewOnly) w.Write((byte)0); else CoopWriteTool(w);
            CoopWriteAnim(w);   // PlayAnim.cs
        });
    }

    static void CoopWV(BinaryWriter w, Vector3 v) { w.Write(v.X); w.Write(v.Y); w.Write(v.Z); }
    static Vector3 CoopRV(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

    // 0 none, 1 gizmo, 2 terrain brush, 3 paint brush, 4 prefab brush / scatter, 5 placement or building-planner ghost
    void CoopWriteTool(BinaryWriter w)
    {
        if (_coopFakeTool != null) { w.Write(_coopFakeTool); return; }   // verifier (headless editor has no mouse)
        if (CoopToolGhostPlay(w)) return;   // CoopToolGhost.cs: play mode (held Building Plan)
        if (GizmoActive)
        {
            var axes = _gzLocal ? _selected.Node.GlobalTransform.Basis.Orthonormalized() : Basis.Identity;
            w.Write((byte)1); w.Write((byte)_gzMode); w.Write((byte)_gzDrag); CoopWV(w, SelectionPivot()); CoopWV(w, axes.X); CoopWV(w, axes.Y); CoopWV(w, axes.Z);
            return;
        }
        if ((_sculptMode || _paintMode) && _brushCursor != null && _brushCursor.Visible)
        {
            string label = _paintMode
                ? PaintLayerTypeNames[System.Math.Clamp(_paintLayerType, 0, PaintLayerTypeNames.Length - 1)] + (_paintLayerType == 0 && _paintLayer >= 0 && _paintLayer < SplatLayerNames.Length ? " " + SplatLayerNames[_paintLayer]
                    : _paintLayerType == 1 && _paintLayer >= 0 && _paintLayer < BiomeLayerNames.Length ? " " + BiomeLayerNames[_paintLayer] : "")
                : "Terrain " + SculptOpNames[System.Math.Clamp(_sculptOp, 0, SculptOpNames.Length - 1)];
            var c = _brushMat?.AlbedoColor ?? Colors.Orange;
            w.Write((byte)(_paintMode ? 3 : 2)); CoopWV(w, _brushCursor.GlobalPosition); w.Write(_brushCursor.Scale.X); w.Write(label); w.Write(c.R); w.Write(c.G); w.Write(c.B);
            return;
        }
        if ((_brushMode || _scatterMode) && _cam != null)
        {
            var mp = GetViewport().GetMousePosition();
            if (RayTerrain(_cam.ProjectRayOrigin(mp), _cam.ProjectRayNormal(mp), out var hit))
            {
                float r = _scatterMode ? _scatterRadius : System.Math.Max(3f, _brushSpacing * 2f);
                string label = _scatterMode ? "Scatter " + System.IO.Path.GetFileNameWithoutExtension(_placePath ?? "") : $"Prefab brush ({_brushItems.Count})";
                w.Write((byte)4); CoopWV(w, hit + Vector3.Up * 0.6f); w.Write(r); w.Write(label); w.Write(0.35f); w.Write(0.8f); w.Write(1f);
                return;
            }
        }
        if (_bpMode && _bpGhost != null && GodotObject.IsInstanceValid(_bpGhost) && _bpGhost.Visible && _bpGhost.IsInsideTree() && BpCurrent != null)
        {
            w.Write((byte)5); w.Write(BpCurrent.Path); w.Write(_bpGrade); CoopWX(w, _bpGhost.GlobalTransform); w.Write(_bpLastOk);
            return;
        }
        if (_placePath != null && _ghostNode != null && GodotObject.IsInstanceValid(_ghostNode) && _ghostNode.Visible && _ghostNode.IsInsideTree())
        {
            w.Write((byte)5); w.Write(_placePath); w.Write(0); CoopWX(w, _ghostNode.GlobalTransform); w.Write(true);
            return;
        }
        w.Write((byte)0);
    }
    byte[] _coopFakeTool;

    static void CoopWX(BinaryWriter w, GTransform x) { CoopWV(w, x.Basis.X); CoopWV(w, x.Basis.Y); CoopWV(w, x.Basis.Z); CoopWV(w, x.Origin); }
    static GTransform CoopRX(BinaryReader r) { var bx = CoopRV(r); var by = CoopRV(r); var bz = CoopRV(r); return new GTransform(new Basis(bx, by, bz), CoopRV(r)); }

    // ---------------------------------------------------------------- presence in
    void CoopApplyPresence(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        int id = r.ReadInt32();
        if (id == _coopPeerId) return;
        double sendT = r.ReadDouble();
        var pos = CoopRV(r); float yaw = r.ReadSingle(), pitch = r.ReadSingle();
        var v = CoopVizOf(id);
        v.Target = pos; v.TYaw = yaw; v.TPitch = pitch;
        if (!v.Has) { v.Pos = pos; v.Yaw = yaw; v.Pitch = pitch; v.Has = true; }
        v.Avatar = CoopAvatarOf(id);
        v.Tool = r.ReadByte();
        switch (v.Tool)
        {
            case 1: v.GzMode = r.ReadByte(); v.GzDrag = r.ReadByte(); v.Pivot = CoopRV(r); v.Axes = new Basis(CoopRV(r), CoopRV(r), CoopRV(r)); break;
            case 2: case 3: case 4: v.BrushPos = CoopRV(r); v.BrushR = r.ReadSingle(); v.Label = r.ReadString(); v.BrushCol = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); break;
            case 5: v.GhostPath = r.ReadString(); v.GhostGrade = r.ReadInt32(); v.GhostXf = CoopRX(r); v.GhostOk = r.ReadBoolean(); break;
        }
        CoopReadAnim(r, id);
        CoopInterpPush(id, v, sendT);   // CoopInterp.cs
    }

    CoopPeerViz CoopVizOf(int id)
    {
        if (_coopViz.TryGetValue(id, out var v) && GodotObject.IsInstanceValid(v.Root)) return v;
        var col = CoopPeerColor(id);
        v = new CoopPeerViz { Root = new Node3D { Name = $"CoopPeer{id}" } };
        v.Name = new Label3D { Name = "Name", Position = new Vector3(0, 0.55f, 0), FontSize = 32, PixelSize = 0.0012f, FixedSize = true, NoDepthTest = true, RenderPriority = 110, OutlineRenderPriority = 109, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Modulate = col, OutlineSize = 8 };
        v.Root.AddChild(v.Name);
        v.Look = new Node3D { Name = "Look" };
        var cone = new MeshInstance3D
        {
            Mesh = new CylinderMesh { TopRadius = 0f, BottomRadius = 0.18f, Height = 0.9f, RadialSegments = 12, Rings = 1 },
            RotationDegrees = new Vector3(-90, 0, 0), Position = new Vector3(0, 0, -0.75f), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(col, 0.55f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha },
        };
        v.Look.AddChild(cone);
        v.Root.AddChild(v.Look);
        AddChild(v.Root);
        _coopViz[id] = v;
        _coopMarkers[id] = v.Root;
        return v;
    }

    void CoopRemovePeerVisuals(int id)
    {
        void Free(Node n) { if (n != null && GodotObject.IsInstanceValid(n)) n.QueueFree(); }
        if (_coopMarkers.Remove(id, out var m)) Free(m);
        if (_coopSelViz.Remove(id, out var s)) Free(s);
        if (_coopViz.Remove(id, out var v)) { Free(v.Root); Free(v.ToolRoot); Free(v.Ghost); }
        _coopAnim.Remove(id); _coopInterp.Remove(id); _coopSelSig.Remove(id);   // CoopInterp.cs / CoopProtocol.cs
        MinimapRemoveMark("coop:" + id);
    }

    // ---------------------------------------------------------------- per frame
    void CoopVisualsTick()
    {
        if (_coopViz.Count == 0 || _cam == null) return;
        float dt = (float)GetProcessDeltaTime(), a = 1f - Mathf.Exp(-dt * 12f);
        double now = CoopNow;
        if (now >= _coopLodAt) { _coopLodAt = now + 0.25; CoopUpdateLod(); }   // CoopScale.cs: bodies / names for the nearest players only
        int builds = 0;
        foreach (var (id, v) in _coopViz)
        {
            if (!v.Has || !GodotObject.IsInstanceValid(v.Root)) continue;
            if (!CoopInterpApply(id, v, now))   // CoopInterp.cs: ~100 ms behind, between real samples (brief extrapolation on gaps)
            {
                v.Pos = v.Pos.Lerp(v.Target, a); v.Yaw = Mathf.LerpAngle(v.Yaw, v.TYaw, a); v.Pitch = Mathf.Lerp(v.Pitch, v.TPitch, a);
                if ((v.Pos - v.Target).LengthSquared() > 250000f) v.Pos = v.Target;   // jumped across the map: no slow glide
                v.RPivot = v.Pivot; v.RAxes = v.Axes; v.RBrush = v.BrushPos; v.RGhost = v.GhostXf;
            }
            v.Root.GlobalPosition = v.Pos;
            v.Root.Rotation = new Vector3(0, v.Yaw, 0);
            v.Look.Rotation = new Vector3(v.Pitch, 0, 0);
            if (now >= v.NameAt)
            {
                v.NameAt = now + 0.5;
                string nm = (_coopNames.TryGetValue(id, out var nn) ? nn : $"player {id}") + CoopPingSuffix(id) + CoopHpTag(id) + "\n" + CoopRoleTag(id);   // CoopProtocol.cs ping, CoopPlay.cs health, CoopRoles.cs role
                if (v.Name.Text != nm) v.Name.Text = nm;
            }
            v.Name.Visible = v.LodName;
            if (v.LodName) { var mc = v.Name.Modulate; if (Mathf.Abs(mc.A - v.NameAlpha) > 0.02f) v.Name.Modulate = new Color(mc, v.NameAlpha); }
            bool body = v.LodBody;
            bool inHead = !_playMode && _cam.GlobalPosition.DistanceSquaredTo(v.Pos) < 4f;   // both cameras at one place: not looking out of the other one's head
            if (body && v.Built != v.Avatar && builds++ == 0) CoopBuildBody(id, v);   // at most one suit build per frame (each hitches)
            if (v.Body != null && GodotObject.IsInstanceValid(v.Body) && v.Body.Visible != (body && !inHead)) v.Body.Visible = body && !inHead;
            if (body)
            {
                v.AnimAcc += dt;   // far bodies animate at a lower rate
                if (v.Dist < 120f || v.AnimAcc >= 0.05f) { CoopAnimTick(id, v, v.AnimAcc); v.AnimAcc = 0f; }
            }
            else if (v.Look != null && !v.Look.Visible) v.Look.Visible = true;
            CoopToolViz(id, v);
            CoopToolIdle(id, v);   // CoopToolGhost.cs
            if (now >= v.MiniAt) { v.MiniAt = now + 0.1; CoopMiniMarker(id, v); }   // the minimap redraws whole: ≤ 10 Hz per player
        }
    }

    // The chosen suit's wearable prefab (falls back to a simple figure when the bundles lack it).
    void CoopBuildBody(int id, CoopPeerViz v)
    {
        v.Built = v.Avatar;
        if (v.Body != null && GodotObject.IsInstanceValid(v.Body)) v.Body.QueueFree();
        v.Body = CoopBuildAnimBody(id, string.IsNullOrEmpty(v.Avatar) ? OutfitDefaultSpec : v.Avatar);
        v.Body.Name = "Body";
        v.Body.Position = new Vector3(0, -CoopEye, 0);
        v.Root.AddChild(v.Body);
    }

    Node3D CoopBuildSuit(string path)
    {
        Node3D node = null;
        try
        {
            var go = bundles != null && !string.IsNullOrEmpty(path) && path.StartsWith("assets/prefabs/clothes/") ? ResolveDataGo(path) : null;
            if (go != null) node = PlacePrefabXf(go, path, GTransform.Identity);
            if (node != null && CountMeshes(node) == 0) { node.QueueFree(); node = null; }
        }
        catch (System.Exception ex) { GD.PrintErr($"[coop] avatar {path}: {ex.Message}"); node = null; }
        if (node != null)
        {
            foreach (var mi in node.FindChildren("*", "GeometryInstance3D", true, false)) ((GeometryInstance3D)mi).CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
            return node;
        }
        // fallback: capsule body + head
        var root = new Node3D();
        var mat = new StandardMaterial3D { AlbedoColor = new Color(0.85f, 0.65f, 0.15f) };
        root.AddChild(new MeshInstance3D { Mesh = new CapsuleMesh { Radius = 0.28f, Height = 1.45f }, Position = new Vector3(0, 0.75f, 0), MaterialOverride = mat });
        root.AddChild(new MeshInstance3D { Mesh = new SphereMesh { Radius = 0.16f, Height = 0.32f }, Position = new Vector3(0, 1.62f, 0), MaterialOverride = mat });
        return root;
    }

    // ---------------------------------------------------------------- remote tools
    void CoopToolViz(int id, CoopPeerViz v)
    {
        var col = CoopPeerColor(id);
        if (v.ToolRoot == null || !GodotObject.IsInstanceValid(v.ToolRoot)) { v.ToolRoot = new Node3D { Name = $"CoopTool{id}" }; AddChild(v.ToolRoot); }
        string who = _coopNames.TryGetValue(id, out var nn) ? nn : $"editor {id}";
        // gizmo
        bool giz = v.Tool == 1;
        if (giz)
        {
            int key = v.GzMode * 16 + v.GzDrag;
            if (v.Gizmo == null || !GodotObject.IsInstanceValid(v.Gizmo) || v.GizmoKey != key) { if (v.Gizmo != null && GodotObject.IsInstanceValid(v.Gizmo)) v.Gizmo.QueueFree(); v.Gizmo = CoopBuildGizmo(v.GzMode, v.GzDrag, col); v.GizmoKey = key; v.ToolRoot.AddChild(v.Gizmo); }
            float dist = (_cam.GlobalPosition - v.RPivot).Length();
            float s = System.Math.Max(0.01f, dist * GzScreenFrac * 2f * Mathf.Tan(Mathf.DegToRad(_cam.Fov * 0.5f)) * 0.85f);
            var ax = v.RAxes.Orthonormalized();
            v.Gizmo.GlobalTransform = new GTransform(ax.ScaledLocal(new Vector3(s, s, s)), v.RPivot);
        }
        if (v.Gizmo != null && GodotObject.IsInstanceValid(v.Gizmo)) v.Gizmo.Visible = giz;
        // brush ring
        bool brush = v.Tool is 2 or 3 or 4;
        if (brush && (v.Ring == null || !GodotObject.IsInstanceValid(v.Ring)))
        {
            v.RingMat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, NoDepthTest = true, RenderPriority = 108, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
            v.Ring = new MeshInstance3D { Name = "Brush", Mesh = MakeUnitRing(), MaterialOverride = v.RingMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            v.ToolRoot.AddChild(v.Ring);
            // a thinner inner ring in the editor's colour tells whose brush it is
            v.Ring.AddChild(new MeshInstance3D { Mesh = MakeUnitRing(), Scale = new Vector3(0.9f, 1f, 0.9f), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, NoDepthTest = true, RenderPriority = 108, CullMode = BaseMaterial3D.CullModeEnum.Disabled, AlbedoColor = new Color(col, 0.8f) } });
        }
        if (v.Ring != null && GodotObject.IsInstanceValid(v.Ring))
        {
            v.Ring.Visible = brush;
            if (brush) { v.Ring.GlobalPosition = v.RBrush; v.Ring.Scale = new Vector3(System.Math.Max(0.5f, v.BrushR), 1f, System.Math.Max(0.5f, v.BrushR)); v.RingMat.AlbedoColor = new Color(v.BrushCol, 0.85f); }
        }
        // placement / building ghost
        bool ghost = v.Tool == 5 && v.GhostPath != "";
        if (ghost)
        {
            string gk = v.GhostPath + "|" + v.GhostGrade;
            if (v.Ghost == null || !GodotObject.IsInstanceValid(v.Ghost) || v.GhostKey != gk)
            {
                if (v.Ghost != null && GodotObject.IsInstanceValid(v.Ghost)) v.Ghost.QueueFree();
                v.Ghost = null; v.GhostKey = gk; v.GhostState = -1;
                var go = ResolveDataGo(v.GhostPath);
                if (go != null)
                {
                    _blockBuildGrade = System.Math.Max(0, v.GhostGrade);
                    try { v.Ghost = PlacePrefabXf(go, v.GhostPath, GTransform.Identity); } finally { _blockBuildGrade = 0; }
                    if (v.Ghost != null) { v.Ghost.Name = $"CoopGhost{id}"; AddChild(v.Ghost); }
                }
            }
            if (v.Ghost != null)
            {
                v.Ghost.GlobalTransform = v.RGhost;
                int st = v.GhostOk ? 1 : 0;
                if (st != v.GhostState)
                {
                    v.GhostState = st;
                    var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                        AlbedoColor = v.GhostOk ? new Color(col, 0.4f) : new Color(1f, 0.25f, 0.2f, 0.4f) };
                    foreach (var gi in v.Ghost.FindChildren("*", "GeometryInstance3D", true, false)) { ((GeometryInstance3D)gi).MaterialOverride = mat; ((GeometryInstance3D)gi).CastShadow = GeometryInstance3D.ShadowCastingSetting.Off; }
                }
            }
        }
        if (v.Ghost != null && GodotObject.IsInstanceValid(v.Ghost)) v.Ghost.Visible = ghost;
        // label: who and what
        if (v.ToolLabel == null || !GodotObject.IsInstanceValid(v.ToolLabel))
        {
            v.ToolLabel = new Label3D { FontSize = 26, PixelSize = 0.0011f, FixedSize = true, NoDepthTest = true, RenderPriority = 110, OutlineRenderPriority = 109, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Modulate = col, OutlineSize = 7 };
            v.ToolRoot.AddChild(v.ToolLabel);
        }
        v.ToolLabel.Visible = v.Tool != 0;
        if (v.Tool != 0)
        {
            string what = v.Tool switch
            {
                1 => (GzMode)System.Math.Min((int)v.GzMode, 2) switch { GzMode.Move => "Move", GzMode.Rotate => "Rotate", _ => "Scale" } + (v.GzDrag != 0 ? " (dragging)" : ""),
                2 or 3 or 4 => v.Label,
                _ => CoopGhostLabel(v.GhostPath, v.GhostGrade),   // CoopToolGhost.cs
            };
            string t = $"{who}: {what}";
            if (v.ToolLabel.Text != t) v.ToolLabel.Text = t;
            v.ToolLabel.GlobalPosition = v.Tool switch { 1 => v.RPivot, 2 or 3 or 4 => v.RBrush + Vector3.Up * 2f, _ => v.RGhost.Origin + Vector3.Up * 3f };
        }
    }

    // Unit gizmo (length 1) in gizmo space: x right, y up, Rust north (z) = −Z. Handle colours as the local gizmo,
    // the handle being dragged in yellow, centre dot in the editor's colour.
    Node3D CoopBuildGizmo(byte mode, byte drag, Color peer)
    {
        var root = new Node3D { Name = "Gizmo" };
        Color[] cols = { GzRed, GzGreen, GzBlue };
        var rot = new[] { new Vector3(0, 0, -90), Vector3.Zero, new Vector3(-90, 0, 0) };   // +Y mesh → +X, +Y, −Z
        var ringRot = new[] { new Vector3(0, 0, 90), Vector3.Zero, new Vector3(90, 0, 0) };   // torus (axis Y) → around X, Y, Z
        for (int i = 0; i < 3; i++)
        {
            var c = drag == i + 1 ? GzHot : cols[i];
            var axis = new Node3D { RotationDegrees = mode == 1 ? ringRot[i] : rot[i] };
            root.AddChild(axis);
            MeshInstance3D M(Mesh m, Vector3 at) { var mi = new MeshInstance3D { Mesh = m, Position = at, MaterialOverride = GzMat(new Color(c, 0.85f)), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off }; axis.AddChild(mi); return mi; }
            if (mode == 1) M(new TorusMesh { InnerRadius = 0.95f, OuterRadius = 1f, Rings = 48, RingSegments = 6 }, Vector3.Zero);
            else
            {
                M(new CylinderMesh { TopRadius = 0.022f, BottomRadius = 0.022f, Height = 0.8f, RadialSegments = 8, Rings = 1 }, new Vector3(0, 0.4f, 0));
                if (mode == 0) M(new CylinderMesh { TopRadius = 0f, BottomRadius = 0.07f, Height = 0.2f, RadialSegments = 12, Rings = 1 }, new Vector3(0, 0.9f, 0));
                else M(new BoxMesh { Size = new Vector3(0.12f, 0.12f, 0.12f) }, new Vector3(0, 0.94f, 0));
            }
        }
        root.AddChild(new MeshInstance3D { Mesh = new SphereMesh { Radius = 0.07f, Height = 0.14f, RadialSegments = 12, Rings = 6 }, MaterialOverride = GzMat(peer), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        return root;
    }

    // Arrow + name per editor through the minimap mark API (MinimapMarkers.cs), key "coop:<peer>".
    void CoopMiniMarker(int id, CoopPeerViz v)
    {
        if (_heightSize <= 0) return;
        string nm = _coopNames.TryGetValue(id, out var nn) ? nn : $"editor {id}";
        float px = _heightSize / (float)MinimapSize;   // the minimap overlay redraws whole: only when the arrow moved a pixel / turned
        if (v.Mini && nm == v.MiniName && new Vector2(v.Pos.X - v.MiniPos.X, v.Pos.Z - v.MiniPos.Z).LengthSquared() < px * px && Mathf.Abs(Mathf.AngleDifference(v.Yaw, v.MiniYaw)) < 0.05f) return;
        v.MiniPos = v.Pos; v.MiniYaw = v.Yaw; v.MiniName = nm;
        MinimapSetMark("coop:" + id, v.Pos, CoopPeerColor(id), nm, v.Yaw);
        v.Mini = true;
    }

    // ---------------------------------------------------------------- join / leave popups
    readonly List<string> _coopNoticeLog = new();

    void CoopNotify(string text, Color col)
    {
        GD.Print("[coop] notice: " + text);
        _coopNoticeLog.Add(text); if (_coopNoticeLog.Count > 50) _coopNoticeLog.RemoveAt(0);
        Notify(text, LogNotice, col);   // Console.cs notice stack (was its own stack at the same spot)
    }

    void CoopNotifyPeerChanges(Dictionary<int, string> old)
    {
        if (old.Count == 0)
        {
            if (_coopClient && _coopNames.TryGetValue(0, out var hn)) CoopNotify($"Joined {hn}'s co-op session ({_coopNames.Count} editors)", CoopPeerColor(0));
            return;
        }
        foreach (var kv in _coopNames) if (!old.ContainsKey(kv.Key) && kv.Key != _coopPeerId) CoopNotify($"{kv.Value} joined the session", CoopPeerColor(kv.Key));
        foreach (var kv in old) if (!_coopNames.ContainsKey(kv.Key) && kv.Key != _coopPeerId) CoopNotify($"{kv.Value} left the session", CoopPeerColor(kv.Key).Darkened(0.15f));
    }

}
