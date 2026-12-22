using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Node = Godot.Node;
using Mesh = Godot.Mesh;

namespace RustBuild;

// Play mode items: a 1–7 hotbar (hand, rock, hatchet, pickaxe, torch, flashlight, building plan — the game's world models held in
// front of the camera), LMB swings the held item, E uses what the crosshair is on: IO entities (switches, buttons,
// timers, card readers, fuse boxes → IOSim.cs), loot containers (map loot profile if one is assigned, else the
// container's own loot tables), dropped loot, Server Spawns (PlaySpawns.cs) and — when nothing else is there — doors.
// Hover text names the target and shows IO power. Everything is view state, reset when play mode ends.
public partial class Main
{
    static readonly (string Name, string Model)[] PiTools =
    {
        ("Hand", null),
        ("Rock", "assets/prefabs/weapons/rock/rock.worldmodel.prefab"),
        ("Hatchet", "assets/prefabs/weapons/hatchet/hatchet.worldmodel.prefab"),
        ("Pickaxe", "assets/prefabs/weapons/pickaxe/pickaxe.worldmodel.prefab"),
        ("Torch", "assets/prefabs/weapons/torch/torch.worldmodel.prefab"),
        ("Flashlight", "assets/prefabs/tools/flashlight/flashlight.worldmodel.prefab"),
        ("Building Plan", PpModel),   // PlayPlanner.cs
        ("Revolver", "assets/prefabs/weapons/revolver/pistol_revolver.worldmodel.prefab"),   // CoopPvp.cs
        ("Spray Can", SkCanModel),   // SprayCan.cs (last slot)
    };
    int _piSlot;
    Node3D _piHand; readonly Node3D[] _piHeld = new Node3D[PiTools.Length];
    OmniLight3D _piTorch; bool _piFlashOurs;
    float _piSwing = -1f, _piCooldown;
    CanvasLayer _piHud; readonly PanelContainer[] _piSlotPanels = new PanelContainer[PiTools.Length];
    Label _piHover, _piToast, _piInvLbl, _piHint; double _piToastT, _piHoverT;
    PanelContainer _piLootPanel; Label _piLootTitle, _piLootBody; PiLoot _piLootOpen; Vector3 _piLootAt;
    readonly Dictionary<string, int> _piInv = new();
    readonly Dictionary<Node3D, Inst> _piInstByNode = new();
    readonly Dictionary<Inst, float> _piInstHp = new();
    readonly List<Inst> _piHiddenInsts = new();

    sealed class PiLoot { public string Title = "", Source = ""; public List<(string name, int amount)> Items = new(); public Action OnEmptied; }
    readonly Dictionary<object, PiLoot> _piLootCache = new();
    sealed class PiDrop { public Node3D Node; public PiLoot Loot; }
    readonly List<PiDrop> _piDrops = new();

    struct PiTarget { public int Kind; public int Sp; public IOSimNode Io; public Inst Ins; public PiDrop Drop; public float Dist; public Vector3 Point; }
    const int PtNone = 0, PtSpawn = 1, PtIO = 2, PtInst = 3, PtDrop = 4, PtDoor = 5;

    // ---- hooks ----
    void PlayItemsEnter()
    {
        _piInstByNode.Clear();
        foreach (var ins in instances) if (InstAlive(ins)) _piInstByNode[ins.Node] = ins;
        _piInv.Clear(); _piInstHp.Clear(); _piLootCache.Clear(); _piSwing = -1f; _piCooldown = 0f;
        IOSimBuild();
        PiSelect(_piSlot, true);
    }

    void PlayItemsExit()
    {
        SprayCanPlayExit();   // SprayCan.cs: keep / remove play mode sprays
        IOSimClear();
        PsExit();
        foreach (var ins in _piHiddenInsts) if (InstAlive(ins)) ins.Node.Visible = true;
        _piHiddenInsts.Clear(); _piInstHp.Clear();
        foreach (var d in _piDrops) if (GodotObject.IsInstanceValid(d.Node)) d.Node.QueueFree();
        _piDrops.Clear(); _piLootCache.Clear(); _piLootOpen = null; _piInv.Clear();
        if (_piLootPanel != null) _piLootPanel.Visible = false;
        if (_piFlashOurs) { SetFlashlight(false); _piFlashOurs = false; }
        PlayPlannerExit(); PlayLightsExit();   // PlayPlanner.cs, PlayLights.cs
        PvpPlayExit();   // CoopPvp.cs: ammo / death HUD off
        NpPlayExit();   // NpcPatrolsPlay.cs: scientists go
        BreakExit();   // PlayModeDoorsBarricades.cs: broken barricades back
        if (_piHand != null && GodotObject.IsInstanceValid(_piHand)) _piHand.QueueFree();
        _piHand = null; _piTorch = null; Array.Clear(_piHeld);
        if (_piHud != null) _piHud.Visible = false;
        _piInstByNode.Clear();
    }

    void PlayItemsTick(float dt)
    {
        if (_player == null) return;
        PiEnsureHud();
        PlayPlannerTick();   // PlayPlanner.cs
        SprayCanPlayTick(dt);   // SprayCan.cs
        PsBodiesTick(dt);
        PsFallTick(dt);
        IOSimTick(dt);
        _piCooldown -= dt;
        if (_piHand != null && GodotObject.IsInstanceValid(_piHand))
        {
            // swing: wind up, chop down, recover (0.45 s)
            float a = 0f, f = 0f;
            if (_piSwing >= 0f)
            {
                _piSwing += dt / 0.45f;
                float s = _piSwing;
                a = s < 0.25f ? Mathf.Lerp(0f, 0.55f, s / 0.25f) : s < 0.5f ? Mathf.Lerp(0.55f, -1.1f, (s - 0.25f) / 0.25f) : Mathf.Lerp(-1.1f, 0f, Mathf.Clamp((s - 0.5f) / 0.5f, 0f, 1f));
                f = s < 0.5f ? s * 0.25f : (1f - s) * 0.25f;
                if (_piSwing >= 1f) _piSwing = -1f;
            }
            float bob = _player.Velocity.Length() > 0.5f && _player.IsOnFloor() ? Mathf.Sin(Time.GetTicksMsec() / 1000f * 9f) * 0.012f : 0f;
            _piHand.Visible = !_playThird;   // PlayAnim.cs third person: the avatar is seen, not the first-person item
            _piHand.Transform = new Transform3D(new Basis(Vector3.Right, a), new Vector3(0.3f, -0.36f + bob, -0.55f - f));
            if (_piTorch != null && GodotObject.IsInstanceValid(_piTorch)) _piTorch.LightEnergy = _plTorchE * (1f + Mathf.Sin(Time.GetTicksMsec() / 1000f * 23f) * 0.075f + Mathf.Sin(Time.GetTicksMsec() / 1000f * 7.3f) * 0.11f);
        }
        if ((_piToastT -= dt) <= 0 && _piToast != null) _piToast.Visible = false;
        if (_piLootOpen != null && _player.GlobalPosition.DistanceTo(_piLootAt) > 3.5f) PiCloseLoot();
        if ((_piHoverT -= dt) <= 0 && _piHover != null)
        {
            _piHoverT = 0.1;
            var t = PiTargetAt(3.5f);
            _piHover.Text = t.Kind == PtNone ? BreakHover() : PiDescribe(t);   // PlayModeDoorsBarricades.cs
            if (_piInvLbl != null) _piInvLbl.Text = _piInv.Count == 0 ? "" : "Gathered: " + string.Join("  ·  ", _piInv.OrderByDescending(kv => kv.Value).Take(10).Select(kv => $"{kv.Key} {kv.Value}"));
        }
    }

    // PlayInput hook: true = handled.
    bool PlayItemsInput(InputEvent e)
    {
        if (!_playMode || _player == null) return false;
        if (PlayPlannerInput(e)) return true;   // PlayPlanner.cs
        if (PvpInput(e)) return true;   // CoopPvp.cs: revolver reload
        if (SprayCanPlayInput(e)) return true;   // SprayCan.cs: spray can
        if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (k.Keycode >= Key.Key1 && k.Keycode < Key.Key1 + PiTools.Length) { PiSelect((int)(k.Keycode - Key.Key1), false); return true; }
            if (KB("play.wires", k)) { SimToggleWires(); return true; }   // DoorControllerCheck.cs
            if (k.Keycode == Key.E)
            {
                if (_piLootOpen != null) { PiTakeAll(); return true; }
                return PiUse();
            }
            if ((k.Keycode == Key.Escape || k.Keycode == Key.Tab) && _piLootOpen != null) { PiCloseLoot(); return true; }
        }
        if (e is InputEventMouseButton mb && mb.Pressed && Input.MouseMode == Input.MouseModeEnum.Captured)
        {
            if (mb.ButtonIndex == MouseButton.WheelUp) { PiSelect((_piSlot + PiTools.Length - 1) % PiTools.Length, false); return true; }
            if (mb.ButtonIndex == MouseButton.WheelDown) { PiSelect((_piSlot + 1) % PiTools.Length, false); return true; }
            if (mb.ButtonIndex == MouseButton.Left) { PiAttack(); return true; }
        }
        return false;
    }

    // ---- hotbar / held item ----
    void PiSelect(int slot, bool force)
    {
        slot = Math.Clamp(slot, 0, PiTools.Length - 1);
        if (slot == _piSlot && !force && _piHand != null) return;
        _piSlot = slot;
        if (_piHand == null || !GodotObject.IsInstanceValid(_piHand)) { _piHand = new Node3D { Name = "PlayHand" }; _cam.AddChild(_piHand); Array.Clear(_piHeld); _piTorch = null; }
        for (int i = 0; i < PiTools.Length; i++) if (_piHeld[i] != null && GodotObject.IsInstanceValid(_piHeld[i])) _piHeld[i].Visible = i == slot;
        if (PiTools[slot].Model != null && (_piHeld[slot] == null || !GodotObject.IsInstanceValid(_piHeld[slot])))
        {
            // world models are held by the grip at their origin, blade/head along +Y
            var n = PiBuildModel(PiTools[slot].Model, Transform3D.Identity);
            if (n != null)
            {
                var hold = new Node3D { Name = PiTools[slot].Name };
                hold.Transform = new Transform3D(new Basis(Vector3.Up, -0.35f) * new Basis(Vector3.Right, -0.25f), Vector3.Zero);
                hold.AddChild(n);
                foreach (var gi in n.FindChildren("*", "GeometryInstance3D", true, false).OfType<GeometryInstance3D>()) { gi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off; gi.VisibilityRangeEnd = 0; gi.VisibilityRangeBegin = 0; gi.ExtraCullMargin = 2f; }
                _piHand.AddChild(hold);
                _piHeld[slot] = hold;
                if (slot == ToolTorch) _piTorch = PlayTorchFx(hold, n);   // PlayLights.cs: the game's flame + light
            }
        }
        PlayFlashlight(slot == ToolFlashlight);   // PlayLights.cs: the game's flashlight beam
        PlayPlannerSelect(slot == ToolPlanner);   // PlayPlanner.cs
        PiRefreshHotbar();
        GD.Print($"[playitems] holding {PiTools[slot].Name}");
    }

    // A prefab's model, without registering its colliders / triggers / IO / animators with the map.
    Node3D PiBuildModel(string path, Transform3D xf)
    {
        var go = ResolveDataGo(path);
        if (go == null) return null;
        int vs0 = _volSpecs.Count, ah = _animHosts.Count, ie = _ioEmb.Count;
        Node3D n = null;
        try { n = PlacePrefabXf(go, path, xf); }
        catch (Exception ex) { GD.Print($"[playitems] model {path}: {ex.Message}"); }
        if (_volSpecs.Count > vs0) _volSpecs.RemoveRange(vs0, _volSpecs.Count - vs0);
        if (_animHosts.Count > ah) _animHosts.RemoveRange(ah, _animHosts.Count - ah);
        if (_ioEmb.Count > ie) _ioEmb.RemoveRange(ie, _ioEmb.Count - ie);
        // world models whose LOD children are all inactive (rock.worldmodel): take the first LOD renderer as it is
        if (n != null && !n.FindChildren("*", "MeshInstance3D", true, false).Any(m => m.Name != "Gizmo"))
        {
            foreach (var ch in n.GetChildren()) { n.RemoveChild(ch); ch.QueueFree(); }
            go.EnsureLinks();
            foreach (var cr in go.m_Transform.m_Children)
            {
                if (!cr.TryGet(out AssetStudio.Transform ct) || !ct.m_GameObject.TryGet<GameObject>(out var cg)) continue;
                cg.EnsureLinks();
                if (BreakShimMesh(cg) is { } fs && BreakShimPreview(fs) is { } fmi) { fmi.Name = cg.m_Name; fmi.Transform = LocalTransform(ct); n.AddChild(fmi); break; }   // Ferrite
                if (cg.m_MeshFilter == null || cg.m_MeshRenderer == null || !cg.m_MeshFilter.m_Mesh.TryGet(out var mesh)) continue;
                var mi = new MeshInstance3D { Name = cg.m_Name, Mesh = GetArrayMesh(mesh), Transform = LocalTransform(ct) };
                ApplyMaterials(mi, cg.m_MeshRenderer, mesh.assetsFile, mesh.m_PathID);
                FixMaterialOrder(mi);
                n.AddChild(mi);
                break;
            }
        }
        return n;
    }

    // ---- targeting ----
    Inst PiInstOf(Node n)
    {
        for (Node q = n; q != null && q != world; q = q.GetParent())
            if (q is Node3D q3 && _piInstByNode.TryGetValue(q3, out var ins)) return ins;
        return null;
    }

    // Ray vs a spawn's colliders (local boxes) — works before the physics bodies are in the space.
    float PsRayHit(int i, Vector3 from, Vector3 dir, float reach)
    {
        var inst = _spInst[i];
        var cols = PsColliders(inst.Prefab);
        float best = float.MaxValue;
        bool Box(Transform3D g, Vector3 half)
        {
            var inv = g.AffineInverse(); var o = inv * from; var d = inv.Basis * dir;
            float t0 = 0f, t1 = reach * 4f;
            for (int a = 0; a < 3; a++)
            {
                float oa = o[a], da = d[a], h = half[a];
                if (Mathf.Abs(da) < 1e-6f) { if (oa < -h || oa > h) return false; continue; }
                float ta = (-h - oa) / da, tb = (h - oa) / da; if (ta > tb) (ta, tb) = (tb, ta);
                t0 = Mathf.Max(t0, ta); t1 = Mathf.Min(t1, tb); if (t0 > t1) return false;
            }
            var hit = g * (o + d * t0); float dist = hit.DistanceTo(from);
            if (dist < best) best = dist;
            return true;
        }
        foreach (var (lx, s) in cols)
        {
            var g = inst.Xf * lx;
            if (s.Kind == 3) { var m = s.Mesh; if (m == null) continue; var bb = m.GetAabb(); Box(g * new Transform3D(Basis.Identity, bb.GetCenter()), bb.Size * 0.5f); }
            else Box(g * new Transform3D(Basis.Identity, s.Center), s.Size * 0.5f);
        }
        if (cols.Count == 0) Box(new Transform3D(Basis.Identity, inst.Xf.Origin + Vector3.Up * 0.45f), Vector3.One * 0.45f);
        return best <= reach ? best : float.MaxValue;
    }

    // Interaction ray: the camera in first person; in third person (PlayAnim.cs, V) from the player's eyes toward what the
    // crosshair points at, so reach is measured from the player and not from the orbit camera behind him.
    void PiRay(out Vector3 from, out Vector3 dir)
    {
        from = _cam.GlobalPosition; dir = -_cam.GlobalTransform.Basis.Z;
        if (!_playThird || _player == null) return;
        var head = _player.GlobalPosition + Vector3.Up * (_playCrouch ? PlayCrouchEye : PlayEye);
        var q = PhysicsRayQueryParameters3D.Create(from, from + dir * 80f, 0xFFFFFFFF);
        q.Exclude = new Godot.Collections.Array<Rid> { _player.GetRid() };
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(q);
        var aim = hit.Count > 0 ? (Vector3)hit["position"] : from + dir * 80f;
        if (hit.Count == 0 && RayTerrain(from, dir, out var th) && th.DistanceTo(from) < 80f) aim = th;
        // a point between the camera and the player's head (e.g. aiming at the ground behind) would turn the ray around
        if ((aim - head).Dot(dir) < 0.2f) aim = head + dir * 3f;
        from = head; dir = (aim - head).Normalized();
    }

    // PlayInteract (Main.cs) with our ray: animated doors, then name-matched door nodes.
    void PiDoorInteract(Vector3 from, Vector3 dir)
    {
        var q = PhysicsRayQueryParameters3D.Create(from, from + dir * 3.5f);
        q.Exclude = new Godot.Collections.Array<Rid> { _player.GetRid() };
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(q);
        if (TryToggleAnimDoor(hit, from, dir)) return;
        Node3D door = null;
        if (hit.Count > 0 && hit["collider"].AsGodotObject() is Node col && col.HasMeta("hostPath"))
            for (Node n = GetNodeOrNull<Node3D>(col.GetMeta("hostPath").AsNodePath()); n != null && n != world; n = n.GetParent())
                if (n is Node3D n3 && IsDoorName(n3.Name) && InDoorEntity(n3)) { door = n3; break; }
        door ??= NearestDoorInFront(from, dir, 3.0f);
        if (door == null) { GD.Print("[play] nothing to open here"); return; }
        ToggleDoor(door, from);
    }

    PiTarget PiTargetAt(float reach)
    {
        var t = new PiTarget { Kind = PtNone, Sp = -1, Dist = reach };
        if (_cam == null || _player == null) return t;
        PiRay(out var from, out var dir);
        var q = PhysicsRayQueryParameters3D.Create(from, from + dir * reach, 0xFFFFFFFF);
        q.Exclude = new Godot.Collections.Array<Rid> { _player.GetRid() };
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(q);
        float wall = reach;
        if (hit.Count > 0)
        {
            var pos = (Vector3)hit["position"]; float d = pos.DistanceTo(from);
            var col = hit["collider"].AsGodotObject() as Node;
            bool goneBody = false;
            if (col != null && col.HasMeta("sp")) { int i = col.GetMeta("sp").AsInt32(); if (_spInst != null && i < _spInst.Length && !_psGone.Contains(i)) return new PiTarget { Kind = PtSpawn, Sp = i, Dist = d, Point = pos }; goneBody = true; }
            if (col != null && col.HasMeta("pidrop")) { var dr = _piDrops.FirstOrDefault(x => x.Node == col.GetParent()); if (dr != null) return new PiTarget { Kind = PtDrop, Drop = dr, Dist = d, Point = pos, Sp = -1 }; }
            if (col != null && col.HasMeta("hostPath"))
            {
                var host = GetNodeOrNull<Node3D>(col.GetMeta("hostPath").AsNodePath());
                var io = SimNodeFor(host);
                if (io != null) return new PiTarget { Kind = PtIO, Io = io, Dist = d, Point = pos, Sp = -1 };
                // small switches / card readers / buttons mounted on door frames: their colliders sit behind the frame's
                var near = SimNodeOnRay(from, dir, d + 0.35f);
                if (near != null && SimInteractive(near)) return new PiTarget { Kind = PtIO, Io = near, Dist = d, Point = near.LightPos, Sp = -1 };
                if (FindAnimDoor(host) != null) return new PiTarget { Kind = PtDoor, Dist = d, Point = pos, Sp = -1 };
                var ins = PiInstOf(host);
                if (ins != null && EntKind(InstPath(ins)) == 1) return new PiTarget { Kind = PtInst, Ins = ins, Dist = d, Point = pos, Sp = -1 };
            }
            if (!goneBody) wall = d + 0.05f;   // a just-removed spawn's body lingers until the end of the frame
        }
        // geometric fallbacks: spawns (bodies may not be in the physics space yet), drops, small IO entities
        if (_spInst != null && _psBodies.Count > 0)
            foreach (int i in _psBodies.Keys)
            {
                if (_psGone.Contains(i)) continue;
                float d = PsRayHit(i, from, dir, Mathf.Min(wall, t.Dist));
                if (d < t.Dist) t = new PiTarget { Kind = PtSpawn, Sp = i, Dist = d, Point = from + dir * d };
            }
        foreach (var dr in _piDrops)
        {
            if (!GodotObject.IsInstanceValid(dr.Node)) continue;
            var c = dr.Node.GlobalPosition + Vector3.Up * 0.25f; var to = c - from; float along = to.Dot(dir);
            if (along > 0 && along < Mathf.Min(wall, t.Dist) && (to - dir * along).Length() < 0.45f) t = new PiTarget { Kind = PtDrop, Drop = dr, Dist = along, Point = c, Sp = -1 };
        }
        var ion = SimNodeOnRay(from, dir, Mathf.Min(wall, t.Dist));
        if (ion != null) t = new PiTarget { Kind = PtIO, Io = ion, Dist = (ion.LightPos - from).Length(), Point = ion.LightPos, Sp = -1 };
        return t;
    }

    string PiDescribe(PiTarget t) => t.Kind switch
    {
        PtSpawn => PsHover(t.Sp),
        PtIO => SimDescribe(t.Io),
        PtInst => $"{InstName(t.Ins)}\n[{(PiIsBarrel(t.Ins) ? "LMB break" : "E open")}]",
        PtDrop => $"Dropped loot ({t.Drop.Loot.Items.Count} items)\n[E look]",
        PtDoor => LockDoorHint(t.Point) ?? "Door\n[E open / close]",   // DoorLocks.cs
        _ => "",
    };

    bool PiIsBarrel(Inst ins) { string p = InstPath(ins)?.ToLowerInvariant() ?? ""; return p.Contains("barrel") && EntKind(InstPath(ins)) == 1; }

    // E
    bool PiUse()
    {
        if (ElevatorUse() is string em) { PiToast(em); return true; }   // ElevatorPlay.cs: ride / call a lift
        var t = PiTargetAt(3.2f);
        string msg = null;
        switch (t.Kind)
        {
            case PtDoor: case PtNone: { PiRay(out var f, out var d); PiDoorInteract(f, d); return true; }
            case PtIO: msg = SimUse(t.Io) ?? SimDescribe(t.Io).Split('\n')[0]; break;
            case PtSpawn: msg = PsUse(t.Sp); break;
            case PtDrop: PiShowLoot(t.Drop.Loot); break;
            case PtInst:
                if (PiIsBarrel(t.Ins)) msg = "break it with a tool (LMB) to get its loot";
                else { var ins = t.Ins; var l = PiInstLoot(ins); l.OnEmptied = () => { if (PiDestroyOnEmpty(ResolveDataGo(InstPath(ins)))) PiHideInst(ins); }; PiShowLoot(l); }
                break;
        }
        if (msg != null) PiToast(msg);
        return true;
    }

    // LMB
    void PiAttack()
    {
        if (_piCooldown > 0f || PvpBlocked() || NpPlayerDead) return;   // NpcPatrolsPlay.cs: dead
        if (PvpFire()) return;   // CoopPvp.cs: revolver
        _piCooldown = PvpRepeatDelay(_piSlot); _piSwing = 0f;   // the game's repeatDelay per weapon
        PvpSwing(_piSlot);   // CoopPvp.cs: everyone sees and hears the swing
        if (CoopPlayAttack(_piSlot)) return;   // CoopPlay.cs: a co-op player under the crosshair (the host decides)
        if (NpMelee(_piSlot)) return;   // NpcPatrolsPlay.cs: a patrolling scientist under the crosshair
        if (BreakAttack(_piSlot)) return;   // PlayModeDoorsBarricades.cs: monument barricades / blockers
        var t = PiTargetAt(2.6f);
        string msg = null;
        if (t.Kind == PtSpawn) msg = PsHit(t.Sp, _piSlot, t.Point);
        else if (t.Kind == PtInst && PiIsBarrel(t.Ins)) msg = PiHitInst(t.Ins, t.Point);
        if (msg != null) PiToast(msg);
    }

    string PiHitInst(Inst ins, Vector3 at)
    {
        float dmg = PsToolDamage(PsBarrel, _piSlot);
        if (dmg <= 0) return "barrels need a rock, hatchet, pickaxe or torch";
        float hp = (_piInstHp.TryGetValue(ins, out var h) ? h : 1f) - dmg; _piInstHp[ins] = hp;
        PsChips(at, new Color(0.35f, 0.38f, 0.42f), 3);
        if (hp > 0) return $"(barrel {Mathf.CeilToInt(hp * 100)}%)";
        var xf = ins.Node.GlobalTransform;
        var loot = PiInstLoot(ins);
        PiHideInst(ins);
        PsGibs(xf, "assets/bundled/prefabs/fx/entities/loot_barrel/gib.prefab", new Color(0.25f, 0.33f, 0.45f));
        PiDropLoot(xf.Origin, loot);
        return "barrel broken — loot dropped (E to look)";
    }

    void PiHideInst(Inst ins)
    {
        if (!InstAlive(ins) || !ins.Node.Visible) return;
        ins.Node.Visible = false; _piHiddenInsts.Add(ins);
        _blockedHosts.Add(ins.Node); PlayEnforceBlockers();
    }

    string PiGive(string item, int n)
    {
        if (n <= 0) return "";
        _piInv.TryGetValue(item, out int c); _piInv[item] = c + n;
        return $"+{n} {item}";
    }

    // ---- loot ----
    PiLoot PiInstLoot(Inst ins)
    {
        if (_piLootCache.TryGetValue(ins, out var l)) return l;
        string prof = CategoryProfile(CoopCatOf(ins));
        var items = PiRollLoot(ResolveDataGo(InstPath(ins)), prof, ins.Node.GetInstanceId().GetHashCode(), out var src);
        return _piLootCache[ins] = new PiLoot { Title = InstName(ins), Source = src, Items = items };
    }

    PiLoot PiSpawnLoot(int i)
    {
        if (_piLootCache.TryGetValue(("sp", i), out var l)) return l;
        var items = PiRollLoot(ResolveDataGo(_spPrefabs[_spInst[i].Prefab]), null, i * 7919 + 17, out var src);
        return _piLootCache[("sp", i)] = new PiLoot { Title = PsName(i), Source = src, Items = items };
    }

    readonly Dictionary<(SerializedFile, long), System.Collections.IDictionary> _piTypeCache = new();
    System.Collections.IDictionary PiType(object pptr, SerializedFile sf, out string name)
    {
        name = null;
        if (pptr is not System.Collections.IDictionary d || sf == null) return null;
        long pid; int fid;
        try { pid = Convert.ToInt64(d["m_PathID"]); fid = Convert.ToInt32(d["m_FileID"]); } catch { return null; }
        if (pid == 0) return null;
        var pp = new PPtr<MonoBehaviour>(fid, pid, sf);
        if (!pp.TryGet(out var mb) || mb == null) return null;
        name = mb.m_Name;
        var key = (mb.assetsFile, mb.m_PathID);
        if (_piTypeCache.TryGetValue(key, out var t)) return t;
        try { t = mb.ToType(); } catch { t = null; }
        if (t != null) t["__sf"] = mb.assetsFile;
        return _piTypeCache[key] = t;
    }

    string PiItemName(object pptr, SerializedFile sf)
    {
        var t = PiType(pptr, sf, out var nm);
        if (t == null) return null;
        string s = PhraseText(t["displayName"]);
        return string.IsNullOrEmpty(s) ? t["shortname"] as string ?? nm : s;
    }

    static System.Collections.IDictionary PiRootMb(GameObject go, Func<string, bool> cls, out SerializedFile sf)
    {
        sf = null;
        if (go == null) return null;
        go.EnsureLinks();
        foreach (var cp in go.m_Components)
            if (cp.TryGet<AssetStudio.Object>(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && cls(ms.m_ClassName))
            {
                try { sf = mb.assetsFile; return mb.ToType(); } catch { return null; }
            }
        return null;
    }

    // LootContainer.FillLoot / LootSpawn.SpawnIntoContainer with a seeded random; a map loot profile (standard
    // lootcontainerdata, category ":::name") replaces the tables like the usual server extension does.
    List<(string name, int amount)> PiRollLoot(GameObject go, string profile, int seed, out string source)
    {
        var rng = new Random(seed);
        var res = new List<(string, int)>();
        source = "";
        if (!string.IsNullOrEmpty(profile))
        {
            var p = _loot?.FirstOrDefault(c => c.filename == profile);
            if (p != null)
            {
                source = $"map loot profile \"{profile}\" ({p.items.Count} items, spawns {p.spawnAmountMin}–{p.spawnAmountMax})";
                int n = Math.Min(p.items.Count, rng.Next(Math.Min(p.spawnAmountMin, p.spawnAmountMax), Math.Max(p.spawnAmountMin, p.spawnAmountMax) + 1));
                foreach (var it in p.items.OrderBy(_ => rng.Next()).Take(n))
                {
                    string nm = _itemByShort != null && _itemByShort.TryGetValue(it.shortname, out var d) ? d.Name : it.shortname;
                    res.Add((nm + (it.blueprint ? " (blueprint)" : ""), rng.Next(Math.Min(it.minimum, it.maximum), Math.Max(it.minimum, it.maximum) + 1)));
                }
                return PiMerge(res);
            }
            source = $"map loot profile \"{profile}\" (not in this map) — ";
        }
        var t = PiRootMb(go, c => LootClasses.Contains(c) || c.Contains("Loot"), out var sf);
        if (t == null) { source += "no loot table"; return res; }
        var names = new List<string>();
        void Spawn(object pptr, int depth)
        {
            var ls = PiType(pptr, sf, out var nm);
            if (ls == null || depth > 10) return;
            var lsf = ls["__sf"] as SerializedFile ?? sf;
            if (depth == 0 && nm != null) names.Add(nm);
            if (ls["subSpawn"] is System.Collections.IList sub && sub.Count > 0)
            {
                var entries = sub.OfType<System.Collections.IDictionary>().Select(e => (e, w: (int)IOF(e, "weight", 0))).Where(x => x.w > 0).ToList();
                int total = entries.Sum(x => x.w);
                if (total <= 0) return;
                int r = rng.Next(total);
                foreach (var (e, w) in entries)
                {
                    if ((r -= w) >= 0) continue;
                    int times = 1 + (int)IOF(e, "extraSpawns", 0);
                    for (int k = 0; k < times; k++) SpawnSub(e["category"], lsf, depth + 1);
                    break;
                }
                return;
            }
            if (ls["items"] is System.Collections.IList items)
                foreach (var o in items.OfType<System.Collections.IDictionary>())
                {
                    float amt = IOF(o, "amount", 1f), max = IOF(o, "maxAmount", -1f);
                    int n = (int)(max > 0 && max > amt ? amt + (float)rng.NextDouble() * (max - amt) : amt);
                    string item = PiItemName(o["itemDef"], lsf);
                    if (item != null && n > 0) res.Add((item, n));
                }
        }
        void SpawnSub(object pptr, SerializedFile f, int depth) { var keep = sf; sf = f; Spawn(pptr, depth); sf = keep; }
        if (t["LootSpawnSlots"] is System.Collections.IList slots && slots.Count > 0)
        {
            foreach (var s in slots.OfType<System.Collections.IDictionary>())
            {
                int num = (int)IOF(s, "numberToSpawn", 1); float prob = IOF(s, "probability", 1f);
                for (int j = 0; j < num; j++) if (rng.NextDouble() <= prob) Spawn(s["definition"], 0);
            }
            source += $"loot slots: {string.Join(", ", slots.OfType<System.Collections.IDictionary>().Select(s => { PiType(s["definition"], sf, out var n); return n; }).Where(n => n != null).Distinct())}";
        }
        else
        {
            int max = Math.Max(1, (int)IOF(t, "maxDefinitionsToSpawn", 1));
            for (int j = 0; j < max; j++) Spawn(t["lootDefinition"], 0);
            PiType(t["lootDefinition"], sf, out var ln);
            source += $"loot table: {ln ?? "?"}{(max > 1 ? $" ×{max}" : "")}";
        }
        int scrap = (int)IOF(t, "scrapAmount", 0);
        if (scrap > 0) res.Add(("Scrap", scrap));
        return PiMerge(res);
    }

    static List<(string, int)> PiMerge(List<(string name, int amount)> l) => l.GroupBy(x => x.name).Select(g => (g.Key, g.Sum(x => x.amount))).ToList();

    List<(string name, int amount)> PiCollectibleItems(GameObject go)
    {
        var res = new List<(string, int)>();
        var t = PiRootMb(go, c => c == "CollectibleEntity", out var sf);
        if (t?["itemList"] is System.Collections.IList l)
            foreach (var o in l.OfType<System.Collections.IDictionary>())
            {
                string n = PiItemName(o["itemDef"], sf); int a = (int)IOF(o, "amount", 1);
                if (n != null && a > 0) res.Add((n, a));
            }
        return res;
    }

    bool PiDestroyOnEmpty(GameObject go)
    {
        var t = PiRootMb(go, c => LootClasses.Contains(c) || c.Contains("Loot"), out _);
        return t == null || !t.Contains("destroyOnEmpty") || IOB(t, "destroyOnEmpty");
    }

    void PiDropLoot(Vector3 at, PiLoot loot)
    {
        if (_playRoot == null || loot == null || loot.Items.Count == 0) return;
        var root = new Node3D { Name = "LootDrop" };
        _playRoot.AddChild(root);
        root.GlobalPosition = new Vector3(at.X, Mathf.Max(at.Y, SampleTerrain(at.X, at.Z)) + 0.05f, at.Z);
        var model = PiBuildModel("assets/prefabs/misc/item drop/item_drop_backpack.prefab", Transform3D.Identity);
        if (model != null && CountMeshes(model) > 0) root.AddChild(model);
        else { model?.QueueFree(); root.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.45f, 0.3f, 0.35f) }, Position = new Vector3(0, 0.15f, 0), MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.35f, 0.3f, 0.2f) } }); }
        root.AddChild(new Label3D { Text = "Loot", FontSize = 40, PixelSize = 0.004f, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Position = new Vector3(0, 0.75f, 0), OutlineSize = 10, Modulate = new Color(1f, 0.9f, 0.55f) });
        var body = new StaticBody3D { CollisionLayer = 2, CollisionMask = 0 };
        body.SetMeta("pidrop", true);
        body.AddChild(new CollisionShape3D { Shape = new SphereShape3D { Radius = 0.4f }, Position = new Vector3(0, 0.25f, 0) });
        root.AddChild(body);
        var drop = new PiDrop { Node = root, Loot = loot };
        loot.OnEmptied = () => { if (GodotObject.IsInstanceValid(root)) root.QueueFree(); _piDrops.Remove(drop); };
        _piDrops.Add(drop);
    }

    void PiShowLoot(PiLoot l)
    {
        PiEnsureHud();
        _piLootOpen = l; _piLootAt = _player.GlobalPosition;
        _piLootTitle.Text = l.Title;
        var sb = new System.Text.StringBuilder();
        if (l.Items.Count == 0) sb.Append("(empty)\n");
        foreach (var (n, a) in l.Items) sb.Append($"  {a,5} × {n}\n");
        sb.Append('\n').Append(l.Source).Append("\n\n[E] take all     [Esc] close");
        _piLootBody.Text = sb.ToString();
        _piLootPanel.Visible = true;
        GD.Print($"[playitems] loot '{l.Title}': {string.Join(", ", l.Items.Select(i => $"{i.amount} {i.name}"))} ({l.Source})");
    }

    void PiCloseLoot() { _piLootOpen = null; if (_piLootPanel != null) _piLootPanel.Visible = false; }

    void PiTakeAll()
    {
        var l = _piLootOpen; if (l == null) return;
        var got = l.Items.Select(i => PiGive(i.name, i.amount)).Where(s => s.Length > 0).ToList();
        l.Items.Clear();
        PiCloseLoot();
        PiToast(got.Count > 0 ? "took " + string.Join(", ", got.Take(6)) + (got.Count > 6 ? "…" : "") : "nothing to take");
        l.OnEmptied?.Invoke();
    }

    // ---- HUD ----
    void PiEnsureHud()
    {
        if (_piHud != null && GodotObject.IsInstanceValid(_piHud)) { _piHud.Visible = true; return; }
        _piHud = new CanvasLayer { Name = "PlayItemsHud", Layer = 8 };
        AddChild(_piHud);
        Label L(int size, Color c) { var l = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, Modulate = c }; l.AddThemeFontSizeOverride("font_size", size); l.AddThemeConstantOverride("outline_size", 5); l.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f)); return l; }
        var bar = new HBoxContainer { Name = "Hotbar", MouseFilter = Control.MouseFilterEnum.Ignore };
        bar.AddThemeConstantOverride("separation", 6);
        bar.SetAnchorsPreset(Control.LayoutPreset.CenterBottom);
        bar.GrowHorizontal = Control.GrowDirection.Both; bar.GrowVertical = Control.GrowDirection.Begin;
        bar.OffsetTop = -78; bar.OffsetBottom = -14;
        for (int i = 0; i < PiTools.Length; i++)
        {
            var p = new PanelContainer { CustomMinimumSize = new Vector2(96, 58), MouseFilter = Control.MouseFilterEnum.Ignore };
            var v = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            var num = L(12, new Color(0.8f, 0.8f, 0.8f)); num.Text = (i + 1).ToString();
            var nm = L(15, Colors.White); nm.Text = PiTools[i].Name; nm.HorizontalAlignment = HorizontalAlignment.Center;
            v.AddChild(num); v.AddChild(nm); p.AddChild(v);
            bar.AddChild(p); _piSlotPanels[i] = p;
        }
        _piHud.AddChild(bar);
        _piHover = L(16, new Color(1f, 1f, 1f, 0.95f));
        _piHover.SetAnchorsPreset(Control.LayoutPreset.Center); _piHover.GrowHorizontal = Control.GrowDirection.Both;
        _piHover.HorizontalAlignment = HorizontalAlignment.Center; _piHover.OffsetTop = 22; _piHover.OffsetLeft = -300; _piHover.OffsetRight = 300;
        _piHud.AddChild(_piHover);
        _piToast = L(17, new Color(1f, 0.92f, 0.6f));
        _piToast.SetAnchorsPreset(Control.LayoutPreset.CenterBottom); _piToast.GrowHorizontal = Control.GrowDirection.Both; _piToast.GrowVertical = Control.GrowDirection.Begin;
        _piToast.HorizontalAlignment = HorizontalAlignment.Center; _piToast.OffsetTop = -134; _piToast.OffsetBottom = -106; _piToast.OffsetLeft = -400; _piToast.OffsetRight = 400;
        _piHud.AddChild(_piToast);
        _piInvLbl = L(14, new Color(0.85f, 1f, 0.85f));
        _piInvLbl.SetAnchorsPreset(Control.LayoutPreset.BottomLeft); _piInvLbl.GrowVertical = Control.GrowDirection.Begin; _piInvLbl.OffsetLeft = 16; _piInvLbl.OffsetTop = -164; _piInvLbl.OffsetBottom = -140;   // above the hotbar, its hint and the messages
        _piHud.AddChild(_piInvLbl);
        _piHint = L(13, new Color(1f, 1f, 1f, 0.75f));
        _piHint.Text = $"1–{PiTools.Length} / wheel: item   LMB: hit / chop / mine   E: use · open · pick up   {KBText("play.wires")}: powered wires";
        _piHint.SetAnchorsPreset(Control.LayoutPreset.CenterBottom); _piHint.GrowHorizontal = Control.GrowDirection.Both; _piHint.GrowVertical = Control.GrowDirection.Begin;
        _piHint.OffsetLeft = -400; _piHint.OffsetRight = 400; _piHint.OffsetTop = -102; _piHint.OffsetBottom = -82; _piHint.HorizontalAlignment = HorizontalAlignment.Center;   // above the hotbar
        _piHud.AddChild(_piHint);
        _piLootPanel = new PanelContainer { Name = "LootPanel", Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore };
        _piLootPanel.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.1f, 0.09f, 0.08f, 0.88f), ContentMarginLeft = 14, ContentMarginRight = 14, ContentMarginTop = 10, ContentMarginBottom = 10, CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4, CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4, BorderColor = new Color(0.55f, 0.45f, 0.3f), BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1 });
        _piLootPanel.SetAnchorsPreset(Control.LayoutPreset.CenterRight); _piLootPanel.GrowHorizontal = Control.GrowDirection.Begin; _piLootPanel.GrowVertical = Control.GrowDirection.Both;
        _piLootPanel.OffsetLeft = -460; _piLootPanel.OffsetRight = -60; _piLootPanel.CustomMinimumSize = new Vector2(380, 120);
        var lv = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _piLootTitle = L(19, new Color(1f, 0.85f, 0.5f));
        _piLootBody = L(15, Colors.White); _piLootBody.AutowrapMode = TextServer.AutowrapMode.WordSmart; _piLootBody.CustomMinimumSize = new Vector2(360, 0);
        lv.AddChild(_piLootTitle); lv.AddChild(_piLootBody); _piLootPanel.AddChild(lv);
        _piHud.AddChild(_piLootPanel);
        PiRefreshHotbar();
    }

    void PiRefreshHotbar()
    {
        for (int i = 0; i < PiTools.Length; i++)
        {
            var p = _piSlotPanels[i]; if (p == null || !GodotObject.IsInstanceValid(p)) continue;
            bool sel = i == _piSlot;
            p.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = sel ? new Color(0.45f, 0.62f, 0.25f, 0.85f) : new Color(0.12f, 0.12f, 0.12f, 0.6f), ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 4, ContentMarginBottom = 4,
                BorderColor = sel ? new Color(0.85f, 1f, 0.6f) : new Color(1, 1, 1, 0.2f), BorderWidthBottom = 2, BorderWidthTop = 2, BorderWidthLeft = 2, BorderWidthRight = 2, CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3 });
        }
    }

    void PiToast(string s)
    {
        PiEnsureHud();
        _piToast.Text = s; _piToast.Visible = true; _piToastT = 3.0;
        GD.Print("[playitems] " + s);
    }

    // Test helper: stand 'dist' m from spawn i (east side) in play mode and look at it.
    void PiDebugAim(int i, float dist)
    {
        var o = _spInst[i].Xf.Origin;
        var stand = o + new Vector3(1, 0, 0.3f).Normalized() * dist;
        if (!_playMode) DebugEnterPlayAt(stand.X, stand.Z, 0f);
        _player.GlobalPosition = new Vector3(stand.X, SampleTerrain(stand.X, stand.Z) + 0.05f, stand.Z);
        _player.Velocity = Vector3.Zero;
        UpdateTerrainPatch(true); RefreshPlayBodies(true);   // teleported: collision around the new spot now
        _psBodyAt = new Vector3(float.NaN, 0, 0); _psBodyT = 0; PsBodiesTick(0f);
        PiDebugLook(o + Vector3.Up * (PsKind(i) == PsTree ? 1.2f : PsKind(i) == PsCollect ? 0.25f : 0.45f));
    }

    void PiDebugLook(Vector3 at)
    {
        var eye = _player.GlobalPosition + Vector3.Up * PlayEye;
        var d = (at - eye).Normalized();
        _pYaw = Mathf.Atan2(-d.X, -d.Z); _pPitch = Mathf.Asin(Mathf.Clamp(d.Y, -1f, 1f));
        _cam.GlobalPosition = eye; _cam.GlobalRotation = new Vector3(_pPitch, _pYaw, 0f);
    }


}
