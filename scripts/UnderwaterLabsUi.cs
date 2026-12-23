extern alias wg;
using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using UV3 = wg::UnityEngine.Vector3;
using UV2 = wg::UnityEngine.Vector2;

namespace RustBuild;

// Underwater Lab Generator window: where (one lab at a point picked on the map / under the camera, or N labs in deep
// water), settings for every part, live preview (module boxes drawn through the water and terrain; red = a problem),
// warnings, Generate / Regenerate with a new seed (replaces the lab it just made), one undo step. Settings in
// uwlab_gen.cfg.
public partial class Main
{
    PanelContainer _uwWin;
    readonly UwSettings _uw = new();
    OptionButton _uwModeOpt, _uwMonOpt;
    SpinBox _uwX, _uwZ, _uwYaw, _uwMax, _uwMin, _uwBudget, _uwFloors, _uwIter, _uwBranch, _uwMoon, _uwLad, _uwMid, _uwEnd, _uwMinD, _uwMaxD, _uwSeed, _uwCount, _uwSpacing, _uwLand;
    CheckBox _uwYawRnd, _uwEntAuto, _uwLegs, _uwHatch, _uwSeabed, _uwLoot, _uwNpc, _uwGroupChk, _uwPreviewChk;
    Label _uwStats, _uwWarn, _uwStatus;
    Button _uwPickBtn;
    VBoxContainer _uwTypesBox;
    readonly Dictionary<string, (CheckBox on, SpinBox w, SpinBox max)> _uwTypeRows = new(StringComparer.OrdinalIgnoreCase);
    Control _uwAutoRow, _uwCentreRow;
    MeshInstance3D _uwOverlay;
    bool _uwSyncing, _uwPreviewDirty, _uwBusy, _uwPickArmed;
    double _uwPreviewAt; int _uwPreviewGen;
    Godot.Timer _uwTimer;
    List<UwLab> _uwPreviewLabs = new();
    int _uwMode;

    string UwCfgPath => UserFile("uwlab_gen.cfg");

    void UwLoadCfg()
    {
        var cf = new ConfigFile();
        if (cf.Load(UwCfgPath) != Error.Ok) return;
        int I(string k, int d) => (int)(long)cf.GetValue("uwlab", k, (long)d);
        float F(string k, float d) => (float)(double)cf.GetValue("uwlab", k, (double)d);
        var s = _uw;
        _uwMode = I("mode", 0); s.Monument = I("monument", -1); s.Seed = I("seed", 12345); s.Iterations = I("iterations", 25); s.StartBudget = I("budget", 3); s.Floors = I("floors", 2);
        s.MidBudget = I("midbudget", 4); s.EndBudget = I("endbudget", 5); s.MaxModules = I("max", 0); s.MinModules = I("min", 0); s.Moonpools = I("moonpools", -1); s.Ladders = I("ladders", -1);
        s.AutoCount = I("autocount", 3); s.Yaw = F("yaw", -1); s.Branching = F("branching", 1); s.MinDepth = F("mindepth", 20); s.MaxDepth = F("maxdepth", 0);
        s.AutoSpacing = F("spacing", 300); s.AutoLand = F("land", 350); s.Legs = I("legs", 1) != 0; s.Hatches = I("hatches", 1) != 0; s.AllowSeabed = I("seabed", 0) != 0;
        s.Loot = I("loot", 1) != 0; s.Npcs = I("npc", 1) != 0; s.Group = I("group", 1) != 0;
        s.Types.Clear();
        foreach (var t in ((string)cf.GetValue("uwlab", "types", "")).Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = t.Split(',');
            if (p.Length == 4 && int.TryParse(p[2], out var w) && int.TryParse(p[3], out var m)) s.Types[p[0]] = (p[1] == "1", w, m);
        }
    }

    void UwSaveCfg()
    {
        var cf = new ConfigFile();
        void S(string k, Variant v) => cf.SetValue("uwlab", k, v);
        var s = _uw;
        S("mode", _uwMode); S("monument", s.Monument); S("seed", s.Seed); S("iterations", s.Iterations); S("budget", s.StartBudget); S("floors", s.Floors); S("midbudget", s.MidBudget); S("endbudget", s.EndBudget);
        S("max", s.MaxModules); S("min", s.MinModules); S("moonpools", s.Moonpools); S("ladders", s.Ladders); S("autocount", s.AutoCount); S("yaw", s.Yaw); S("branching", s.Branching);
        S("mindepth", s.MinDepth); S("maxdepth", s.MaxDepth); S("spacing", s.AutoSpacing); S("land", s.AutoLand); S("legs", s.Legs ? 1 : 0); S("hatches", s.Hatches ? 1 : 0); S("seabed", s.AllowSeabed ? 1 : 0);
        S("loot", s.Loot ? 1 : 0); S("npc", s.Npcs ? 1 : 0); S("group", s.Group ? 1 : 0);
        S("types", string.Join(";", s.Types.Select(kv => $"{kv.Key},{(kv.Value.on ? 1 : 0)},{kv.Value.weight},{kv.Value.max}")));
        try { cf.Save(UwCfgPath); } catch { }
    }

    public void ToggleUwLabWindow()
    {
        bool first = _uwWin == null;
        if (first) UwBuildWindow();
        _uwWin.Visible = !_uwWin.Visible;
        if (_uwWin.Visible) { _uwWin.MoveToFront(); if (first) { UwCentreOnCamera(); UwToUi(); } UwEnsureTimer(); UwQueuePreview(); }
        else UwClearPreview();
    }

    void UwBuildWindow()
    {
        UwLoadCfg();
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uwWin = new PanelContainer { Name = "UwLabGenerator", Position = new Vector2(90, 100), Visible = false };
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(450, 560), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var vb = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; vb.AddThemeConstantOverride("separation", 5);
        GridContainer grid = null;
        void Section(string title)
        {
            var l = new Label { Text = title, Modulate = new Color(0.6f, 0.85f, 1f) };
            vb.AddChild(l);
            grid = new GridContainer { Columns = 2 }; grid.AddThemeConstantOverride("h_separation", 10); grid.AddThemeConstantOverride("v_separation", 4);
            vb.AddChild(grid);
        }
        Control Row(string label, Control c, string tip)
        {
            var l = new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass };
            c.TooltipText = tip; c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            grid.AddChild(l); grid.AddChild(c);
            return l;
        }
        SpinBox Spin(double min, double max, double step, string suffix = "") => new SpinBox { MinValue = min, MaxValue = max, Step = step, Suffix = suffix, CustomMinimumSize = new Vector2(110, 0), SelectAllOnFocus = true };
        CheckBox Chk(string t, string tip) => new CheckBox { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None };

        Section("Where");
        _uwModeOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _uwModeOpt.AddItem("One lab at the centre point"); _uwModeOpt.AddItem("Several labs in deep water");
        Row("Place", _uwModeOpt, "One lab at a point you pick, or several at random deep-water spots (away from land and other prefabs).");
        var posRow = new HBoxContainer();
        _uwX = Spin(-100000, 100000, 1, "m"); _uwZ = Spin(-100000, 100000, 1, "m");
        _uwX.CustomMinimumSize = _uwZ.CustomMinimumSize = new Vector2(90, 0);
        posRow.AddChild(new Label { Text = "X" }); posRow.AddChild(_uwX); posRow.AddChild(new Label { Text = "Z" }); posRow.AddChild(_uwZ);
        _uwPickBtn = new Button { Text = "Pick", FocusMode = Control.FocusModeEnum.None, TooltipText = "Click the map (sea floor) where the lab goes" };
        _uwPickBtn.Pressed += () => { _uwPickArmed = !_uwPickArmed; _uwPickBtn.Text = _uwPickArmed ? "Click map…" : "Pick"; };
        posRow.AddChild(_uwPickBtn);
        var camBtn = new Button { Text = "Camera", FocusMode = Control.FocusModeEnum.None, TooltipText = "Put the lab under the camera" };
        camBtn.Pressed += () => { UwCentreOnCamera(); UwQueuePreview(); };
        posRow.AddChild(camBtn);
        _uwCentreRow = Row("Centre", posRow, "Map position of the lab monument (the main moonpool).");
        var autoRow = new HBoxContainer();
        _uwCount = Spin(1, 50, 1); _uwSpacing = Spin(50, 5000, 10, "m"); _uwLand = Spin(0, 5000, 10, "m");
        _uwCount.CustomMinimumSize = new Vector2(70, 0); _uwSpacing.CustomMinimumSize = _uwLand.CustomMinimumSize = new Vector2(90, 0);
        autoRow.AddChild(_uwCount); autoRow.AddChild(new Label { Text = "apart" }); autoRow.AddChild(_uwSpacing); autoRow.AddChild(new Label { Text = "from land" }); autoRow.AddChild(_uwLand);
        _uwAutoRow = Row("Labs", autoRow, "How many labs, the distance between them, and the distance every lab keeps from land (checked in 8 directions).");
        var monRow = new HBoxContainer();
        _uwMonOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _uwMonOpt.AddItem("Random");
        monRow.AddChild(_uwMonOpt);
        _uwYaw = Spin(0, 359, 1, "°"); monRow.AddChild(_uwYaw);
        _uwYawRnd = Chk("Random turn", "Turn the lab at random (the game does)"); monRow.AddChild(_uwYawRnd);
        Row("Main moonpool", monRow, "The lab monument the modules grow from (the game's underwater_lab_a–d: different main moonpools) and its turn.");

        Section("Size and shape");
        _uwMax = Spin(0, 500, 1); Row("Max modules", _uwMax, "Most modules (rooms and corridors) per lab. 0 = no limit (the budget decides, as in the game).");
        _uwMin = Spin(0, 500, 1); Row("Min modules", _uwMin, "Layouts with fewer modules lose against ones that reach this. The best of the layout attempts is used.");
        _uwBudget = Spin(1, 200, 1); Row("Reach (budget)", _uwBudget, "How far branches grow from the main moonpool: each module costs its cost (most 1, tubes 0). Game: 3.");
        _uwFloors = Spin(0, 10, 1); Row("Floors", _uwFloors, "Most floors above the main moonpool's floor (ladder modules stack). Game: 2.");
        _uwBranch = Spin(0, 100, 1, "%"); Row("Branching", _uwBranch, "100 % = the game (every free socket grows). Lower: after the first new neighbour, a module's other sockets only grow with this chance → longer, thinner labs.");
        _uwIter = Spin(1, 500, 1); Row("Layout attempts", _uwIter, "Layouts tried; the game keeps the one with the most special modules, then the most modules. Game: 25.");

        Section("Module types");
        _uwTypesBox = new VBoxContainer();
        vb.AddChild(new Label { Text = "On / weight (how often it is picked; game value first) / max per lab (−1 = the game's limit)", Modulate = new Color(1, 1, 1, 0.65f), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) });
        vb.AddChild(_uwTypesBox);

        Section("Entrances");
        _uwEntAuto = Chk("Game rule", "1 extra entrance at the far end when the lab has more than 5 parts, a 2nd when more than 25 (moonpool or ladder entrance at random)");
        Row("Extra entrances", _uwEntAuto, "Entrances besides the main moonpool: the game rule, or your own counts below.");
        _uwMoon = Spin(0, 20, 1); Row("Moonpool entrances", _uwMoon, "Moonpool entrances added at the lab's far ends (each one as far as possible from the others).");
        _uwLad = Spin(0, 20, 1); Row("Ladder entrances", _uwLad, "Moonpool entrances with a ladder (moonpool_1200x1800_ladder).");
        _uwMid = Spin(1, 200, 1); Row("First entrance reach", _uwMid, "Budget for the path to the first extra entrance. Game: 4.");
        _uwEnd = Spin(1, 200, 1); Row("Later entrance reach", _uwEnd, "Budget for the other extra entrances. Game: 5.");

        Section("Pieces and checks");
        _uwLegs = Chk("Legs to the sea floor", "Pillar legs under the modules (the game's leg end pieces)"); Row("Legs", _uwLegs, "Pillar legs under the modules.");
        _uwHatch = Chk("Hatch doorways", "Hatches where a room meets a corridor (the game's transition pieces)"); Row("Hatches", _uwHatch, "Hatch doorways between rooms and corridors.");
        _uwMinD = Spin(0, 1000, 1, "m"); Row("Min water depth", _uwMinD, "Warn when the water at the lab is shallower. Automatic placement only uses spots this deep. Game: 20 m.");
        _uwMaxD = Spin(0, 2000, 1, "m"); Row("Max water depth", _uwMaxD, "Warn when deeper (0 = no limit).");
        _uwSeabed = Chk("Allow modules into the sea floor", "Off = the game's rule: a module is only placed where the sea floor under it stays 1 m below it. On: modules may cut into the ground (warned)."); Row("Sea floor", _uwSeabed, "The game's rule keeps every module 1 m above the sea floor.");

        Section("Loot and NPCs");
        _uwLoot = Chk("Loot crates", "The crates the modules spawn (part of the game's module prefabs)"); Row("Crates", _uwLoot, "Off: the server helper plugin (RustBuildHelper) switches this lab's crate spawners off.");
        _uwNpc = Chk("Dwellers (NPCs)", "The underwater dwellers the modules spawn"); Row("NPCs", _uwNpc, "Off: the server helper plugin switches this lab's NPC spawners off.");

        Section("Seed");
        var seedRow = new HBoxContainer();
        _uwSeed = Spin(1, 999999999, 1); seedRow.AddChild(_uwSeed);
        var rndBtn = new Button { Text = "Random", FocusMode = Control.FocusModeEnum.None, TooltipText = "Pick a new random seed" };
        rndBtn.Pressed += () => { _uwSeed.Value = 1 + (int)(GD.Randi() % 999999998u); };
        seedRow.AddChild(rndBtn);
        Row("Seed", seedRow, "The same seed and settings give the same lab.");

        _uwGroupChk = Chk("Group the pieces (a click selects the whole lab)", ""); vb.AddChild(_uwGroupChk);
        _uwPreviewChk = new CheckBox { Text = "Show preview", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "Draw the modules before building (rooms blue, corridors orange, entrances green, ends grey, problems red)" };
        vb.AddChild(_uwPreviewChk);
        _uwStats = new Label { Modulate = new Color(1, 1, 1, 0.85f), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        vb.AddChild(_uwStats);
        _uwWarn = new Label { Modulate = new Color(1f, 0.6f, 0.45f), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        vb.AddChild(_uwWarn);
        var btnRow = new HBoxContainer();
        var gen = new Button { Text = "Generate", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Place the lab(s) on the map as one undo step" };
        gen.Pressed += () => _ = UwGenerateFromUi(false);
        var regen = new Button { Text = "Regenerate (new seed)", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "New seed; the lab(s) this window just placed are replaced (if nothing else was done since)" };
        regen.Pressed += () => _ = UwGenerateFromUi(true);
        btnRow.AddChild(gen); btnRow.AddChild(regen);
        vb.AddChild(btnRow);
        _uwStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        _uwStatus.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_uwStatus);
        scroll.AddChild(vb);
        _uwWin.AddChild(scroll);
        _uiLayer.AddChild(_uwWin);
        MakeFloating(_uwWin, "Underwater Lab Generator", 470, 0);
        _uwWin.VisibilityChanged += () => { if (!_uwWin.Visible) { UwClearPreview(); _uwPickArmed = false; } };

        UwFillTypes();
        UwToUi();
        foreach (var sp in new[] { _uwX, _uwZ, _uwYaw, _uwMax, _uwMin, _uwBudget, _uwFloors, _uwIter, _uwBranch, _uwMoon, _uwLad, _uwMid, _uwEnd, _uwMinD, _uwMaxD, _uwSeed, _uwCount, _uwSpacing, _uwLand }) sp.ValueChanged += _ => UwFromUi();
        _uwModeOpt.ItemSelected += _ => UwFromUi(); _uwMonOpt.ItemSelected += _ => UwFromUi();
        foreach (var c in new[] { _uwYawRnd, _uwEntAuto, _uwLegs, _uwHatch, _uwSeabed, _uwLoot, _uwNpc, _uwGroupChk }) c.Toggled += _ => UwFromUi();
        _uwPreviewChk.Toggled += on => { if (on) UwQueuePreview(); else UwClearPreview(); };
    }

    void UwFillTypes()
    {
        if (!UwCatalog() || _uwTypeRows.Count > 0) return;
        _uwMonOpt.Clear(); _uwMonOpt.AddItem("Random");
        foreach (var m in _uwMons) _uwMonOpt.AddItem(m.Name.Replace("underwater_lab_", "Lab ").ToUpperInvariant().Replace("LAB ", "Lab "));
        void Add(UwLink l, string kind)
        {
            var row = new HBoxContainer();
            var on = new CheckBox { Text = l.Name, FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = $"{kind}: {l.Path}\ncost {l.Cost}, game limit {(l.MaxLocal < 0 ? "none" : l.MaxLocal.ToString())}{(l.MaxFloor >= 0 ? $", up to floor {l.MaxFloor}" : "")}, {l.Sockets.Count} sockets" };
            var w = new SpinBox { MinValue = 0, MaxValue = 50, Step = 1, CustomMinimumSize = new Vector2(70, 0), TooltipText = $"Weight (game: {l.Weight})" };
            var mx = new SpinBox { MinValue = -1, MaxValue = 500, Step = 1, CustomMinimumSize = new Vector2(70, 0), TooltipText = "Max per lab (−1 = the game's limit; yours replaces it)" };
            row.AddChild(on); row.AddChild(w); row.AddChild(mx);
            _uwTypesBox.AddChild(row);
            _uwTypeRows[l.Name] = (on, w, mx);
            on.Toggled += _ => UwFromUi(); w.ValueChanged += _ => UwFromUi(); mx.ValueChanged += _ => UwFromUi();
        }
        foreach (var l in _uwSegs) Add(l, l.Type == 0 ? "Room" : l.Type == 1 ? "Corridor" : "Module");
        _uwTypesBox.AddChild(new Label { Text = "Entrances", Modulate = new Color(1, 1, 1, 0.65f) });
        foreach (var l in _uwBase) Add(l, "Entrance");
    }

    void UwToUi()
    {
        _uwSyncing = true;
        var s = _uw;
        _uwModeOpt.Selected = Math.Clamp(_uwMode, 0, 1);
        _uwX.Value = s.X; _uwZ.Value = s.Z; _uwYawRnd.ButtonPressed = s.Yaw < 0; _uwYaw.Value = Math.Max(0, s.Yaw);
        _uwMonOpt.Selected = Math.Clamp(s.Monument + 1, 0, _uwMonOpt.ItemCount - 1);
        _uwMax.Value = s.MaxModules; _uwMin.Value = s.MinModules; _uwBudget.Value = s.StartBudget; _uwFloors.Value = s.Floors; _uwBranch.Value = s.Branching * 100; _uwIter.Value = s.Iterations;
        _uwEntAuto.ButtonPressed = s.Moonpools < 0 && s.Ladders < 0; _uwMoon.Value = Math.Max(0, s.Moonpools); _uwLad.Value = Math.Max(0, s.Ladders); _uwMid.Value = s.MidBudget; _uwEnd.Value = s.EndBudget;
        _uwLegs.ButtonPressed = s.Legs; _uwHatch.ButtonPressed = s.Hatches; _uwMinD.Value = s.MinDepth; _uwMaxD.Value = s.MaxDepth; _uwSeabed.ButtonPressed = s.AllowSeabed;
        _uwLoot.ButtonPressed = s.Loot; _uwNpc.ButtonPressed = s.Npcs; _uwSeed.Value = s.Seed; _uwGroupChk.ButtonPressed = s.Group;
        _uwCount.Value = s.AutoCount; _uwSpacing.Value = s.AutoSpacing; _uwLand.Value = s.AutoLand;
        foreach (var l in (_uwSegs ?? new()).Concat(_uwBase ?? new()))
        {
            if (!_uwTypeRows.TryGetValue(l.Name, out var row)) continue;
            (bool on, int weight, int max) t = s.Types.TryGetValue(l.Name, out var tt) ? tt : (true, l.Weight, -1);
            row.on.ButtonPressed = t.on; row.w.Value = t.weight; row.max.Value = t.max;
        }
        _uwSyncing = false;
        UwUiExtras();
    }

    void UwFromUi()
    {
        if (_uwSyncing) return;
        var s = _uw;
        _uwMode = _uwModeOpt.Selected;
        s.X = (float)_uwX.Value; s.Z = (float)_uwZ.Value; s.Yaw = _uwYawRnd.ButtonPressed ? -1f : (float)_uwYaw.Value; s.Monument = _uwMonOpt.Selected - 1;
        s.MaxModules = (int)_uwMax.Value; s.MinModules = (int)_uwMin.Value; s.StartBudget = (int)_uwBudget.Value; s.Floors = (int)_uwFloors.Value; s.Branching = (float)_uwBranch.Value / 100f; s.Iterations = (int)_uwIter.Value;
        bool auto = _uwEntAuto.ButtonPressed; s.Moonpools = auto ? -1 : (int)_uwMoon.Value; s.Ladders = auto ? -1 : (int)_uwLad.Value; s.MidBudget = (int)_uwMid.Value; s.EndBudget = (int)_uwEnd.Value;
        s.Legs = _uwLegs.ButtonPressed; s.Hatches = _uwHatch.ButtonPressed; s.MinDepth = (float)_uwMinD.Value; s.MaxDepth = (float)_uwMaxD.Value; s.AllowSeabed = _uwSeabed.ButtonPressed;
        s.Loot = _uwLoot.ButtonPressed; s.Npcs = _uwNpc.ButtonPressed; s.Seed = (int)_uwSeed.Value; s.Group = _uwGroupChk.ButtonPressed;
        s.AutoCount = (int)_uwCount.Value; s.AutoSpacing = (float)_uwSpacing.Value; s.AutoLand = (float)_uwLand.Value;
        s.Types.Clear();
        foreach (var l in (_uwSegs ?? new()).Concat(_uwBase ?? new()))
        {
            if (!_uwTypeRows.TryGetValue(l.Name, out var row)) continue;
            var t = (row.on.ButtonPressed, (int)row.w.Value, (int)row.max.Value);
            if (t != (true, l.Weight, -1)) s.Types[l.Name] = t;
        }
        UwUiExtras();
        UwSaveCfg();
        UwQueuePreview();
    }

    void UwUiExtras()
    {
        bool auto = _uwModeOpt.Selected == 1;
        void Vis(Control label, bool v) { label.Visible = v; if (label.GetParent().GetChild(label.GetIndex() + 1) is Control c) c.Visible = v; }
        Vis(_uwAutoRow, auto); Vis(_uwCentreRow, !auto);
        _uwYaw.Editable = !_uwYawRnd.ButtonPressed;
        bool own = !_uwEntAuto.ButtonPressed;
        _uwMoon.Editable = _uwLad.Editable = own;
    }

    void UwCentreOnCamera()
    {
        if (_cam == null || _uwX == null) return;
        var p = _cam.GlobalPosition;
        float half = _heightSize * 0.5f;
        _uwSyncing = true;
        _uwX.Value = Mathf.Round(Mathf.Clamp(p.X, -half, half)); _uwZ.Value = Mathf.Round(Mathf.Clamp(-p.Z, -half, half));
        _uwSyncing = false;
        _uw.X = (float)_uwX.Value; _uw.Z = (float)_uwZ.Value;
    }

    // Hook (SelectionToolsMouseDown): "Pick" armed → this click sets the centre
    bool UwPickClick(Vector2 mouse)
    {
        if (!_uwPickArmed || _uwWin == null || !_uwWin.Visible) return false;
        _uwPickArmed = false; _uwPickBtn.Text = "Pick";
        if (!RayTerrain(_cam.ProjectRayOrigin(mouse), _cam.ProjectRayNormal(mouse), out var hit)) return true;
        UwSetCentre(hit.X, -hit.Z);
        return true;
    }

    public void UwSetCentre(float ux, float uz)
    {
        _uwSyncing = true; _uwX.Value = Mathf.Round(ux); _uwZ.Value = Mathf.Round(uz); _uwSyncing = false;
        if (_uwModeOpt.Selected != 0) _uwModeOpt.Selected = 0;
        UwFromUi();
    }

    List<UV2> UwSpotsFor(UwSettings s, bool auto, out string info)
    {
        info = "";
        if (!auto) return new List<UV2> { new UV2(s.X, s.Z) };
        var l = UwOceanSpots(s, Math.Max(1, s.AutoCount), out var why);
        if (l.Count < s.AutoCount) info = $"only {l.Count} of {s.AutoCount} deep-water spots found ({why})";
        return l;
    }

    async Task<List<UwLab>> UwPlanAsync(UwSettings s, bool auto, Action<string> info, bool preview = false)
    {
        if (!UwPrepare()) { info?.Invoke("underwater lab pieces not found in the game files"); return new List<UwLab>(); }
        var spots = UwSpotsFor(s, auto, out var why);
        var labs = await Task.Run(() => UwGrowAll(s, spots));
        // the preview shows what Regenerate would build in place of the lab just made
        var skip = preview && _uwLastOp != null && _undoTop > 0 && _undoStack[_undoTop - 1] == _uwLastOp ? new HashSet<Inst>(_uwLastBuilt) : null;
        foreach (var lab in labs) UwValidate(s, lab, skip);
        info?.Invoke(why);
        return labs;
    }

    async Task UwGenerateFromUi(bool newSeed)
    {
        if (_uwBusy) return;
        _uwBusy = true;
        try
        {
            if (newSeed)
            {
                _uwSeed.Value = 1 + (int)(GD.Randi() % 999999998u);
                if (_uwLastOp != null && _undoTop > 0 && _undoStack[_undoTop - 1] == _uwLastOp) { Undo(); _uwLastOp = null; }
            }
            _uwStatus.Text = "Building…";
            var s = _uw.Clone();
            string why = "";
            var labs = await UwPlanAsync(s, _uwModeOpt.Selected == 1, w => why = w);
            if (labs.Count == 0) { _uwStatus.Text = why.Length > 0 ? char.ToUpper(why[0]) + why[1..] : "No lab spot found."; return; }
            var r = await UwBuild(s, labs, true);
            var warn = labs.SelectMany(l => l.Problems).Distinct().ToList();
            _uwStatus.Text = char.ToUpper(r[0]) + r[1..] + (r.StartsWith("placed") ? ". Edit ▸ Undo removes it in one step." : "") + (why.Length > 0 ? " " + why + "." : "") + (warn.Count > 0 ? "\nWarnings: " + string.Join("; ", warn) : "");
            UwClearPreview();
        }
        finally { _uwBusy = false; }
    }

    void UwQueuePreview() { _uwPreviewDirty = true; _uwPreviewAt = Time.GetTicksMsec() / 1000.0 + 0.3; }

    void UwEnsureTimer()
    {
        if (_uwTimer != null) return;
        _uwTimer = new Godot.Timer { WaitTime = 0.1, Autostart = true, OneShot = false };
        _uwTimer.Timeout += () =>
        {
            if (!_uwPreviewDirty || Time.GetTicksMsec() / 1000.0 < _uwPreviewAt || _uwWin == null || !_uwWin.Visible || _uwBusy) return;
            _uwPreviewDirty = false;
            _ = UwDrawPreview();
        };
        AddChild(_uwTimer);
    }

    void UwClearPreview()
    {
        if (_uwOverlay != null && GodotObject.IsInstanceValid(_uwOverlay)) _uwOverlay.QueueFree();
        _uwOverlay = null;
    }

    static Color UwKindColour(UwSeg s) =>
        s.Problem != null ? new Color(1f, 0.15f, 0.15f, 0.95f)
        : s.Start || s.Entrance ? new Color(0.25f, 1f, 0.35f, 0.9f)
        : s.Tr != null ? new Color(1f, 0.95f, 0.3f, 0.9f)
        : s.Link?.Folder == 2 ? new Color(0.7f, 0.7f, 0.7f, 0.8f)
        : s.Link?.Type == 0 ? new Color(0.35f, 0.65f, 1f, 0.9f) : new Color(1f, 0.6f, 0.15f, 0.9f);

    // Preview: every module's DungeonVolume boxes as lines (no depth test: seen through water and terrain), plus a
    // depth line at each monument. Returns a summary.
    public async Task<string> UwDrawPreview()
    {
        UwEnsureTimer();
        if (world == null) return "no map";
        int gen = ++_uwPreviewGen;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var s = _uw.Clone();
        string why = "";
        var labs = await UwPlanAsync(s, _uwModeOpt.Selected == 1, w => why = w, preview: true);
        if (gen != _uwPreviewGen) return "superseded";
        _uwPreviewLabs = labs;
        int mods = labs.Sum(l => l.Modules), pcs = labs.Sum(l => l.Segs.Count(x => !x.Start)), ent = labs.Sum(l => l.Segs.Count(x => x.Entrance)), fl = labs.Count == 0 ? 0 : labs.Max(l => l.Segs.Where(x => x.Link?.Folder == 1 || x.Start).Select(x => x.Floor).DefaultIfEmpty().Max());
        _uwStats.Text = labs.Count == 0 ? (why.Length > 0 ? why : "no lab") :
            $"{labs.Count} lab(s): {mods} modules, {pcs} pieces incl. ends and hatches, {ent} extra entrance(s), {fl + 1} floor(s)" +
            (labs.Count == 1 ? $"; water {labs[0].Depth:0.#} m deep, {labs[0].Mon.Name}" : "") + (why.Length > 0 ? "; " + why : "") + ".";
        var warn = labs.SelectMany(l => l.Problems).ToList();
        _uwWarn.Text = warn.Count > 0 ? "⚠ " + string.Join("\n⚠ ", warn.Distinct()) : "";
        if (_uwPreviewChk == null || !_uwPreviewChk.ButtonPressed) { UwClearPreview(); return _uwStats.Text; }
        var im = new ImmediateMesh();
        im.SurfaceBegin(Mesh.PrimitiveType.Lines);
        Vector3 G(UV3 u) => new Vector3(u.x, u.y, -u.z);
        void Ln(UV3 a, UV3 b, Color c) { im.SurfaceSetColor(c); im.SurfaceAddVertex(G(a)); im.SurfaceSetColor(c); im.SurfaceAddVertex(G(b)); }
        int lines = 0;
        foreach (var lab in labs)
        {
            foreach (var sg in lab.Segs)
            {
                var col = UwKindColour(sg);
                if (sg.Link == null || sg.Link.Vols.Count == 0)
                {   // transitions: a small cross
                    Ln(sg.Pos - new UV3(0.6f, 0, 0), sg.Pos + new UV3(0.6f, 0, 0), col); Ln(sg.Pos - new UV3(0, 0.6f, 0), sg.Pos + new UV3(0, 0.6f, 0), col); Ln(sg.Pos - new UV3(0, 0, 0.6f), sg.Pos + new UV3(0, 0, 0.6f), col);
                    lines += 3; continue;
                }
                foreach (var v in sg.Link.Vols)
                {
                    var o = UwVolObb(v, sg.Pos, sg.Rot, UV3.zero);
                    UV3 P(int i) => o.GetPoint((i & 1) != 0 ? 1 : -1, (i & 2) != 0 ? 1 : -1, (i & 4) != 0 ? 1 : -1);
                    for (int i = 0; i < 8; i++) for (int bit = 1; bit < 8; bit <<= 1) if ((i & bit) == 0) { Ln(P(i), P(i | bit), col); lines++; }
                }
            }
            // depth line: sea level down to the sea floor at the monument
            var top = new UV3(lab.RootPos.x, 0, lab.RootPos.z);
            Ln(top, new UV3(lab.RootPos.x, -lab.Depth, lab.RootPos.z), lab.Problems.Count > 0 ? new Color(1f, 0.3f, 0.2f) : new Color(0.4f, 0.9f, 1f));
        }
        if (lines == 0) { Ln(UV3.zero, UV3.zero, Colors.White); }
        im.SurfaceEnd();
        if (_uwOverlay == null || !GodotObject.IsInstanceValid(_uwOverlay))
        {
            var mat = new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 112,
            };
            _uwOverlay = new MeshInstance3D { Name = "UwLabPreview", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = mat };
            AddChild(_uwOverlay);
        }
        _uwOverlay.Mesh = im;
        return $"ok preview {labs.Count} labs {pcs} pieces {warn.Count} warnings in {sw.ElapsedMilliseconds} ms";
    }
}
