using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Cave Generator window: settings, live 3D outline preview (drawn through the terrain), Build (one undo step).
// Settings remembered in cave_gen.cfg.
public partial class Main
{
    PanelContainer _cvWin;
    readonly CvSettings _cv = new();
    OptionButton _cvPocketSizeOpt, _cvEntrStyleOpt;
    SpinBox _cvW, _cvH, _cvDensity, _cvBranch, _cvLoops, _cvPockets, _cvSlopes, _cvLevels, _cvEntr, _cvSeed, _cvX, _cvZ, _cvDepth, _cvEntrOff;
    CheckBox _cvGroupChk, _cvHoleChk, _cvPreviewChk;
    Label _cvSize, _cvStats, _cvStatus;
    MeshInstance3D _cvOverlay;
    bool _cvSyncing, _cvPreviewDirty, _cvBuilding;
    double _cvPreviewAt;
    Godot.Timer _cvTimer;

    string CvCfgPath => UserFile("cave_gen.cfg");

    void CvLoadCfg()
    {
        var cf = new ConfigFile();
        if (cf.Load(CvCfgPath) != Error.Ok) return;
        int I(string k, int d) => (int)(long)cf.GetValue("cave", k, (long)d);
        float F(string k, float d) => (float)(double)cf.GetValue("cave", k, (double)d);
        _cv.W = I("w", 8); _cv.H = I("h", 8); _cv.Seed = I("seed", 4242); _cv.Pockets = I("pockets", 3); _cv.PocketSize = System.Math.Clamp(I("pocketsize", 3), 0, 3);
        _cv.Entrances = I("entrances", 2); _cv.EntranceStyle = System.Math.Clamp(I("entrancestyle", 2), 0, 2); _cv.Levels = I("levels", 2);
        _cv.Density = F("density", 0.8f); _cv.Branching = F("branching", 0.5f); _cv.Loops = F("loops", 0.3f); _cv.Slopes = F("slopes", 0.35f); _cv.Depth = F("depth", 30f);
        _cv.Group = I("group", 1) != 0; _cv.OpenTerrain = I("hole", 1) != 0; _cv.Rocks = I("rocks", 1) != 0; _cv.MinCover = F("cover", 1f);
        _cv.EntranceOffset = F("entranceoffset", -10f);
    }

    void CvSaveCfg()
    {
        var cf = new ConfigFile();
        void S(string k, Variant v) => cf.SetValue("cave", k, v);
        S("w", _cv.W); S("h", _cv.H); S("seed", _cv.Seed); S("pockets", _cv.Pockets); S("pocketsize", _cv.PocketSize); S("entrances", _cv.Entrances); S("entrancestyle", _cv.EntranceStyle);
        S("levels", _cv.Levels); S("density", _cv.Density); S("branching", _cv.Branching); S("loops", _cv.Loops); S("slopes", _cv.Slopes); S("depth", _cv.Depth);
        S("group", _cv.Group ? 1 : 0); S("hole", _cv.OpenTerrain ? 1 : 0); S("rocks", _cv.Rocks ? 1 : 0); S("cover", _cv.MinCover); S("entranceoffset", _cv.EntranceOffset);
        try { cf.Save(CvCfgPath); } catch { }
    }

    public void ToggleCaveWindow()
    {
        bool first = _cvWin == null;
        if (first) CvBuildWindow();
        _cvWin.Visible = !_cvWin.Visible;
        if (_cvWin.Visible) { _cvWin.MoveToFront(); if (first) { CvCentreOnCamera(); CvToUi(); } CvEnsureTimer(); CvQueuePreview(); }
        else CvClearPreview();
    }

    void CvBuildWindow()
    {
        CvLoadCfg();
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _cvWin = new PanelContainer { Name = "CaveGenerator", Position = new Vector2(100, 120), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 5);
        var grid = new GridContainer { Columns = 2 }; grid.AddThemeConstantOverride("h_separation", 10); grid.AddThemeConstantOverride("v_separation", 4);
        void Row(string label, Control c, string tip)
        {
            var l = new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass };
            c.TooltipText = tip; c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            grid.AddChild(l); grid.AddChild(c);
        }
        void Row2(string label, SpinBox c, string tip, string label2, SpinBox c2, string tip2)   // two settings on one row
        {
            var h = new HBoxContainer(); h.AddThemeConstantOverride("separation", 8);
            c.CustomMinimumSize = c2.CustomMinimumSize = new Vector2(80, 0); c.SizeFlagsHorizontal = c2.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            h.AddChild(c); h.AddChild(new Label { Text = label2, TooltipText = tip2, MouseFilter = Control.MouseFilterEnum.Pass }); h.AddChild(c2);
            Row(label, h, tip); h.TooltipText = ""; c.TooltipText = tip; c2.TooltipText = tip2;
        }
        SpinBox Spin(double min, double max, double step, string suffix = "") => new SpinBox { MinValue = min, MaxValue = max, Step = step, Suffix = suffix, CustomMinimumSize = new Vector2(150, 0), SelectAllOnFocus = true };

        var sizeRow = new HBoxContainer();
        _cvW = Spin(2, 80, 1); _cvH = Spin(2, 80, 1);
        _cvW.CustomMinimumSize = _cvH.CustomMinimumSize = new Vector2(80, 0);
        sizeRow.AddChild(_cvW); sizeRow.AddChild(new Label { Text = "×" }); sizeRow.AddChild(_cvH);
        _cvSize = new Label { Modulate = new Color(1, 1, 1, 0.7f) }; sizeRow.AddChild(_cvSize);
        Row("Size (cells)", sizeRow, "Width (west–east) × length (south–north) of the cave area in 15 m cells.");
        _cvDensity = Spin(5, 100, 1, "%"); Row("Fill", _cvDensity, "How much of the area the tunnels cover.");
        _cvBranch = Spin(0, 100, 1, "%"); _cvLoops = Spin(0, 100, 1, "%");
        Row2("Branching", _cvBranch, "Low: long winding tunnels. High: many short side branches.", "Loops", _cvLoops, "Chance that two tunnels next to each other are joined, so there is more than one way round. Dead ends are always joined into loops (no cave piece closes a tunnel).");
        var pocketRow = new HBoxContainer();
        _cvPockets = Spin(0, 40, 1); _cvPockets.CustomMinimumSize = new Vector2(80, 0); pocketRow.AddChild(_cvPockets);
        _cvPocketSizeOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        foreach (var n in CvPocketSizes) _cvPocketSizeOpt.AddItem(n);
        pocketRow.AddChild(_cvPocketSizeOpt);
        Row("Building pockets", pocketRow, "Number and size of the caves' building pockets (open rooms where players can build, like in the game's caves). Small 2×2, medium 3×3, large 4×4 foundations. Each takes a 2 × 2 cell block.");
        _cvSlopes = Spin(0, 100, 1, "%"); _cvLevels = Spin(0, 8, 1);
        Row2("Slopes", _cvSlopes, "Share of straight tunnels that climb or drop 3 m, so the cave has several floor heights.", "Height range", _cvLevels, "How many 3 m steps the floor may climb or drop from the centre (0 = all on one level).");
        var entrRow = new HBoxContainer();
        _cvEntr = Spin(0, 12, 1); _cvEntr.CustomMinimumSize = new Vector2(80, 0); entrRow.AddChild(_cvEntr);
        _cvEntrStyleOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        foreach (var n in CvEntranceStyles) _cvEntrStyleOpt.AddItem(n);
        entrRow.AddChild(_cvEntrStyleOpt);
        Row("Entrances", entrRow, "Tunnels from the edge of the cave up to the surface, ending in a sinkhole that opens the terrain.");
        _cvDepth = Spin(6, 300, 0.5, "m"); Row("Depth", _cvDepth, "Floor depth below the ground at the centre. Deeper caves need longer entrance tunnels.");
        _cvEntrOff = Spin(-30, 10, 0.5, "m"); Row("Entrance depth offset", _cvEntrOff, "How far below the surrounding ground each sinkhole entrance sits (negative = lower). The ground slopes gently down to the opening and the rocks follow it, so lower entrances sit hidden in a hollow. 0 = the rim centred on the ground.");
        var seedRow = new HBoxContainer();
        _cvSeed = Spin(0, 999999999, 1); seedRow.AddChild(_cvSeed);
        var rndBtn = new Button { Text = "Random", FocusMode = Control.FocusModeEnum.None, TooltipText = "Pick a new random seed" };
        rndBtn.Pressed += () => { _cvSeed.Value = (int)(GD.Randi() % 999999999u); };
        seedRow.AddChild(rndBtn);
        Row("Seed", seedRow, "The same seed and settings always give the same cave.");
        var posRow = new HBoxContainer();
        _cvX = Spin(-100000, 100000, 1, "m"); _cvZ = Spin(-100000, 100000, 1, "m");
        _cvX.CustomMinimumSize = _cvZ.CustomMinimumSize = new Vector2(100, 0);
        posRow.AddChild(new Label { Text = "X" }); posRow.AddChild(_cvX); posRow.AddChild(new Label { Text = "Z" }); posRow.AddChild(_cvZ);
        var camBtn = new Button { Text = "Camera", FocusMode = Control.FocusModeEnum.None, TooltipText = "Centre the cave under the camera" };
        camBtn.Pressed += () => { CvCentreOnCamera(); CvQueuePreview(); };
        posRow.AddChild(camBtn);
        Row("Centre", posRow, "Map position of the cave's centre.");
        vb.AddChild(grid);
        _cvHoleChk = new CheckBox { Text = "Open the terrain at the entrances", FocusMode = Control.FocusModeEnum.None, TooltipText = "Cut a hole in the terrain (alpha) over each sinkhole, like the game's cave monuments" };
        vb.AddChild(_cvHoleChk);
        var rocksRow = new HBoxContainer(); rocksRow.AddThemeConstantOverride("separation", 12); vb.AddChild(rocksRow);
        CaveEntranceRocksUi(rocksRow);
        _cvGroupChk = new CheckBox { Text = "Group the pieces (a click selects the whole cave)", FocusMode = Control.FocusModeEnum.None };
        vb.AddChild(_cvGroupChk);
        _cvPreviewChk = new CheckBox { Text = "Show preview outline", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "Draw the cave through the terrain before building (tunnels orange, slopes yellow, building pockets green, entrances cyan)" };
        rocksRow.AddChild(_cvPreviewChk);
        _cvStats = new Label { Modulate = new Color(1, 1, 1, 0.8f), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) };
        vb.AddChild(_cvStats);
        var build = new Button { Text = "Build Cave", FocusMode = Control.FocusModeEnum.None, TooltipText = "Place the pieces on the map as one undo step" };
        build.Pressed += () => _ = CvBuildFromUi();
        vb.AddChild(build);
        _cvStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) };
        _cvStatus.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_cvStatus);
        CaveEntranceRocksExposureUi(vb);
        _cvWin.AddChild(vb);
        _uiLayer.AddChild(_cvWin);
        MakeFloating(_cvWin, "Cave Generator", 440, 0);
        _cvWin.VisibilityChanged += () => { if (!_cvWin.Visible) CvClearPreview(); };

        CvToUi();
        foreach (var sp in new[] { _cvW, _cvH, _cvDensity, _cvBranch, _cvLoops, _cvPockets, _cvSlopes, _cvLevels, _cvEntr, _cvSeed, _cvX, _cvZ, _cvDepth, _cvEntrOff }) sp.ValueChanged += _ => CvFromUi();
        _cvPocketSizeOpt.ItemSelected += _ => CvFromUi(); _cvEntrStyleOpt.ItemSelected += _ => CvFromUi();
        _cvGroupChk.Toggled += _ => CvFromUi(); _cvHoleChk.Toggled += _ => CvFromUi();
        _cvPreviewChk.Toggled += on => { if (on) CvQueuePreview(); else CvClearPreview(); };
    }

    void CvToUi()
    {
        _cvSyncing = true;
        _cvW.Value = _cv.W; _cvH.Value = _cv.H; _cvDensity.Value = _cv.Density * 100; _cvBranch.Value = _cv.Branching * 100; _cvLoops.Value = _cv.Loops * 100;
        _cvPockets.Value = _cv.Pockets; _cvPocketSizeOpt.Selected = _cv.PocketSize; _cvSlopes.Value = _cv.Slopes * 100; _cvLevels.Value = _cv.Levels;
        _cvEntr.Value = _cv.Entrances; _cvEntrStyleOpt.Selected = _cv.EntranceStyle; _cvDepth.Value = _cv.Depth; _cvEntrOff.Value = _cv.EntranceOffset; _cvSeed.Value = _cv.Seed;
        _cvX.Value = _cv.X; _cvZ.Value = _cv.Z; _cvGroupChk.ButtonPressed = _cv.Group; _cvHoleChk.ButtonPressed = _cv.OpenTerrain; CaveEntranceRocksToUi();
        _cvSyncing = false;
        _cvSize.Text = $"  {_cv.W * CvCell:0} × {_cv.H * CvCell:0} m";
    }

    void CvFromUi()
    {
        if (_cvSyncing) return;
        _cv.W = (int)_cvW.Value; _cv.H = (int)_cvH.Value; _cv.Density = (float)_cvDensity.Value / 100f; _cv.Branching = (float)_cvBranch.Value / 100f; _cv.Loops = (float)_cvLoops.Value / 100f;
        _cv.Pockets = (int)_cvPockets.Value; _cv.PocketSize = _cvPocketSizeOpt.Selected; _cv.Slopes = (float)_cvSlopes.Value / 100f; _cv.Levels = (int)_cvLevels.Value;
        _cv.Entrances = (int)_cvEntr.Value; _cv.EntranceStyle = _cvEntrStyleOpt.Selected; _cv.Depth = (float)_cvDepth.Value; _cv.EntranceOffset = (float)_cvEntrOff.Value; _cv.Seed = (int)_cvSeed.Value;
        _cv.X = (float)_cvX.Value; _cv.Z = (float)_cvZ.Value; _cv.Group = _cvGroupChk.ButtonPressed; _cv.OpenTerrain = _cvHoleChk.ButtonPressed; CaveEntranceRocksFromUi();
        _cvSize.Text = $"  {_cv.W * CvCell:0} × {_cv.H * CvCell:0} m";
        CvSaveCfg();
        CvQueuePreview();
    }

    void CvCentreOnCamera()
    {
        if (_cam == null || _cvX == null) return;
        var p = _cam.GlobalPosition;
        float half = _heightSize * 0.5f;
        _cvSyncing = true;
        _cvX.Value = Mathf.Round(Mathf.Clamp(p.X, -half, half)); _cvZ.Value = Mathf.Round(Mathf.Clamp(-p.Z, -half, half));
        _cvSyncing = false;
        _cv.X = (float)_cvX.Value; _cv.Z = (float)_cvZ.Value;
    }

    async System.Threading.Tasks.Task CvBuildFromUi()
    {
        if (_cvBuilding) return;
        _cvBuilding = true;
        try
        {
            _cvStatus.Text = "Building…";
            var r = await CvBuild(_cv.Clone(), true);
            _cvStatus.Text = char.ToUpper(r[0]) + r.Substring(1) + (r.StartsWith("placed") ? ". Edit ▸ Undo removes it in one step." : "");
            CvClearPreview();
            if (r.StartsWith("placed")) await CaveEntranceRocksRunCheck();
        }
        finally { _cvBuilding = false; }
    }

    void CvQueuePreview() { _cvPreviewDirty = true; _cvPreviewAt = Time.GetTicksMsec() / 1000.0 + 0.3; }

    void CvEnsureTimer()
    {
        if (_cvTimer != null) return;
        _cvTimer = new Godot.Timer { WaitTime = 0.1, Autostart = true, OneShot = false };
        _cvTimer.Timeout += () =>
        {
            CaveEntranceRocksStale();
            if (!_cvPreviewDirty || Time.GetTicksMsec() / 1000.0 < _cvPreviewAt || _cvWin == null || !_cvWin.Visible) return;
            _cvPreviewDirty = false;
            CvDrawPreview();
        };
        AddChild(_cvTimer);
    }

    void CvClearPreview()
    {
        if (_cvOverlay != null && GodotObject.IsInstanceValid(_cvOverlay)) _cvOverlay.QueueFree();
        _cvOverlay = null;
    }

    // Outline: a ribbon from every piece's ends to its middle at tunnel height, the mouths' terrain holes, the area.
    public string CvDrawPreview()
    {
        CvEnsureTimer();
        if (world == null) return "no map";
        var s = _cv.Clone();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var C = CvGenerate(s);
        var plan = CvMakePlan(s, C);
        int cells = C.L.Mask.Count - C.L.Entrance.Count;
        _cvStats.Text = $"{cells} cells, {plan.Items.Count} prefabs — {C.Pockets.Count} building pockets{(C.Pockets.Count < s.Pockets ? $" (only room for {C.Pockets.Count})" : "")}, {C.L.Junctions} junctions, {C.L.Loops} loop joins, {C.Slopes} slopes, {plan.Holes.Count} entrances. "
                        + $"Area {C.L.W * CvCell:0} × {C.L.H * CvCell:0} m, floor at {plan.Base:0.#} m." + (plan.Above > 0 ? $" {plan.Above} pieces reach above the ground: increase the depth." : "");
        if (_cvPreviewChk == null || !_cvPreviewChk.ButtonPressed) { CvClearPreview(); return _cvStats.Text; }
        var im = new ImmediateMesh();
        im.SurfaceBegin(Mesh.PrimitiveType.Triangles);
        Vector3 G(Vector3 u) => new(u.X, u.Y, -u.Z);
        void Ribbon(Vector3 a, Vector3 b, float w, Color col)
        {
            var dir = b - a; dir.Y = 0;
            var side = dir.LengthSquared() < 1e-4f ? new Vector3(w, 0, 0) : new Vector3(dir.Z, 0, -dir.X).Normalized() * w;
            im.SurfaceSetColor(col);
            im.SurfaceAddVertex(G(a - side)); im.SurfaceAddVertex(G(b - side)); im.SurfaceAddVertex(G(b + side));
            im.SurfaceAddVertex(G(a - side)); im.SurfaceAddVertex(G(b + side)); im.SurfaceAddVertex(G(a + side));
        }
        foreach (var it in plan.Items)
        {
            var col = it.Kind switch
            {
                "pocket" => new Color(0.3f, 1f, 0.35f, 0.85f), "slope" => new Color(1f, 0.9f, 0.2f, 0.85f), "entrance" => new Color(0.3f, 0.9f, 1f, 0.85f),
                "connector" => new Color(0.6f, 0.9f, 0.4f, 0.8f), _ => new Color(1f, 0.6f, 0.15f, 0.75f),
            };
            var ends = it.P.Tubes.Select(e => it.It.Pos + DgRotY(e.C, it.K) - new Vector3(0, 1.4f, 0)).ToList();
            if (it.P.Mouth != null) ends.Add(it.It.Pos + DgRotY(it.P.Mouth.C, it.K));
            if (ends.Count == 0) continue;
            var mid = ends.Aggregate(Vector3.Zero, (a, b) => a + b) / ends.Count;
            if (it.Kind == "pocket")
            {
                var bb = CvRotBox(it.P.Bb, it.K, it.It.Pos); float y = it.It.Pos.Y + 0.1f;
                var c0 = new Vector3(bb.Position.X, y, bb.Position.Z); var c1 = new Vector3(bb.End.X, y, bb.Position.Z); var c2 = new Vector3(bb.End.X, y, bb.End.Z); var c3 = new Vector3(bb.Position.X, y, bb.End.Z);
                Ribbon(c0, c1, 0.4f, col); Ribbon(c1, c2, 0.4f, col); Ribbon(c2, c3, 0.4f, col); Ribbon(c3, c0, 0.4f, col);
                mid = new Vector3(bb.GetCenter().X, y, bb.GetCenter().Z);
            }
            foreach (var e in ends) Ribbon(e, mid, 0.9f, col);
        }
        foreach (var (hull, _) in plan.Holes)
            for (int i = 0; i < hull.Count; i++)
            {
                var a = hull[i]; var b = hull[(i + 1) % hull.Count];
                Ribbon(new Vector3(a.X, SampleTerrain(a.X, -a.Y) + 0.3f, a.Y), new Vector3(b.X, SampleTerrain(b.X, -b.Y) + 0.3f, b.Y), 0.35f, new Color(0.3f, 0.9f, 1f, 0.9f));
            }
        var o = plan.Origin; float hc = CvCell * 0.5f, gy = SampleTerrain(s.X, -s.Z) + 0.5f;
        var mn = new Vector3(o.X - hc, gy, o.Z - hc); var mx = new Vector3(o.X + (C.L.W - 0.5f) * CvCell, gy, o.Z + (C.L.H - 0.5f) * CvCell);
        var oc = new Color(0.5f, 0.8f, 1f, 0.6f);
        Ribbon(mn, new Vector3(mx.X, gy, mn.Z), 0.3f, oc); Ribbon(new Vector3(mx.X, gy, mn.Z), mx, 0.3f, oc); Ribbon(mx, new Vector3(mn.X, gy, mx.Z), 0.3f, oc); Ribbon(new Vector3(mn.X, gy, mx.Z), mn, 0.3f, oc);
        im.SurfaceEnd();
        if (_cvOverlay == null || !GodotObject.IsInstanceValid(_cvOverlay))
        {
            var mat = new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 10,
            };
            _cvOverlay = new MeshInstance3D { Name = "CavePreview", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = mat };
            AddChild(_cvOverlay);
        }
        _cvOverlay.Mesh = im;
        return $"ok preview {cells} cells {plan.Items.Count} prefabs {C.Pockets.Count} pockets {plan.Holes.Count} entrances above={plan.Above} in {sw.ElapsedMilliseconds} ms";
    }
}
