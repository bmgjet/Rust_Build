using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Quaternion = Godot.Quaternion;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Boat Building Planner (Tools menu): player boats from the game's boat building pieces, with the Building Planner's socket
// engine. Rust builds a boat on a Boat Building Station's netting; "Finish" (BoatBuildingStation.CreateBoat) spawns a PlayerBoat
// at the blocks' centre on the sea and parents the blocks + deployables to it, keeping their world positions. In the editor the
// first hull goes straight onto the sea where the station's netting would hold it (hull deck 0.5 m above the water, as player
// boats float in the game's demos), further blocks snap to the boat's sockets like core blocks, and parts (steering wheel, sail,
// engine, anchor…) go on its decks (SocketMod_BoatBuildingBlock) or their specific sockets (anchor). Each boat is an editor group
// (Inst.GroupId): clicking a part selects the whole boat, the gizmo moves it, Delete removes it. Boats are saved in the RustBuild
// data blob (<boat><part …/>), not in world.prefabs, so vanilla servers do not spawn loose boat blocks; RustBuildHelper spawns
// them as real player boats on the server's first start.
public partial class Main
{
    const float BoatSea = 0f;          // Env.oceanlevel
    const float BoatDeckY = 0.5f;      // hull pivot above the sea (player boats in the game's demos: hulls at local y 0.5)
    const float BoatHullDepth = 2.6f;  // hull bottom below its pivot (+0.1 clearance): shallower water is refused
    const int BoatMaxBlocks = 180, BoatMaxParts = 120;   // PlayerBoat.MaxBlockCount / MaxDeployableCount (server defaults)
    static readonly string[] BoatPartPaths =
    {
        "assets/prefabs/deployable/boatbuilding/steeringwheel/steeringwheel.deployed.prefab",
        "assets/prefabs/deployable/boatbuilding/sail/sail.deployed.prefab",
        "assets/prefabs/deployable/boatbuilding/smallengine/smallengine.deployed.prefab",
        "assets/prefabs/deployable/boatbuilding/anchor/anchor.deployed.prefab",
        "assets/prefabs/deployable/boatbuilding/cannon/cannon.deployed.prefab",
        "assets/prefabs/deployable/boatbuilding/small_ramp/small_ramp.deployed.prefab",
        "assets/prefabs/deployable/boatbuilding/plank/plank.deployed.prefab",
        "assets/prefabs/building/door.hinged.mboat/door.hinged.mboat.wood.prefab",
    };
    static readonly string[] BoatPartNames = { "Steering Wheel", "Sail", "Small Engine", "Anchor", "Cannon", "Small Ramp", "Plank", "Boat Door" };
    const string BoatWheelFile = "steeringwheel.deployed.prefab";
    static readonly string[] BoatPropulsionFiles = { "sail.deployed.prefab", "smallengine.deployed.prefab" };

    sealed class BoatRec { public string Name = ""; public readonly List<XElement> Unresolved = new(); }
    readonly Dictionary<int, BoatRec> _boats = new();   // GroupId → boat
    bool _bpBoatMode;
    List<BpDef> _boatCatalog, _bpCoreCatalog; int _boatSel, _bpCoreSel; Label _bpCoreStatus;
    readonly HashSet<BpDef> _boatPartDefs = new();
    int _boatAimGid;   // boat the current ghost belongs to (0 = a new boat)

    int BoatOf(Inst ins) => ins != null && ins.GroupId != 0 && _boats.ContainsKey(ins.GroupId) ? ins.GroupId : 0;
    IEnumerable<Inst> BoatParts(int gid) => instances.Where(i => i.GroupId == gid && InstAlive(i) && i.Node.IsInsideTree());
    bool IsBoatDeploy(BpDef d) => d != null && _boatPartDefs.Contains(d);
    static bool BoatFile(Inst i, string file) => System.IO.Path.GetFileName(i.NewPath ?? "").Equals(file, System.StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- catalogue
    List<BpDef> BoatCatalog()
    {
        if (_boatCatalog != null && _boatCatalog.Count > 0) return _boatCatalog;
        var blocks = new List<BpDef>();
        foreach (var p in (_allPaths != null && _allPaths.Count > 0 ? _allPaths : (IEnumerable<string>)pool?.Paths ?? System.Array.Empty<string>()))
        {
            if (!IsBoatBlockPath(p)) continue;
            var d = BpDefFor(p);
            if (d != null && d.Socks.Any(s => s.Male && !s.MaleDummy && ((s.IsConstruction && s.Block == 1) || s.Cls == "Socket_BoatBuildingNetting"))) blocks.Add(d);
        }
        // two blocks with one name (Low Wall / Low Wall cannon): the file tells them apart
        foreach (var g in blocks.GroupBy(d => d.Name).Where(g => g.Count() > 1))
            foreach (var d in g.Skip(1)) d.Name += " (" + System.IO.Path.GetFileNameWithoutExtension(d.Path).Split('.').Last() + ")";
        // parts: Socket_Free on a boat deck, a Socket_Specific whose target some boat block offers (anchor), or a construction socket
        // a boat block has a female for (boat door on a boat doorway)
        var femaleNames = new HashSet<string>(blocks.SelectMany(b => b.Socks).Where(s => s.Cls == "Socket_Specific_Female").SelectMany(s => s.Allowed));
        var females = blocks.SelectMany(b => b.Socks).Where(s => s.IsConstruction && s.Female && !s.FemaleDummy).ToList();
        var parts = new List<BpDef>();
        _boatPartDefs.Clear();
        for (int i = 0; i < BoatPartPaths.Length; i++)
        {
            string p = BoatPartPaths[i];
            var go = ResolveDataGo(p);
            var d = go != null ? BpBuildDef(go, p, true) : null;
            if (d == null || BlockInfoFor(go, p) != null) continue;
            if (!d.Socks.Any(s => s.Male && !s.MaleDummy && (s.Cls == "Socket_Free" || s.Cls == "Socket_Specific" && femaleNames.Contains(s.TargetName ?? "")
                || s.IsConstruction && females.Any(f => BpCompatible(s, f))))) continue;
            d.Name = BoatPartNames[i];
            parts.Add(d); _boatPartDefs.Add(d);
        }
        _boatCatalog = blocks.OrderBy(d => d.Order).ThenBy(d => d.Name).Concat(parts).ToList();
        GD.Print($"[boat] catalogue: {blocks.Count} blocks, {parts.Count} parts ({string.Join(", ", _boatCatalog.Select(d => d.Name))})");
        return _boatCatalog;
    }

    // ---------------------------------------------------------------- mode
    public void ToggleBoatPlanner()
    {
        if (bundles == null || world == null) { GD.Print("[boat] no map / bundles"); return; }
        if (_bpMode && _bpBoatMode) { ToggleBuildPlanner(); return; }   // off (BoatPlannerOff restores the core planner)
        if (_bpMode) ToggleBuildPlanner();
        var cat = BoatCatalog();
        if (cat.Count == 0) { Notify("This Rust install has no boat building pieces.", LogWarn); return; }
        BoatSetFloat(false);
        _sculptMode = false; _paintMode = false; _scatterMode = false; _fillMode = false; _customMode = false;
        _npcMode = false; _vehicleMode = false; _ioMode = false;
        if (_brushMode) ToggleBrushMode();
        if (_tunnelMode) ToggleTunnelMode();
        CancelPlace();
        _bpCoreCatalog = _bpCatalog; _bpCoreSel = _bpSel; _bpCoreStatus = _bpStatus;
        _bpBoatMode = true; _bpCatalog = cat; _bpBlocksStamp = -1; _bpRot = Vector3.Zero;
        _bpMode = true;
        if (_boatPanel == null) BuildBoatPanel();   // BoatPlannerUi.cs
        _bpStatus = _boatStatus;
        _boatPanel.Visible = true; _boatPanel.MoveToFront();
        BoatSelect(_boatSel);
        BoatUiRefresh();
        GD.Print("[boat] planner on");
        UpdateToolbar();
    }

    // Hook (ToggleBuildPlanner, off branch).
    void BoatPlannerOff()
    {
        if (!_bpBoatMode) return;
        _boatSel = _bpSel;
        _bpCatalog = _bpCoreCatalog; _bpSel = _bpCoreSel; _bpStatus = _bpCoreStatus;
        _bpBoatMode = false; _bpBlocksStamp = -1; _bpRot = Vector3.Zero;
        if (_boatPanel != null) _boatPanel.Visible = false;
        GD.Print("[boat] planner off");
    }

    void BoatSelect(int i)
    {
        BpSelect(i);
        for (int k = 0; k < _boatBtns.Count; k++) _boatBtns[k].ButtonPressed = k == _bpSel;
    }

    // Hook (BpKey, boat mode first).
    bool BoatKey(InputEventKey k)
    {
        if (KB("bp.remove", k)) { BoatRemoveAtCursor(GetViewport().GetMousePosition()); return true; }
        if (KB("bp.prev", k)) { BoatSelect(_bpSel - 1); return true; }
        if (KB("bp.next", k)) { BoatSelect(_bpSel + 1); return true; }
        if (KB("bp.rotate", k) && IsBoatDeploy(BpCurrent)) { BoatRotatePart(k.ShiftPressed ? -1f : 1f); return true; }
        for (int g = 0; g < 5; g++) if (!k.ShiftPressed && KB($"bp.grade{g}", k)) return true;   // boat blocks have one grade (wood)
        if (KB("bp.up", k) || KB("bp.down", k)) return true;
        return false;
    }

    void BoatRotatePart(float sign) { _bpRot = new Vector3(0f, Mathf.PosMod(_bpRot.Y + 45f * sign, 360f), 0f); }

    // ---------------------------------------------------------------- aim (BpTick hook)
    void BoatTick(Vector2? at)
    {
        var def = BpCurrent;
        if (def == null) return;
        _bpGrade = 1;
        BpEnsureGhost(def);
        BpHints(def);
        var mp = at ?? (_bpAimSet ? _bpAim : GetViewport().GetMousePosition());
        BoatAim(def, _cam.ProjectRayOrigin(mp), _cam.ProjectRayNormal(mp));
        BoatUiTick();
    }

    void BoatAim(BpDef def, Vector3 o, Vector3 d)
    {
        if (BoatIsDeckPart(def)) { BoatDeckAim(def, o, d); return; }
        var t = BpAcquire(def, o, d, _bpRot);
        bool netting = def.Socks.Any(s => s.Male && s.Cls == "Socket_BoatBuildingNetting");
        if (t.Sock == null && netting) { BoatWaterAim(def, o, d); return; }
        BpShow(def, t);
        _boatAimGid = BoatOf(t.Ent);
        if (t.Sock == null && _bpLastOk) { _bpLastOk = false; _bpLastErr = "Aim at a socket of a boat"; }
        else if (_bpLastOk && _boatAimGid == 0) { _bpLastOk = false; _bpLastErr = "Not part of a boat"; }
        if (t.Sock == null) _bpLastErr = IsBoatDeploy(def) ? $"Aim at a free {(def.Socks.Any(s => s.Male && s.Cls == "Socket_Specific") ? "anchor socket on a hull" : "doorway of a boat")}" : netting ? _bpLastErr : "Aim at a socket of a boat";
        if (!_bpLastOk && _bpGhost != null && t.Sock == null) _bpGhost.Visible = false;
        BoatStatus(def, _bpLastOk, _bpLastErr, t.Sock != null ? $"{System.IO.Path.GetFileNameWithoutExtension(InstPath(t.Ent))} · {t.Sock.Name.Split('/').Skip(2).DefaultIfEmpty(t.Sock.Name).Aggregate((a, b) => a + "/" + b)}" : "nothing");
    }

    // parts that stand on a deck (Socket_Free only); anchor / door use their sockets through the socket solver
    bool BoatIsDeckPart(BpDef def) => IsBoatDeploy(def) && !def.Socks.Any(s => s.Male && !s.MaleDummy && (s.Cls == "Socket_Specific" || s.IsConstruction));

    // First hull: on the sea, where the station's netting would hold it.
    void BoatWaterAim(BpDef def, Vector3 o, Vector3 d)
    {
        _boatAimGid = 0;
        string err = null;
        var pl = new BpPlace();
        float tw = Mathf.Abs(d.Y) > 1e-5f ? (BoatSea - o.Y) / d.Y : -1f;
        if (tw <= 0f) err = "Aim at the sea to start a boat";
        else
        {
            var gw = o + d * tw;
            float reach = Mathf.Max(BpReach(def), 60f);
            if (RayTerrain(o, d, out var th) && o.DistanceTo(th) < tw) err = "Aim at the sea to start a boat (land in the way)";
            var dir = BpMirror(new Vector3(d.X, 0f, d.Z));
            var q = BpLook(dir.LengthSquared() > 1e-8f ? dir.Normalized() : BpFwd, Vector3.Up) * BpEuler(_bpRot);
            pl = new BpPlace { Ok = true, Pos = BpMirror(gw) + Vector3.Up * BoatDeckY, Rot = q };
            if (err == null && tw > reach && !_bpFree) err = $"Too far away ({tw:F0} m, reach {reach:F0} m)";
            if (err == null && !_bpFree) err = BoatHullCheck(def, pl);
        }
        BoatShowManual(def, pl, err == null && pl.Ok, err, "the sea (new boat)");
    }

    // Water depth under the hull footprint, space against other boats' blocks (DeployVolume) and BuildingProximity.
    string BoatHullCheck(BpDef def, BpPlace pl)
    {
        var e = def.BoundsE; var c = def.BoundsC;
        for (int ix = -1; ix <= 1; ix++)
            for (int iz = -1; iz <= 1; iz++)
            {
                var u = pl.Pos + pl.Rot * (c + new Vector3(e.X * ix, 0f, e.Z * iz));
                if (Mathf.Abs(u.X) > _terrHalf || Mathf.Abs(u.Z) > _terrHalf) return "Outside the map";
                if (SampleTerrain(u.X, -u.Z) > BoatSea + BoatDeckY - BoatHullDepth) return $"Water too shallow here (a hull needs {BoatHullDepth - BoatDeckY:F1} m)";
            }
        var near = BpNear(pl.Pos, 14f);
        var vh = BpVolumeHit(def, pl, near);
        if (vh != null) return "Not enough space (" + System.IO.Path.GetFileNameWithoutExtension(InstPath(vh)) + ")";
        var ph = BpProximityHit(def, pl, near);
        if (ph != null) return "Too close to " + ph.Name;
        return null;
    }

    // Deck parts (Socket_Free + SocketMod_BoatBuildingBlock): on the top of a boat floor / hull deck.
    void BoatDeckAim(BpDef def, Vector3 o, Vector3 d)
    {
        _boatAimGid = 0;
        float reach = Mathf.Max(BpReach(def), 8f);
        string err = null; var pl = new BpPlace(); string tgt = "nothing";
        if (!BpRaySolid(o, d, reach, out float t, out var hit, out _, out _, out var ins, BpConstructionLayer | (1 << 8))) err = "Aim at the deck of a boat";
        else
        {
            int gid = BoatOf(ins);
            string ip = ins != null ? InstPath(ins) : null;
            if (gid == 0 || !IsBoatBlockPath(ip)) err = ins == null ? "Aim at the deck of a boat" : "Not on a boat deck";
            else
            {
                tgt = System.IO.Path.GetFileNameWithoutExtension(ip);
                float dy = hit.Y - ins.Node.GlobalPosition.Y;
                if (dy < -0.05f || dy > 0.35f) err = "Place it on a deck (floor or hull top)";
                var dir = BpMirror(new Vector3(d.X, 0f, d.Z));
                var q = BpLook(dir.LengthSquared() > 1e-8f ? dir.Normalized() : BpFwd, Vector3.Up) * BpEuler(_bpRot);
                pl = new BpPlace { Ok = true, Pos = BpMirror(hit), Rot = q };
                _boatAimGid = gid;
                if (err == null && !_bpFree)
                {
                    var parts = BoatParts(gid).Where(i => !IsBoatBlockPath(InstPath(i))).ToList();
                    if (parts.Count >= BoatMaxParts) err = $"Part limit reached ({BoatMaxParts})";
                    else if (parts.Any(i => i.Node.GlobalPosition.DistanceTo(hit) < 0.8f)) err = "Too close to another part";
                }
            }
        }
        BoatShowManual(def, pl, err == null && pl.Ok, err, tgt);
    }

    void BoatShowManual(BpDef def, BpPlace pl, bool ok, string err, string tgt)
    {
        _bpTarget = null; _bpLastOk = ok; _bpLast = pl; _bpLastErr = ok ? null : err ?? "Can't build here";
        if (_bpGhost != null)
        {
            _bpGhost.Visible = pl.Ok;
            if (pl.Ok) { _bpGhost.GlobalTransform = BpXf(pl.Pos, pl.Rot); BpGhostMat(ok); }
        }
        BpHideGuide();
        if (_bpMark != null) _bpMark.Visible = false;
        BoatStatus(def, ok, _bpLastErr, tgt);
    }

    void BoatStatus(BpDef def, bool ok, string err, string tgt)
    {
        if (_bpStatus == null) return;
        _bpStatus.Text = $"{def.Name}{(_bpRot != Vector3.Zero ? $" rot {_bpRot.Y:F0}°" : "")}\n→ {tgt}{(_boatAimGid != 0 && _boats.TryGetValue(_boatAimGid, out var b) ? " · " + b.Name : "")}\n{(ok ? "OK — click to build" : err)}";
        _bpStatus.Modulate = ok ? new Color(0.6f, 1f, 0.6f) : new Color(1f, 0.6f, 0.55f);
    }

    // ---------------------------------------------------------------- build / remove (undoable)
    Inst BoatPlaceNow()
    {
        var def = BpCurrent;
        if (def == null) return null;
        if (!_bpLastOk) { if (_status != null) _status.Text = "Can't build: " + _bpLastErr; GD.Print($"[boat] blocked: {_bpLastErr}"); return null; }
        int gid = _boatAimGid;
        bool part = IsBoatDeploy(def);
        if (gid == 0 && part) return null;
        if (gid == 0) { gid = ++_groupCounter; _boats[gid] = new BoatRec { Name = BoatNextName() }; }
        var ins = part ? BoatCreatePart(def, _bpLast.Pos, _bpLast.Rot) : BpCreate(def, _bpLast.Pos, _bpLast.Rot, 1);
        if (ins == null) return null;
        ins.GroupId = gid;
        _boatUiStamp = -1;
        if (_status != null) _status.Text = $"built {def.Name} on {_boats[gid].Name}";
        GD.Print($"[boat] {_boats[gid].Name}: placed {def.Name} ({BoatParts(gid).Count()} parts)");
        return ins;
    }

    string BoatNextName()
    {
        int n = 1;
        while (_boats.Values.Any(b => b.Name == "Boat " + n) && n < 100000) n++;
        return "Boat " + n;
    }

    Inst BoatCreatePart(BpDef def, Vector3 pu, Quaternion qu)
    {
        var go = ResolveDataGo(def.Path);
        if (go == null) return null;
        var node = PlacePrefabXf(go, def.Path, BpXf(pu, qu));
        if (node == null) return null;
        world.AddChild(node);
        var ins = new Inst { Node = node, Id = def.Id, MapIndex = -1, IsNew = true, NewPath = def.Path, Modified = true };
        instances.Add(ins); _newPlacements.Add(def.Path);
        Push(new PlaceOp(this, ins, world));
        return ins;
    }

    // X in the boat planner: the boat part under the cursor (one undo step).
    bool BoatRemoveAtCursor(Vector2 mp)
    {
        if (_cam == null) return false;
        var o = _cam.ProjectRayOrigin(mp); var d = _cam.ProjectRayNormal(mp);
        if (!BpRaySolid(o, d, 2000f, out _, out _, out _, out _, out var ins, BpConstructionLayer | (1 << 8)) || BoatOf(ins) == 0)
        {
            if (_status != null) _status.Text = "Nothing of a boat under the cursor";
            return false;
        }
        return BoatRemovePart(ins);
    }

    bool BoatRemovePart(Inst ins)
    {
        var nb = IsBoatBlockPath(InstPath(ins)) ? BpLinkedBlocks(ins).ToList() : new List<Inst>();
        var op = new DeleteOp(this, ins, world);
        op.DoRedo();
        Push(op);
        if (nb.Count > 0) BpRefreshSkins(nb);
        _bpBlocksStamp = -1; _boatUiStamp = -1;
        string name = _boats.TryGetValue(ins.GroupId, out var b) ? b.Name : "boat";
        if (_status != null) _status.Text = $"removed {System.IO.Path.GetFileNameWithoutExtension(InstPath(ins))} from {name}";
        GD.Print($"[boat] removed {InstPath(ins)} from {name}");
        return true;
    }

    void BoatDelete(int gid)
    {
        var parts = BoatParts(gid).ToList();
        if (parts.Count == 0) return;
        var ops = new List<IUndoable>();
        foreach (var p in parts) { var op = new DeleteOp(this, p, world); op.DoRedo(); ops.Add(op); }
        Push(new CompositeOp($"delete {_boats[gid].Name}", ops));
        if (parts.Contains(_selected)) Select(null);
        _bpBlocksStamp = -1; _boatUiStamp = -1;
        GD.Print($"[boat] deleted {_boats[gid].Name} ({parts.Count} parts)");
    }

    // ---------------------------------------------------------------- checks (the game's BoatBuildingStation.ValidBoat)
    T WithBoatBlocks<T>(System.Func<T> f)
    {
        bool was = _bpBoatMode; _bpBoatMode = true; _bpBlocksStamp = -1;
        try { return f(); } finally { _bpBoatMode = was; _bpBlocksStamp = -1; }
    }

    List<string> BoatProblems(int gid, out int blocks, out int parts)
    {
        var all = BoatParts(gid).ToList();
        var bl = all.Where(i => IsBoatBlockPath(InstPath(i))).ToList();
        blocks = bl.Count; parts = all.Count - bl.Count;
        var p = new List<string>();
        if (bl.Count == 0) p.Add("no blocks");
        if (bl.Count > BoatMaxBlocks) p.Add($"{bl.Count} blocks (server limit {BoatMaxBlocks})");
        if (parts > BoatMaxParts) p.Add($"{parts} parts (server limit {BoatMaxParts})");
        if (!all.Any(i => BoatFile(i, BoatWheelFile))) p.Add("no steering wheel");
        if (!all.Any(i => BoatPropulsionFiles.Any(f => BoatFile(i, f)))) p.Add("no sail or engine");
        if (bl.Count > 1)
        {
            int reached = WithBoatBlocks(() =>
            {
                var seen = new HashSet<Inst> { bl[0] }; var q = new Queue<Inst>(); q.Enqueue(bl[0]);
                while (q.Count > 0) foreach (var n in BpLinkedBlocks(q.Dequeue())) if (bl.Contains(n) && seen.Add(n)) q.Enqueue(n);
                return seen.Count;
            });
            if (reached < bl.Count) p.Add($"{bl.Count - reached} block(s) not connected to the rest");
        }
        return p;
    }

    // Boat forward like BoatBuildingStation.CalculateBoatForward (the steering wheel's rotation) + the blocks' centre.
    (Vector3 centreU, float yaw) BoatFrame(int gid)
    {
        var all = BoatParts(gid).ToList();
        var wheel = all.FirstOrDefault(i => BoatFile(i, BoatWheelFile));
        float yaw = 0f;
        if (wheel != null) yaw = BpEulerOf(BpU(BoatBaseXf(wheel)).q).Y;
        var bl = all.Where(i => IsBoatBlockPath(InstPath(i))).Select(i => BpU(BoatBaseXf(i)).p).ToList();
        if (bl.Count == 0) return (Vector3.Zero, yaw);
        var mn = bl.Aggregate((a, b) => a.Min(b)); var mx = bl.Aggregate((a, b) => a.Max(b));
        return ((mn + mx) * 0.5f, yaw);
    }

    // ---------------------------------------------------------------- save / load (RustBuild data blob)
    // Hook (SaveTo instance loop): boat parts — and loose boat blocks, which BoatsWriteXml puts into boats — are not world prefabs.
    bool BoatSkipSave(Inst ins) => BoatOf(ins) != 0 || IsBoatBlockPath(InstPath(ins));

    // Boat blocks outside any boat (ungrouped, pasted…) become boats of their own: one per cluster of touching blocks.
    void BoatAdoptOrphans()
    {
        var orphans = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && BoatOf(i) == 0 && IsBoatBlockPath(InstPath(i))).ToList();
        while (orphans.Count > 0)
        {
            int gid = ++_groupCounter; _boats[gid] = new BoatRec { Name = BoatNextName() };
            var q = new Queue<Inst>(); q.Enqueue(orphans[0]); orphans.RemoveAt(0);
            while (q.Count > 0)
            {
                var c = q.Dequeue(); c.GroupId = gid;
                for (int k = orphans.Count - 1; k >= 0; k--)
                    if (orphans[k].Node.GlobalPosition.DistanceTo(c.Node.GlobalPosition) < 4.5f) { q.Enqueue(orphans[k]); orphans.RemoveAt(k); }
            }
            GD.Print($"[boat] loose boat blocks grouped into {_boats[gid].Name}");
        }
    }

    // Hook (WriteMapExtBlob): <boat id name x z yaw><part prefab id grade kind x y z qx qy qz qw/>…</boat> (Unity world space).
    int BoatsWriteXml(XElement root)
    {
        BoatAdoptOrphans();
        int n = 0;
        foreach (var (gid, rec) in _boats.OrderBy(k => k.Key))
        {
            var parts = BoatParts(gid).ToList();
            if (parts.Count == 0) continue;
            var (c, yaw) = BoatFrame(gid);
            var be = new XElement("boat", new XAttribute("id", ++n), new XAttribute("name", rec.Name), new XAttribute("x", F(c.X)), new XAttribute("z", F(c.Z)), new XAttribute("yaw", F(yaw)));
            foreach (var ins in parts.OrderBy(i => IsBoatBlockPath(InstPath(i)) ? 0 : 1))
            {
                var (p, q) = BpU(BoatBaseXf(ins));
                string path = InstPath(ins);
                bool block = IsBoatBlockPath(path);
                uint id = ins.Id != 0 ? ins.Id : pool.TryGetId(path) ?? 0u;
                be.Add(new XElement("part", new XAttribute("prefab", path), new XAttribute("id", id), new XAttribute("grade", block ? BlockGrade(ins) : 0), new XAttribute("kind", block ? "block" : "deploy"),
                    new XAttribute("x", F(p.X)), new XAttribute("y", F(p.Y)), new XAttribute("z", F(p.Z)),
                    new XAttribute("qx", q.X.ToString("R", System.Globalization.CultureInfo.InvariantCulture)), new XAttribute("qy", q.Y.ToString("R", System.Globalization.CultureInfo.InvariantCulture)),
                    new XAttribute("qz", q.Z.ToString("R", System.Globalization.CultureInfo.InvariantCulture)), new XAttribute("qw", q.W.ToString("R", System.Globalization.CultureInfo.InvariantCulture))));
            }
            foreach (var u in rec.Unresolved) be.Add(new XElement(u));
            root.Add(be);
        }
        if (n > 0) GD.Print($"[boat] wrote {n} boat(s) to the RustBuild data");
        return n;
    }

    // Hook (LoadMapExt): boats back as grouped editable parts.
    void BoatsLoadXml(XElement root)
    {
        if (root == null) return;
        int boats = 0, parts = 0, missingParts = 0;
        foreach (var be in root.Elements("boat"))
        {
            int gid = ++_groupCounter;
            var rec = new BoatRec { Name = (string)be.Attribute("name") ?? BoatNextName() };
            _boats[gid] = rec; boats++;
            foreach (var pe in be.Elements("part"))
            {
                string path = (string)pe.Attribute("prefab");
                uint id = uint.TryParse((string)pe.Attribute("id"), out var u) ? u : 0;
                if (string.IsNullOrEmpty(path) && id != 0) path = pool.TryGet(id);
                var go = path != null ? ResolveDataGo(path) : null;
                if (go == null) { rec.Unresolved.Add(new XElement(pe)); NoteMissing(path ?? "boat part id:" + id); missingParts++; continue; }
                var pu = new Vector3(PF(pe.Attribute("x")), PF(pe.Attribute("y")), PF(pe.Attribute("z")));
                var qu = new Quaternion(PF(pe.Attribute("qx")), PF(pe.Attribute("qy")), PF(pe.Attribute("qz")), PF(pe.Attribute("qw"), 1f));
                qu = qu.LengthSquared() > 1e-6f ? qu.Normalized() : Quaternion.Identity;
                int grade = (int)PF(pe.Attribute("grade"));
                bool block = BlockInfoFor(go, path) != null;
                Node3D node;
                _blockBuildGrade = block ? grade : 0;
                try { node = PlacePrefabXf(go, path, BpXf(pu, qu)); } finally { _blockBuildGrade = 0; }
                if (node == null) { rec.Unresolved.Add(new XElement(pe)); missingParts++; continue; }
                world.AddChild(node);
                if (id == 0) id = pool.TryGetId(path) ?? 0u;
                var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = path, Modified = false, GroupId = gid };
                instances.Add(ins);
                if (block) _blockGrade[ins] = grade;
                _mapPaths.Add(path); pathToId[path] = id;
                placed++; parts++;
            }
        }
        if (boats > 0) GD.Print($"[boat] loaded {boats} boat(s), {parts} part(s){(missingParts > 0 ? $", {missingParts} not in this Rust install (kept)" : "")}");
    }

    // Hook (TeardownMap).
    void BoatMapReset()
    {
        _boats.Clear(); _boatAimGid = 0;
        _boatFloatOn = false; _boatFloatCopies.Clear(); _boatFloatRoot = null; _boatUiStamp = -1;
    }

    // ---------------------------------------------------------------- floating preview
    // Copies of every boat bob on the sea (heave, roll, pitch) while the real parts are hidden; editing anything ends it.
    bool _boatFloatOn; float _boatFloatT; int _boatFloatUndo; Node3D _boatFloatRoot;
    readonly List<(Inst ins, Node3D copy)> _boatFloatCopies = new();
    readonly List<(Node3D pivot, int gid)> _boatFloatPivots = new();

    GTransform BoatBaseXf(Inst ins) => ins.Node.IsInsideTree() ? ins.Node.GlobalTransform : ins.Node.Transform;

    void BoatSetFloat(bool on)
    {
        if (on == _boatFloatOn) return;
        if (on)
        {
            if (_bpMode && _bpBoatMode) BpClearGhost();
            _boatFloatRoot = new Node3D { Name = "BoatFloatPreview" };
            world.AddChild(_boatFloatRoot);
            _boatFloatCopies.Clear(); _boatFloatPivots.Clear();
            foreach (var gid in _boats.Keys.ToList())
            {
                var parts = BoatParts(gid).ToList();
                if (parts.Count == 0) continue;
                var (c, _) = BoatFrame(gid);
                var pivot = new Node3D { Name = "Boat" + gid, Position = new Vector3(c.X, BoatSea, -c.Z) };
                _boatFloatRoot.AddChild(pivot);
                _boatFloatPivots.Add((pivot, gid));
                var inv = pivot.Transform.AffineInverse();
                foreach (var p in parts)
                {
                    var copy = (Node3D)p.Node.Duplicate();
                    copy.Transform = inv * p.Node.GlobalTransform;
                    pivot.AddChild(copy);
                    p.Node.Visible = false;
                    _boatFloatCopies.Add((p, copy));
                }
            }
            _boatFloatUndo = _undoTop; _boatFloatT = 0f;
            _boatFloatOn = _boatFloatCopies.Count > 0;
            if (!_boatFloatOn) { _boatFloatRoot.QueueFree(); _boatFloatRoot = null; }
        }
        else
        {
            foreach (var (ins, _) in _boatFloatCopies) if (InstAlive(ins)) ins.Node.Visible = true;
            _boatFloatCopies.Clear(); _boatFloatPivots.Clear();
            if (_boatFloatRoot != null && GodotObject.IsInstanceValid(_boatFloatRoot)) _boatFloatRoot.QueueFree();
            _boatFloatRoot = null; _boatFloatOn = false;
        }
        if (_boatFloatChk != null) _boatFloatChk.SetPressedNoSignal(_boatFloatOn);
        GD.Print($"[boat] floating preview {(_boatFloatOn ? "on" : "off")}");
    }

    // Hook (MapExtTick, every frame).
    void BoatFloatTick(float dt)
    {
        if (!_boatFloatOn) return;
        if (_undoTop != _boatFloatUndo || (_bpMode && _bpBoatMode) || _boatFloatRoot == null || !GodotObject.IsInstanceValid(_boatFloatRoot)) { BoatSetFloat(false); return; }
        _boatFloatT += dt;
        foreach (var (pivot, gid) in _boatFloatPivots)
        {
            float ph = gid * 1.7f, t = _boatFloatT;
            var basis = new Basis(Vector3.Forward, Mathf.DegToRad(1.6f) * Mathf.Sin(0.7f * t + ph)) * new Basis(Vector3.Right, Mathf.DegToRad(1.0f) * Mathf.Sin(0.53f * t + ph + 1f));
            var p = pivot.Position; p.Y = BoatSea + 0.12f * Mathf.Sin(0.9f * t + ph);
            pivot.Transform = new GTransform(basis, p);
        }
    }
}
