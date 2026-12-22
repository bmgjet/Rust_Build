using Godot;
using System;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Preferences window (Edit ▸ Preferences…), standard preferences style: one window, categorised tabs.
//   General · Camera & Controls · Graphics (GraphicsSettings.cs page) · Editing · Folders · Co-op · Autosave
// Every control writes its field and saves the prefs immediately; the tab contents re-read the fields each time the
// window opens so menu toggles / other panels changing the same values never leave the window stale.
public partial class Main
{
    const int SettingsPageW = 470, SettingsPageH = 540;
    static readonly string[] SettingsTabNames = { "General", "Camera & Controls", "Graphics", "Editing", "Folders", "Co-op", "Appearance", "AI Assistant", "Remote Control", "Autosave", "Recording", "Keybindings" };
    readonly List<Action> _setRefresh = new();
    bool _setSync;
    int _coopPrefPort = CoopDefaultPort;
    readonly Dictionary<string, Vector2> _winDefault = new();

    void LoadPrefsSettings(ConfigFile cf)
    {
        string n = (string)cf.GetValue("coop", "name", "");
        if (!string.IsNullOrWhiteSpace(n)) _coopName = n;
        _coopPrefPort = Math.Clamp((int)(long)cf.GetValue("coop", "port", (long)CoopDefaultPort), 1024, 65535);
        string av = (string)cf.GetValue("coop", "avatar", ""); if (av.Length > 0 && CoopAvatarOk(av)) _coopAvatar = av;
        _nudgeStep = Mathf.Max(0.001f, (float)(double)cf.GetValue("general", "nudgeStep", (double)_nudgeStep));
        _fpsOn = (bool)cf.GetValue("general", "fpsCounter", false);
        _mqFilterOn = (bool)cf.GetValue("general", "boxSelectFilter", true);
        _extAutoOpen = (bool)cf.GetValue("general", "entityDataWindow", true);
        _monLabelsOn = (bool)cf.GetValue("view", "monumentLabels", false);
        _originMarkerOn = (bool)cf.GetValue("view", "originMarker", true);
        if (_monLabelBtn != null) _monLabelBtn.SetPressedNoSignal(_monLabelsOn);
        LoadPrefsKeys(cf);   // Keybinds.cs
        MemCapLoadPrefs(cf);   // MemCap.cs
        UndoLoadPrefs(cf);   // UndoDepth.cs
        CinemaLoadPrefs(cf);   // CinemaEncode.cs
        CustopLoadPrefs(cf);   // CustomTopoNames.cs
        UpdLoadPrefs(cf);   // UpdateCheck.cs
        BpReachLoadPrefs(cf);   // BuildingReach.cs
        McpLoadPrefs(cf);   // Mcp.cs
        ViewOptionsLoadPrefs(cf);   // ViewOptions.cs
        SockLoadPrefs(cf);   // PrefabSocketsView.cs
        CoopAdvLoadPrefs(cf);   // CoopAdvertise.cs
        LoadViewLoadPrefs(cf);   // MapLoadingView.cs
        TextOvLoadPrefs(cf);   // TextOverlays.cs
        DeepSeaLoadPrefs(cf);   // DeepSeaZone.cs
        FrnLoadPrefs(cf);   // FixRailNodes.cs
        DemLabelLoadPrefs(cf);   // DemoLabels.cs
        FdLoadPrefs(cf);   // FileDialogMemory.cs
        HmClearLoadPrefs(cf);   // HeightImportClear.cs
        CustomPrefabCopiesLoadPrefs(cf);   // CustomPrefabCopies.cs
        CameraInputLoadPrefs(cf);   // CameraInput.cs: top bar auto-hide, library view
        EditGroupTransformsLoadPrefs(cf);   // EditGroupTransforms.cs
        RcLoadPrefs(cf);   // RemoteControl.cs
        VcLoadPrefs(cf);   // CoopVoice.cs
    }

    void SavePrefsSettings(ConfigFile cf)
    {
        cf.SetValue("coop", "name", _coopName ?? "");
        cf.SetValue("coop", "port", (long)_coopPrefPort);
        cf.SetValue("coop", "avatar", _coopAvatar ?? "");
        cf.SetValue("general", "nudgeStep", (double)_nudgeStep);
        cf.SetValue("general", "fpsCounter", _fpsOn);
        cf.SetValue("general", "boxSelectFilter", _mqFilterOn);
        cf.SetValue("general", "entityDataWindow", _extAutoOpen);
        cf.SetValue("view", "monumentLabels", _monLabelsOn);
        cf.SetValue("view", "originMarker", _originMarkerOn);
        SavePrefsKeys(cf);   // Keybinds.cs
        MemCapSavePrefs(cf);   // MemCap.cs
        UndoSavePrefs(cf);   // UndoDepth.cs
        CinemaSavePrefs(cf);   // CinemaEncode.cs
        CustopSavePrefs(cf);   // CustomTopoNames.cs
        UpdSavePrefs(cf);   // UpdateCheck.cs
        BpReachSavePrefs(cf);   // BuildingReach.cs
        McpSavePrefs(cf);   // Mcp.cs
        ViewOptionsSavePrefs(cf);   // ViewOptions.cs
        SockSavePrefs(cf);   // PrefabSocketsView.cs
        CoopAdvSavePrefs(cf);   // CoopAdvertise.cs
        VcSavePrefs(cf);   // CoopVoice.cs
        LoadViewSavePrefs(cf);   // MapLoadingView.cs
        TextOvSavePrefs(cf);   // TextOverlays.cs
        DeepSeaSavePrefs(cf);   // DeepSeaZone.cs
        FrnSavePrefs(cf);   // FixRailNodes.cs
        DemLabelSavePrefs(cf);   // DemoLabels.cs
        FdSavePrefs(cf);   // FileDialogMemory.cs
        HmClearSavePrefs(cf);   // HeightImportClear.cs
        CustomPrefabCopiesSavePrefs(cf);   // CustomPrefabCopies.cs
        CameraInputSavePrefs(cf);   // CameraInput.cs
        EditGroupTransformsSavePrefs(cf);   // EditGroupTransforms.cs
        RcSavePrefs(cf);   // RemoteControl.cs
    }

    // Toggle the window; with a tab name, switch to that tab (and only close when it is already showing).
    public void OpenSettings(string tab)
    {
        if (_prefsPanel == null) BuildPreferencesPanel();
        bool showing = _prefsPanel.Visible && (tab == null || SettingsTabName() == tab);
        if (showing) { _prefsPanel.Visible = false; return; }
        if (tab != null) SelectSettingsTab(tab);
        RefreshSettings();
        _prefsPanel.Visible = true;
        _prefsPanel.MoveToFront();
    }

    string SettingsTabName() => _prefsTabs?.GetCurrentTabControl()?.Name ?? "";

    void SelectSettingsTab(string tab)
    {
        if (_prefsTabs == null) return;
        if (tab == "Graphics") BuildGraphicsWindow();
        for (int i = 0; i < _prefsTabs.GetTabCount(); i++)
            if (_prefsTabs.GetTabControl(i).Name == tab) { _prefsTabs.CurrentTab = i; break; }
        RefreshSettings();
    }

    void RefreshSettings()
    {
        _setSync = true;
        try { foreach (var r in _setRefresh) r(); }
        catch (Exception e) { GD.PrintErr("[settings] refresh: " + e.Message); }
        finally { _setSync = false; }
        GfxSyncUi();
    }

    // ---------------- page helpers ----------------
    VBoxContainer SettingsPage(TabContainer tabs, string name)
    {
        var sc = new ScrollContainer { Name = name, CustomMinimumSize = new Vector2(SettingsPageW + PrefsPadR, SettingsPageH), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var vb = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        vb.AddThemeConstantOverride("separation", 5);
        sc.AddChild(WindowNamesPagePad(vb));   // WindowNames.cs: room for the scroll bar on the right and at the bottom
        tabs.AddChild(sc);
        return vb;
    }
    static void SHead(VBoxContainer vb, string t)
    {
        if (vb.GetChildCount() > 0) vb.AddChild(new HSeparator());
        var l = new Label { Text = t };
        l.AddThemeColorOverride("font_color", new Color(0.56f, 0.82f, 1f));
        vb.AddChild(l);
    }
    static Label SNote(VBoxContainer vb, string t)
    {
        var l = new Label { Text = t, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(SettingsPageW - 30, 0), Modulate = new Color(1, 1, 1, 0.72f) };
        l.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(l);
        return l;
    }
    static void SRow(VBoxContainer vb, string label, Control c, string tip = null)
    {
        var hb = new HBoxContainer();
        hb.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(180, 0), TooltipText = tip ?? "", MouseFilter = Control.MouseFilterEnum.Pass });
        c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        if (tip != null) c.TooltipText = tip;
        hb.AddChild(c);
        vb.AddChild(hb);
    }
    void SSlider(VBoxContainer vb, string label, double min, double max, double step, Func<double> get, Action<double> set, Func<double, string> fmt, string tip = null)
    {
        var hb = new HBoxContainer();
        var val = new Label { CustomMinimumSize = new Vector2(70, 0) };
        var s = new HSlider { MinValue = min, MaxValue = max, Step = step, CustomMinimumSize = new Vector2(150, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        s.ValueChanged += v => { val.Text = fmt(v); if (_setSync) return; set(v); SavePrefs(); };
        _setRefresh.Add(() => { s.Value = get(); val.Text = fmt(get()); });
        hb.AddChild(s); hb.AddChild(val);
        SRow(vb, label, hb, tip);
    }
    void SSpin(VBoxContainer vb, string label, double min, double max, double step, string suffix, Func<double> get, Action<double> set, string tip = null)
    {
        var sp = new SpinBox { MinValue = min, MaxValue = max, Step = step, Suffix = suffix, CustomMinimumSize = new Vector2(110, 0) };
        sp.ValueChanged += v => { if (_setSync) return; set(v); SavePrefs(); };
        _setRefresh.Add(() => sp.Value = get());
        SRow(vb, label, sp, tip);
    }
    void SCheck(VBoxContainer vb, string label, Func<bool> get, Action<bool> set, string tip = null)
    {
        var c = new CheckBox { FocusMode = Control.FocusModeEnum.None };
        c.Toggled += on => { if (_setSync) return; set(on); SavePrefs(); };
        _setRefresh.Add(() => c.ButtonPressed = get());
        SRow(vb, label, c, tip);
    }
    void SFolder(VBoxContainer vb, string label, Func<string> get, string button, Action act, string tip = null)
    {
        var hb = new HBoxContainer();
        var path = new LineEdit { Editable = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(200, 0) };
        _setRefresh.Add(() => { path.Text = get() ?? ""; path.TooltipText = path.Text; });
        var b = new Button { Text = button, FocusMode = Control.FocusModeEnum.None };
        b.Pressed += () => { act(); RefreshSettings(); };
        hb.AddChild(path); hb.AddChild(b);
        vb.AddChild(new Label { Text = label, TooltipText = tip ?? "", MouseFilter = Control.MouseFilterEnum.Pass });
        vb.AddChild(hb);
    }
    static Button SButton(VBoxContainer vb, string text, Action act, string tip = null)
    {
        var b = new Button { Text = text, FocusMode = Control.FocusModeEnum.None, TooltipText = tip ?? "", SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin };
        b.Pressed += act;
        vb.AddChild(b);
        return b;
    }
    static void OpenFolder(string dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        try { System.IO.Directory.CreateDirectory(dir); OS.ShellOpen(dir); } catch (Exception e) { GD.PrintErr("[settings] open folder: " + e.Message); }
    }

    // ---------------- tabs ----------------
    void BuildSettingsTabs(TabContainer tabs)
    {
        _setRefresh.Clear();

        var g = SettingsPage(tabs, "General");
        SHead(g, "Interface");
        UiScaleSettingsRow(g);   // WindowShrinkReset.cs: UI scale used on Apply
        SCheck(g, "Compass", () => _compassOn, on => { _compassOn = on; if (_compass != null) _compass.Visible = on; }, "Heading and camera position at the top right.");
        SCheck(g, "Info text (key hints)", () => !_hudHidden, on => SetHudHidden(!on), "Also View ▸ Info Text.");
        SCheck(g, "Mini map", () => !_minimapHidden, on => SetMinimapHidden(!on), "Also View ▸ Mini Map.");
        SCheck(g, "Labels on prefabs without models", () => _gizmoLabels, on => SetGizmoLabels(on), "Name tags on logic-only prefabs (spawners, sounds, triggers).");
        SCheck(g, "Monument marker names", () => _ovMarkerNames, on => SetMarkerNamesShown(on), "The name above each monument marker pin. Also View ▸ Overlays.");   // TextOverlays.cs
        SCheck(g, "NPC spawner labels", () => _ovNpcLabels, on => SetNpcLabelsShown(on), "\"NPC Spawner\" and the NPC type above each NPC spawner. Also View ▸ Overlays.");
        SCheck(g, "FPS counter", () => _fpsOn, on => SetFpsCounter(on), "Frames per second and frame time at the top left.");
        CameraInputSettingsRows(g);   // CameraInput.cs: auto-hide the top bar
        MemCapSettingsRows(g);   // MemCap.cs: Max RAM (GB)
        VramSettingsRows(g);   // Vram.cs: video memory limit
        LoadViewSettingsRows(g);   // MapLoadingView.cs: map loading view
        DemLabelSettingsRows(g);   // DemoLabels.cs: Relay Server / Demo Player labels
        SHead(g, "Windows");
        WinSettingsRows(g);   // WindowShrinkReset.cs: per-window reset + Reset all windows
        SHead(g, "Recent files");
        SButton(g, "Clear the recent files list", () => { _recentMaps.Clear(); RebuildRecentMenu(); SavePrefs(); });
        UpdSettingsRows(g);   // UpdateCheck.cs: Updates
        DataResetSettingsRows(g);   // DataReset.cs: Clear all data and settings

        var c = SettingsPage(tabs, "Camera & Controls");
        SHead(c, "Camera");
        SSlider(c, "Camera speed", 5, 500, 5, () => _moveSpeed, v => _moveSpeed = (float)v, v => $"{v:F0} m/s", "Also the mouse wheel while flying.");
        SSlider(c, "Fast speed (hold Shift)", 2, 20, 1, () => _camFastMult, v => _camFastMult = (float)v, v => $"× {v:F0}");
        SSlider(c, "Field of view", 40, 120, 1, () => _fov, v => { _fov = (float)v; if (_cam != null) _cam.Fov = _fov; }, v => $"{v:F0}°");
        SHead(c, "Moving prefabs");
        SSpin(c, "Arrow-key nudge step", 0.01, 100, 0.01, " m", () => _nudgeStep, v => _nudgeStep = (float)v, "Arrow keys / Page Up / Page Down move the selection by this much (× 10 with Shift).");
        SSpin(c, "Gizmo move snap (Ctrl)", 0.01, 100, 0.01, " m", () => _snapMove, v => { _snapMove = (float)v; _ttSnapMove?.SetValueNoSignal(v); });
        SSpin(c, "Gizmo rotate snap (Ctrl)", 0.1, 180, 0.1, "°", () => _snapRot, v => { _snapRot = (float)v; _ttSnapRot?.SetValueNoSignal(v); });
        SSpin(c, "Gizmo scale snap (Ctrl)", 0.01, 10, 0.01, "", () => _snapScale, v => { _snapScale = (float)v; _ttSnapScale?.SetValueNoSignal(v); });
        SHead(c, "Keyboard");
        SNote(c, "Shortcuts are shown next to the menu items. Hold the right mouse button to look around and fly; every key can be changed on the Keybindings page.");
        SButton(c, "Show all keyboard shortcuts…", DebugKeys);
        SButton(c, "Change keys…", () => SelectSettingsTab("Keybindings"));

        BuildGraphicsWindow();   // "Graphics" page (GraphicsSettings.cs)

        var e = SettingsPage(tabs, "Editing");
        SHead(e, "Prefab terrain");
        SCheck(e, "Stamp terrain on placement", () => _pftOnPlace, on => { _pftOnPlace = on; PftSyncUi(); }, "Monuments placed from the prefab library also apply their terrain stamp (height, textures, topology…).");
        SCheck(e, "Terrain ghost preview", () => _pftGhostOn, on => { _pftGhostOn = on; PftSyncUi(); if (!on) PftGhostClear(); }, "Translucent preview of the height a selected / placed monument would stamp.");
        SHead(e, "Selection");
        SCheck(e, "Box selection filter window", () => _mqFilterOn, on => _mqFilterOn = on, "After a box (drag) selection, show the window that filters the boxed prefabs by type and distance from the camera.");
        SCheck(e, "Entity Data window on click", () => _extAutoOpen, on => _extAutoOpen = on, "Clicking a sign, picture frame or other entity opens the Entity Data window (image on the sign, skin ID, scale for the server plugin). Also Tools ▸ Entities ▸ Entity Data.");
        SHead(e, "Effects");
        SCheck(e, "Particles and sounds", () => _fxEnabled, on => SetEffectsEnabled(on), "Also View ▸ Overlays ▸ Effects.");
        UndoSettingsRows(e);   // UndoDepth.cs
        SockSettingsRows(e);   // PrefabSocketsView.cs

        var f = SettingsPage(tabs, "Folders");
        SHead(f, "Rust");
        SFolder(f, "Rust client folder (bundles the editor renders)", () => ClientRoot, "Change…", OpenSetClientDialog, "The Rust install to read prefabs and textures from (contains Bundles or data\\content). After a change Rust Build reloads with the new folder and opens the map again.");
        SFolder(f, "Rust server folder (optional: spawner labels, regenerating server saves)", () => string.IsNullOrEmpty(_serverRoot) ? "(not set)" : _serverRoot, "Change…", () => OpenServerFolderDialog());
        SHead(f, "RustBuild");
        SFolder(f, "Settings and caches", () => UserDataDir, "Open", () => OpenFolder(UserDataDir));
        SFolder(f, "Custom prefabs", () => CustomPrefabDir, "Open", () => OpenFolder(CustomPrefabDir));
        SFolder(f, "Folder of the open map (autosaves go here)", () => string.IsNullOrEmpty(MapFile) ? "(no map file)" : System.IO.Path.GetDirectoryName(MapFile), "Open",
            () => { if (!string.IsNullOrEmpty(MapFile)) OpenFolder(System.IO.Path.GetDirectoryName(MapFile)); });

        var o = SettingsPage(tabs, "Co-op");
        SHead(o, "Defaults for hosting and joining");
        var name = new LineEdit { PlaceholderText = System.Environment.UserName };
        name.TextChanged += t => { if (_setSync || string.IsNullOrWhiteSpace(t)) return; _coopName = t.Trim(); if (_coopNameEdit != null && !CoopActive) _coopNameEdit.Text = _coopName; SavePrefs(); };
        _setRefresh.Add(() => name.Text = _coopName ?? "");
        SRow(o, "Your name", name, "Shown to the other editors.");
        SSpin(o, "Port", 1024, 65535, 1, "", () => _coopPrefPort, v => _coopPrefPort = (int)v, "TCP port used when hosting and pre-filled when joining.");
        SNote(o, "How the other editors see you: Preferences ▸ Appearance.");
        SNote(o, "The host is the admin. People who join start view-only; the host allows editing from the join popup or the session panel.");
        SButton(o, "Open the co-op session panel…", () => ShowCoopPanel(CoopActive ? 2 : 0));
        CoopAdvSettingsRows(o);   // CoopAdvertise.cs: server list address
        VcSettingsRows(o);   // CoopVoiceUi.cs: voice chat
        OutfitSettingsPage(tabs);   // OutfitUi.cs: your player model + outfit

        McpSettingsPage(tabs);   // McpUi.cs: AI Assistant
        RcSettingsPage(tabs);   // RemoteControlUi.cs: Remote Control

        var a = SettingsPage(tabs, "Autosave");
        SHead(a, "Autosave");
        SCheck(a, "Autosave enabled", () => _autosaveOn, on => { _autosaveOn = on; _autosaveTimer = 0; });
        SSpin(a, "Interval", 1, 240, 1, " min", () => _autosaveMinutes, v => _autosaveMinutes = (float)v);
        SSpin(a, "Files to keep", 1, 100, 1, "", () => _autosaveMax, v => _autosaveMax = (int)v, "The oldest autosave is deleted when there are more.");
        SNote(a, "Autosaves are written next to the open map as <map>_autosave_<date>.map (new and generated maps: RustBuildData\\newmaps until you use Save As).");

        CinemaSettingsPage(tabs);   // CinemaEncode.cs: video encoder for Cinematic Mode
        BuildKeybindsPage(tabs);   // Keybinds.cs

        // Category list on the left (seven tabs do not fit a tab bar): the TabContainer keeps the pages, its tab bar is hidden.
        var host = tabs.GetParent();
        var hb = new HBoxContainer { Name = "SettingsBody" };
        hb.AddThemeConstantOverride("separation", 10);
        var side = new VBoxContainer { CustomMinimumSize = new Vector2(150, 0) };
        side.AddThemeConstantOverride("separation", 2);
        var group = new ButtonGroup();
        var catBtns = new List<Button>();
        for (int i = 0; i < tabs.GetTabCount(); i++)
        {
            string tn = tabs.GetTabControl(i).Name;
            var b = new Button { Text = tn, ToggleMode = true, ButtonGroup = group, Alignment = HorizontalAlignment.Left, FocusMode = Control.FocusModeEnum.None, ButtonPressed = i == 0 };
            b.AddThemeColorOverride("font_pressed_color", new Color(1f, 0.85f, 0.45f));
            b.AddThemeColorOverride("font_hover_pressed_color", new Color(1f, 0.85f, 0.45f));
            b.Pressed += () => SelectSettingsTab(tn);
            side.AddChild(b); catBtns.Add(b);
        }
        tabs.TabChanged += t => { for (int j = 0; j < catBtns.Count; j++) catBtns[j].SetPressedNoSignal(j == t); };   // SetPressedNoSignal skips the ButtonGroup: unpress the others too
        tabs.TabsVisible = false;
        tabs.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        if (host != null) { host.RemoveChild(tabs); host.AddChild(hb); }
        hb.AddChild(side); hb.AddChild(new VSeparator()); hb.AddChild(tabs);
    }

    // ---------------- tool windows ----------------
    // Opaque dark panels with a thin border (standard tool panels); the default theme panel is 60 % transparent, so
    // overlapping windows bled into each other.
    StyleBoxFlat _winStyle;
    void StyleToolWindow(PanelContainer p)
    {
        if (p.HasThemeStyleboxOverride("panel")) return;
        _winStyle ??= new StyleBoxFlat
        {
            BgColor = new Color(0.105f, 0.118f, 0.14f, 0.97f), BorderColor = new Color(0.26f, 0.3f, 0.37f),
            BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10, CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
            ShadowColor = new Color(0, 0, 0, 0.45f), ShadowSize = 12, ShadowOffset = new Vector2(0, 3), AntiAliasing = true,
        };
        p.AddThemeStyleboxOverride("panel", _winStyle);
    }

    // A window opened on top of another one moves to the nearest free spot (other editors close overlapped tool panels
    // instead; moving keeps both usable). Windows already open at startup, the inspector, library and hierarchy stay put.
    readonly HashSet<PanelContainer> _winShown = new();
    bool _winShownInit;
    void PlaceNewlyOpenedWindows()
    {
        List<PanelContainer> opened = null;
        foreach (var p in _floatPanels)
        {
            if (!GodotObject.IsInstanceValid(p)) continue;
            if (!p.Visible) { _winShown.Remove(p); continue; }
            if (_winShown.Add(p) && _winShownInit && p != _insp && p != _browser && p != _hier) (opened ??= new()).Add(p);
        }
        _winShownInit = true;
        if (opened != null) foreach (var p in opened) AvoidWindowOverlap(p);
    }

    public void AvoidWindowOverlap(PanelContainer p)
    {
        if (_torn.ContainsKey(p)) return;   // TornWindows.cs
        var vs = GetViewport().GetVisibleRect().Size;
        var min = p.GetCombinedMinimumSize();
        var size = new Vector2(Mathf.Max(p.Size.X, min.X), Mathf.Max(p.Size.Y, min.Y));
        float area = size.X * size.Y;
        if (area <= 1f) return;
        var others = new List<Rect2>();
        foreach (var o in _floatPanels) if (o != p && GodotObject.IsInstanceValid(o) && !o.IsQueuedForDeletion() && o.Visible && !_torn.ContainsKey(o)) others.Add(o.GetRect());   // a window being rebuilt is not "another window"
        float Over(Vector2 pos) { var r = new Rect2(pos, size); float a = 0; foreach (var o in others) a += r.Intersection(o).Area; return a; }
        float cur = Over(p.Position);
        if (cur < area * 0.15f) return;
        Vector2 best = p.Position; float bestA = cur, bestD = 0f;
        for (float y = 40f; y + size.Y <= vs.Y - 8f || y == 40f; y += 24f)
            for (float x = 8f; x + size.X <= vs.X - 8f; x += 24f)
            {
                var c = new Vector2(x, y);
                float a = Over(c), d = c.DistanceSquaredTo(p.Position);
                if (a < bestA - 1f || (Mathf.Abs(a - bestA) <= 1f && d < bestD)) { bestA = a; bestD = d; best = c; }
            }
        if (best != p.Position) { p.Position = ClampWinPos(p, best); GD.Print($"[ui] '{p.Name}' opened over another window → moved to {p.Position}"); }
    }

    // View ▸ Reset Tool Panels: every window back to where it first opened; remembered positions cleared.
    public void ResetWindowPositions()
    {
        TornDockAll();   // TornWindows.cs: windows on other monitors come back first
        LoadWinPos();
        _winPos.Clear();
        int n = 0;
        foreach (var p in _floatPanels)
        {
            if (!GodotObject.IsInstanceValid(p) || !_winDefault.TryGetValue(p.Name, out var d)) continue;
            p.Position = ClampWinPos(p, d); n++;
        }
        WinResetExtras();   // WindowShrinkReset.cs: unrolled, not shrinkable
        ResetWindowSizes();   // WindowResize.cs
        SavePrefs();
        if (_status != null) _status.Text = $"Window positions reset ({n}).";
        GD.Print($"[ui] window positions reset ({n})");
    }
}
