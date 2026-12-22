using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// UI polish:
//  • every floating panel gets MakeFloating's title bar (drag + ✕); positions persist in prefs [winpos]
//  • pointer readout at the bottom (no "N" prefix); grid address next to the compass; toolbar moved into the top row
//  • double-click in lists (hierarchy / prefab library / entities / buried-floating) → select + fly to it
//  • the inspector ✕ deselects; the inspector component tree pages instead of "… (N more nodes)"
//  • New Map size = slider 300–8000 + number box; Tools ▸ Map Size… re-lays the terrain to a typed size
public partial class Main
{
    // ================= floating windows =================
    static readonly Dictionary<string, string> FloatTitles = new()
    {
        ["DataIO"] = "Terrain Data", ["MergePanel"] = "Merge Map", ["NewMapPanel"] = "New Map", ["GoToPanel"] = "Go To Coordinate",
        ["AutoTexPanel"] = "Auto-Texture Terrain", ["StatsPanel"] = "Map Statistics", ["TextPanel"] = "Generate Text Prefab",
        ["ReplacePanel"] = "Replace Prefabs", ["Entities"] = "Entities", ["TimeWeather"] = "Time / Weather",
    };
    // Not windows: the minimap HUD (fixed bottom-right, View ▸ Show Mini Map) and the click-pick popup.
    static readonly HashSet<string> FloatSkip = new() { "MinimapPanel", "PickList" };
    int _floatScanCount = -1;
    Dictionary<string, Vector2> _winPos;
    readonly List<PanelContainer> _floatPanels = new();

    static string HumanizeName(string n)
    {
        n = n.Replace("Panel", "");
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < n.Length; i++)
        {
            if (i > 0 && char.IsUpper(n[i]) && char.IsLower(n[i - 1])) sb.Append(' ');
            sb.Append(n[i]);
        }
        return sb.Length > 0 ? sb.ToString() : "Window";
    }

    // Panels built without MakeFloating (DataIO, Merge, New Map, Go To, Stats, …) are wrapped the first frame after
    // they appear on the UI layer, so they get the same title bar / drag / ✕ as every other window.
    void ScanFloatingPanels()
    {
        if (_uiLayer == null || _uiLayer.GetChildCount() == _floatScanCount) return;
        _floatScanCount = _uiLayer.GetChildCount();
        foreach (var c in _uiLayer.GetChildren())
        {
            if (c is not PanelContainer pc || FloatSkip.Contains(pc.Name) || pc.GetNodeOrNull("FloatRoot") != null) continue;
            string title = FloatTitles.TryGetValue(pc.Name, out var t) ? t : HumanizeName(pc.Name);
            int w = (int)Mathf.Max(pc.CustomMinimumSize.X, pc.Size.X);
            MakeFloating(pc, title, w, 0);
            GD.Print($"[float] wrapped '{pc.Name}' as '{title}'");
        }
        _floatScanCount = _uiLayer.GetChildCount();
    }

    void LoadWinPos()
    {
        if (_winPos != null) return;
        _winPos = new();
        var cf = new ConfigFile();
        if (cf.Load(PrefsPath) != Error.Ok || !cf.HasSection("winpos")) return;
        foreach (var k in cf.GetSectionKeys("winpos"))
        {
            var v = cf.GetValue("winpos", k);
            if (v.VariantType == Variant.Type.Vector2) _winPos[k] = v.AsVector2();
        }
        UiFitLoadWinPos();   // UiFitScreen.cs: saved on another canvas
    }

    void SavePrefsUiPolish(ConfigFile cf)
    {
        LoadWinPos();
        foreach (var p in _floatPanels) if (GodotObject.IsInstanceValid(p) && !_torn.ContainsKey(p)) _winPos[p.Name] = p.Position;
        foreach (var kv in _winPos) cf.SetValue("winpos", kv.Key, kv.Value);
        SaveTornWindows(cf);   // TornWindows.cs: [wintorn]
        SaveWinSizes(cf);   // WindowResize.cs: [winsize]
        SaveWinRolls(cf);   // WindowRollup.cs: [winroll]
    }

    Vector2 ClampWinPos(Control panel, Vector2 p)
    {
        if (panel is PanelContainer tp && _torn.ContainsKey(tp)) return p;   // TornWindows.cs: in its own OS window
        var vs = GetViewport().GetVisibleRect().Size;
        float top = Mathf.Max(32f, (_topBarBg?.Size.Y ?? 0f) + 2f);   // below the top bar (TopBar.cs; two rows on narrow windows)
        return new Vector2(Mathf.Clamp(p.X, 0f, Mathf.Max(0f, vs.X - panel.Size.X)), Mathf.Clamp(p.Y, top, Mathf.Max(top, vs.Y - panel.Size.Y)));
    }

    // Called at the end of MakeFloating: restore the remembered position + panel-specific ✕ behaviour.
    void OnFloatingMade(PanelContainer panel, Button close)
    {
        WindowNamesNamePanel(panel);   // WindowNames.cs: no auto names (@PanelContainer@…)
        LoadWinPos();
        _winDefault.TryAdd(panel.Name, panel.Position);   // View ▸ Windows ▸ Reset Window Positions (Settings.cs)
        StyleToolWindow(panel);
        if (!_floatPanels.Contains(panel)) _floatPanels.Add(panel);
        AddWindowGrips(panel);   // WindowResize.cs: corner / edge resizing
        WinTitleAttach(panel);   // WindowShrinkReset.cs: title clips (windows shrink further)
        if (_winPos.TryGetValue(panel.Name, out var pos))
            Callable.From(() => { if (GodotObject.IsInstanceValid(panel)) panel.Position = ClampWinPos(panel, pos); }).CallDeferred();
        if (panel == _insp || panel.Name == "Inspector")
            close.Pressed += () => { ClearSelection(); DeselectPath(); };   // the inspector follows the selection, so ✕ = deselect
        else if (panel.Name == "BrushPanel")
            close.Pressed += () => { if (_brushMode) ToggleBrushMode(); };
        close.FocusMode = Control.FocusModeEnum.None;
        TornRestore(panel);   // TornWindows.cs: back onto the monitor it was on
        RollAttach(panel, close);   // WindowRollup.cs: "–" roll-up button on windows whose ✕ ends a mode
        HowToAttach(panel, close);   // HowTo.cs: "?" opens the window's how-to
    }

    void OnFloatDragEnd(PanelContainer panel)
    {
        panel.Position = ClampWinPos(panel, panel.Position);
        RollSnap(panel);   // WindowRollup.cs
        LoadWinPos();
        _winPos[panel.Name] = panel.Position;
        SavePrefs();
    }

    // ================= top bar / pointer readout =================
    Label _gridLabel;
    Vector2? _dbgMouse = null;   // eval/testing: pretend the pointer is here (the bridge cannot move the OS cursor)

    void SetPointerReadout(string coord, string grid)
    {
        grid = CamGridCell();   // TopNavigation.cs: the camera's cell, not the pointer's
        if (_coordLabel != null && _coordLabel.Text != coord) _coordLabel.Text = coord;
        if (_gridLabel == null && _compass != null)
        {
            _gridLabel = new Label { Name = "GridAddress", TooltipText = "Map grid cell under the pointer (camera position when the pointer is off the map)" };
            _gridLabel.AddThemeFontSizeOverride("font_size", 16);
            _gridLabel.AddThemeColorOverride("font_color", new Color(1f, 0.92f, 0.6f));
            _gridLabel.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.85f));
            _gridLabel.AddThemeConstantOverride("outline_size", 4);
            _compass.GetParent().AddChild(_gridLabel);
            NavHookLabels();   // TopNavigation.cs
        }
        if (_gridLabel != null)
        {
            string g = string.IsNullOrEmpty(grid) ? (_topBarBg != null ? "Grid  –" : "") : "Grid " + grid;   // TopBar.cs: always shown
            if (_gridLabel.Text != g) _gridLabel.Text = g;
        }
    }

    void LayoutUiPolish()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        if (_coordLabel != null)
        {
            if (_coordLabel.GetThemeStylebox("normal") is not StyleBoxFlat || !_coordLabel.HasThemeStyleboxOverride("normal"))
                _coordLabel.AddThemeStyleboxOverride("normal", new StyleBoxFlat { BgColor = new Color(0.06f, 0.07f, 0.09f, 0.55f), ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 1, ContentMarginBottom = 1, CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3 });
            _coordLabel.Visible = _coordLabel.Text.Length > 0;
            var sz = _coordLabel.GetCombinedMinimumSize();
            _coordLabel.CustomMinimumSize = Vector2.Zero;
            _coordLabel.Size = sz;
            float y = (_hud != null && _hud.Visible) ? _hud.Position.Y - sz.Y - 4f : vs.Y - sz.Y - 6f;
            _coordLabel.Position = new Vector2(Mathf.Round((vs.X - sz.X) * 0.5f), Mathf.Round(y));
        }
        if (_gizmo != null)
        {
            // UpdateGizmo assumes the browser sits at vs.X-340; windows now move/grow, so dodge its real rect instead
            float gy = Mathf.Max(30f, (_topBarBg?.Size.Y ?? 0f) + 4f);   // TopBar.cs: under the bar
            var g = new Rect2(vs.X - GizmoSize - 12, gy, GizmoSize, GizmoSize);
            if (_browser != null && _browser.Visible && _browser.GetRect().Intersects(g)) g.Position = new Vector2(_browser.Position.X - GizmoSize - 10, gy);
            if (_gizmo.Position != g.Position) _gizmo.Position = new Vector2(Mathf.Max(8, g.Position.X), gy);
        }
        if (_gridLabel != null)
        {
            _gridLabel.Visible = _gridLabel.Text.Length > 0;
            float right = _fsBtn != null && _fsBtn.Visible ? _fsBtn.Position.X : (_compass != null && _compass.Visible ? _compass.Position.X : vs.X - 8f);
            if (_topBarBg == null) _gridLabel.Position = new Vector2(right - _gridLabel.GetCombinedMinimumSize().X - 8f, TopBarY(_gridLabel));
        }
        TopBarLayout();   // TopBar.cs: the strip, the pills, menus | tools | gizmo centred
    }

    // Toolbar (Sockets … Global) lives in the top row between the menus and the grid/compass now that the pointer
    // readout moved to the bottom; falls back to a second row when the window is too narrow.
    Vector2 ToolbarPos(float mw)
    {
        var vs = GetViewport().GetVisibleRect().Size;
        float left = (_menuBar != null ? _menuBar.GetCombinedMinimumSize().X : 320f) + 12f;
        float right = vs.X - 8f;
        if (_gridLabel != null && _gridLabel.Visible) right = _gridLabel.Position.X - 12f;
        else if (_fsBtn != null && _fsBtn.Visible) right = _fsBtn.Position.X - 12f;
        else if (_compass != null && _compass.Visible) right = _compass.Position.X - 12f;
        if (right - left >= mw)
            return new Vector2(Mathf.Round(Mathf.Clamp((vs.X - mw) * 0.5f, left, right - mw)), 2);
        return new Vector2(Mathf.Max(8, (vs.X - mw) * 0.5f), 36);
    }

    // Keep every open window inside the viewport and below the menu row (a panel whose content grew past the right
    // edge hid its ✕; the inspector restored at a remembered y ran off the bottom).
    void KeepPanelsOnScreen()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        foreach (var p in _floatPanels)
        {
            if (!GodotObject.IsInstanceValid(p) || !p.Visible) continue;
            var pos = ClampWinPos(p, p.Position);
            if (pos != p.Position) p.Position = pos;
        }
    }

    void UiFloatingPanelsTick()
    {
        ScanFloatingPanels(); PtkSub("ui.ScanFloating");
        PlaceNewlyOpenedWindows(); PtkSub("ui.PlaceNew");   // Settings.cs
        KeepPanelsOnScreen(); PtkSub("ui.KeepOnScreen");
        HookListDoubleClicks(); PtkSub("ui.Hook");
        LayoutUiPolish(); PtkSub("ui.Layout");
        UiThemeAndWindowsTick(); PtkSub("ui.UiFix");   // UiThemeAndWindows.cs
    }

    // ================= double-click in lists → go to it =================
    bool _dcHier, _dcTree, _dcEnt, _dcFit;
    readonly Dictionary<string, int> _goCycle = new();

    void HookListDoubleClicks()
    {
        if (!_dcHier && _hierList != null)
        {
            _dcHier = true;
            // deferred: the list re-emits ItemSelected (select-all-of-type) on the second press, after ItemActivated
            _hierList.ItemActivated += i =>
            {
                int ix = (int)i;
                if (ix >= 0 && ix < _hierFiltered.Count) { string p = _hierFiltered[ix]; Callable.From(() => GoToPrefabInstance(p)).CallDeferred(); }
            };
        }
        if (!_dcTree && _tree != null)
        {
            _dcTree = true;
            _tree.ItemActivated += () =>
            {
                var md = _tree.GetSelected()?.GetMetadata(0);
                if (md == null || md.Value.VariantType == Variant.Type.Nil) return;
                string p = md.Value.AsString();
                if (p.StartsWith("custom:")) return;
                if (GoToPrefabInstance(p)) { CancelPlace(); _customMode = false; }
                else if (_status != null) _status.Text = $"no {System.IO.Path.GetFileName(p)} placed on this map";
            };
        }
        if (!_dcEnt && _entitiesList != null)
        {
            _dcEnt = true;
            _entitiesList.AllowReselect = true;   // clicking the same row again re-focuses it
            _entitiesList.ItemActivated += i => { int ix = (int)i; if (ix >= 0 && ix < _entitiesFiltered.Count) { var (cat, sub) = _entitiesFiltered[ix]; OnEntityPicked(cat, sub); } };
        }
        if (!_dcFit && _fitList != null)
        {
            _dcFit = true;
            _fitList.AllowReselect = true;
            _fitList.ItemActivated += i => { if (i >= 0 && i < _fitFound.Count && InstAlive(_fitFound[(int)i])) { Select(_fitFound[(int)i]); FocusSelected(); } };
        }
    }

    // Select ONE placed instance of a prefab path and fly to it; repeated calls cycle through the instances.
    bool GoToPrefabInstance(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var list = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && string.Equals(PathOf(i), path, StringComparison.OrdinalIgnoreCase)).ToList();
        if (list.Count == 0) return false;
        int k = _goCycle.TryGetValue(path, out var c) ? (c + 1) % list.Count : 0;
        _goCycle[path] = k;
        Select(list[k]);
        FocusSelected();
        GD.Print($"[goto] {System.IO.Path.GetFileName(path)} {k + 1}/{list.Count}");
        return true;
    }

    // ================= inspector component tree paging =================
    string _compPath; int _compLineCap = 16, _compGoCap = 24, _compHidden; bool _compGoCapHit;
    Button _compMoreBtn;

    void CompPagingBegin(string path)
    {
        if (path != _compPath) { _compPath = path; _compLineCap = 16; _compGoCap = 24; }
        _compGoCapHit = false; _compHidden = 0;
    }

    string CapComponentLines(string text)
    {
        var lines = text.Split('\n');
        _compHidden = Mathf.Max(0, lines.Length - _compLineCap);
        SyncCompMoreBtn();
        return _compHidden > 0 ? string.Join("\n", lines.Take(_compLineCap)) : text;
    }

    void BuildInspCompMore(VBoxContainer vb)
    {
        _compMoreBtn = new Button { Text = "", Flat = true, Visible = false, Alignment = HorizontalAlignment.Left, FocusMode = Control.FocusModeEnum.None, TooltipText = "Show more of the prefab's node tree" };
        _compMoreBtn.AddThemeColorOverride("font_color", new Color(0.55f, 0.75f, 1f));
        _compMoreBtn.Pressed += () =>
        {
            _compLineCap += 40; _compGoCap += 40;
            if (_selected != null) _inspComponents = BuildComponentSummary(PathOf(_selected));
        };
        vb.AddChild(_compMoreBtn);
    }

    void SyncCompMoreBtn()
    {
        if (_compMoreBtn == null) return;
        bool more = _compHidden > 0 || _compGoCapHit;
        _compMoreBtn.Visible = more;
        _compMoreBtn.Text = _compHidden > 0 ? $"… ({_compHidden} more nodes) — click to show {Mathf.Min(40, _compHidden)} more" : "… (more nodes) — click to show more";
    }

    // ================= map size picker (New Map) =================
    Func<int> _nmSizeGet, _startSizeGet;

    Control MakeMapSizePicker(int initial, out Func<int> get, float sliderWidth = 150f)
    {
        var vb = new VBoxContainer();
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        var slider = new HSlider { MinValue = 300, MaxValue = MapSizeMax, Step = MapSizeUnlocked ? 100 : 50, Value = initial, CustomMinimumSize = new Vector2(sliderWidth, 20), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter, TooltipText = "Map size in metres (300–8000)" };
        var spin = new SpinBox { MinValue = 300, MaxValue = MapSizeMax, Step = 1, Value = initial, Suffix = "m", CustomMinimumSize = new Vector2(96, 0), TooltipText = MapSizeUnlocked ? $"Map size in metres (300–{MapSizeMax:N0}, unlocked by {MapSizeUnlockArg})" : $"Map size in metres (300–{MapSizeMax}). Start the editor with {MapSizeUnlockArg} for up to {MapSizeUnlockedMax:N0} m" };   // MapSizeLimit.cs
        var warn = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(sliderWidth + 100, 0), Visible = false };
        warn.AddThemeColorOverride("font_color", new Color(1f, 0.72f, 0.3f));
        warn.AddThemeFontSizeOverride("font_size", 12);
        void Sync(double v)
        {
            warn.Visible = v < 1000 || v > 6000;
            warn.Text = "⚠ Rust servers only accept 1000–6000 m maps. Other sizes need a server plugin that overrides the world size limits."
                + (v > 8192 ? $" Above 8192 m the terrain keeps a 4097² heightmap, so it gets coarser ({(v / 4096.0):F1} m per height sample)." : "");
        }
        slider.ValueChanged += v => { spin.SetValueNoSignal(v); Sync(v); };
        spin.ValueChanged += v => { slider.SetValueNoSignal(v); Sync(v); };
        Sync(initial);
        row.AddChild(slider); row.AddChild(spin);
        vb.AddChild(row); vb.AddChild(warn);
        // In a row with other controls (start screen: Size … Base height … Create) the warning would make the whole row taller
        // and stretch its neighbours: it moves to its own full-width line under that row instead.
        vb.Ready += () =>
        {
            if (vb.GetParent() is not HBoxContainer hrow || hrow.GetParent() is not Container outer || warn.GetParent() != vb) return;
            vb.RemoveChild(warn);
            warn.CustomMinimumSize = Vector2.Zero; warn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            outer.AddChild(warn); outer.MoveChild(warn, hrow.GetIndex() + 1);
        };
        get = () => (int)Math.Round(spin.Value);
        return vb;
    }

    // ================= Tools ▸ Map Size… =================
    PanelContainer _mapSizePanel; Label _msInfo, _msWarn; SpinBox _msSpin;
    const int MenuIdMapSize = 140;

    public void ToggleMapSizePanel()
    {
        if (_mapSizePanel == null) BuildMapSizePanel();
        _mapSizePanel.Visible = !_mapSizePanel.Visible;
        if (_mapSizePanel.Visible) { RefreshMapSizePanel(); _msSpin.SetValueNoSignal(_heightSize); SyncMapSizeWarn(); }
    }

    float PrefabExtent()
    {
        float m = 0f;
        foreach (var i in instances)
            if (InstAlive(i)) { var p = i.Node.GlobalPosition; m = Mathf.Max(m, Mathf.Max(Mathf.Abs(p.X), Mathf.Abs(p.Z))); }
        return m;
    }

    void BuildMapSizePanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _mapSizePanel = new PanelContainer { Name = "MapSizePanel", Position = new Vector2(600, 64), CustomMinimumSize = new Vector2(380, 0), Visible = false };
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 6);
        _mapSizePanel.AddChild(vb);
        _msInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        vb.AddChild(_msInfo);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        row.AddChild(new Label { Text = "New size" });
        _msSpin = new SpinBox { MinValue = 256, MaxValue = MapSizeToolMax, Step = 1, Suffix = "m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _msSpin.ValueChanged += _ => SyncMapSizeWarn();
        row.AddChild(_msSpin);
        var apply = new Button { Text = "Apply" };
        apply.Pressed += () => SlowOp("Setting map size", () => { var r = SetMapSizeOnly((int)Math.Round(_msSpin.Value)); RefreshMapSizePanel(); _msWarn.Text = r; _msWarn.Visible = true; });   // SlowOps.cs
        row.AddChild(apply);
        vb.AddChild(row);
        var quick = new HBoxContainer();
        quick.AddThemeConstantOverride("separation", 4);
        quick.AddChild(new Label { Text = "Set to:" });
        foreach (var (label, f) in new (string, Func<int>)[] {
            ("size field", () => _world != null && _world.size >= 256 && _world.size <= MapSizeToolMax ? (int)_world.size : _heightSize),
            ("heightmap res−1", () => Math.Max(256, _heightRes - 1)),
            ("2× res−1", () => Math.Max(256, 2 * (_heightRes - 1))),
        })
        {
            var b = new Button { Text = label, FocusMode = Control.FocusModeEnum.None };
            b.Pressed += () => _msSpin.Value = f();
            quick.AddChild(b);
        }
        vb.AddChild(quick);
        var help = new Label { Text = "Re-lays the terrain over the new size WITHOUT resampling any map layer (height, splat, biome, alpha, topology keep their pixels). Prefabs, paths and entities stay at their world positions. Saved as WorldData.size. Ctrl+Z undoes.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0), Modulate = new Color(1, 1, 1, 0.7f) };
        help.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(help);
        _msWarn = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0), Visible = false };
        _msWarn.AddThemeColorOverride("font_color", new Color(1f, 0.72f, 0.3f));
        vb.AddChild(_msWarn);
        _uiLayer.AddChild(_mapSizePanel);
        MakeFloating(_mapSizePanel, "Map Size", 380, 0);
    }

    void RefreshMapSizePanel()
    {
        if (_msInfo == null) return;
        string field = _world == null ? "–" : _world.size == 0xFFFFFFFF ? "unset (0xFFFFFFFF)" : _world.size.ToString();
        float mps = _heightRes > 1 ? _heightSize / (float)(_heightRes - 1) : 0f;
        _msInfo.Text = $"Size value (WorldData.size):  {field}\n" +
                       $"Terrain laid out over:  {_heightSize} m  (±{_heightSize / 2} m)\n" +
                       $"Heightmap:  {_heightRes}×{_heightRes}  ({mps:F2} m/sample)\n" +
                       $"Splat / biome / alpha / topology res:  {_splatRes} / {_biomeRes} / {_alphaRes} / {_topoRes}\n" +
                       $"Prefabs reach:  ±{PrefabExtent():F0} m";
    }

    void SyncMapSizeWarn()
    {
        if (_msWarn == null || _msSpin == null) return;
        int s = (int)Math.Round(_msSpin.Value);
        var w = new List<string>();
        if (s < 1000 || s > 6000) w.Add("Rust servers only accept 1000–6000 m maps; other sizes need a server plugin that overrides the size limits.");
        float ext = PrefabExtent();
        if (ext > s * 0.5f) w.Add($"Some prefabs (±{ext:F0} m) lie outside a {s} m map.");
        _msWarn.Text = string.Join("\n", w.Select(x => "⚠ " + x));
        _msWarn.Visible = w.Count > 0;
    }

    // Change only the world size: same heightmap/splat/… pixels stretched over a different extent. Prefabs keep their
    // world positions (they are not scaled — that is Resize Map's job). One undo step.
    public string SetMapSizeOnly(int newSize)
    {
        if (_world == null || _heightRaw == null) return "no map loaded";
        if (newSize < 256 || newSize > MapSizeToolMax) return $"size {newSize} out of range (256–{MapSizeToolMax})";   // MapSizeLimit.cs
        int oldSize = _heightSize; uint oldField = _world.size;
        if (newSize == oldSize && oldField == (uint)newSize) return "size unchanged";
        ApplyTerrainExtent(newSize, (uint)newSize);
        Push(new DelegateOp($"map size {oldSize}→{newSize}", () => ApplyTerrainExtent(oldSize, oldField), () => ApplyTerrainExtent(newSize, (uint)newSize)));
        GD.Print($"[mapsize] {oldSize} -> {newSize} (field {oldField} -> {newSize}) res={_heightRes}");
        return $"Map size {oldSize} → {newSize} m (Ctrl+Z to undo)";
    }

    void ApplyTerrainExtent(int s, uint field)
    {
        _heightSize = s;
        if (_splatRes > 0) _splatSize = s;
        _world.size = field;
        int samples = (_heightRes - 1) / Step + 1;
        _terrH = new float[samples * samples]; _terrSamples = samples;
        _terrScale = s / (float)(_heightRes - 1) * Step; _terrHalf = s * 0.5f;
        RecomputeDecimated();
        int cx2 = (samples - 1 + Chunk - 1) / Chunk;
        if (_chunks == null || _chunksX != cx2)
        {
            if (_terrainRoot != null)
                foreach (var c in _terrainRoot.GetChildren()) { _terrainRoot.RemoveChild(c); c.QueueFree(); }
            _chunks = new MeshInstance3D[cx2, cx2]; _chunksX = cx2;
        }
        for (int cz = 0; cz < cx2; cz++) for (int cx = 0; cx < cx2; cx++) RebuildChunk(cx, cz);
        if (_terrainSplatMat != null) { _terrainSplatMat.SetShaderParameter("map_size", (float)s); _terrainSplatMat.SetShaderParameter("grid_cells", (float)GridCellCount); }
        if (_terrainSplatMat != null || (_realTerrainTex && _albedoBake != null)) RebakeAlbedoRect(-s * 0.5f - 1, s * 0.5f + 1, -s * 0.5f - 1, s * 0.5f + 1);
        foreach (var n in new Node[] { _waterNode, _inlandWaterNode, _waterNode?.GetNodeOrNull("OpenSea") })
            if (n is GeometryInstance3D gi && gi.MaterialOverride is ShaderMaterial sm) { sm.SetShaderParameter("map_half", s * 0.5f); sm.SetShaderParameter("map_size", (float)s); }
        if (_waterNode?.GetNodeOrNull<MeshInstance3D>("OpenSea") is MeshInstance3D sea)
        {
            float h = s * 0.5f, far = 60000f;
            var v = new List<Vector3>();
            void Quad(float x0, float z0, float x1, float z1) { v.Add(new Vector3(x0, 0, z0)); v.Add(new Vector3(x1, 0, z0)); v.Add(new Vector3(x1, 0, z1)); v.Add(new Vector3(x0, 0, z0)); v.Add(new Vector3(x1, 0, z1)); v.Add(new Vector3(x0, 0, z1)); }
            Quad(-far, -far, far, -h); Quad(-far, h, far, far); Quad(-far, -h, -h, h); Quad(h, -h, far, h);
            var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
            arr[(int)Mesh.ArrayType.Vertex] = v.ToArray();
            arr[(int)Mesh.ArrayType.Normal] = Enumerable.Repeat(Vector3.Up, v.Count).ToArray();
            var am = new ArrayMesh(); am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
            sea.Mesh = am;
        }
        BuildWaterMesh();
        foreach (var pv in _pathVizes.ToList()) RebuildPathViz(pv);
        BuildMinimap();
        RefreshMapSizePanel();
    }

}
