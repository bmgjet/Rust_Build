using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Quaternion = Godot.Quaternion;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Building planner, part 2: mode, panel, ghost, input and the verifier. Toolbar "Building Planner" / Tools menu.
// LMB places the ghost (green = valid by the game's rules, red = blocked; reason in the panel), R rotates (blocks with
// canRotateBeforePlacement, by Construction.rotationAmount), [ ] cycle blocks, 1-5 grade, Esc leaves. Blocks are normal
// building-block instances (grade in _blockGrade) so they save to the buildingblocks blob / custom prefabs like any other.
public partial class Main
{
    const int BpMenuId = 150;
    bool _bpMode, _bpFree;
    int _bpSel, _bpGrade;
    Vector3 _bpRot;
    List<BpDef> _bpCatalog;
    PanelContainer _bpPanel; Label _bpStatus; OptionButton _bpGradeOpt; readonly List<Button> _bpBtns = new(); Button _tbBuild;
    Node3D _bpGhost; string _bpGhostKey; int _bpGhostState = -1; MeshInstance3D _bpMark;
    StandardMaterial3D _bpOkMat, _bpBadMat, _bpMarkMat;
    BpTarget _bpTarget; BpPlace _bpLast; bool _bpLastOk; string _bpLastErr;

    List<BpDef> BpCatalog()
    {
        if (_bpCatalog != null && _bpCatalog.Count > 0) return _bpCatalog;
        var list = new List<BpDef>();
        foreach (var p in (_allPaths != null && _allPaths.Count > 0 ? _allPaths : (IEnumerable<string>)pool?.Paths ?? System.Array.Empty<string>()))
        {
            if (!p.StartsWith(BpRoot, System.StringComparison.OrdinalIgnoreCase)) continue;
            var d = BpDefFor(p);
            if (d != null && d.Socks.Any(s => s.Male && !s.MaleDummy && ((s.IsConstruction && s.Block == 0) || s.Cls == "Socket_Terrain"))) list.Add(d);
        }
        _bpCatalog = list.OrderBy(d => d.Order).ThenBy(d => d.Name).ToList();
        GD.Print($"[build] catalogue: {_bpCatalog.Count} blocks ({string.Join(", ", _bpCatalog.Select(d => d.Name))})");
        return _bpCatalog;
    }

    BpDef BpCurrent => _bpCatalog != null && _bpSel >= 0 && _bpSel < _bpCatalog.Count ? _bpCatalog[_bpSel] : null;

    public void ToggleBuildPlanner()
    {
        if (bundles == null || world == null) { GD.Print("[build] no map / bundles"); return; }
        _bpMode = !_bpMode;
        if (_bpMode)
        {
            _sculptMode = false; _paintMode = false; _scatterMode = false; _fillMode = false; _customMode = false;
            _npcMode = false; _vehicleMode = false; _ioMode = false;
            if (_brushMode) ToggleBrushMode();
            if (_tunnelMode) ToggleTunnelMode();
            CancelPlace();
            if (BpCatalog().Count == 0) { _bpMode = false; GD.Print("[build] no building blocks found in the bundles"); return; }
            if (_bpPanel == null) BuildBpPanel();
            _bpPanel.Visible = true; _bpPanel.MoveToFront();
            BpSelect(_bpSel);
        }
        else
        {
            if (_bpPanel != null) _bpPanel.Visible = false;
            BpClearGhost();
            BoatPlannerOff();   // BoatPlanner.cs: leaving the boat planner restores the core catalogue
        }
        GD.Print($"[build] planner {(_bpMode ? "on" : "off")}");
        UpdateToolbar();
    }

    // Toolbar "Sockets" on while planning: small markers on every free socket the armed block can attach to.
    MultiMeshInstance3D _bpHints; string _bpHintKey;
    void BpHints(BpDef def)
    {
        string key = _socketsVisible ? def.Path + "|" + _bpBlocksStamp + "|" + BpBlocks().Count : null;
        if (key == _bpHintKey) return;
        _bpHintKey = key;
        if (_bpHints == null)
        {
            _bpHints = new MultiMeshInstance3D { Name = "BuildSocketHints", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(1f, 0.8f, 0.15f), NoDepthTest = true } };
            AddChild(_bpHints);
        }
        var pts = new List<Vector3>();
        if (key != null)
            foreach (var ins in BpBlocks())
            {
                var od = BpDefFor(InstPath(ins));
                var (op, oq) = BpU(ins.Node.GlobalTransform);
                foreach (var s in od.Socks)
                {
                    if (!s.Female || s.FemaleDummy) continue;
                    var t = new BpTarget { Valid = true, Ent = ins, EntDef = od, EntPos = op, EntRot = oq, Sock = s };
                    if (!def.Socks.Any(m => m.Male && !m.MaleDummy && BpTestTarget(m, t)) || BpOccupied(t, BpNear(t.WorldPos(), 14f))) continue;
                    pts.Add(BpMirror(t.WorldPos()));
                    if (pts.Count >= 4000) break;
                }
            }
        var mm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, Mesh = new BoxMesh { Size = new Vector3(0.18f, 0.18f, 0.18f) }, InstanceCount = pts.Count };
        for (int i = 0; i < pts.Count; i++) mm.SetInstanceTransform(i, new GTransform(Basis.Identity, pts[i]));
        _bpHints.Multimesh = mm;
        _bpHints.Visible = pts.Count > 0;
    }

    void BpClearGhost()
    {
        if (_bpHints != null) { _bpHints.Visible = false; _bpHintKey = null; }
        if (_bpGhost != null && GodotObject.IsInstanceValid(_bpGhost)) _bpGhost.QueueFree();
        _bpGhost = null; _bpGhostKey = null; _bpGhostState = -1;
        if (_bpMark != null) _bpMark.Visible = false;
        BpHideGuide();
    }

    void BpSelect(int i)
    {
        if (_bpCatalog == null || _bpCatalog.Count == 0) return;
        _bpSel = ((i % _bpCatalog.Count) + _bpCatalog.Count) % _bpCatalog.Count;
        _bpRot = Vector3.Zero;
        for (int k = 0; k < _bpBtns.Count; k++) _bpBtns[k].ButtonPressed = k == _bpSel;
    }

    void BpSetGrade(int g)
    {
        _bpGrade = System.Math.Clamp(g, 0, GradeNames.Length - 1);
        _bpGradeOpt?.Select(_bpGrade);
    }

    void BpRotate(float sign)
    {
        var d = BpCurrent;
        if (d == null || !d.CanRotate || d.RotAmount == Vector3.Zero) return;
        _bpRot += d.RotAmount * sign;
        _bpRot = new Vector3(Mathf.PosMod(_bpRot.X, 360f), Mathf.PosMod(_bpRot.Y, 360f), Mathf.PosMod(_bpRot.Z, 360f));
    }

    void BuildBpPanel()
    {
        var vsz = GetViewport().GetVisibleRect().Size;
        _bpPanel = new PanelContainer { Name = "BuildPlannerPanel", Position = new Vector2(Mathf.Max(260f, vsz.X - 640f), 64), Size = new Vector2(320, 640) };
        var box = new VBoxContainer();
        box.AddChild(new Label { Text = "LMB place · R rotate · [ ] block · 1-5 grade · Esc exit\nGreen = valid by Rust's socket rules, red = blocked.\nPgUp/PgDn or Shift+wheel = foundation height\n(with Ignore rules: free height).", Modulate = new Color(0.8f, 0.85f, 0.9f) });
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(300, 250), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _bpBtns.Clear();
        for (int i = 0; i < _bpCatalog.Count; i++)
        {
            int k = i;
            var b = new Button { Text = _bpCatalog[i].Name, ToggleMode = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = _bpCatalog[i].Path, ClipText = true };
            b.Pressed += () => BpSelect(k);
            grid.AddChild(b); _bpBtns.Add(b);
        }
        scroll.AddChild(grid);
        box.AddChild(scroll);
        var gradeRow = new HBoxContainer();
        gradeRow.AddChild(new Label { Text = "Grade" });
        _bpGradeOpt = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var g in GradeNames) _bpGradeOpt.AddItem(g);
        _bpGradeOpt.Select(_bpGrade);
        _bpGradeOpt.ItemSelected += idx => _bpGrade = (int)idx;
        gradeRow.AddChild(_bpGradeOpt);
        box.AddChild(gradeRow);
        BuildingSkinsPlannerUi(box);   // BuildingSkinsUi.cs: skins & wallpaper
        var row = new HBoxContainer();
        var rot = new Button { Text = "Rotate (R)" }; rot.Pressed += () => BpRotate(1f);
        var apply = new Button { Text = "Grade → selection", TooltipText = "Set the grade above on every selected building block (one undo step)" };
        apply.Pressed += () => BpGradeSelection(_bpGrade);
        var joins = new Button { Text = "Refresh joins", TooltipText = "Rebuild every building block's trims / corners / roof joins from its neighbours (e.g. after loading a map)" };
        joins.Pressed += () => { var all = BpBlocks().ToList(); void Run() { BpRefreshSkins(all); GD.Print($"[build] re-joined {all.Count} blocks"); } if (all.Count >= 150) SlowOp($"Re-joining {all.Count} building blocks", Run); else Run(); };   // SlowOps.cs
        row.AddChild(rot); row.AddChild(apply); row.AddChild(joins);
        box.AddChild(row);
        var free = new CheckBox { Text = "Ignore placement rules (snap only)", ButtonPressed = _bpFree };
        free.Toggled += on => _bpFree = on;
        box.AddChild(free);
        BpFloatUi(box, free);
        BpRaiseUi(box);   // BuildingRaise.cs
        BpReachUi(box);   // BuildingReach.cs
        _bpStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 60) };
        box.AddChild(_bpStatus);
        var close = new Button { Text = "Close" }; close.Pressed += ToggleBuildPlanner;
        box.AddChild(close);
        _bpPanel.AddChild(box);
        _uiLayer.AddChild(_bpPanel);
        MakeFloating(_bpPanel, "Building Planner", 320, 640);
        _bpPanel.VisibilityChanged += () => { if (!_bpPanel.Visible && _bpMode) ToggleBuildPlanner(); };
    }

    void BpGradeSelection(int g)
    {
        var ops = new List<IUndoable>();
        foreach (var ins in _selection.ToList())
        {
            if (!InstAlive(ins) || !IsBlockInst(ins)) continue;
            int before = BlockGrade(ins);
            if (before == g) continue;
            ApplyBlockGrade(ins, g); ins.Modified = true;
            ops.Add(new BlockGradeOp(this, ins, before, g));
        }
        if (ops.Count > 0) Push(new CompositeOp("block grade x" + ops.Count, ops));
        var sel = _selection.Where(i => InstAlive(i) && IsBlockInst(i)).ToList();
        BpRefreshSkins(sel.Concat(sel.SelectMany(BpLinkedBlocks)));
        GD.Print($"[build] grade {GradeNames[g]} -> {ops.Count} selected block(s)");
    }

    // Hook (_UnhandledInput key branch). Returns true when the planner used the key.
    bool BpKey(InputEventKey k)
    {
        if (!_bpMode) return false;   // keys: Keybinds.cs (Building Planner)
        if (_bpBoatMode && BoatKey(k)) return true;   // BoatPlanner.cs
        if (KB("bp.exit", k)) { ToggleBuildPlanner(); return true; }
        if (KB("bp.rotate", k)) { BpRotate(k.ShiftPressed ? -1f : 1f); return true; }
        if (KB("bp.prev", k)) { BpSelect(_bpSel - 1); return true; }
        if (KB("bp.next", k)) { BpSelect(_bpSel + 1); return true; }
        if (KB("bp.up", k) || KB("bp.down", k)) { if (BpNudgeHeight((KB("bp.up", k) ? 1f : -1f) * (k.ShiftPressed ? 3f : 1f))) return true; return false; }
        for (int g = 0; g < 5; g++) if (!k.ShiftPressed && KB($"bp.grade{g}", k)) { BpSetGrade(g); return true; }
        return false;
    }

    // Hook (_UnhandledInput LMB).
    void BpMouseButton(InputEventMouseButton lb)
    {
        if (!lb.Pressed) return;
        if (BuildingSkinsPaintClick(lb.Position)) return;   // BuildingSkinsUi.cs: paint mode
        BpTick(lb.Position);
        if (_bpBoatMode) { BoatPlaceNow(); return; }   // BoatPlanner.cs
        BpPlaceNow();
    }

    Inst BpPlaceNow()
    {
        var def = BpCurrent;
        if (def == null) return null;
        if (!_bpLastOk) { if (_status != null) _status.Text = "Can't build: " + _bpLastErr; GD.Print($"[build] blocked: {_bpLastErr}"); return null; }
        var ins = BpCreate(def, _bpLast.Pos, _bpLast.Rot, _bpGrade);
        if (ins != null && _status != null) _status.Text = $"built {def.Name} ({GradeNames[_bpGrade]})";
        return ins;
    }

    Inst BpCreate(BpDef def, Vector3 pu, Quaternion qu, int grade)
    {
        var go = ResolveDataGo(def.Path);
        if (go == null) return null;
        Node3D node;
        _blockBuildGrade = grade;
        try { node = PlacePrefabXf(go, def.Path, BpXf(pu, qu)); } finally { _blockBuildGrade = 0; }
        if (node == null) return null;
        world.AddChild(node);
        var ins = new Inst { Node = node, Id = def.Id, MapIndex = -1, IsNew = true, NewPath = def.Path, Modified = true };
        instances.Add(ins); _newPlacements.Add(def.Path); _blockGrade[ins] = grade;
        BuildingSkinsOnBuilt(ins, grade);   // BuildingSkins.cs: the planner's skin + wallpaper choices
        var nb = BpLinkedBlocks(ins).ToList();
        BpRefreshSkins(nb.Append(ins));   // re-join this block and its neighbours (BuildingJoins.cs)
        Push(new BpPlaceOp(this, new PlaceOp(this, ins, world), ins, nb));
        GD.Print($"[build] placed {def.Name} [{GradeNames[grade]}] at ({node.GlobalPosition.X:F2},{node.GlobalPosition.Y:F2},{node.GlobalPosition.Z:F2})");
        return ins;
    }

    // Hook (_Process): solve the placement under the cursor and move the ghost.
    void BpTick(Vector2? at = null)
    {
        if (_playMode) return;   // play mode: the held building plan drives the ghost (PlayPlanner.cs)
        if (!_bpMode || _cam == null) { if (_bpGhost != null) BpClearGhost(); return; }
        if (_bpBoatMode) { BoatTick(at); return; }   // BoatPlanner.cs
        if (BuildingSkinsTick()) return;   // BuildingSkinsUi.cs: paint mode (no ghost)
        var def = BpCurrent;
        if (def == null) return;
        BpEnsureGhost(def);
        BpHints(def);
        var mp = at ?? (_bpAimSet ? _bpAim : GetViewport().GetMousePosition());
        var t = BpAcquire(def, _cam.ProjectRayOrigin(mp), _cam.ProjectRayNormal(mp), _bpRot);
        BpShow(def, t);
    }

    void BpShow(BpDef def, BpTarget t)
    {
        _bpTarget = t;
        _bpLastOk = BpUpdatePlacement(def, t, _bpFree, out var pl, out var fail, out _bpLastErr);
        _bpLast = _bpLastOk ? pl : fail;
        bool show = _bpLastOk || fail.Ok;
        if (_bpGhost != null)
        {
            bool guide = !show && t.Valid;   // nothing fits: the red guide at the aim point, like the game (BuildingReach.cs)
            _bpGhost.Visible = show || guide;
            if (show) { _bpGhost.GlobalTransform = BpXf(_bpLast.Pos, _bpLast.Rot); BpGhostMat(_bpLastOk); }
            else if (guide) { _bpGhost.GlobalTransform = BpGuideXf(def, t); BpGhostMat(false); }
        }
        BpGuide(def, show);
        if (_bpMark == null)
        {
            _bpMarkMat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, AlbedoColor = new Color(1f, 0.85f, 0.2f, 0.25f), NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
            _bpMark = new MeshInstance3D { Name = "BuildSocketMark", Mesh = new BoxMesh { Size = Vector3.One }, MaterialOverride = _bpMarkMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            AddChild(_bpMark);
        }
        _bpMark.Visible = t.Sock != null;
        if (t.Sock != null)
        {
            var ob = BpSelectBounds(t.Sock, t.EntPos, t.EntRot);
            var xf = BpXf(ob.C, ob.R);
            _bpMark.GlobalTransform = new GTransform(xf.Basis.ScaledLocal(ob.E * 2f + new Vector3(0.02f, 0.02f, 0.02f)), xf.Origin);
        }
        if (_bpStatus != null)
        {
            string tgt = t.Sock != null ? $"{System.IO.Path.GetFileNameWithoutExtension(InstPath(t.Ent))} · {t.Sock.Name.Split('/').Skip(2).DefaultIfEmpty(t.Sock.Name).Aggregate((a, b) => a + "/" + b)}" : t.OnTerrain ? (t.Air ? (t.AirWhy != null ? "floating, " : "") + BpAirText(t) : "terrain" + BpRaiseText(def, t)) : "nothing";
            _bpStatus.Text = $"{def.Name} [{GradeNames[_bpGrade]}]{(_bpRot != Vector3.Zero ? $" rot {_bpRot.Y:F0}°" : "")}\n→ {tgt}\n{(_bpLastOk ? "OK — click to build" : _bpLastErr)}";
            _bpStatus.Modulate = _bpLastOk ? new Color(0.6f, 1f, 0.6f) : new Color(1f, 0.6f, 0.55f);
        }
    }

    void BpEnsureGhost(BpDef def)
    {
        string key = def.Path + "|" + _bpGrade;
        if (_bpGhost != null && _bpGhostKey == key && GodotObject.IsInstanceValid(_bpGhost)) return;
        BpClearGhost();
        _bpGhostKey = key;
        var go = ResolveDataGo(def.Path);
        if (go == null) return;
        _blockBuildGrade = _bpGrade;
        try { _bpGhost = PlacePrefabXf(go, def.Path, GTransform.Identity); } finally { _blockBuildGrade = 0; }
        if (_bpGhost == null) return;
        _bpGhost.Name = "BuildGhost";
        AddChild(_bpGhost);
        _bpOkMat ??= new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, AlbedoColor = new Color(0.35f, 1f, 0.4f, 0.45f), CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        _bpBadMat ??= new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, AlbedoColor = new Color(1f, 0.25f, 0.2f, 0.45f), CullMode = BaseMaterial3D.CullModeEnum.Disabled };
    }

    void BpGhostMat(bool ok)
    {
        int st = ok ? 1 : 0;
        if (_bpGhost == null || _bpGhostState == st) return;
        _bpGhostState = st;
        var mat = ok ? _bpOkMat : _bpBadMat;
        void Ov(Node x) { if (x is GeometryInstance3D gi) { gi.MaterialOverride = mat; gi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off; } foreach (var c in x.GetChildren()) Ov(c); }
        Ov(_bpGhost);
    }

    // ---------------------------------------------------------------- verifier
    BpTarget BpAimSocket(Inst ent, int type, int nth, Vector3 rayDirU, string nameHas = null)
    {
        var od = BpDefFor(InstPath(ent));
        var s = od?.Socks.Where(x => x.IsConstruction && x.Female && !x.FemaleDummy && x.Type == type && (nameHas == null || x.Name.Contains(nameHas))).Skip(nth).FirstOrDefault();
        if (s == null) return new BpTarget();
        var (p, q) = BpU(ent.Node.GlobalTransform);
        var c = BpSelectBounds(s, p, q).C;
        return new BpTarget { Valid = true, RayO = c - rayDirU * 5f, RayD = rayDirU.Normalized(), Ent = ent, EntDef = od, EntPos = p, EntRot = q, Sock = s, Pos = c };
    }

    BpDef BpDefNamed(string file) => BpCatalog().FirstOrDefault(d => System.IO.Path.GetFileName(d.Path).Equals(file, System.StringComparison.OrdinalIgnoreCase));



}
