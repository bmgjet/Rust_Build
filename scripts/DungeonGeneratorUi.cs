using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Dungeon Generator window: settings, live outline preview in the world, Build (one undo step). Settings remembered in
// dungeon_gen.cfg (own file so it never collides with other windows' prefs).
public partial class Main
{
    PanelContainer _dgWin;
    readonly DgSettings _dg = new();
    OptionButton _dgSetOpt, _dgEndOpt;
    SpinBox _dgW, _dgH, _dgDensity, _dgBranch, _dgLoops, _dgDead, _dgEntr, _dgSeed, _dgX, _dgZ, _dgY;
    CheckBox _dgAbs, _dgGroupChk, _dgPreviewChk;
    Label _dgSize, _dgStats, _dgStatus;
    Control _dgEntrRow, _dgEndRow;
    MeshInstance3D _dgOverlay;
    bool _dgSyncing, _dgPreviewDirty, _dgBuilding;
    double _dgPreviewAt;

    string DgCfgPath => UserFile("dungeon_gen.cfg");

    void DgLoadCfg()
    {
        var cf = new ConfigFile();
        if (cf.Load(DgCfgPath) != Error.Ok) return;
        int I(string k, int d) => (int)(long)cf.GetValue("dungeon", k, (long)d);
        float F(string k, float d) => (float)(double)cf.GetValue("dungeon", k, (double)d);
        _dg.Set = System.Math.Clamp(I("set", 0), 0, 2); _dg.W = I("w", 24); _dg.H = I("h", 24); _dg.Entrances = I("entrances", 2); _dg.Seed = I("seed", 12345);
        _dg.SewerEnd = I("sewerend", 0); _dg.Density = F("density", 0.85f); _dg.Branching = F("branching", 0.5f); _dg.Loops = F("loops", 0.15f); _dg.DeadEnds = F("deadends", 0.5f);
        _dg.Height = F("height", 0f); _dg.HeightAbsolute = I("abs", 0) != 0; _dg.Group = I("group", 1) != 0;
        DgExtrasLoad(cf);
    }

    void DgSaveCfg()
    {
        var cf = new ConfigFile();
        void S(string k, Variant v) => cf.SetValue("dungeon", k, v);
        S("set", _dg.Set); S("w", _dg.W); S("h", _dg.H); S("entrances", _dg.Entrances); S("seed", _dg.Seed); S("sewerend", _dg.SewerEnd);
        S("density", _dg.Density); S("branching", _dg.Branching); S("loops", _dg.Loops); S("deadends", _dg.DeadEnds);
        S("height", _dg.Height); S("abs", _dg.HeightAbsolute ? 1 : 0); S("group", _dg.Group ? 1 : 0);
        DgExtrasSave(cf);
        try { cf.Save(DgCfgPath); } catch { }
    }

    public void ToggleDungeonWindow()
    {
        bool first = _dgWin == null;
        if (first) DgBuildWindow();
        _dgWin.Visible = !_dgWin.Visible;
        if (_dgWin.Visible) { _dgWin.MoveToFront(); if (first) { DgCentreOnCamera(); DgToUi(); } DgEnsureTimer(); DgQueuePreview(); }
        else DgClearPreview();
    }

    void DgBuildWindow()
    {
        DgLoadCfg();
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _dgWin = new PanelContainer { Name = "DungeonGenerator", Position = new Vector2(80, 110), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 5);
        var grid = new GridContainer { Columns = 2 }; grid.AddThemeConstantOverride("h_separation", 10); grid.AddThemeConstantOverride("v_separation", 4);
        Control Row(string label, Control c, string tip)
        {
            var l = new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass };
            c.TooltipText = tip; c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            grid.AddChild(l); grid.AddChild(c);
            return l;
        }
        SpinBox Spin(double min, double max, double step, string suffix = "") => new SpinBox { MinValue = min, MaxValue = max, Step = step, Suffix = suffix, CustomMinimumSize = new Vector2(150, 0), SelectAllOnFocus = true };

        _dgSetOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        foreach (var n in DgSetNames) _dgSetOpt.AddItem(n);
        Row("Pieces", _dgSetOpt, "Which event's dungeon pieces to build with. Sewer tunnels build a sewer system from the game's sewer tunnel pieces.");
        var sizeRow = new HBoxContainer();
        _dgW = Spin(2, 400, 1); _dgH = Spin(2, 400, 1);
        _dgW.CustomMinimumSize = _dgH.CustomMinimumSize = new Vector2(80, 0);
        sizeRow.AddChild(_dgW); sizeRow.AddChild(new Label { Text = "×" }); sizeRow.AddChild(_dgH);
        _dgSize = new Label { Modulate = new Color(1, 1, 1, 0.7f) }; sizeRow.AddChild(_dgSize);
        Row("Size (cells)", sizeRow, "Width (west–east) × length (south–north) in grid cells: 12 m per cell for the event dungeons, 6 m for sewers.");
        _dgDensity = Spin(5, 100, 1, "%"); Row("Fill", _dgDensity, "How much of the area the tunnels cover. 100 % fills every cell.");
        _dgBranch = Spin(0, 100, 1, "%"); Row("Branching", _dgBranch, "Low: long winding corridors. High: many short side branches.");
        _dgLoops = Spin(0, 100, 1, "%"); Row("Loops", _dgLoops, "Chance that two corridors next to each other are joined, so there is more than one way round.");
        _dgDead = Spin(0, 100, 1, "%"); Row("Dead ends kept", _dgDead, "Share of dead ends that stay. The others join a neighbouring corridor or are cut back to the last junction.");
        _dgEntr = Spin(0, 16, 1); _dgEntrRow = Row("Entrances", _dgEntr, "Entrance tunnels on the outer edge (the event's exit pieces).");
        _dgEndOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _dgEndOpt.AddItem("Sewer end piece"); _dgEndOpt.AddItem("Concrete cube");
        _dgEndRow = Row("Dead ends", _dgEndOpt, "How sewer dead ends are closed: the sewer end piece, or a straight tunnel closed with a concrete cube.");
        DgExtrasRows(Row, (a, b, c, d) => Spin(a, b, c, d));
        var seedRow = new HBoxContainer();
        _dgSeed = Spin(0, 999999999, 1); seedRow.AddChild(_dgSeed);
        var rndBtn = new Button { Text = "Random", FocusMode = Control.FocusModeEnum.None, TooltipText = "Pick a new random seed" };
        rndBtn.Pressed += () => { _dgSeed.Value = (int)(GD.Randi() % 999999999u); };
        seedRow.AddChild(rndBtn);
        Row("Seed", seedRow, "The same seed and settings always give the same dungeon.");
        var posRow = new HBoxContainer();
        _dgX = Spin(-100000, 100000, 1, "m"); _dgZ = Spin(-100000, 100000, 1, "m");
        _dgX.CustomMinimumSize = _dgZ.CustomMinimumSize = new Vector2(100, 0);
        posRow.AddChild(new Label { Text = "X" }); posRow.AddChild(_dgX); posRow.AddChild(new Label { Text = "Z" }); posRow.AddChild(_dgZ);
        var camBtn = new Button { Text = "Camera", FocusMode = Control.FocusModeEnum.None, TooltipText = "Centre the dungeon under the camera" };
        camBtn.Pressed += () => { DgCentreOnCamera(); DgQueuePreview(); };
        posRow.AddChild(camBtn);
        Row("Centre", posRow, "Map position of the dungeon's centre.");
        var hRow = new HBoxContainer();
        _dgY = Spin(-1000, 2000, 0.5, "m"); hRow.AddChild(_dgY);
        _dgAbs = new CheckBox { Text = "Absolute", FocusMode = Control.FocusModeEnum.None, TooltipText = "On: the height is a world height. Off: metres above (or below, negative) the ground at the centre." };
        hRow.AddChild(_dgAbs);
        Row("Height", hRow, "Floor height of the dungeon.");
        vb.AddChild(grid);
        _dgGroupChk = new CheckBox { Text = "Group the pieces (a click selects the whole dungeon)", FocusMode = Control.FocusModeEnum.None };
        vb.AddChild(_dgGroupChk);
        _dgPreviewChk = new CheckBox { Text = "Show preview outline", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "Draw the layout in the world before building (corridors orange, entrances green, dead ends red)" };
        vb.AddChild(_dgPreviewChk);
        _dgStats = new Label { Modulate = new Color(1, 1, 1, 0.8f), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(380, 0) };
        vb.AddChild(_dgStats);
        var btnRow = new HBoxContainer();
        var build = new Button { Text = "Build Dungeon", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Place the pieces on the map as one undo step" };
        build.Pressed += () => _ = DgBuildFromUi();
        btnRow.AddChild(build);
        vb.AddChild(btnRow);
        _dgStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(380, 0) };
        _dgStatus.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_dgStatus);
        _dgWin.AddChild(vb);
        _uiLayer.AddChild(_dgWin);
        MakeFloating(_dgWin, "Dungeon Generator", 420, 0);
        _dgWin.VisibilityChanged += () => { if (!_dgWin.Visible) DgClearPreview(); };

        DgToUi();
        foreach (var sp in new[] { _dgW, _dgH, _dgDensity, _dgBranch, _dgLoops, _dgDead, _dgEntr, _dgSeed, _dgX, _dgZ, _dgY }) sp.ValueChanged += _ => DgFromUi();
        _dgSetOpt.ItemSelected += _ => DgFromUi(); _dgEndOpt.ItemSelected += _ => DgFromUi();
        _dgAbs.Toggled += _ => DgFromUi(); _dgGroupChk.Toggled += _ => DgFromUi();
        _dgPreviewChk.Toggled += on => { if (on) DgQueuePreview(); else DgClearPreview(); };
    }

    void DgToUi()
    {
        _dgSyncing = true;
        _dgSetOpt.Selected = _dg.Set; _dgW.Value = _dg.W; _dgH.Value = _dg.H; _dgDensity.Value = _dg.Density * 100; _dgBranch.Value = _dg.Branching * 100;
        _dgLoops.Value = _dg.Loops * 100; _dgDead.Value = _dg.DeadEnds * 100; _dgEntr.Value = _dg.Entrances; _dgEndOpt.Selected = _dg.SewerEnd; _dgSeed.Value = _dg.Seed;
        _dgX.Value = _dg.X; _dgZ.Value = _dg.Z; _dgY.Value = _dg.Height; _dgAbs.ButtonPressed = _dg.HeightAbsolute; _dgGroupChk.ButtonPressed = _dg.Group;
        DgExtrasToUi();
        _dgSyncing = false;
        DgUiExtras();
    }

    void DgFromUi()
    {
        if (_dgSyncing) return;
        bool absChanged = _dg.HeightAbsolute != _dgAbs.ButtonPressed;
        _dg.Set = _dgSetOpt.Selected; _dg.W = (int)_dgW.Value; _dg.H = (int)_dgH.Value; _dg.Density = (float)_dgDensity.Value / 100f; _dg.Branching = (float)_dgBranch.Value / 100f;
        _dg.Loops = (float)_dgLoops.Value / 100f; _dg.DeadEnds = (float)_dgDead.Value / 100f; _dg.Entrances = (int)_dgEntr.Value; _dg.SewerEnd = _dgEndOpt.Selected; _dg.Seed = (int)_dgSeed.Value;
        _dg.X = (float)_dgX.Value; _dg.Z = (float)_dgZ.Value; _dg.HeightAbsolute = _dgAbs.ButtonPressed; _dg.Group = _dgGroupChk.ButtonPressed;
        DgExtrasFromUi();
        if (absChanged)
        {   // keep the dungeon where it is when switching between ground-relative and absolute height
            float g = SampleTerrain(_dg.X, -_dg.Z);
            _dgSyncing = true; _dgY.Value = _dg.HeightAbsolute ? _dg.Height + g : _dg.Height - g; _dgSyncing = false;
        }
        _dg.Height = (float)_dgY.Value;
        DgUiExtras();
        DgSaveCfg();
        DgQueuePreview();
    }

    void DgUiExtras()
    {
        bool sewer = _dg.Set == 2;
        _dgEntrRow.Visible = _dgEntr.Visible = !sewer;
        _dgEndRow.Visible = _dgEndOpt.Visible = sewer;
        DgExtrasVisible(sewer);
        float sp = DgSpacing(_dg.Set);
        _dgSize.Text = $"  {_dg.W * sp:0} × {_dg.H * sp:0} m";
    }

    void DgCentreOnCamera()
    {
        if (_cam == null || _dgX == null) return;
        var p = _cam.GlobalPosition;
        float half = _heightSize * 0.5f;
        _dgSyncing = true;
        _dgX.Value = Mathf.Round(Mathf.Clamp(p.X, -half, half)); _dgZ.Value = Mathf.Round(Mathf.Clamp(-p.Z, -half, half));
        _dgSyncing = false;
        _dg.X = (float)_dgX.Value; _dg.Z = (float)_dgZ.Value;
    }

    async System.Threading.Tasks.Task DgBuildFromUi()
    {
        if (_dgBuilding) return;
        _dgBuilding = true;
        try
        {
            _dgStatus.Text = "Building…";
            var r = await DgBuild(_dg.Clone(), true);
            _dgStatus.Text = char.ToUpper(r[0]) + r.Substring(1) + (r.StartsWith("placed") ? ". Edit ▸ Undo removes it in one step." : "");
            DgClearPreview();
        }
        finally { _dgBuilding = false; }
    }

    void DgQueuePreview() { _dgPreviewDirty = true; _dgPreviewAt = Time.GetTicksMsec() / 1000.0 + 0.25; }

    // _Process-free throttle: a timer node polls the dirty flag
    Godot.Timer _dgTimer;
    void DgEnsureTimer()
    {
        if (_dgTimer != null) return;
        _dgTimer = new Godot.Timer { WaitTime = 0.1, Autostart = true, OneShot = false };
        _dgTimer.Timeout += () =>
        {
            if (!_dgPreviewDirty || Time.GetTicksMsec() / 1000.0 < _dgPreviewAt || _dgWin == null || !_dgWin.Visible) return;
            _dgPreviewDirty = false;
            DgDrawPreview();
        };
        AddChild(_dgTimer);
    }

    void DgClearPreview()
    {
        if (_dgOverlay != null && GodotObject.IsInstanceValid(_dgOverlay)) _dgOverlay.QueueFree();
        _dgOverlay = null;
    }

    // Outline of the layout: a flat ribbon per corridor half (cell centre → open side), drawn through terrain.
    public string DgDrawPreview()
    {
        DgEnsureTimer();
        if (world == null) return "no map";
        var s = _dg.Clone();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var L = DgGenerate(s);
        int missing = 0, pieces = 0;
        if (bundles != null) { var plan = DgSafePlan(s, L, out missing); pieces = plan.Count; if (s.Set == 2 && s.Ladders > 0 && s.FitDepth && L.FloorY is float fy) _dgY.SetValueNoSignal(s.HeightAbsolute ? fy : fy - SampleTerrain(s.X, -s.Z)); }
        float sp = DgSpacing(s.Set);
        _dgStats.Text = $"{L.Mask.Count} cells ({L.Mask.Count * sp * sp / 10000f:0.0} ha of tunnels), {pieces} prefabs — {L.Junctions} junctions, {L.Loops} loop joins, {L.DeadEnds} dead ends" + (s.Set == 2 ? "" : $", {L.Entrance.Count} entrances")
                        + (missing > 0 ? $"; {missing} cells have no matching piece" : "") + $". Area {L.W * sp:0} × {L.H * sp:0} m" + DgExtrasSummary(L) + ".";
        if (_dgPreviewChk == null || !_dgPreviewChk.ButtonPressed) { DgClearPreview(); return _dgStats.Text; }
        var im = new ImmediateMesh();
        im.SurfaceBegin(Mesh.PrimitiveType.Triangles);
        var o = DgOrigin(s, L);
        float hw = sp * 0.18f, y = o.Y + 0.6f;
        Vector3 G(Vector3 u) => new Vector3(u.X, y, -u.Z);
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Color col)
        {
            im.SurfaceSetColor(col); im.SurfaceAddVertex(G(a)); im.SurfaceAddVertex(G(b)); im.SurfaceAddVertex(G(c));
            im.SurfaceAddVertex(G(a)); im.SurfaceAddVertex(G(c)); im.SurfaceAddVertex(G(d));
        }
        foreach (var kv in L.Mask)
        {
            var c = o + new Vector3(kv.Key.Item1, 0, kv.Key.Item2) * sp;
            bool ent = L.Entrance.Contains(kv.Key), dead = !ent && DgBits(kv.Value) == 1;
            var col = ent ? new Color(0.2f, 1f, 0.3f, 0.85f) : dead ? new Color(1f, 0.25f, 0.2f, 0.85f) : new Color(1f, 0.6f, 0.15f, 0.75f);
            Quad(c + new Vector3(-hw, 0, -hw), c + new Vector3(-hw, 0, hw), c + new Vector3(hw, 0, hw), c + new Vector3(hw, 0, -hw), col);
            for (int d = 0; d < 4; d++)
            {
                if ((kv.Value & (1 << d)) == 0) continue;
                var dir = new Vector3(DgDirs[d].di, 0, DgDirs[d].dj); var side = new Vector3(dir.Z, 0, -dir.X) * hw;
                var a = c + dir * hw; var e = c + dir * (sp * 0.5f);
                Quad(a - side, e - side, e + side, a + side, col);
            }
        }
        DgPreviewExtras(L, o, sp, Quad);
        // area outline
        var mn = o - new Vector3(sp * 0.5f, 0, sp * 0.5f); var mx = o + new Vector3((L.W - 0.5f) * sp, 0, (L.H - 0.5f) * sp); float t = System.Math.Max(0.4f, sp * 0.05f);
        var oc = new Color(0.5f, 0.8f, 1f, 0.7f);
        Quad(new Vector3(mn.X, 0, mn.Z), new Vector3(mn.X, 0, mn.Z + t), new Vector3(mx.X, 0, mn.Z + t), new Vector3(mx.X, 0, mn.Z), oc);
        Quad(new Vector3(mn.X, 0, mx.Z - t), new Vector3(mn.X, 0, mx.Z), new Vector3(mx.X, 0, mx.Z), new Vector3(mx.X, 0, mx.Z - t), oc);
        Quad(new Vector3(mn.X, 0, mn.Z), new Vector3(mn.X + t, 0, mn.Z), new Vector3(mn.X + t, 0, mx.Z), new Vector3(mn.X, 0, mx.Z), oc);
        Quad(new Vector3(mx.X - t, 0, mn.Z), new Vector3(mx.X, 0, mn.Z), new Vector3(mx.X, 0, mx.Z), new Vector3(mx.X - t, 0, mx.Z), oc);
        im.SurfaceEnd();
        if (_dgOverlay == null || !GodotObject.IsInstanceValid(_dgOverlay))
        {
            var mat = new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 10,
            };
            _dgOverlay = new MeshInstance3D { Name = "DungeonPreview", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = mat };
            AddChild(_dgOverlay);
        }
        _dgOverlay.Mesh = im;
        return $"ok preview {L.Mask.Count} cells {pieces} prefabs in {sw.ElapsedMilliseconds} ms";
    }
}
