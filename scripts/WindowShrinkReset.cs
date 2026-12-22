using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Batch 22 window fixes:
//  • every tool window shrinks far below its content: the first time it is sized smaller than its content, the content
//    moves into a scroll area (ShrinkScroll) and the window's own minimum drops to the title bar + 120×60; reset undoes it
//  • every window gets the "–" roll-up button (WindowRollup.cs, was only on mode windows)
//  • per window reset (position, size, rolled up, other monitor) and "Reset all windows" in Preferences ▸ General
//  • torn-out windows stay on a monitor while dragged; the monitor of a hidden torn-out window is taken from its rect
//    (asking the OS for a window that does not exist logged "!windows.has(p_window) … INVALID_SCREEN")
//  • UI scale is staged in Preferences until Apply; the FPS limit applies at once, without the Graphics Apply
public partial class Main
{
    readonly HashSet<PanelContainer> _shrunk = new();
    readonly Dictionary<PanelContainer, Vector2> _shrinkMin = new();   // the panel's own minimum, parked while shrinkable
    ulong _windowFixesNoWrapFrame = ulong.MaxValue;   // resets clamp to the first size: no scroll area for that frame

    // OnFloatingMade hook: the title text clips (a long title no longer sets the window's minimum width).
    void WinTitleAttach(PanelContainer panel)
    {
        var lbl = panel.GetNodeOrNull("FloatRoot/TitleBar")?.FindChildren("*", "Label", true, false).OfType<Label>().FirstOrDefault();
        if (lbl == null) return;
        lbl.ClipText = true;
        lbl.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        lbl.CustomMinimumSize = new Vector2(24, lbl.CustomMinimumSize.Y);
        if (string.IsNullOrEmpty(lbl.TooltipText)) { lbl.TooltipText = lbl.Text; lbl.MouseFilter = Control.MouseFilterEnum.Pass; }
    }

    // Content moves into a scroll area so the window can be smaller than it. false = already done / not possible.
    bool WinShrinkWrap(PanelContainer p)
    {
        if (_shrunk.Contains(p) || RollIs(p)) return false;
        var pad = p.GetNodeOrNull<MarginContainer>("FloatRoot/Pad");
        if (pad == null) return false;
        var cap = pad.GetNodeOrNull<ScrollContainer>("CapScroll");   // WindowCaps.cs height cap: replaced by this one
        var kids = (cap != null && cap.GetChildCount() > 0 ? cap.GetChild(0) : pad).GetChildren().OfType<Control>().Where(c => c != cap).ToList();
        var sc = new ScrollContainer { Name = "ShrinkScroll", HorizontalScrollMode = ScrollContainer.ScrollMode.Auto, VerticalScrollMode = ScrollContainer.ScrollMode.Auto, FollowFocus = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        var inner = new MarginContainer { Name = "ShrinkInner", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        foreach (var m in new[] { "margin_left", "margin_right", "margin_top", "margin_bottom" }) inner.AddThemeConstantOverride(m, 0);
        sc.AddChild(inner);
        pad.AddChild(sc);
        foreach (var k in kids) k.Reparent(inner, false);
        if (cap != null) { pad.RemoveChild(cap); cap.QueueFree(); }
        _shrinkMin[p] = p.CustomMinimumSize;
        p.CustomMinimumSize = Vector2.Zero;
        _shrunk.Add(p);
        GD.Print($"[ui] window '{p.Name}' can shrink below its content ({kids.Count} part(s) scroll)");
        return true;
    }

    void WinShrinkUnwrap(PanelContainer p)
    {
        if (!_shrunk.Remove(p)) return;
        var pad = p.GetNodeOrNull<MarginContainer>("FloatRoot/Pad");
        var sc = pad?.GetNodeOrNull<ScrollContainer>("ShrinkScroll");
        if (sc != null && sc.GetChildCount() > 0)
        {
            foreach (var k in sc.GetChild(0).GetChildren().OfType<Control>().ToList()) k.Reparent(pad, false);
            pad.RemoveChild(sc); sc.QueueFree();
        }
        if (_shrinkMin.Remove(p, out var m)) p.CustomMinimumSize = m;
    }

    // The window's minimum as if its content did not scroll (fit-to-content size).
    Vector2 WinContentMin(PanelContainer p)
    {
        var min = p.GetCombinedMinimumSize();
        var sc = p.GetNodeOrNull<ScrollContainer>("FloatRoot/Pad/ShrinkScroll");
        if (sc == null || sc.GetChildCount() == 0) return min;
        var inner = sc.GetChild<Control>(0).GetCombinedMinimumSize();
        var own = _shrinkMin.TryGetValue(p, out var m) ? m : Vector2.Zero;
        var r = min - sc.GetCombinedMinimumSize() + inner;
        return new Vector2(Mathf.Max(r.X, own.X), Mathf.Max(r.Y, own.Y));
    }

    // WinClampSize hook: a size below the content minimum makes the window shrinkable; 0 = fit the content.
    Vector2 WinShrinkCheck(PanelContainer p, Vector2 s, ref Vector2 min)
    {
        if (!_shrunk.Contains(p))
        {
            bool below = (s.X != 0f && s.X < min.X - 0.5f) || (s.Y != 0f && s.Y < min.Y - 0.5f);   // 0 = fit the content
            // only a size the user chose: a grip drag, or the remembered size of one (other callers keep the content size)
            bool chosen = _winResizing == p || (_winSize != null && _winSize.TryGetValue(p.Name, out var ws) && (ws - s).LengthSquared() < 0.25f);
            if (!below || !chosen || _windowFixesNoWrapFrame == Engine.GetProcessFrames() || !WinShrinkWrap(p)) return s;
            min = p.GetCombinedMinimumSize();
        }
        var pad = p.GetNodeOrNull<MarginContainer>("FloatRoot/Pad");
        var sc = pad?.GetNodeOrNull<ScrollContainer>("ShrinkScroll");
        if (sc != null && sc.GetChildCount() > 0)   // content added later straight into the window (late builders): into the scroll area too
            foreach (var c in pad.GetChildren()) if (c is Control lc && lc != sc && !lc.TopLevel) lc.Reparent(sc.GetChild(0), false);
        if (s.X == 0f || s.Y == 0f) { var cm = WinContentMin(p); if (s.X == 0f) s.X = cm.X; if (s.Y == 0f) s.Y = cm.Y; }
        return s;
    }

    // ---------------------------------------------------------------- reset (Preferences ▸ General ▸ Windows)
    PanelContainer WinByName(string n) => _floatPanels.FirstOrDefault(p => GodotObject.IsInstanceValid(p) && p.Name == n);

    string WinTitle(string n)
    {
        var p = WinByName(n);
        var lbl = p?.GetNodeOrNull("FloatRoot/TitleBar")?.FindChildren("*", "Label", true, false).OfType<Label>().FirstOrDefault();
        if (lbl != null && lbl.Text.Length > 0) return lbl.Text;
        return FloatTitles.TryGetValue(n, out var t) ? t : HumanizeName(n);
    }

    // Every window with something remembered or built this session, by title.
    List<string> WinKnownNames()
    {
        LoadWinPos(); LoadWinSizes(); RollPrefsLoad(); TornPrefsLoad();
        var set = new HashSet<string>(_floatPanels.Where(GodotObject.IsInstanceValid).Select(p => (string)p.Name));
        set.UnionWith(_winPos.Keys); set.UnionWith(_winSize.Keys); set.UnionWith(_rollPrefs); set.UnionWith(_tornPrefs.Keys);
        WindowNamesDropAutoNames(set);   // WindowNames.cs
        return set.OrderBy(WinTitle, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // One window back to how it first opened: position, size, not rolled up, in the editor window.
    public void WinReset(string name, bool save = true)
    {
        LoadWinPos(); LoadWinSizes(); RollPrefsLoad(); TornPrefsLoad();
        _windowFixesNoWrapFrame = Engine.GetProcessFrames();
        var p = WinByName(name);
        if (p != null)
        {
            if (_torn.ContainsKey(p)) Dock(p, TornDockPos(p));
            if (RollIs(p)) RollSet(p, false, false);
            WinShrinkUnwrap(p);
        }
        _winPos.Remove(name); _winSize.Remove(name); _rollPrefs.Remove(name); _tornPrefs.Remove(name);
        if (p != null)
        {
            p.Size = _winDefSize.TryGetValue(name, out var d) ? WinClampSize(p, d) : Vector2.Zero;
            if (_winDefault.TryGetValue(name, out var at)) p.Position = ClampWinPos(p, at);
            if (!_torn.ContainsKey(p)) _winPos[name] = p.Position;
        }
        if (save) SavePrefs();
        GD.Print($"[ui] window '{name}' reset");
    }

    // ResetWindowPositions hook (Reset all windows): unrolled and not shrinkable any more.
    void WinResetExtras()
    {
        RollPrefsLoad();
        _windowFixesNoWrapFrame = Engine.GetProcessFrames();
        foreach (var p in _floatPanels.ToList())
        {
            if (!GodotObject.IsInstanceValid(p)) continue;
            if (RollIs(p)) RollSet(p, false, false);
            WinShrinkUnwrap(p);
        }
        _rollPrefs.Clear();
    }

    OptionButton _windowFixesPick;
    readonly List<string> _windowFixesNames = new();

    // Settings.cs hook: the Windows rows of Preferences ▸ General.
    void WinSettingsRows(VBoxContainer g)
    {
        SNote(g, "Every window can be dragged by its title bar and sized from its corners and edges (as small as you like: the content scrolls). \"–\" rolls a window up to its title bar; \"+\" or a double-click on the title opens it again. Position, size, rolled-up state and the set of open windows are remembered.");
        var hb = new HBoxContainer();
        _windowFixesPick = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "A window to reset" };
        var one = new Button { Text = "Reset this window", FocusMode = Control.FocusModeEnum.None, TooltipText = "Puts the chosen window back where and how big it first opened (and opens it if it was rolled up or on another monitor)." };
        one.Pressed += () =>
        {
            int i = _windowFixesPick.Selected;
            if (i < 0 || i >= _windowFixesNames.Count) return;
            WinReset(_windowFixesNames[i]);
            if (_status != null) _status.Text = $"Window \"{WinTitle(_windowFixesNames[i])}\" reset.";
        };
        hb.AddChild(_windowFixesPick); hb.AddChild(one);
        SRow(g, "Window", hb);
        _setRefresh.Add(WinPickRefresh);
        SButton(g, "Reset all windows", ResetWindowPositions, "Every window back where and how big it first opened, none rolled up, all inside the editor window.");
    }

    void WinPickRefresh()
    {
        if (_windowFixesPick == null) return;
        string keep = _windowFixesPick.Selected >= 0 && _windowFixesPick.Selected < _windowFixesNames.Count ? _windowFixesNames[_windowFixesPick.Selected] : null;
        _windowFixesNames.Clear(); _windowFixesNames.AddRange(WinKnownNames());
        _windowFixesPick.Clear();
        foreach (var n in _windowFixesNames) _windowFixesPick.AddItem(WinTitle(n));
        int k = keep != null ? _windowFixesNames.IndexOf(keep) : -1;
        if (_windowFixesNames.Count > 0) _windowFixesPick.Select(k >= 0 ? k : 0);
    }

    // ---------------------------------------------------------------- torn-out windows: valid monitor
    static int ScreenNearest(Vector2I pt)
    {
        int n = DisplayServer.GetScreenCount(), best = 0; long bd = long.MaxValue;
        for (int i = 0; i < n; i++)
        {
            var r = new Rect2I(DisplayServer.ScreenGetPosition(i), DisplayServer.ScreenGetSize(i));
            if (r.HasPoint(pt)) return i;
            long dx = Math.Max(Math.Max(r.Position.X - pt.X, pt.X - r.End.X), 0), dy = Math.Max(Math.Max(r.Position.Y - pt.Y, pt.Y - r.End.Y), 0);
            if (dx * dx + dy * dy < bd) { bd = dx * dx + dy * dy; best = i; }
        }
        return best;
    }

    // The monitor of a torn-out window; a hidden one has no OS window, so its remembered rect decides.
    static int TornScreen(Window w)
    {
        int n = DisplayServer.GetScreenCount();
        int id = w.GetWindowId(), sc = -1;
        if (w.Visible && id > 0 && DisplayServer.GetWindowList().Contains(id)) sc = DisplayServer.WindowGetCurrentScreen(id);
        if (sc < 0 || sc >= n) sc = ScreenNearest(w.Position + w.Size / 2);
        return Math.Clamp(sc, 0, Math.Max(0, n - 1));
    }

    // A torn-out window's position kept inside the usable area of the monitor under `at` (the cursor while dragging).
    static Vector2I TornKeepOnScreen(Vector2I pos, Vector2I size, Vector2I at)
    {
        if (DisplayServer.GetScreenCount() <= 0) return pos;
        var r = DisplayServer.ScreenGetUsableRect(ScreenNearest(at));
        if (r.Size.X <= 0 || r.Size.Y <= 0) return pos;
        return new Vector2I(Math.Clamp(pos.X, r.Position.X, Math.Max(r.Position.X, r.End.X - size.X)), Math.Clamp(pos.Y, r.Position.Y, Math.Max(r.Position.Y, r.End.Y - size.Y)));
    }

    // ---------------------------------------------------------------- UI scale: staged until Apply
    float _windowFixesPend = -1f;   // < 0 = nothing staged
    HSlider _windowFixesSlider; Button _windowFixesApply, _windowFixesRevert; Label _windowFixesVal;
    bool UiScaleDirty => _windowFixesPend > 0f && Mathf.Abs(_windowFixesPend - _uiScale) > 0.001f;

    // Settings.cs hook (replaces the live slider).
    void UiScaleSettingsRow(VBoxContainer g)
    {
        var hb = new HBoxContainer();
        _windowFixesVal = new Label { CustomMinimumSize = new Vector2(52, 0) };
        _windowFixesSlider = new HSlider { MinValue = 0.5, MaxValue = 3, Step = 0.05, CustomMinimumSize = new Vector2(110, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        _windowFixesApply = new Button { Text = "Apply", FocusMode = Control.FocusModeEnum.None, TooltipText = "Use the new UI scale now." };
        _windowFixesRevert = new Button { Text = "Revert", FocusMode = Control.FocusModeEnum.None, TooltipText = "Back to the UI scale in use." };
        _windowFixesSlider.ValueChanged += v => { _windowFixesVal.Text = $"{v * 100:F0} %"; if (_setSync) return; _windowFixesPend = (float)v; UiScaleSync(); };
        _windowFixesApply.Pressed += UiScaleApply;
        _windowFixesRevert.Pressed += () => { _windowFixesPend = -1f; UiScaleSync(); };
        _setRefresh.Add(UiScaleSync);
        hb.AddChild(_windowFixesSlider); hb.AddChild(_windowFixesVal); hb.AddChild(_windowFixesApply); hb.AddChild(_windowFixesRevert);
        SRow(g, "UI scale", hb, "Size of all text and windows. Changes are used when you press Apply.");
        UiFitSettingsRow(g);   // UiFitScreen.cs
        if (_prefsPanel != null) _prefsPanel.VisibilityChanged += () => { if (_prefsPanel != null && !_prefsPanel.Visible && UiScaleDirty) { _windowFixesPend = -1f; UiScaleSync(); } };
    }

    public void UiScaleApply()
    {
        if (!UiScaleDirty) return;
        _uiScale = Mathf.Clamp(_windowFixesPend, 0.5f, 3f);
        _windowFixesPend = -1f;
        ApplyPrefs();
        SavePrefs();
        UiScaleSync();
        GD.Print($"[ui] UI scale applied: {_uiScale * 100:F0} %");
    }

    void UiScaleSync()
    {
        if (_windowFixesSlider == null) return;
        bool dirty = UiScaleDirty;
        if (!dirty) _windowFixesPend = -1f;
        double v = dirty ? _windowFixesPend : _uiScale;
        bool s0 = _setSync; _setSync = true;
        try { _windowFixesSlider.SetValueNoSignal(v); } finally { _setSync = s0; }
        _windowFixesVal.Text = $"{v * 100:F0} %";
        _windowFixesApply.Disabled = !dirty; _windowFixesRevert.Disabled = !dirty;
        _windowFixesVal.AddThemeColorOverride("font_color", dirty ? new Color(1f, 0.78f, 0.35f) : new Color(1, 1, 1));
    }

    // ---------------------------------------------------------------- FPS limit: applied on its own, at once
    // GraphicsSettings.cs hook: the slider writes the staged and the live value together (no Apply, no other setting).
    void GfxFpsLive(int v)
    {
        Gs.FpsLimit = v;
        _gfxFpsLimit = v;
        Engine.MaxFps = v;
        SavePrefs();
    }


    async Task DbgWin(string keysCsv)
    {
        var fails = new List<string>(); var info = new List<string>();
        async Task Frames(int n) { for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
        try
        {
            var reg = WindowRegistry();
            var panels = new List<PanelContainer>();
            foreach (var key in keysCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var e = reg.FirstOrDefault(r => r.key == key);
                if (e.key == null) { fails.Add("no window " + key); continue; }
                e.open(); await Frames(3);
            }
            await Frames(3);
            foreach (var key in keysCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var p = _floatPanels.FirstOrDefault(q => GodotObject.IsInstanceValid(q) && q.IsVisibleInTree() && !panels.Contains(q) && reg.First(r => r.key == key).isOpen() && q.Visible && WindowRegistryPanel(key) == q);
                if (p != null) panels.Add(p); else fails.Add("window not open: " + key);
            }
            foreach (var p in panels)
            {
                string n = p.Name;
                WinReset(n, false); await Frames(3);
                var s0 = p.Size; var cmin = p.GetCombinedMinimumSize();
                // 1. minimise button on every window
                if (!_rollable.Contains(p) || !_rollBtns.ContainsKey(p)) fails.Add(n + ": no roll-up button");
                else
                {
                    RollSet(p, true); await Frames(3);
                    float hRolled = p.Size.Y;
                    RollSet(p, false); await Frames(3);
                    if (hRolled > 48f || (p.Size - s0).Length() > 2f) fails.Add($"{n}: roll up {hRolled:F0}px, back {p.Size} want {s0}");
                    else info.Add($"{n}: rolled {p.Size.X:F0}x{hRolled:F0}");
                }
                // 2. shrink far below the content
                var r0 = new Rect2(p.Position, p.Size);
                WinFlex(p);
                _winResizing = p; WinResizeTo(p, SideR | SideB, r0, new Vector2(-4000, -4000)); _winResizing = null; WinSaveRect(p); await Frames(3);
                var small = p.Size;
                bool smallOk = small.X <= WinMinW + 1f && small.Y <= WinMinH + 1f;
                if (!smallOk) fails.Add($"{n}: smallest {small} (content min was {cmin})");
                var sc = p.GetNodeOrNull<ScrollContainer>("FloatRoot/Pad/ShrinkScroll");
                if ((cmin.X > WinMinW + 1 || cmin.Y > WinMinH + 1) && sc == null) fails.Add(n + ": content does not scroll");
                // and big again: content fills the window
                r0 = new Rect2(p.Position, p.Size);
                _winResizing = p; WinResizeTo(p, SideR | SideB, r0, s0 + new Vector2(60, 40) - small); _winResizing = null; WinSaveRect(p); await Frames(4);
                if (sc != null && sc.GetChildCount() > 0)
                {
                    var inner = sc.GetChild<Control>(0);
                    if (inner.Size.X < sc.Size.X - 16f || inner.Size.Y < sc.Size.Y - 16f) fails.Add($"{n}: content {inner.Size} does not fill {sc.Size}");
                }
                info.Add($"{n}: {s0.X:F0}x{s0.Y:F0} (content {cmin.X:F0}x{cmin.Y:F0}) → {small.X:F0}x{small.Y:F0} → {p.Size.X:F0}x{p.Size.Y:F0}");
                // 3. remembered: size, position, rolled up
                if (_rollable.Contains(p)) RollSet(p, true);
                p.Position = ClampWinPos(p, new Vector2(140, 120)); OnFloatDragEnd(p);
                var cf = new ConfigFile(); cf.Load(PrefsPath);
                bool saved = cf.HasSectionKey("winsize", n) && cf.HasSectionKey("winpos", n) && cf.HasSectionKey("winroll", n);
                if (!saved) fails.Add(n + ": not all remembered (size/pos/rolled)");
                // 4. per-window reset
                WinReset(n); await Frames(3);
                cf = new ConfigFile(); cf.Load(PrefsPath);
                bool reset = !RollIs(p) && !_shrunk.Contains(p) && !cf.HasSectionKey("winsize", n) && !cf.HasSectionKey("winroll", n) && (p.Size - s0).Length() < 3f;
                if (!reset) fails.Add($"{n}: reset rolled={RollIs(p)} shrunk={_shrunk.Contains(p)} size {p.Size} want {s0}");
            }
            // 5. reset all
            foreach (var p in panels) { if (_rollable.Contains(p)) RollSet(p, true); }
            ResetWindowPositions(); await Frames(3);
            if (panels.Any(p => RollIs(p) || _shrunk.Contains(p))) fails.Add("reset all left windows rolled up / shrunk");
            // 6. torn-out window off every monitor: kept on one; hidden torn window: monitor from its rect
            if (TornSupported() && panels.Count > 0)
            {
                var p = panels[0];
                var off = new Vector2I(-5000, -3000);
                TearOut(p, off, false); await Frames(3);
                if (_torn.TryGetValue(p, out var t))
                {
                    bool on = TornOnScreen(t.W.Position) && TornOnScreen(t.W.Position + t.W.Size - Vector2I.One);
                    if (!on) fails.Add($"torn window off screen at {t.W.Position}");
                    // dragging past the screen edge
                    _dbgScreenMouse = new Vector2I(-200, 300); _tdPanel = p; _tdGrab = new Vector2I(30, 10);
                    FloatBarInput(p, p.GetNode<Control>("FloatRoot/TitleBar"), new InputEventMouseMotion { ButtonMask = MouseButtonMask.Left });
                    _tdPanel = null; _dbgScreenMouse = null;
                    if (!TornOnScreen(t.W.Position)) fails.Add($"dragged torn window left the screen: {t.W.Position}");
                    p.Visible = false; await Frames(3);
                    int sc = TornScreen(t.W);
                    if (sc < 0 || sc >= DisplayServer.GetScreenCount()) fails.Add("hidden torn window screen " + sc);
                    SavePrefs();   // used to log !windows.has(p_window) for the hidden window
                    info.Add($"torn at {t.W.Position}, hidden → screen {sc}");
                    p.Visible = true; await Frames(2);
                    Dock(p, TornDockPos(p)); SavePrefs();
                }
                else fails.Add("tear out failed");
            }
            // 7. UI scale waits for Apply
            if (_prefsPanel == null) BuildPreferencesPanel();
            OpenSettings("General"); await Frames(2);
            if (!_prefsPanel.Visible) OpenSettings("General");
            float ui0 = _uiScale, csf0 = GetWindow().ContentScaleFactor;
            double want = Mathf.Abs(ui0 - 1.25f) < 0.01f ? 1.1 : 1.25;
            _windowFixesSlider.Value = want; await Frames(2);
            bool staged = Mathf.IsEqualApprox(_uiScale, ui0) && Mathf.IsEqualApprox(GetWindow().ContentScaleFactor, csf0) && !_windowFixesApply.Disabled;
            _windowFixesApply.EmitSignal(BaseButton.SignalName.Pressed); await Frames(2);
            bool applied = Mathf.IsEqualApprox(_uiScale, (float)want) && Mathf.IsEqualApprox(GetWindow().ContentScaleFactor, UiContentScale()) && _windowFixesApply.Disabled;   // UiFitScreen.cs: × fit
            _windowFixesSlider.Value = 2.0; await Frames(1);
            _prefsPanel.Visible = false; await Frames(1);
            bool discarded = Mathf.IsEqualApprox(_uiScale, (float)want) && !UiScaleDirty;
            _prefsPanel.Visible = true;
            _windowFixesSlider.Value = ui0; _windowFixesApply.EmitSignal(BaseButton.SignalName.Pressed); await Frames(2);
            if (!staged || !applied || !discarded) fails.Add($"UI scale staged={staged} applied={applied} discarded on close={discarded}");
            info.Add($"UI scale: staged, applied {want * 100:F0} %, restored {_uiScale * 100:F0} %");
            // 8. FPS limit alone, at once (another staged change stays staged)
            OpenSettings("Graphics"); await Frames(2);
            if (!_prefsPanel.Visible) OpenSettings("Graphics");
            var fps = GfxRowControl<HSlider>("FPS limit"); var bright = GfxRowControl<HSlider>("Brightness");
            if (fps == null || bright == null) fails.Add("graphics rows not found");
            else
            {
                GfxRevert();
                int f0 = _gfxFpsLimit; float b0 = _gfxBright;
                bright.Value = Mathf.Abs(b0 - 1.2f) < 0.01f ? 1.1 : 1.2; await Frames(1);
                int fw = f0 == 60 ? 90 : 60;
                fps.Value = fw; await Frames(2);
                bool live = Engine.MaxFps == fw && _gfxFpsLimit == fw;
                bool other = Mathf.IsEqualApprox(_gfxBright, b0) && GfxDirty;
                var cf = new ConfigFile(); cf.Load(PrefsPath);
                bool savedF = (long)cf.GetValue("graphics", "fpsLimit", -1L) == fw;
                GfxRevert(); await Frames(1);
                bool kept = Engine.MaxFps == fw;
                fps.Value = f0; await Frames(1);
                if (!live || !other || !savedF || !kept) fails.Add($"FPS limit live={live} otherStaged={other} saved={savedF} keptAfterRevert={kept}");
                info.Add($"FPS limit {fw} applied alone (MaxFps {fw}), restored {Engine.MaxFps}");
            }
            _prefsPanel.Visible = false;
        }
        catch (Exception ex) { fails.Add("exception " + ex); }
        _dbgAsync = (fails.Count == 0 ? "ok " : $"FAIL({fails.Count}) " + string.Join("; ", fails) + " | ") + string.Join("; ", info);
        GD.Print("[wintitles] " + _dbgAsync);
    }

    PanelContainer WindowRegistryPanel(string key) => key switch
    {
        "undo" => _undoPanel, "seltools" => _selToolsPanel, "visfilter" => _visPanel, "io" => _ioPanel, "hierarchy" => _hier, "browser" => _browser,
        "inspector" => _insp, "group" => _groupPanel, "bulk" => _bulkPanel, "dup" => _dupPanel, "topology" => _customTopoPanel, "keys" => _keysPanel, "about" => _aboutPanel,
        _ => null,
    };
}
