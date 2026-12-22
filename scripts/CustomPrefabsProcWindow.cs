using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// cpwin22: the procedural custom prefab placement in its own window (Tools ▸ Generation ▸ Custom Prefabs…), replacing the
// generator window's Custom Prefabs tab. Left: the custom prefab library, searchable, one checkbox per file — ticked files
// are the "chosen" list on the right. Each chosen entry is one collapsed row (colour, name, use, spots, fly, remove);
// clicking the name opens all its settings (count, spacing, clearance, height, slope, biomes, topology, water, rotation,
// terrain and which of the file's captured maps to stamp, the members' own terrain stamps incl. water, height offset).
// Where it goes: "Preview spots" finds the spots without changing the map; spots (preview or placed) are drawn on the map
// as coloured rings + beams + labels and on the window's overview map, where the open entry also shows its allowed ground
// (green = fits, orange = fits but prefabs / roads in the way). Click a dot or a spot number to fly there.
// Rules stay in the generator settings (cp.list, same JSON as before + new fields with defaults), so old settings load, and
// the generator's step lists get a "Custom Prefabs" checkbox (cp.enabled) that runs them after the generator steps.
public partial class Main
{
    PanelContainer _cpWin;
    LineEdit _cpWinSearch;
    VBoxContainer _cpWinLib, _cpWinChosen;
    Label _cpWinStatus, _cpWinChosenHdr;
    CheckBox _cpWinStep, _cpWinMarkChk;
    Control _cpWinMap;
    readonly HashSet<string> _cpWinOpen = new(System.StringComparer.OrdinalIgnoreCase);   // expanded entries (by file)
    int _cpWinFocus = -1;                                                                   // entry whose allowed area is shown
    readonly Dictionary<string, CpRule> _cpWinStash = new(System.StringComparer.OrdinalIgnoreCase);   // settings of unticked files (this session)
    readonly Dictionary<int, int> _cpWinFlyNext = new();
    short[] _cpLastMap;                     // the map the spots belong to
    MeshInstance3D _cpMarkMesh; Node3D _cpMarkRoot;
    ImageTexture _cpAreaTex; int _cpAreaRule = -1, _cpAreaVer, _cpWinVer; string _cpAreaNote = "";
    const string CpWinTitle = "Custom Prefabs (procedural placement)";

    // ---------------------------------------------------------------- open / close
    public void ToggleCustomPrefabsWindow()
    {
        if (_cpWin != null && IsInstanceValid(_cpWin) && _cpWin.Visible) { _cpWin.Visible = false; CpMarkersClear(); return; }
        ShowCustomPrefabsWindow();
    }

    public void ShowCustomPrefabsWindow()
    {
        if (_genValues.Count == 0) LoadGenSettings();
        if (_cpWin == null || !IsInstanceValid(_cpWin)) CpWinBuild();
        _cpWin.Visible = true; _cpWin.MoveToFront();
        CpWinRefresh();
        CpWinOnShow();   // CustomPrefabsWindow.cs: fixed-spot rings again after close / reopen / another map
    }

    bool CpWinShown => _cpWin != null && IsInstanceValid(_cpWin) && _cpWin.Visible;

    void CpWinBuild()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _cpWin = new PanelContainer { Name = "CustomPrefabsProc", Position = new Vector2(Mathf.Max(20, vs.X - 830), 60), Visible = false };   // right side: the spots stay visible in the view
        _cpWin.VisibilityChanged += () => { if (_cpWin != null && IsInstanceValid(_cpWin) && !_cpWin.Visible) CpMarkersClear(); };
        var root = new VBoxContainer(); root.AddThemeConstantOverride("separation", 6);
        root.AddChild(new Label { Text = "Places your custom prefabs in free spots: as a generation step, or now on the open map. Tick them on the left, click a name on the right for its settings.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(760, 0), Modulate = new Color(0.75f, 0.9f, 1f) });
        _cpWinStep = new CheckBox { Text = "Place them as a generation step (after the generator steps)", ButtonPressed = GenBool("cp.enabled"),
            TooltipText = "The same as the \"Custom Prefabs\" checkbox in the generator's step list: a new map, or Rerun Generation Steps, places the chosen custom prefabs after its steps (one undo step with them)." };
        _cpWinStep.Toggled += on => CpSetStepOn(on);
        root.AddChild(_cpWinStep);

        var cols = new HBoxContainer(); cols.AddThemeConstantOverride("separation", 10);
        // library
        var left = new VBoxContainer { CustomMinimumSize = new Vector2(250, 0) };
        left.AddChild(new Label { Text = "Custom prefab library", Modulate = new Color(1f, 0.85f, 0.5f) });
        _cpWinSearch = new LineEdit { PlaceholderText = "Search…", ClearButtonEnabled = true, TooltipText = "Show only custom prefabs whose name contains this text" };
        _cpWinSearch.TextChanged += _ => CpWinFillLib();
        left.AddChild(_cpWinSearch);
        var ls = new ScrollContainer { CustomMinimumSize = new Vector2(250, 150), SizeFlagsVertical = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _cpWinLib = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        ls.AddChild(_cpWinLib); left.AddChild(ls);
        var lb = new HBoxContainer();
        var browse = new Button { Text = "Browse…", TooltipText = "Choose a .prefab file from anywhere (it is added to the chosen list)" };
        browse.Pressed += () =>
        {
            var dlg = new FileDialog { FileMode = FileDialog.FileModeEnum.OpenFile, Access = FileDialog.AccessEnum.Filesystem, Filters = new[] { "*.prefab ; Custom prefab" }, UseNativeDialog = true };
            dlg.FileSelected += f => CpWinAdd(f);
            AddChild(dlg); dlg.PopupCentered(new Vector2I(900, 600));
        };
        lb.AddChild(browse);
        var refresh = new Button { Text = "Refresh", TooltipText = "Read the custom prefab library folder again" };
        refresh.Pressed += () => { _cpwInfo.Clear(); CpWinRefresh(); };
        lb.AddChild(refresh);
        left.AddChild(lb);
        _cpWinMap = new Control { Name = "CpMap", CustomMinimumSize = new Vector2(250, 240), MouseFilter = Control.MouseFilterEnum.Stop,
            TooltipText = "Where they go. Dots = spots (preview or placed), the open entry brighter; green = ground that fits the open entry, orange = fits but prefabs / roads are in the way. Click a dot (or anywhere) to fly there." };
        _cpWinMap.Draw += CpWinDrawMap;
        _cpWinMap.GuiInput += CpWinMapInput;
        left.AddChild(new Label { Text = "Where they go", Modulate = new Color(1f, 0.85f, 0.5f) });
        left.AddChild(_cpWinMap);
        cols.AddChild(left);
        // chosen
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(500, 0) };
        var ch = new HBoxContainer();
        _cpWinChosenHdr = new Label { Text = "Chosen", Modulate = new Color(1f, 0.85f, 0.5f), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        ch.AddChild(_cpWinChosenHdr);
        var collapse = new Button { Text = "Collapse all", Flat = true, TooltipText = "Close every open entry" };
        collapse.Pressed += () => { _cpWinOpen.Clear(); CpWinFillChosen(); };
        ch.AddChild(collapse);
        right.AddChild(ch);
        var cs = new ScrollContainer { CustomMinimumSize = new Vector2(500, 280), SizeFlagsVertical = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _cpWinChosen = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _cpWinChosen.AddThemeConstantOverride("separation", 3);
        cs.AddChild(_cpWinChosen); right.AddChild(cs);
        cols.AddChild(right);
        root.AddChild(cols);

        // options + actions (under the chosen list)
        var opt = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        var og = new GridContainer { Columns = 2 }; og.AddThemeConstantOverride("h_separation", 10);
        string prev = null;
        foreach (var f in CpFields)
        {
            if (f.Key == "cp.enabled") continue;
            string tip = GenFieldTip(f, prev); if (!f.Label.StartsWith("…")) prev = f.Label;   // GeneratorWindow.cs
            og.AddChild(new Label { Text = f.Label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(330, 0) });
            var c = GenControl(f); c.TooltipText = tip;   // ProcGen.cs: saved with the generator settings
            if (c is SpinBox sb) sb.ValueChanged += _ => CpAreaQueue();
            if (c is CheckBox cbx) cbx.Toggled += _ => CpAreaQueue();
            og.AddChild(c);
        }
        opt.AddChild(og);
        opt.AddChild(CpBlendRow());   // CustomPrefabsWindow.cs: Blend edge slider
        var acts = new HBoxContainer(); acts.AddThemeConstantOverride("separation", 6);
        var pv = new Button { Text = "Preview spots", TooltipText = "Find the spots on the open map with these settings and show them (on the map and here). Nothing is placed or changed." };
        pv.Pressed += () => { if (_heightRaw == null) { CpWinMsg("Open or create a map first."); return; } CpWinMsg(CpPlaceAll(out _, true)); };
        acts.AddChild(pv);
        var now = new Button { Text = "Place on the open map now", TooltipText = "Place the used custom prefabs on the open map now, without generating (one undo step)" };
        foreach (var st in new[] { "normal", "hover", "pressed", "focus", "disabled" }) GenAccent(now, st);   // GeneratorWindow.cs
        now.Pressed += async () =>
        {
            if (_heightRaw == null) { CpWinMsg("Open or create a map first."); return; }
            int mark = _undoTop; string r = null;
            await BusyRunSync("Placing custom prefabs", () => r = CpPlaceAll(out _));   // ProgressUI.cs
            UndoFold(mark, "custom prefabs"); CpWinMsg(r);
        };
        acts.AddChild(now);
        var clr = new Button { Text = "Clear spots", TooltipText = "Remove the spot markers (the placed prefabs stay)" };
        clr.Pressed += () => { _cpLast.Clear(); CpWinAfterRun(); };
        acts.AddChild(clr);
        opt.AddChild(acts);
        _cpWinMarkChk = new CheckBox { Text = "Show the spots on the map (rings, beams, names)", ButtonPressed = true, TooltipText = "Coloured rings with a beam and the name at every spot while this window is open" };
        _cpWinMarkChk.Toggled += _ => CpMarkersBuild();
        opt.AddChild(_cpWinMarkChk);
        _cpWinStatus = new Label { Text = _cpLastMsg, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(500, 0), MaxLinesVisible = 2, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, MouseFilter = Control.MouseFilterEnum.Pass };   // full text in the tooltip
        opt.AddChild(_cpWinStatus);
        right.AddChild(new HSeparator());
        right.AddChild(opt);
        _cpWin.AddChild(root);
        _uiLayer.AddChild(_cpWin);
        MakeFloating(_cpWin, CpWinTitle, 800, 0);
    }

    void CpWinMsg(string s) { if (_cpWinStatus != null && IsInstanceValid(_cpWinStatus)) { _cpWinStatus.Text = s ?? ""; _cpWinStatus.TooltipText = s ?? ""; } }

    void CpWinRefresh()
    {
        if (!CpWinShown) return;
        _cpWinStep?.SetPressedNoSignal(GenBool("cp.enabled"));
        CpWinFillLib(); CpWinFillChosen(); CpMarkersBuild(); CpAreaQueue();
    }

    void CpSetStepOn(bool on)
    {
        _genValues["cp.enabled"] = on ? "true" : "false"; SaveGenSettings();
        if (_cpWinStep != null && IsInstanceValid(_cpWinStep)) _cpWinStep.SetPressedNoSignal(on);
        GenUpdateGoText();   // GeneratorWindow.cs
    }

    // ---------------------------------------------------------------- the step row in the generator's step lists (ProcUi20 / ProcManager hooks)
    Control CpStepRow()
    {
        var row = new HBoxContainer();
        int n = CpRules().Count(CpUsed);
        _pmCustom = new CheckBox { Text = $"Custom Prefabs — place your custom prefabs ({n} chosen)", ButtonPressed = GenBool("cp.enabled"), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Rust Build step after the generator's steps: places the custom prefabs chosen in Tools ▸ Generation ▸ Custom Prefabs (procedural placement) in free spots. One undo step with the run." };
        _pmCustom.Toggled += on => CpSetStepOn(on);
        row.AddChild(_pmCustom);
        var b = new Button { Text = "Choose…", TooltipText = "Open the Custom Prefabs window: which custom prefabs, how many, where" };
        b.Pressed += ShowCustomPrefabsWindow;
        row.AddChild(b);
        return row;
    }

    // ---------------------------------------------------------------- library list (checkbox = in the chosen list)
    List<string> CpLibraryFiles()
    {
        try { if (System.IO.Directory.Exists(CustomPrefabDir)) return System.IO.Directory.GetFiles(CustomPrefabDir, "*.prefab").OrderBy(s => System.IO.Path.GetFileName(s), System.StringComparer.OrdinalIgnoreCase).ToList(); } catch { }
        return new List<string>();
    }

    void CpWinFillLib()
    {
        if (_cpWinLib == null || !IsInstanceValid(_cpWinLib)) return;
        foreach (var c in _cpWinLib.GetChildren()) { _cpWinLib.RemoveChild(c); c.QueueFree(); }
        var files = CpLibraryFiles();
        var chosen = new HashSet<string>(CpRules().Select(r => System.IO.Path.GetFullPath(r.File)), System.StringComparer.OrdinalIgnoreCase);
        string q = _cpWinSearch?.Text?.Trim() ?? "";
        int shown = 0;
        foreach (var f in files)
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(f);
            if (q.Length > 0 && !name.Contains(q, System.StringComparison.OrdinalIgnoreCase)) continue;
            string file = f;
            var cb = new CheckBox { Text = name, ButtonPressed = chosen.Contains(System.IO.Path.GetFullPath(f)), TooltipText = f, ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            cb.Toggled += on => { if (on) CpWinAdd(file); else CpWinRemoveFile(file); };
            _cpWinLib.AddChild(cb); shown++;
        }
        if (files.Count == 0) _cpWinLib.AddChild(new Label { Text = "The custom prefab library is empty: save a selection or an area as a custom prefab first (Prefab Library ▸ Custom Prefabs).", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(230, 0) });
        else if (shown == 0) _cpWinLib.AddChild(new Label { Text = "No custom prefab matches the search." });
    }

    void CpWinAdd(string file)
    {
        var all = CpRules();
        var r = _cpWinStash.TryGetValue(file, out var s) ? s : new CpRule { File = file, HeightOffset = CpHandOffset(file) };
        r.File = file; all.Add(r); CpSaveRules(all);
        _cpWinOpen.Add(file); _cpWinFocus = all.Count - 1;
        CpWinFillLib(); CpWinFillChosen(); CpPmStepText(); CpAreaQueue();
    }

    void CpWinRemoveFile(string file)
    {
        var all = CpRules(); string full = System.IO.Path.GetFullPath(file);
        for (int i = all.Count - 1; i >= 0; i--) if (string.Equals(System.IO.Path.GetFullPath(all[i].File), full, System.StringComparison.OrdinalIgnoreCase)) CpWinRemoveAt(all, i);
        CpSaveRules(all); CpWinFillLib(); CpWinFillChosen(); CpPmStepText(); CpMarkersBuild(); CpAreaQueue();
    }

    void CpWinRemoveAt(List<CpRule> all, int i)
    {
        _cpWinStash[all[i].File] = all[i]; _cpWinOpen.Remove(all[i].File);
        all.RemoveAt(i);
        _cpLast.RemoveAll(p => p.Rule == i);
        foreach (var p in _cpLast) if (p.Rule > i) p.Rule--;
        if (_cpWinFocus == i) _cpWinFocus = -1; else if (_cpWinFocus > i) _cpWinFocus--;
        _cpWinFlyNext.Clear();
    }

    void CpPmStepText()
    {
        int n = CpRules().Count(CpUsed);
        if (_pmCustom != null && IsInstanceValid(_pmCustom)) _pmCustom.Text = $"Custom Prefabs — place your custom prefabs ({n} chosen)";
    }

    // hand placement's remembered height offset for a file (EditGroupTransforms.cs)
    float CpHandOffset(string file)
    {
        string k = EditGroupTransformsKey(file);
        return k.Length > 0 && _editFixesOffsets != null && _editFixesOffsets.TryGetValue(k, out var v) ? (float)v.AsDouble() : 0f;
    }

    // ---------------------------------------------------------------- file facts (members, size, captured maps, stamps)
    sealed class CpInfoRec { public long Stamp; public int Members, Blocks; public float Extent; public bool[] Maps = new bool[5]; public int Monuments; public string Error; }
    readonly Dictionary<string, CpInfoRec> _cpwInfo = new(System.StringComparer.OrdinalIgnoreCase);
    CpInfoRec CpInfo(string file)
    {
        long stamp = 0; try { stamp = System.IO.File.GetLastWriteTimeUtc(file).Ticks; } catch { }
        if (_cpwInfo.TryGetValue(file, out var c) && c.Stamp == stamp) return c;
        c = new CpInfoRec { Stamp = stamp };
        if (!System.IO.File.Exists(file)) c.Error = "file missing";
        else
            try
            {
                var f = LoadCustomFile(file);
                var keepGrades = new Dictionary<PrefabData, int>(_customGrades);
                var members = CustomGroupMembers(f);   // CustomBlocks.cs (resets the armed prefab's grades: put them back)
                _customGrades.Clear(); foreach (var kv in keepGrades) _customGrades[kv.Key] = kv.Value;
                c.Members = members.Count; c.Blocks = members.Count - f.prefabs.Count;
                c.Extent = members.Count == 0 ? 0f : members.Max(m => m.position == null ? 0f : new Vector2(m.position.x, m.position.z).Length());
                if (_heightRaw != null) CustomPrefabCreateOwns(f);
                if (f.HasLayers) foreach (var L in f.terrLayers) { if (L.kind >= 0 && L.kind < 5) c.Maps[L.kind] = true; }
                else if (f.HasTerrain) { c.Maps[0] = true; c.Maps[1] = f.terrSplat?.Length > 0; c.Maps[2] = f.HasBiome; c.Maps[3] = f.HasAlpha; c.Maps[4] = f.HasTopo; }
                c.Monuments = f.prefabs.Count(m => (pool.TryGet(m.id) ?? "").Contains("/monument/", System.StringComparison.OrdinalIgnoreCase));
            }
            catch (System.Exception ex) { c.Error = ex.Message; }
        _cpwInfo[file] = c;
        return c;
    }

    static readonly Color[] CpPalette = { new(1f, 0.55f, 0.1f), new(0.95f, 0.3f, 0.95f), new(0.25f, 0.85f, 1f), new(1f, 0.95f, 0.25f), new(1f, 0.3f, 0.3f), new(0.55f, 0.55f, 1f), new(1f, 1f, 1f), new(1f, 0.7f, 0.75f) };
    static Color CpRuleColor(int i) => i < 0 ? Colors.White : CpPalette[i % CpPalette.Length];   // no greens: they vanish on grass

    // ---------------------------------------------------------------- chosen list
    void CpWinFillChosen()
    {
        if (_cpWinChosen == null || !IsInstanceValid(_cpWinChosen)) return;
        foreach (var c in _cpWinChosen.GetChildren()) { _cpWinChosen.RemoveChild(c); c.QueueFree(); }
        var rules = CpRules();
        if (_cpWinChosenHdr != null) _cpWinChosenHdr.Text = $"Chosen ({rules.Count(r => r.On)} used of {rules.Count}) — click a name for its settings";
        for (int k = 0; k < rules.Count; k++) _cpWinChosen.AddChild(CpWinEntry(k, rules[k]));
        if (rules.Count == 0) _cpWinChosen.AddChild(new Label { Text = "Nothing chosen yet: tick custom prefabs in the library on the left.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(480, 0) });
    }

    Control CpWinEntry(int idx, CpRule r)
    {
        void Save() { var all = CpRules(); if (idx < all.Count) { all[idx] = r; CpSaveRules(all); } CpAreaQueue(); }
        var info = CpInfo(r.File);
        bool open = _cpWinOpen.Contains(r.File);
        var box = new VBoxContainer { Name = "Entry" + idx };
        var head = new HBoxContainer(); head.AddThemeConstantOverride("separation", 4);
        var sw = new ColorRect { Color = CpRuleColor(idx), CustomMinimumSize = new Vector2(12, 12), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter, TooltipText = "Colour of its spots on the map" };
        head.AddChild(sw);
        var name = new Button { Name = "Name", Text = (open ? "▾ " : "▸ ") + System.IO.Path.GetFileNameWithoutExtension(r.File), Flat = true, Alignment = HorizontalAlignment.Left, ClipText = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = r.File + (info.Error != null ? "\n" + info.Error : "") + "\nClick to show / hide its settings" };
        if (info.Error != null) name.Modulate = new Color(1f, 0.5f, 0.5f);
        if (idx == _cpWinFocus) name.AddThemeColorOverride("font_color", new Color(1f, 0.92f, 0.6f));
        name.Pressed += () => { if (!_cpWinOpen.Remove(r.File)) _cpWinOpen.Add(r.File); _cpWinFocus = idx; CpWinFillChosen(); CpMarkersBuild(); CpAreaQueue(); };
        head.AddChild(name);
        var spots = _cpLast.Where(p => p.Rule == idx).ToList();
        head.AddChild(new Label { Text = (r.Fixed ? "fixed" : $"×{r.Count}{(r.PerIsland ? "/island" : "")}") + (spots.Count > 0 ? $" · {spots.Count} {(spots[0].Dry ? "spot" : "placed")}{(spots.Count == 1 || !spots[0].Dry ? "" : "s")}" : ""), Modulate = new Color(0.75f, 0.8f, 0.9f) });
        var use = new CheckBox { Text = "use", ButtonPressed = r.On, TooltipText = "Place this one (untick to keep it in the list but skip it)" };
        use.Toggled += b => { r.On = b; Save(); CpPmStepText(); };
        head.AddChild(use);
        var fly = new Button { Text = "Fly", Disabled = spots.Count == 0, TooltipText = spots.Count == 0 ? "No spots yet: press Preview spots" : "Fly the camera to its next spot" };
        fly.Pressed += () => { int k = _cpWinFlyNext.GetValueOrDefault(idx) % System.Math.Max(1, spots.Count); _cpWinFlyNext[idx] = k + 1; CpFlyTo(spots[k]); _cpWinFocus = idx; CpMarkersBuild(); CpAreaQueue(); };
        head.AddChild(fly);
        var del = new Button { Text = "✕", Flat = true, TooltipText = "Remove from the chosen list" };
        del.Pressed += () => { var all = CpRules(); if (idx < all.Count) CpWinRemoveAt(all, idx); CpSaveRules(all); CpWinFillLib(); CpWinFillChosen(); CpPmStepText(); CpMarkersBuild(); CpAreaQueue(); };
        head.AddChild(del);
        box.AddChild(head);
        if (open) box.AddChild(CpWinEntryBody(idx, r, info, spots, Save));
        return box;
    }

    Control CpWinEntryBody(int idx, CpRule r, CpInfoRec info, List<CpPlaced> spots, System.Action Save)
    {
        var body = new VBoxContainer { Name = "Body" };
        body.AddThemeConstantOverride("separation", 4);
        var sb = new StyleBoxFlat { BgColor = new Color(0.13f, 0.15f, 0.2f), ContentMarginLeft = 16, ContentMarginRight = 6, ContentMarginTop = 4, ContentMarginBottom = 6, BorderColor = CpRuleColor(idx), BorderWidthLeft = 3 };
        var panel = new PanelContainer(); panel.AddThemeStyleboxOverride("panel", sb);
        panel.AddChild(body);
        string facts = info.Error ?? $"{info.Members} prefab(s){(info.Blocks > 0 ? $" ({info.Blocks} building blocks)" : "")}, about {2 * (info.Extent + r.Padding):F0} m across"
            + (info.Maps.Any(b => b) ? ", captured maps: " + string.Join(", ", Enumerable.Range(0, 5).Where(k => info.Maps[k]).Select(k => CpMapNames[k])) : ", no captured terrain")
            + (info.Monuments > 0 ? $", {info.Monuments} monument(s) with own terrain" : "");
        body.AddChild(new Label { Text = facts, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0), Modulate = new Color(0.75f, 0.85f, 0.95f) });
        CpFixSection(body, idx, r, Save);   // CustomPrefabsFixedPosition.cs

        GridContainer Grid() { var g = new GridContainer { Columns = 4 }; g.AddThemeConstantOverride("h_separation", 6); return g; }
        void Head(string t) => body.AddChild(new Label { Text = t, Modulate = new Color(1f, 0.85f, 0.5f) });
        SpinBox Num(GridContainer g, string label, double v, double min, double max, double step, System.Action<double> set, string tip)
        {
            g.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
            var s = new SpinBox { Name = label, MinValue = min, MaxValue = max, Step = step, Value = v, AllowGreater = true, AllowLesser = true, CustomMinimumSize = new Vector2(90, 0), TooltipText = tip, SelectAllOnFocus = true };
            s.ValueChanged += x => { set(x); Save(); };
            g.AddChild(s); return s;
        }
        CheckBox Chk(Control parent, string text, bool v, System.Action<bool> set, string tip, bool disabled = false)
        {
            var c = new CheckBox { Text = text, ButtonPressed = v, TooltipText = tip, Disabled = disabled };
            c.Toggled += b => { set(b); Save(); };
            parent.AddChild(c); return c;
        }
        OptionButton Opt(GridContainer g, string label, string[] items, int v, System.Action<int> set, string tip)
        {
            g.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
            var o = new OptionButton { TooltipText = tip, FitToLongestItem = false }; foreach (var n in items) o.AddItem(n); o.Select(System.Math.Clamp(v, 0, items.Length - 1));
            o.ItemSelected += i => { set((int)i); Save(); };
            g.AddChild(o); return o;
        }

        Head("How many");
        var g1 = Grid();
        Num(g1, "Count", r.Count, 0, 1000, 1, x => r.Count = (int)x, "Copies to place (in total, or on every island with Per island)");
        g1.AddChild(new Label { Text = "Per island" });
        Chk(g1, "", r.PerIsland, b => r.PerIsland = b, "Multi Island: Count copies on every island (else Count in total, dealt out by island area)");
        Num(g1, "Spacing (m)", r.Spacing, 0, 10000, 5, x => r.Spacing = (float)x, "Minimum distance between copies of this custom prefab");
        Num(g1, "Clearance (m)", r.Clearance, 0, 1000, 1, x => r.Clearance = (float)x, "Extra free space to other prefabs, paths and other custom prefabs");
        Num(g1, "Footprint padding (m)", r.Padding, 0, 500, 1, x => r.Padding = (float)x, "Added to the custom prefab's own size (its members' extent)");
        body.AddChild(g1);

        Head("Where");
        var g2 = Grid();
        Num(g2, "Min height (m)", r.MinH, -500, 500, 1, x => r.MinH = (float)x, "Lowest ground the spot may have");
        Num(g2, "Max height (m)", r.MaxH, -500, 500, 1, x => r.MaxH = (float)x, "Highest ground the spot may have");
        Num(g2, "Max slope (°)", r.MaxSlope, 0, 90, 1, x => r.MaxSlope = (float)x, "Steepest ground under the footprint");
        g2.AddChild(new Label { Text = "Allow in water" });
        Chk(g2, "", r.AllowWater, b => r.AllowWater = b, "May stand in water (ocean, rivers, lakes, ground below 0.5 m)");
        body.AddChild(g2);
        var bio = new HFlowContainer();
        bio.AddChild(new Label { Text = "Biomes (none = any):" });
        for (int b = 0; b < 5; b++) { int bit = 1 << b; Chk(bio, BiomeLayerNames[b], (r.Biomes & bit) != 0, t => r.Biomes = t ? r.Biomes | bit : r.Biomes & ~bit, "Only on " + BiomeLayerNames[b].ToLowerInvariant() + " ground (with the other ticked biomes)"); }
        body.AddChild(bio);
        var topo = new HBoxContainer();
        topo.AddChild(CpTopoMenu($"Topology required ({CpTopoCount(r.TopoAny, "any")}) ▾", () => r.TopoAny, v => { r.TopoAny = v; Save(); }, "Spot centre must have one of these topology layers. Nothing ticked = anywhere"));
        topo.AddChild(CpTopoMenu($"Topology excluded ({CpTopoCount(r.TopoNot, "none")}) ▾", () => r.TopoNot, v => { r.TopoNot = v; Save(); }, "No point of the footprint may have one of these topology layers"));
        body.AddChild(topo);

        Head("Turn and height");
        var g3 = Grid();
        Opt(g3, "Rotation", CpRotNames, r.Rotation, i => r.Rotation = i, "Random yaw, a fixed yaw, or random 90° steps");
        Num(g3, "Yaw (°)", r.Yaw, -360, 360, 1, x => r.Yaw = (float)x, "Yaw for Rotation = Fixed yaw");
        Num(g3, "Height offset (m)", r.HeightOffset, -200, 200, 0.05, x => r.HeightOffset = (float)x, "Raise (+) or lower (−) the prefabs from the ground, like the Place Custom Prefab window's Height offset (taken from there when added). The terrain is not shifted.");
        body.AddChild(g3);

        Head("Terrain maps");
        var g4 = Grid();
        Opt(g4, "Under it", CpTerrainNames, r.Terrain, i => { r.Terrain = i; Save(); CpWinFillChosen(); }, "Leave the ground, flatten it under the footprint, or stamp the custom prefab's own captured maps (flatten when it has none)");
        body.AddChild(g4);
        if (r.Terrain == 2)
        {
            bool any = info.Maps.Any(b => b);
            body.AddChild(new Label { Text = any ? "Stamp these captured maps, like placing it by hand:" : "This custom prefab has no captured terrain: the ground is flattened instead.", Modulate = new Color(0.8f, 0.85f, 0.9f) });
            var maps = new HFlowContainer();
            System.Action<bool>[] set = { v => r.MapHeight = v, v => r.MapSplat = v, v => r.MapBiome = v, v => r.MapAlpha = v, v => r.MapTopo = v };
            bool[] cur = { r.MapHeight, r.MapSplat, r.MapBiome, r.MapAlpha, r.MapTopo };
            for (int k = 0; k < 5; k++) Chk(maps, CpMapNames[k] + (info.Maps[k] ? "" : " (none)"), cur[k], set[k], info.Maps[k] ? $"Stamp the captured {CpMapNames[k].ToLowerInvariant()} map" : "This custom prefab did not capture it", !info.Maps[k]);
            body.AddChild(maps);
            var g5 = Grid();
            Opt(g5, "Height blend", new[] { "Replace", "Raise only", "Lower only" }, r.HeightMode, i => r.HeightMode = i, "Replace the ground with the captured height, or only raise / only lower it");
            Opt(g5, "Topology", new[] { "Replace", "Add" }, r.TopoMode, i => r.TopoMode = i, "Replace the topology, or add the captured layers to what is there");
            var useOwn = Chk(g5, "File's edge falloff", r.Falloff < 0f, b => { r.Falloff = b ? -1f : 8f; Save(); CpWinFillChosen(); }, "Blend the edges over the width saved with the custom prefab");
            g5.AddChild(new Control());
            if (r.Falloff >= 0f) Num(g5, "Edge falloff (m)", r.Falloff, 0, 200, 0.5, x => r.Falloff = (float)x, "Width of the blend at the edge of the captured area (0 = hard edge)");
            body.AddChild(g5);
        }
        var st = new HFlowContainer();
        st.AddChild(new Label { Text = "Prefabs' own terrain (monuments):", TooltipText = "Run the terrain stamps that prefabs in it carry themselves (monuments: height, textures, biome, alpha, topology, water), like Apply Prefab Terrain" });
        foreach (var (n, m) in PftLayerButtons)
        {
            if (m == PftAll) continue;
            int mask = m;
            Chk(st, n, (r.MemberStamps & mask) != 0, b => r.MemberStamps = b ? r.MemberStamps | mask : r.MemberStamps & ~mask, $"Apply the {n.ToLowerInvariant()} part of its prefabs' own terrain stamps (only prefabs that carry one, e.g. monuments{(info.Monuments == 0 ? " — this custom prefab has none" : "")})");
        }
        body.AddChild(st);

        // spots
        var sp = new HFlowContainer { Name = "Spots" };
        sp.AddThemeConstantOverride("h_separation", 3);
        sp.AddChild(new Label { Text = spots.Count == 0 ? "Spots: none yet (Preview spots)" : spots[0].Dry ? "Preview spots:" : "Placed at:" });
        for (int k = 0; k < spots.Count; k++)
        {
            var p = spots[k];
            var b = new Button { Text = $"{k + 1}", TooltipText = $"Fly to spot {k + 1}: ({p.X:F0}, {-p.Z:F0}){(p.Island >= 0 ? $", island {p.Island}" : "")}, yaw {p.Yaw:F0}°" };
            b.Pressed += () => { CpFlyTo(p); _cpWinFocus = idx; CpMarkersBuild(); CpAreaQueue(); };
            sp.AddChild(b);
        }
        body.AddChild(sp);
        return panel;
    }

    static readonly string[] CpMapNames = { "Height", "Splat", "Biome", "Alpha", "Topology" };
    static string CpTopoCount(int mask, string zero) { int n = System.Numerics.BitOperations.PopCount((uint)mask); return n == 0 ? zero : n.ToString(); }

    void CpFlyTo(CpPlaced p) => FocusEntity(new Vector3(p.X, HeightAt(p.X, p.Z), p.Z), Mathf.Max(p.Radius, 15f));

    // ---------------------------------------------------------------- after a run (CpPlaceAll)
    void CpWinAfterRun()
    {
        _cpLastMap = _heightRaw; _cpWinFlyNext.Clear();
        if (!CpWinShown) return;
        CpWinMsg(_cpLastMsg);
        CpWinFillChosen(); CpMarkersBuild(); CpAreaQueue();
    }

    List<CpPlaced> CpSpotsShown() => _heightRaw != null && ReferenceEquals(_heightRaw, _cpLastMap) ? _cpLast : new List<CpPlaced>();

    // ---------------------------------------------------------------- 3D markers: ring on the ground, beam, name
    void CpMarkersClear()
    {
        if (_cpMarkRoot != null && IsInstanceValid(_cpMarkRoot)) _cpMarkRoot.QueueFree();
        _cpMarkRoot = null; _cpMarkMesh = null;
    }

    void CpMarkersBuild()
    {
        CpMarkersClear();
        var spots = CpSpotsShown();
        if (!CpWinShown || _cpWinMarkChk?.ButtonPressed == false || spots.Count == 0 || _heightRaw == null) return;
        _cpMarkRoot = new Node3D { Name = "CustomPrefabSpots" };
        AddChild(_cpMarkRoot);
        var im = new ImmediateMesh();
        im.SurfaceBegin(Mesh.PrimitiveType.Triangles);
        var rules = CpRules();
        foreach (var p in spots)
        {
            bool hi = _cpWinFocus < 0 || p.Rule == _cpWinFocus;
            var col = CpRuleColor(p.Rule); col.A = hi ? 0.9f : 0.35f;
            float w = Mathf.Clamp(p.Radius * 0.05f, 0.4f, 3f);
            const int N = 48;
            for (int i = 0; i < N; i++)
            {
                float a0 = i * Mathf.Tau / N, a1 = (i + 1) * Mathf.Tau / N;
                Vector3 P(float a, float r) { float x = p.X + Mathf.Cos(a) * r, z = p.Z + Mathf.Sin(a) * r; return new Vector3(x, SampleTerrain(x, z) + 0.6f, z); }
                var o0 = P(a0, p.Radius + w); var o1 = P(a1, p.Radius + w); var i0 = P(a0, p.Radius - w); var i1 = P(a1, p.Radius - w);
                im.SurfaceSetColor(col); im.SurfaceAddVertex(o0); im.SurfaceAddVertex(o1); im.SurfaceAddVertex(i1);
                im.SurfaceAddVertex(o0); im.SurfaceAddVertex(i1); im.SurfaceAddVertex(i0);
            }
            CpBlendRing(im, p, col, rules);   // CustomPrefabsWindow.cs: outer ring at the blend distance
            // beam: two crossed quads fading upwards
            float g = SampleTerrain(p.X, p.Z), bw = Mathf.Clamp(p.Radius * 0.02f, 0.3f, 1.2f), bh = hi ? 120f : 50f;
            var top = col; top.A = 0f;
            foreach (var d in new[] { new Vector3(bw, 0, 0), new Vector3(0, 0, bw) })
            {
                var b0 = new Vector3(p.X, g, p.Z) - d; var b1 = new Vector3(p.X, g, p.Z) + d;
                var t0 = b0 + Vector3.Up * bh; var t1 = b1 + Vector3.Up * bh;
                im.SurfaceSetColor(col); im.SurfaceAddVertex(b0); im.SurfaceAddVertex(b1);
                im.SurfaceSetColor(top); im.SurfaceAddVertex(t1);
                im.SurfaceSetColor(col); im.SurfaceAddVertex(b0);
                im.SurfaceSetColor(top); im.SurfaceAddVertex(t1); im.SurfaceAddVertex(t0);
            }
            if (hi)
            {
                string nm = p.Rule >= 0 && p.Rule < rules.Count ? System.IO.Path.GetFileNameWithoutExtension(rules[p.Rule].File) : System.IO.Path.GetFileNameWithoutExtension(p.File);
                int k = spots.Where(s => s.Rule == p.Rule).ToList().IndexOf(p) + 1;
                var lbl = new Label3D { Text = $"{nm} #{k}", Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = true, FixedSize = true, PixelSize = 0.0011f, FontSize = 30, OutlineSize = 8,
                    Modulate = new Color(col.R, col.G, col.B, 1f), OutlineModulate = new Color(0, 0, 0, 0.85f), RenderPriority = 12, OutlineRenderPriority = 11, Position = new Vector3(p.X, g + Mathf.Max(8f, p.Radius * 0.6f), p.Z) };
                _cpMarkRoot.AddChild(lbl);
            }
        }
        im.SurfaceEnd();
        var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 10 };
        _cpMarkMesh = new MeshInstance3D { Name = "Rings", Mesh = im, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _cpMarkRoot.AddChild(_cpMarkMesh);
    }

    // ---------------------------------------------------------------- overview map: minimap + allowed area of the open entry + dots
    void CpAreaQueue()
    {
        if (!CpWinShown) return;
        int v = ++_cpWinVer;
        GetTree().CreateTimer(0.25).Timeout += () => { if (v == _cpWinVer && CpWinShown) { CpAreaBuild(); _cpWinMap?.QueueRedraw(); } };
        _cpWinMap?.QueueRedraw();
    }

    /// <summary>Allowed ground of entry <paramref name="ri"/> on a 128² grid: 2 = fits, 1 = fits but blocked, 0 = no. Also the overview texture.</summary>
    byte[] CpAreaBuild(int ri = -2)
    {
        if (ri == -2) ri = _cpWinFocus;
        _cpAreaTex = null; _cpAreaRule = -1; _cpAreaNote = "";
        var rules = CpRules();
        if (_heightRaw == null || ri < 0 || ri >= rules.Count) return null;
        var rule = rules[ri]; var info = CpInfo(rule.File);
        if (info.Error != null || info.Members == 0) return null;
        const int R = 128;
        float half = _heightSize * 0.5f, cell = _heightSize / (float)R, rad = info.Extent + rule.Padding;
        float slopeTan = Mathf.Tan(Mathf.DegToRad(Mathf.Clamp(rule.MaxSlope, 0f, 89.9f)));
        var obs = CpBuildObstacles();
        var res = new byte[R * R];
        var img = Image.CreateEmpty(R, R, false, Image.Format.Rgba8);
        int fit = 0, blocked = 0;
        for (int i = 0; i < R; i++)
            for (int j = 0; j < R; j++)
            {
                float x = -half + (j + 0.5f) * cell, z = -half + (i + 0.5f) * cell;
                if (Mathf.Abs(x) > half - rad - 10f || Mathf.Abs(z) > half - rad - 10f || !CpSpotOk(rule, x, z, rad, slopeTan, out _)) continue;
                bool b = obs.Blocked(x, z, rad + rule.Clearance);
                res[i * R + j] = (byte)(b ? 1 : 2);
                if (b) blocked++; else fit++;
                img.SetPixel(j, i, b ? new Color(1f, 0.45f, 0.1f, 0.5f) : new Color(0.15f, 1f, 0.35f, 0.32f));
            }
        _cpAreaTex = ImageTexture.CreateFromImage(img); _cpAreaRule = ri; _cpAreaVer++;
        _cpAreaNote = $"{System.IO.Path.GetFileNameWithoutExtension(rule.File)}: {fit * 100f / (R * R):F1}% of the map fits, {blocked * 100f / (R * R):F1}% fits but is taken";
        return res;
    }

    Rect2 CpMapRect()
    {
        var s = _cpWinMap.Size; float d = Mathf.Min(s.X, s.Y);
        return new Rect2((s.X - d) * 0.5f, 0, d, d);
    }

    void CpWinDrawMap()
    {
        var c = _cpWinMap; var rc = CpMapRect();
        c.DrawRect(rc, new Color(0.08f, 0.09f, 0.12f));
        if (_heightRaw == null || _heightSize <= 0) { c.DrawString(ThemeDB.FallbackFont, rc.Position + new Vector2(8, 20), "No map open"); return; }
        if (_minimapTex != null) c.DrawTextureRect(_minimapTex, rc, false);
        if (_cpAreaTex != null && _cpAreaRule == _cpWinFocus) c.DrawTextureRect(_cpAreaTex, rc, false);
        KoDrawOnCpMap(c, rc);   // FixedAreas.cs
        float half = _heightSize * 0.5f;
        foreach (var p in CpSpotsShown())
        {
            var q = rc.Position + new Vector2((p.X + half) / _heightSize, (p.Z + half) / _heightSize) * rc.Size.X;
            bool hi = _cpWinFocus < 0 || p.Rule == _cpWinFocus;
            float r = Mathf.Max(hi ? 4.5f : 2.5f, p.Radius / _heightSize * rc.Size.X * (hi ? 1f : 0.6f));
            var col = CpRuleColor(p.Rule);
            c.DrawCircle(q, r + 1.5f, new Color(0, 0, 0, hi ? 1f : 0.6f));
            c.DrawCircle(q, r, col);
        }
        // camera
        if (_cam != null)
        {
            var cp = _cam.GlobalPosition;
            var q = rc.Position + new Vector2((cp.X + half) / _heightSize, (cp.Z + half) / _heightSize) * rc.Size.X;
            if (rc.HasPoint(q)) { c.DrawCircle(q, 3f, Colors.White); var f = -_cam.GlobalTransform.Basis.Z; c.DrawLine(q, q + new Vector2(f.X, f.Z).Normalized() * 10f, Colors.White, 1.5f); }
        }
        if (_cpAreaNote.Length > 0 && _cpAreaRule == _cpWinFocus) c.TooltipText = _cpAreaNote + "\nClick a dot (or anywhere) to fly there.";
    }

    void CpWinMapInput(InputEvent ev)
    {
        if (ev is not InputEventMouseButton mb || !mb.Pressed || mb.ButtonIndex != MouseButton.Left || _heightRaw == null) return;
        var rc = CpMapRect(); if (!rc.HasPoint(mb.Position)) return;
        float half = _heightSize * 0.5f;
        var w = (mb.Position - rc.Position) / rc.Size.X * _heightSize - new Vector2(half, half);
        if (CpFixPicked(w.X, w.Y, null)) { _cpWinMap.AcceptEvent(); return; }   // CustomPrefabsFixedPosition.cs
        CpPlaced best = null; float bd = float.MaxValue;
        foreach (var p in CpSpotsShown()) { float d = new Vector2(p.X, p.Z).DistanceTo(w); if (d < bd) { bd = d; best = p; } }
        if (best != null && bd < Mathf.Max(best.Radius, 10f / rc.Size.X * _heightSize))
        {
            CpFlyTo(best); _cpWinFocus = best.Rule;
            if (best.Rule >= 0 && best.Rule < CpRules().Count) _cpWinOpen.Add(CpRules()[best.Rule].File);
            CpWinFillChosen(); CpMarkersBuild(); CpAreaQueue();
        }
        else FocusEntity(new Vector3(w.X, HeightAt(w.X, w.Y), w.Y), 60f);
        _cpWinMap.AcceptEvent();
        _cpWinMap.QueueRedraw();
    }




}
