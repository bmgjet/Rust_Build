using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Start screen (start35): big tiles for every way in: New Procedural Map, Open Map, Load Height Map, Open Demo, Open Server
// Save, PNG to Prefab, Monument Breaker, Co-op, Relay; a New empty map card and the recent maps beside them. Tiles are
// buttons (Tab / arrow keys + Enter, number keys 1–9, Esc = Back to Map), at least 76 px tall for touch, and the layout
// folds from two columns to one on narrow (phone) windows; the whole page scrolls. Replaces the old one-column panel
// (Main.EnsureStartMenu hook); the fields other code uses (_startError, _startRecent, _startBack, _startSizeGet,
// _startHeight, the Settings… button) keep their meaning. Flow windows opened from here live on _startScreenTop (layer 11).
public partial class Main
{
    static readonly Color StartScreenAccent = new(0.5f, 0.72f, 1f);
    CanvasLayer _startScreenTop;
    Control _startScreenPage; GridContainer _startScreenCols, _terrainSetupGrid; VBoxContainer _startScreenLeft, _terrainSetupRight; ScrollContainer _startScreenScroll; HFlowContainer _startScreenFoot;
    readonly List<(Button b, Action act)> _startScreenTiles = new();
    readonly List<(Button b, Label title, Label desc, Action fit)> _startScreenTexts = new();   // for the layout: every tile fits on the screen
    float _startScreenTileMin = 84f;
    Label _startScreenTitle;

    CanvasLayer StartScreenTop()
    {
        if (_startScreenTop == null) { _startScreenTop = new CanvasLayer { Name = "StartFlows", Layer = 11 }; AddChild(_startScreenTop); }
        return _startScreenTop;
    }

    // Hook: Main.EnsureStartMenu, after the background. Returns true = the start screen is built.
    bool StartScreenBuild()
    {
        _startScreenTiles.Clear(); _startScreenTexts.Clear();
        var margin = new MarginContainer();
        margin.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        foreach (var s in new[] { "margin_left", "margin_right" }) margin.AddThemeConstantOverride(s, 16);
        foreach (var s in new[] { "margin_top", "margin_bottom" }) margin.AddThemeConstantOverride(s, 12);
        _startLayer.AddChild(margin);
        _startScreenScroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, FollowFocus = true };
        margin.AddChild(_startScreenScroll);
        var center = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill, Alignment = BoxContainer.AlignmentMode.Center };
        _startScreenScroll.AddChild(center);
        var page = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter };
        page.AddThemeConstantOverride("separation", 12);
        _startScreenPage = page;
        center.AddChild(page);

        // header: logo, name, version
        var head = new HBoxContainer();
        head.AddThemeConstantOverride("separation", 14);
        try
        {
            var icon = GD.Load<Texture2D>("res://favicon_src.png");
            if (icon != null) head.AddChild(new TextureRect { Texture = icon, CustomMinimumSize = new Vector2(56, 56), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered });
        }
        catch { }
        var titles = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Alignment = BoxContainer.AlignmentMode.Center };
        _startScreenTitle = new Label { Text = AppTitle, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        _startScreenTitle.AddThemeFontSizeOverride("font_size", 28);
        titles.AddChild(_startScreenTitle);
        titles.AddChild(new Label { Text = "Rust map editor: choose how to start", Modulate = new Color(1, 1, 1, 0.6f) });
        head.AddChild(titles);
        page.AddChild(head);

        _startError = new Label { Visible = false, AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _startError.AddThemeColorOverride("font_color", new Color(1f, 0.45f, 0.4f));
        page.AddChild(_startError);

        _startScreenCols = new GridContainer { Columns = 2 };
        _startScreenCols.AddThemeConstantOverride("h_separation", 16);
        _startScreenCols.AddThemeConstantOverride("v_separation", 16);
        page.AddChild(_startScreenCols);
        _startScreenLeft = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _startScreenLeft.AddThemeConstantOverride("separation", 8);
        _terrainSetupRight = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _terrainSetupRight.AddThemeConstantOverride("separation", 12);
        _startScreenCols.AddChild(_startScreenLeft); _startScreenCols.AddChild(_terrainSetupRight);

        _terrainSetupGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _terrainSetupGrid.AddThemeConstantOverride("h_separation", 8);
        _terrainSetupGrid.AddThemeConstantOverride("v_separation", 8);
        _startScreenLeft.AddChild(_terrainSetupGrid);
        StartScreenTile("New Procedural Map", "Rust's own generator: size, seed and every setting", "proc", new Color(0.45f, 0.85f, 0.5f), () => { HideStartMenu(); ShowGenPanel(); });
        StartScreenTile("Open Map", "Open a .map file", "open", new Color(1f, 0.8f, 0.4f), OpenLoadDialog);
        StartScreenTile("Load Height Map", "PNG, RAW / R16, TIFF or terrain data: a playable map in a few steps", "hm", new Color(0.75f, 0.85f, 1f), StartHeightMapHmStart);
        StartScreenTile("Open Demo (.dem)", "Watch a recorded demo; its map is opened or made for you", "dem", new Color(1f, 0.5f, 0.45f), StartOpenDemStart);
        StartScreenTile("Open Server Save (.sav)", "Edit a server's save; its map is found or made for you", "sav", new Color(0.6f, 0.75f, 0.95f), StartOpenSavStart);
        StartScreenTile("PNG to Prefab", "Turn a picture into cube prefabs on a blank map", "png", new Color(0.95f, 0.6f, 0.95f), StartOpenPngStart);
        StartScreenTile("Monument Breaker", "Break a game monument into its parts to make your own", "mon", new Color(1f, 0.65f, 0.3f), MonumentBreakerMonStart);
        StartScreenTile("Custom Prefab Editor", "Open a custom prefab or monument and change every part of it", "cpe", new Color(0.55f, 0.85f, 1f), CpeShowDialog);   // CustomPrefabEditor.cs
        StartScreenTile("CopyPaste Editor", "Edit CopyPaste / Raidable Bases bases: loot, locks, turrets, traps, IO; or generate a random raid base", "cbe", new Color(1f, 0.45f, 0.35f), CbeShowDialog);   // CopyPasteEditor.cs
        StartScreenTile("Skin Editor", "Every item and its skins like the game's skin screen, plus your own custom skins", "item", new Color(0.95f, 0.75f, 0.35f), SkinStudioStart);   // SkinStudio.cs
        StartScreenTile("Skin Creator", "Make sprays, wallpapers and item icons from your own pictures for the Workshop", "skin", new Color(1f, 0.65f, 0.35f), SkinCreatorStart);   // SkinEditor.cs
        StartScreenTile("Tattoo Editor", "Paint tattoos on the player head and body, load PNG art, and place stamps", "tattoo", new Color(0.9f, 0.5f, 0.7f), TattooEditorStart);   // TattooEditor.cs
        StartScreenTile("Updates", "Check for a newer Rust Build and see what changed", "update", new Color(0.55f, 0.72f, 1f), UpdCheckManual);   // UpdateCheck.cs
        StartScreenTile("Bundle Explorer", "Every file inside the Rust client's bundles in a tree: preview and extract pictures, sounds, meshes and data", "bx", new Color(0.6f, 0.9f, 0.75f), BundleExplorerStart);   // BundleExplorer.cs
        StartScreenTile("Connect to Co-op", "Join someone else's session", "coop", new Color(0.4f, 0.9f, 0.85f), () =>
        {
            HideStartMenu();
            ShowCoopPanel(1);
            _coopFromStart = true;   // only after the panel is up (its build ends with a Visible=false pass)
        });
        StartScreenTile("Relay Server (admin)", "Watch and run a live Rust server", "relay", new Color(0.85f, 0.85f, 0.5f), () => { HideStartMenu(); RelayShowConnect(); _rlFromStart = true; });
        StartScreenTile("Settings", "Preferences: Rust client folder, graphics, keys, camera, co-op", "set", new Color(0.75f, 0.78f, 0.85f), OpenSettingsFromStart);   // FastQuit.cs
        StartScreenTile("Upload Map", "Upload a .map file and get its download URL; your uploaded maps", "up", new Color(0.55f, 0.75f, 1f), OpenUploadFromStart);   // FastQuit.cs / MapUpload.cs

        // right column: new empty map + recent maps
        var nm = StartScreenCard(_terrainSetupRight, "New empty map");
        var sizeRow = new HBoxContainer(); sizeRow.AddThemeConstantOverride("separation", 8);
        sizeRow.AddChild(new Label { Text = "Size", CustomMinimumSize = new Vector2(96, 0) });
        var picker = MakeMapSizePicker(4096, out _startSizeGet, 110f); picker.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        sizeRow.AddChild(picker);
        nm.AddChild(sizeRow);
        var hRow = new HBoxContainer(); hRow.AddThemeConstantOverride("separation", 8);
        hRow.AddChild(new Label { Text = "Base height", CustomMinimumSize = new Vector2(96, 0) });
        _startHeight = new SpinBox { MinValue = -60, MaxValue = 300, Value = 20, Step = 1, Suffix = "m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Starting ground height above the sea" };
        hRow.AddChild(_startHeight);
        nm.AddChild(hRow);
        var create = new Button { Text = "Create", CustomMinimumSize = new Vector2(0, 44), TooltipText = "A flat map of this size (Ctrl+N)" };
        StartScreenBigButtonStyle(create, new Color(0.45f, 0.85f, 0.5f));
        create.Pressed += () => AskUnsaved("New map", () => MapRebuildUi("Creating new map…", () => NewMap(_startSizeGet(), (float)_startHeight.Value)));   // SelectionPerf.cs: overlay painted first
        create.Shortcut = new Shortcut { Events = new Godot.Collections.Array { new InputEventKey { Keycode = Key.N, CtrlPressed = true } } };
        nm.AddChild(create);

        var rc = StartScreenCard(_terrainSetupRight, "Recent maps");
        _startRecent = new VBoxContainer();
        _startRecent.AddThemeConstantOverride("separation", 2);
        _startRecent.ChildEnteredTree += n => { if (n is Button b) { b.CustomMinimumSize = new Vector2(0, 34); b.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; } };   // Main.RebuildStartRecent sets 510 px: too wide for phones
        rc.AddChild(_startRecent);

        // footer
        page.AddChild(new HSeparator());
        _startScreenFoot = new HFlowContainer();
        _startScreenFoot.AddThemeConstantOverride("h_separation", 8);
        _startScreenFoot.AddThemeConstantOverride("v_separation", 6);
        var footL = new HBoxContainer();
        footL.AddThemeConstantOverride("separation", 8);
        var client = new Button { Text = "Set Client Folder…", CustomMinimumSize = new Vector2(StartFootW, 36), TooltipText = "Use another Rust install (the folder that contains Bundles)" };
        client.Pressed += OpenSetClientDialog;
        footL.AddChild(client);   // Settings and Upload Map are tiles now (last row, after Relay Server)
        _startScreenFoot.AddChild(footL);
        var footR = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Alignment = BoxContainer.AlignmentMode.End };
        footR.AddThemeConstantOverride("separation", 8);
        _startBack = new Button { Text = "Back to Map", CustomMinimumSize = new Vector2(StartFootW, 36), TooltipText = "Close the start screen (Esc)" };
        _startBack.Pressed += HideStartMenu;
        footR.AddChild(_startBack);
        var quit = new Button { Text = "Quit", CustomMinimumSize = new Vector2(StartFootW, 36) };
        quit.Pressed += () => AskThenQuit("start screen");   // FastQuit.cs
        footR.AddChild(quit);
        _startScreenFoot.AddChild(footR);
        page.AddChild(_startScreenFoot);

        var keys = new UiInputRelay { Name = "StartKeys", OnUnhandledKey = StartScreenKey };
        _startLayer.AddChild(keys);
        _startLayer.VisibilityChanged += StartScreenOnShown;
        GetViewport().SizeChanged += StartScreenLayout;
        StartScreenLayout();
        return true;
    }

    void StartScreenTile(string title, string desc, string icon, Color tint, Action act)
    {
        int n = _startScreenTiles.Count + 1;
        var b = new Button { CustomMinimumSize = new Vector2(0, 84), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = $"{title}: {desc}  (key {n})", Name = "Tile" + n };
        StartScreenBigButtonStyle(b, tint);
        var m = new MarginContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        m.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        foreach (var (k, v) in new[] { ("margin_left", 12), ("margin_right", 10), ("margin_top", 8), ("margin_bottom", 8) }) m.AddThemeConstantOverride(k, v);
        var hb = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        hb.AddThemeConstantOverride("separation", 12);
        var ic = new Control { CustomMinimumSize = new Vector2(44, 44), MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        ic.Draw += () => StartScreenDrawIcon(ic, icon, tint);
        hb.AddChild(ic);
        var vb = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Alignment = BoxContainer.AlignmentMode.Center };
        vb.AddThemeConstantOverride("separation", 2);
        var t = new Label { Text = title, MouseFilter = Control.MouseFilterEnum.Ignore, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(120, 0) };
        t.AddThemeFontSizeOverride("font_size", 16);
        vb.AddChild(t);
        var d = new Label { Text = desc, MouseFilter = Control.MouseFilterEnum.Ignore, AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = new Color(1, 1, 1, 0.62f), CustomMinimumSize = new Vector2(120, 0) };
        d.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(d);
        hb.AddChild(vb);
        var key = new Label { Text = n.ToString(), MouseFilter = Control.MouseFilterEnum.Ignore, Modulate = new Color(1, 1, 1, 0.35f), SizeFlagsVertical = Control.SizeFlags.ShrinkBegin };
        key.AddThemeFontSizeOverride("font_size", 11);
        hb.AddChild(key);
        m.AddChild(hb);
        b.AddChild(m);
        void Fit()
        {
            float h = Mathf.Max(_startScreenTileMin, hb.GetCombinedMinimumSize().Y + 16);
            if (!Mathf.IsEqualApprox(b.CustomMinimumSize.Y, h)) b.CustomMinimumSize = new Vector2(0, h);
        }
        b.Resized += Fit; hb.MinimumSizeChanged += Fit;
        _startScreenTexts.Add((b, t, d, Fit));
        b.Pressed += () => StartScreenRun(title, act);
        _terrainSetupGrid.AddChild(b);
        _startScreenTiles.Add((b, act));
    }

    void StartScreenRun(string what, Action act)
    {
        GD.Print($"[start] {what}");
        try { act(); }
        catch (Exception e) { GD.PrintErr("[start] " + e); ShowStartMenu($"{what} failed: {e.Message}"); }
    }

    static void StartScreenBigButtonStyle(Button b, Color tint)
    {
        StyleBoxFlat Sb(Color bg, Color border, int bw) => new()
        {
            BgColor = bg, BorderColor = border, BorderWidthLeft = bw, BorderWidthTop = bw, BorderWidthRight = bw, BorderWidthBottom = bw,
            CornerRadiusTopLeft = 8, CornerRadiusTopRight = 8, CornerRadiusBottomLeft = 8, CornerRadiusBottomRight = 8,
            ContentMarginLeft = 10, ContentMarginRight = 10, ContentMarginTop = 6, ContentMarginBottom = 6,
        };
        var edge = new Color(tint.R, tint.G, tint.B, 0.35f);
        b.AddThemeStyleboxOverride("normal", Sb(new Color(0.145f, 0.165f, 0.205f), edge, 1));
        b.AddThemeStyleboxOverride("hover", Sb(new Color(0.18f, 0.215f, 0.28f), tint, 1));
        b.AddThemeStyleboxOverride("pressed", Sb(new Color(0.22f, 0.32f, 0.46f), tint, 2));
        b.AddThemeStyleboxOverride("disabled", Sb(new Color(0.12f, 0.13f, 0.15f), new Color(1, 1, 1, 0.1f), 1));
        var f = Sb(new Color(0, 0, 0, 0), StartScreenAccent, 2); f.DrawCenter = false;
        b.AddThemeStyleboxOverride("focus", f);
    }

    VBoxContainer StartScreenCard(VBoxContainer parent, string title)
    {
        var p = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        p.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.12f, 0.135f, 0.165f), BorderColor = new Color(0.3f, 0.36f, 0.45f),
            BorderWidthLeft = 1, BorderWidthTop = 1, BorderWidthRight = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 8, CornerRadiusTopRight = 8, CornerRadiusBottomLeft = 8, CornerRadiusBottomRight = 8,
            ContentMarginLeft = 14, ContentMarginRight = 14, ContentMarginTop = 10, ContentMarginBottom = 12,
        });
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 8);
        vb.AddChild(SectionLabel(title));
        p.AddChild(vb);
        parent.AddChild(p);
        return vb;
    }

    // Two columns (tiles | new map + recent) on wide windows, one on narrow ones. The tiles take as many columns (3 to 6) as
    // it needs to show every tile and the buttons below without scrolling; a low window also shortens the descriptions.
    void StartScreenLayout() => StartScreenLayoutW(GetViewport().GetVisibleRect().Size);
    void StartScreenLayoutW(Vector2 view)
    {
        if (_startScreenPage == null || !IsInstanceValid(_startScreenPage)) return;
        float maxW = Mathf.Max(280f, view.X - 32f - 12f);   // margins + scroll bar
        float w = Mathf.Min(maxW, 1180f);
        bool two = w >= 860f;
        float left = two ? Mathf.Round(w * 0.64f) : w, right = two ? w - left - 16f : w;
        int cols = left >= 720f ? 3 : left >= 420f ? 2 : 1, lines = -1;   // -1: the whole description
        _startScreenTileMin = 84f;
        if (two)
        {
            float free = view.Y - 24f - 4f; int parts = 0;   // the height left for the tiles
            foreach (var c in _startScreenPage.GetChildren())
                if (c is Control k && k.Visible && k != _startScreenCols) { free -= k == _startError ? 44f : k.GetCombinedMinimumSize().Y; parts++; }
            free -= parts * 12f;
            bool fits = false;
            foreach (int ln in new[] { -1, 3, 2, 1, 0 })
            {
                float min = ln < 0 ? 84f : 60f, least = ln < 0 ? 235f : ln == 0 ? 180f : 205f;
                for (int n = cols; n <= 6 && !fits; n++)
                {
                    float r = Mathf.Clamp(maxW * 0.36f, 300f, 409f), l = Mathf.Min(maxW - r - 16f, n * 262f);
                    if (n == 3) { r = right; l = left; }
                    float tw = (l - (n - 1) * 8f) / n;
                    if (n > 3 && tw < least) break;
                    if (StartScreenTilesHeight(n, tw, ln, min) > free) continue;
                    fits = true; cols = n; lines = ln; left = l; right = r; _startScreenTileMin = min;
                }
                if (fits) break;
            }
            w = left + right + 16f;
        }
        foreach (var (b, _, d, fit) in _startScreenTexts)
        {
            d.Visible = lines != 0;
            d.MaxLinesVisible = lines > 0 ? lines : -1;
            d.TextOverrunBehavior = lines > 0 ? TextServer.OverrunBehavior.TrimWordEllipsis : TextServer.OverrunBehavior.NoTrimming;
            b.CustomMinimumSize = new Vector2(0, _startScreenTileMin);
            Callable.From(fit).CallDeferred();
        }
        _startScreenPage.CustomMinimumSize = new Vector2(w, 0);
        _startScreenCols.Columns = two ? 2 : 1;
        _startScreenLeft.CustomMinimumSize = new Vector2(left, 0);
        _terrainSetupRight.CustomMinimumSize = new Vector2(right, 0);
        _terrainSetupGrid.Columns = cols;
        if (_startScreenTitle != null) _startScreenTitle.CustomMinimumSize = new Vector2(Mathf.Max(100f, w - 90f), 0);
    }

    // The height of the tile grid with this many columns; lines = description lines shown (-1 all, 0 none).
    float StartScreenTilesHeight(int cols, float tileW, int lines, float min)
    {
        float textW = Mathf.Max(120f, tileW - 22f - 44f - 24f - 16f), sum = 0f, row = 0f;   // margins, icon, gaps, number
        for (int i = 0; i < _startScreenTexts.Count; i++)
        {
            var (_, t, d, _) = _startScreenTexts[i];
            float h = 16f + StartScreenTextHeight(t, 16, textW, -1) + (lines == 0 ? 0f : 2f + StartScreenTextHeight(d, 12, textW, lines));
            row = Mathf.Max(row, Mathf.Max(min, h));
            if (i % cols == cols - 1 || i == _startScreenTexts.Count - 1) { sum += row + (sum > 0f ? 8f : 0f); row = 0f; }
        }
        return sum;
    }
    static float StartScreenTextHeight(Label l, int size, float width, int lines)
    {
        var f = l.GetThemeFont("font"); int gap = l.GetThemeConstant("line_spacing");
        float line = f.GetHeight(size);
        int n = Mathf.Max(1, Mathf.RoundToInt(f.GetMultilineStringSize(l.Text, HorizontalAlignment.Left, width, size).Y / line));
        if (lines > 0) n = Mathf.Min(n, lines);
        return n * line + (n - 1) * gap;
    }

    bool StartScreenDialogOpen => _startScreenTop != null && _startScreenTop.GetChildren().OfType<Control>().Any(c => c.Visible);

    void StartScreenOnShown()
    {
        if (!StartMenuVisible) { StartScreenCloseDialogs(); return; }
        StartScreenLayout();
        Callable.From(() => { if (StartMenuVisible && !StartScreenDialogOpen && _startScreenTiles.Count > 0 && GetViewport().GuiGetFocusOwner() == null) _startScreenTiles[0].b.GrabFocus(); }).CallDeferred();
    }

    void StartScreenCloseDialogs()
    {
        if (_startScreenTop == null) return;
        foreach (var c in _startScreenTop.GetChildren().OfType<Control>()) c.Visible = false;
    }

    void StartScreenKey(InputEvent e)
    {
        if (!StartMenuVisible || e is not InputEventKey k || !k.Pressed || k.Echo || k.CtrlPressed || k.AltPressed) return;
        if (StartScreenDialogOpen || BusyActive) return;
        if (k.Keycode == Key.Escape && _startBack != null && _startBack.Visible) { GetViewport().SetInputAsHandled(); HideStartMenu(); return; }
        int n = k.Keycode >= Key.Key1 && k.Keycode <= Key.Key9 ? (int)(k.Keycode - Key.Key1) : k.Keycode >= Key.Kp1 && k.Keycode <= Key.Kp9 ? (int)(k.Keycode - Key.Kp1) : -1;
        if (n < 0 || n >= _startScreenTiles.Count) return;
        GetViewport().SetInputAsHandled();
        _startScreenTiles[n].b.GrabFocus();
        _startScreenTiles[n].b.EmitSignal(BaseButton.SignalName.Pressed);
    }

    // Small vector icons (no font glyphs needed).
    static void StartScreenDrawIcon(Control c, string kind, Color t)
    {
        var s = c.Size; float u = Mathf.Min(s.X, s.Y) / 44f;
        Vector2 P(float x, float y) => new(x * u + (s.X - 44 * u) * 0.5f, y * u + (s.Y - 44 * u) * 0.5f);
        var bg = new Color(t.R, t.G, t.B, 0.16f);
        c.DrawRect(new Rect2(P(0, 0), new Vector2(44, 44) * u), bg);
        var dim = new Color(t.R, t.G, t.B, 0.55f);
        switch (kind)
        {
            case "proc":
                c.DrawColoredPolygon(new[] { P(4, 36), P(17, 14), P(30, 36) }, dim);
                c.DrawColoredPolygon(new[] { P(16, 36), P(28, 18), P(40, 36) }, t);
                c.DrawCircle(P(34, 10), 4 * u, new Color(1f, 0.85f, 0.4f));
                break;
            case "open":
                c.DrawColoredPolygon(new[] { P(5, 12), P(17, 12), P(20, 15), P(39, 15), P(39, 34), P(5, 34) }, dim);
                c.DrawColoredPolygon(new[] { P(5, 34), P(10, 20), P(43, 20), P(39, 34) }, t);
                break;
            case "hm":
                for (int i = 0; i < 6; i++) { float g = 0.2f + i * 0.15f; c.DrawRect(new Rect2(P(5 + i * 5.6f, 30), new Vector2(5.6f, 8) * u), new Color(g, g, g)); }
                c.DrawPolyline(new[] { P(4, 27), P(12, 18), P(18, 22), P(27, 8), P(35, 19), P(40, 15) }, t, 2.5f * u);
                break;
            case "dem":
                c.DrawArc(P(22, 22), 15 * u, 0, Mathf.Tau, 32, t, 2.5f * u);
                c.DrawColoredPolygon(new[] { P(18, 14), P(31, 22), P(18, 30) }, t);
                break;
            case "sav":
                c.DrawRect(new Rect2(P(8, 7), new Vector2(28, 30) * u), dim);
                c.DrawRect(new Rect2(P(13, 7), new Vector2(17, 10) * u), t);
                c.DrawRect(new Rect2(P(12, 23), new Vector2(20, 11) * u), new Color(0.9f, 0.92f, 0.95f, 0.8f));
                break;
            case "png":
                var cols = new[] { t, dim, new Color(1f, 0.85f, 0.4f), new Color(0.5f, 0.8f, 1f), t, new Color(0.5f, 0.9f, 0.5f), dim, new Color(1f, 0.5f, 0.45f), t };
                for (int i = 0; i < 9; i++) c.DrawRect(new Rect2(P(7 + (i % 3) * 10.5f, 7 + (i / 3) * 10.5f), new Vector2(9, 9) * u), cols[i]);
                break;
            case "cpe":   // a block of ground with a building on it and the anchor pin
                c.DrawColoredPolygon(new[] { P(4, 32), P(22, 24), P(40, 32), P(22, 40) }, dim);
                c.DrawRect(new Rect2(P(14, 14), new Vector2(14, 16) * u), t);
                c.DrawColoredPolygon(new[] { P(12, 15), P(21, 7), P(30, 15) }, t);
                c.DrawLine(P(36, 8), P(36, 26), t, 2f * u); c.DrawCircle(P(36, 8), 3f * u, t);
                break;
            case "cbe":   // a walled base with a turret on the roof
                c.DrawRect(new Rect2(P(6, 20), new Vector2(32, 18) * u), dim);
                c.DrawRect(new Rect2(P(18, 28), new Vector2(8, 10) * u), t);
                c.DrawRect(new Rect2(P(6, 17), new Vector2(32, 3) * u), t);
                c.DrawRect(new Rect2(P(19, 9), new Vector2(7, 8) * u), t);
                c.DrawLine(P(25, 12), P(36, 8), t, 2.5f * u);
                break;
            case "bx":   // a box with files coming out of it
                c.DrawRect(new Rect2(P(6, 22), new Vector2(32, 16) * u), dim);
                c.DrawColoredPolygon(new[] { P(6, 22), P(12, 15), P(32, 15), P(38, 22) }, t);
                c.DrawRect(new Rect2(P(14, 6), new Vector2(9, 12) * u), new Color(0.9f, 0.92f, 0.95f, 0.85f));
                c.DrawRect(new Rect2(P(22, 9), new Vector2(9, 12) * u), t);
                break;
            case "item":   // a T-shirt
                c.DrawColoredPolygon(new[] { P(14, 13), P(19, 10), P(25, 10), P(30, 13), P(39, 21), P(33, 27), P(30, 24), P(30, 39), P(14, 39), P(14, 24), P(11, 27), P(5, 21) }, t);
                c.DrawColoredPolygon(new[] { P(18, 10), P(26, 10), P(24, 15), P(20, 15) }, dim);
                break;
            case "skin":   // a paint brush over a colour swatch
                c.DrawRect(new Rect2(P(6, 22), new Vector2(14, 14) * u), new Color(1f, 0.45f, 0.4f));
                c.DrawRect(new Rect2(P(14, 14), new Vector2(14, 14) * u), new Color(0.5f, 0.8f, 1f, 0.9f));
                c.DrawLine(P(24, 34), P(39, 9), dim, 4f * u);
                c.DrawColoredPolygon(new[] { P(20, 40), P(22, 31), P(28, 35) }, t);
                break;
            case "mon":
                c.DrawColoredPolygon(new[] { P(6, 38), P(6, 18), P(14, 12), P(20, 16), P(17, 24), P(21, 31), P(18, 38) }, t);
                c.DrawColoredPolygon(new[] { P(25, 38), P(28, 31), P(24, 24), P(27, 16), P(32, 12), P(38, 18), P(38, 38) }, dim);
                break;
            case "coop":
                c.DrawCircle(P(15, 15), 5.5f * u, t); c.DrawCircle(P(30, 15), 5.5f * u, dim);
                c.DrawColoredPolygon(new[] { P(5, 36), P(8, 25), P(22, 25), P(25, 36) }, t);
                c.DrawColoredPolygon(new[] { P(25, 36), P(23, 25), P(37, 25), P(40, 36) }, dim);
                break;
            case "set":   // a gear
                c.DrawCircle(P(22, 22), 11 * u, t);
                for (int k = 0; k < 8; k++) { float a = k * Mathf.Pi / 4f; var dir = new Vector2(Mathf.Cos(a), Mathf.Sin(a)); c.DrawLine(P(22, 22) + dir * 9 * u, P(22, 22) + dir * 16 * u, t, 5f * u); }
                c.DrawCircle(P(22, 22), 5 * u, new Color(0.13f, 0.15f, 0.19f));
                break;
            case "up":   // a cloud with an arrow going up
                c.DrawCircle(P(15, 26), 8 * u, dim); c.DrawCircle(P(25, 22), 10 * u, dim); c.DrawCircle(P(33, 28), 7 * u, dim);
                c.DrawRect(new Rect2(P(13, 26), new Vector2(22, 9) * u), dim);
                c.DrawLine(P(23, 38), P(23, 17), t, 3.5f * u);
                c.DrawColoredPolygon(new[] { P(16, 21), P(23, 12), P(30, 21) }, t);
                break;
            case "relay":
                c.DrawLine(P(22, 20), P(22, 39), t, 3 * u);
                c.DrawCircle(P(22, 18), 3.5f * u, t);
                c.DrawArc(P(22, 18), 9 * u, Mathf.Pi * 1.15f, Mathf.Pi * 1.85f, 12, dim, 2.5f * u);
                c.DrawArc(P(22, 18), 15 * u, Mathf.Pi * 1.15f, Mathf.Pi * 1.85f, 16, dim, 2.5f * u);
                break;
            case "tattoo":
                c.DrawCircle(P(22, 9), 5 * u, t);
                c.DrawRect(new Rect2(P(17, 15), new Vector2(10, 12) * u), t);
                c.DrawLine(P(17, 20), P(9, 29), t, 4 * u);
                c.DrawLine(P(27, 20), P(35, 29), t, 4 * u);
                c.DrawLine(P(20, 27), P(16, 40), t, 4 * u);
                c.DrawLine(P(24, 27), P(29, 40), t, 4 * u);
                var ink = new Color(1f, 0.45f, 0.6f);
                c.DrawLine(P(23, 21), P(31, 25), ink, 2.5f * u);
                c.DrawCircle(P(34, 29), 2.5f * u, ink);
                break;
            case "update":
                c.DrawCircle(P(22, 22), 3 * u, dim);
                c.DrawArc(P(22, 22), 12 * u, Mathf.Pi * 0.2f, Mathf.Pi * 1.75f, 24, t, 3 * u);
                c.DrawColoredPolygon(new[] { P(30, 6), P(39, 16), P(28, 17) }, t);
                break;
        }
    }

    // ---- shared helpers for the start flows ----
    // A centred dialog over the start screen: title, body box, buttons row. Esc / ✕ hide it.
    (PanelContainer win, VBoxContainer body, HBoxContainer buttons) TerrainSetupDialog(string name, string title, float width)
    {
        var top = StartScreenTop();
        StartScreenCloseDialogs();   // one flow at a time
        var old = top.GetNodeOrNull<PanelContainer>(name);
        old?.QueueFree();
        if (old != null) old.Name = name + "_old";
        var win = new PanelContainer { Name = name, Visible = false };
        win.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.11f, 0.125f, 0.155f), BorderColor = StartScreenAccent * new Color(1, 1, 1, 0.7f),
            BorderWidthLeft = 1, BorderWidthTop = 1, BorderWidthRight = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 8, CornerRadiusTopRight = 8, CornerRadiusBottomLeft = 8, CornerRadiusBottomRight = 8,
            ContentMarginLeft = 18, ContentMarginRight = 18, ContentMarginTop = 12, ContentMarginBottom = 14,
            ShadowColor = new Color(0, 0, 0, 0.5f), ShadowSize = 12,
        });
        var outer = new VBoxContainer(); outer.AddThemeConstantOverride("separation", 10);
        win.AddChild(outer);
        var hd = new HBoxContainer();
        var tl = new Label { Text = title, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        tl.AddThemeFontSizeOverride("font_size", 20);
        hd.AddChild(tl);
        var x = new Button { Text = "✕", Flat = true, CustomMinimumSize = new Vector2(36, 36), TooltipText = "Close (Esc)" };
        x.Pressed += () => win.Visible = false;
        hd.AddChild(x);
        outer.AddChild(hd);
        var scroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, SizeFlagsVertical = Control.SizeFlags.ExpandFill, FollowFocus = true };
        var body = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        body.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(body);
        outer.AddChild(scroll);
        var btns = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        btns.AddThemeConstantOverride("separation", 8);
        outer.AddChild(btns);
        win.GuiInput += e => { if (e is InputEventKey k && k.Pressed && k.Keycode == Key.Escape) { win.Visible = false; win.AcceptEvent(); } };
        win.SetMeta("s35w", width);
        win.VisibilityChanged += () => { if (win.Visible) Callable.From(() => StartScreenFit(win)).CallDeferred(); };
        GetViewport().SizeChanged += () => { if (IsInstanceValid(win) && win.Visible) StartScreenFit(win); };
        top.AddChild(win);
        return (win, body, btns);
    }

    void StartScreenFit(PanelContainer win, bool again = false)
    {
        if (!IsInstanceValid(win)) return;
        var vs = GetViewport().GetVisibleRect().Size;
        float want = (float)win.GetMeta("s35w");
        float w = Mathf.Min(want, vs.X - 16f);
        var body = win.GetChild(0).GetChild(1) as ScrollContainer;
        float contentH = (body?.GetChild(0) as Control)?.GetCombinedMinimumSize().Y ?? 300f;
        if (body?.GetChild(0) is Control bc && bc.GetChildren().OfType<ItemList>().Any()) contentH = Mathf.Max(contentH, 520f);   // lists take what is left
        float h = Mathf.Min(contentH + 130f, vs.Y - 16f);
        if (body != null) body.CustomMinimumSize = new Vector2(0, Mathf.Max(80f, h - 130f));
        win.Size = new Vector2(w, 0);
        win.ResetSize(); win.Size = new Vector2(w, win.Size.Y);
        win.Position = ((vs - win.Size) * 0.5f).Max(new Vector2(8, 8)).Round();
        if (!again) Callable.From(() => StartScreenFit(win, true)).CallDeferred();   // wrapped rows know their height once the width is set
    }

    static Button StartScreenBtn(HBoxContainer row, string text, Action a, bool primary = false, string tip = null)
    {
        var b = new Button { Text = text, CustomMinimumSize = new Vector2(Mathf.Max(96, text.Length * 9), 40), TooltipText = tip ?? "" };
        if (primary) StartScreenBigButtonStyle(b, StartScreenAccent);
        b.Pressed += a;
        row.AddChild(b);
        return b;
    }

    // A blank map of `size` with the loading overlay painted first; true when it is up.
    async System.Threading.Tasks.Task<bool> StartScreenBlank(int size, float baseY, string why)
    {
        size = ClampMapSize(size);   // MapSizeLimit.cs
        ShowLoading(why ?? "Creating new map…");
        await BusyFrames(2);
        try { NewMap(size, baseY); }
        catch (Exception e) { GD.PrintErr("[start] " + e); HideLoading(); ShowStartMenu("Could not create the map: " + e.Message); return false; }
        HideLoading();
        await BusyFrames(1);
        return _world != null && _heightSize == size;
    }

    FileDialog _startScreenDlg;
    void StartScreenPickFile(string title, string[] filters, Action<string> picked)
    {
        _startScreenDlg?.QueueFree();
        _startScreenDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = title, OkButtonText = "Open", Filters = filters };
        _startScreenDlg.FileSelected += p => { _startScreenDlg.Hide(); StartScreenRun(title, () => picked(p)); };
        AddChild(_startScreenDlg);
        _startScreenDlg.PopupCenteredRatio(0.7f);
    }
}
