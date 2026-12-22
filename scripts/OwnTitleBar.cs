using Godot;
using System;

namespace RustBuild;

// Dark title bar on Linux. The OS title bar on Linux is drawn by the window manager with its own theme; the X11 dark hints
// (TitleBarDark.cs) are only honoured by some (Mutter/KWin), not e.g. Xfwm4 / Muffin themes. So on Linux the main window
// is borderless and the menu bar row doubles as the title bar: drag its empty part to move the window (the window
// manager's own move, DisplayServer.WindowStartDrag → _NET_WM_MOVERESIZE), double-click to maximize / restore,
// ─ □ ✕ buttons at the top right, window edges resize (WindowStartResize). Full screen: no title bar, buttons hidden.
// Preferences ▸ Graphics ▸ System "Dark title bar (Linux)" turns it off (system title bar again). Windows keeps the DWM
// dark title bar; RUSTBUILD_OWN_TITLEBAR=1 runs the Linux branch on Windows for testing.
public partial class Main
{
    bool _ownTitleBarPref = true;
    bool _ownTitleOn;
    CanvasLayer _otbLayer;
    HBoxContainer _otbButtons;
    OtbButton _otbMax;
    OtbInput _otbInput;
    const float OtbBtnW = 40f;

    static bool OwnTitleBarSupported => (OperatingSystem.IsLinux() && DisplayServer.GetName() == "X11") || System.Environment.GetEnvironmentVariable("RUSTBUILD_OWN_TITLEBAR") == "1";

    // Room the window buttons take at the right end of the menu bar row (compass / fullscreen button sit left of it).
    float TitleBarReserve => _ownTitleOn && _otbButtons != null && _otbButtons.Visible ? OtbBtnW * 3 + 4 : 0f;

    void TitleBarLoadPrefs(ConfigFile cf)
    {
        _ownTitleBarPref = (bool)cf.GetValue("window2", "ownTitleBar", true);
        Callable.From(TitleBarApply).CallDeferred();
    }
    void TitleBarSavePrefs(ConfigFile cf) => cf.SetValue("window2", "ownTitleBar", _ownTitleBarPref);

    void TitleBarApply()
    {
        var w = GetWindow();
        if (w == null || Cli.Active) return;
        bool want = (_ownTitleBarPref && OwnTitleBarSupported) || BorderlessWindowed;   // WindowMode.cs: borderless windowed on any system
        if (want == _ownTitleOn && (!want || _otbLayer != null)) return;
        if (DisplayServer.GetScreenCount() == 0) { GetTree().CreateTimer(0.5).Timeout += TitleBarApply; return; }   // screens not enumerated yet (early boot): the frame change needs them
        _ownTitleOn = want;
        if (want && _otbLayer == null) TitleBarBuild();
        if (_otbLayer != null) _otbLayer.Visible = want;
        bool max = w.Mode == Window.ModeEnum.Maximized;
        if (max) w.Mode = Window.ModeEnum.Windowed;   // frame changed while windowed, then maximized again (X11 WMs otherwise keep the old frame gap)
        w.Borderless = want;
        if (max) w.Mode = Window.ModeEnum.Maximized;
        if (!want) DarkTitleBar(w);   // system title bar: dark hints where the WM supports them
        GD.Print($"[titlebar] own title bar {(want ? "on" : "off")} (display {DisplayServer.GetName()}, mode {w.Mode})");
    }

    void TitleBarBuild()
    {
        _otbLayer = new CanvasLayer { Name = "OwnTitleBar", Layer = 10 };   // above the start screen (9), below Preferences-over-start (11)
        AddChild(_otbLayer);
        _otbButtons = new HBoxContainer { Name = "WinButtons" };
        _otbButtons.AddThemeConstantOverride("separation", 0);
        _otbLayer.AddChild(_otbButtons);
        var min = new OtbButton(0) { TooltipText = "Minimize" };
        min.Pressed += () => GetWindow().Mode = Window.ModeEnum.Minimized;
        _otbMax = new OtbButton(1) { TooltipText = "Maximize / restore (or double-click the title bar)" };
        _otbMax.Pressed += TitleBarToggleMax;
        var close = new OtbButton(2) { TooltipText = "Close" };
        close.Pressed += () => AskThenQuit("title bar close");   // same as the window ✕
        foreach (var b in new[] { min, _otbMax, close }) _otbButtons.AddChild(b);
        _otbInput = new OtbInput { Name = "OwnTitleBarInput", M = this };
        AddChild(_otbInput);
    }

    void TitleBarToggleMax()
    {
        var w = GetWindow();
        if (BorderlessWindowed) { BorderlessFill(!BorderlessFilled()); return; }   // WindowMode.cs: fill the usable area / restore
        w.Mode = w.Mode == Window.ModeEnum.Maximized ? Window.ModeEnum.Windowed : Window.ModeEnum.Maximized;
    }

    float TitleBarHeight => _topBarBg != null ? TopBarH : Mathf.Max(26f, _menuBar != null ? _menuBar.Size.Y : 30f);   // TopBar.cs: the whole strip

    void TitleBarTick()
    {
        if (!_ownTitleOn || _otbButtons == null) return;
        var w = GetWindow();
        bool fs = w.Mode == Window.ModeEnum.Fullscreen || w.Mode == Window.ModeEnum.ExclusiveFullscreen;
        _otbButtons.Visible = !fs;
        if (!fs && !w.Borderless) w.Borderless = true;   // leaving full screen
        var vs = GetViewport().GetVisibleRect().Size;
        float h = TitleBarHeight;
        foreach (var c in _otbButtons.GetChildren()) if (c is OtbButton b) b.CustomMinimumSize = new Vector2(OtbBtnW, h);
        _otbButtons.Position = new Vector2(vs.X - OtbBtnW * 3, 0);
        if (_otbMax != null) { _otbMax.Restore = w.Mode == Window.ModeEnum.Maximized || (BorderlessWindowed && BorderlessFilled()); }
    }

    // What a left press at viewport position p does: "drag", "max" (double-click), "resize:<edge>", or "" (UI gets it).
    string TitleBarHit(Vector2 p, bool dbl, out DisplayServer.WindowResizeEdge edge)
    {
        edge = DisplayServer.WindowResizeEdge.Top;
        var w = GetWindow();
        if (!_ownTitleOn || w == null) return "";
        if (w.Mode == Window.ModeEnum.Fullscreen || w.Mode == Window.ModeEnum.ExclusiveFullscreen) return "";
        if (w.Mode == Window.ModeEnum.Windowed && !(BorderlessWindowed && BorderlessFilled()))
        {
            var e = TitleBarEdge();
            if (e.HasValue) { edge = e.Value; return "resize:" + e.Value; }
        }
        if (p.Y < 0 || p.Y > TitleBarHeight) return "";
        var hov = GetViewport().GuiGetHoveredControl();
        bool empty = hov == null || (hov is Label && hov.MouseFilter != Control.MouseFilterEnum.Stop) || hov is Panel   // a clickable label (grid cell, camera position: TopNavigation.cs) is UI, not drag space || hov is PanelContainer || hov is ColorRect || hov is TextureRect
            || (hov == _menuBar && p.X > _menuBar.GetGlobalRect().Position.X + _menuBar.GetCombinedMinimumSize().X);   // past its menus (the bar no longer starts at x 0: TopBar.cs)
        if (!empty) return "";
        return dbl ? "max" : "drag";
    }

    // Window edge under the mouse (screen pixels, 6 px band), windowed mode only.
    DisplayServer.WindowResizeEdge? TitleBarEdge()
    {
        int id = GetWindow().GetWindowId();
        return EdgeAt(DisplayServer.MouseGetPosition() - DisplayServer.WindowGetPosition(id), DisplayServer.WindowGetSize(id));
    }

    static DisplayServer.WindowResizeEdge? EdgeAt(Vector2I m, Vector2I sz)
    {
        const int B = 6;
        bool l = m.X >= 0 && m.X < B, r = m.X < sz.X && m.X >= sz.X - B, t = m.Y >= 0 && m.Y < B, b = m.Y < sz.Y && m.Y >= sz.Y - B;
        if (m.X < 0 || m.Y < 0 || m.X >= sz.X || m.Y >= sz.Y) return null;
        if (t && l) return DisplayServer.WindowResizeEdge.TopLeft;
        if (t && r) return DisplayServer.WindowResizeEdge.TopRight;
        if (b && l) return DisplayServer.WindowResizeEdge.BottomLeft;
        if (b && r) return DisplayServer.WindowResizeEdge.BottomRight;
        if (t) return DisplayServer.WindowResizeEdge.Top;
        if (b) return DisplayServer.WindowResizeEdge.Bottom;
        if (l) return DisplayServer.WindowResizeEdge.Left;
        if (r) return DisplayServer.WindowResizeEdge.Right;
        return null;
    }

    internal string OtbHit(Vector2 p, bool dbl, out DisplayServer.WindowResizeEdge edge) => TitleBarHit(p, dbl, out edge);
    internal void OtbToggleMax() => TitleBarToggleMax();
    internal void OtbTick() => TitleBarTick();
    internal DisplayServer.WindowResizeEdge? OtbEdge() => _ownTitleOn && GetWindow().Mode == Window.ModeEnum.Windowed && !(BorderlessWindowed && BorderlessFilled()) ? TitleBarEdge() : null;

    void TitleBarRows(Action<string, Control, string> row)
    {
        if (!OwnTitleBarSupported) return;
        var c = new CheckBox { ButtonPressed = _ownTitleBarPref };
        c.Toggled += on => { _ownTitleBarPref = on; TitleBarApply(); SavePrefs(); };
        _gfxRefresh.Add(() => c.SetPressedNoSignal(_ownTitleBarPref));
        row("Dark title bar (Linux)", c, "Rust Build draws its own dark title bar (drag the empty part of the menu bar, double-click to maximize; ─ □ ✕ at the top right). Untick to use the system title bar. Applied at once.");
    }



}

// Window button with drawn glyphs (no font dependency): 0 minimize, 1 maximize / restore, 2 close.
public partial class OtbButton : Button
{
    readonly int _kind;
    public bool Restore { get => _restore; set { if (_restore != value) { _restore = value; QueueRedraw(); } } }
    bool _restore;
    public OtbButton() { }
    public OtbButton(int kind)
    {
        _kind = kind;
        Flat = true;
        FocusMode = FocusModeEnum.None;
        MouseDefaultCursorShape = CursorShape.Arrow;
    }
    public override void _Draw()
    {
        var sz = Size;
        DrawRect(new Rect2(Vector2.Zero, sz), new Color(0.114f, 0.122f, 0.129f, 0.92f));   // #1D1F21, the Windows title bar colour
        if (IsHovered()) DrawRect(new Rect2(Vector2.Zero, sz), _kind == 2 ? new Color(0.78f, 0.16f, 0.14f) : new Color(1, 1, 1, 0.14f));
        var c = new Color(0.9f, 0.91f, 0.93f);
        var m = sz * 0.5f;
        float s = 5f;
        if (_kind == 0) DrawLine(m + new Vector2(-s, 0), m + new Vector2(s, 0), c, 1.4f);
        else if (_kind == 1)
        {
            if (!_restore) DrawRect(new Rect2(m - new Vector2(s, s), new Vector2(2 * s, 2 * s)), c, false, 1.4f);
            else
            {
                DrawRect(new Rect2(m - new Vector2(s, s - 2), new Vector2(2 * s - 2, 2 * s - 2)), c, false, 1.4f);
                DrawPolyline(new[] { m + new Vector2(-s + 2, -s + 2 - 2), m + new Vector2(-s + 2, -s), m + new Vector2(s, -s), m + new Vector2(s, s - 2), m + new Vector2(s - 2, s - 2) }, c, 1.4f);
            }
        }
        else { DrawLine(m + new Vector2(-s, -s), m + new Vector2(s, s), c, 1.4f); DrawLine(m + new Vector2(-s, s), m + new Vector2(s, -s), c, 1.4f); }
    }
    public override void _Notification(int what)
    {
        if (what == NotificationMouseEnter || what == NotificationMouseExit) QueueRedraw();
    }
}

// Title bar drag / double-click / edge resize, ahead of the UI and the 3-D view.
public partial class OtbInput : Node
{
    public Main M;
    bool _cursorSet;
    public override void _Process(double delta) => M?.OtbTick();
    public override void _Input(InputEvent ev)
    {
        if (M == null || Input.MouseMode == Input.MouseModeEnum.Captured) return;
        if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
        {
            string h = M.OtbHit(mb.Position, mb.DoubleClick, out var edge);
            if (h == "") return;
            GetViewport().SetInputAsHandled();
            if (h == "drag") DisplayServer.WindowStartDrag();
            else if (h == "max") M.OtbToggleMax();
            else if (h.StartsWith("resize")) DisplayServer.WindowStartResize(edge);
        }
        else if (ev is InputEventMouseMotion mm && mm.ButtonMask == 0)
        {
            var e = M.OtbEdge();
            if (e.HasValue)
            {
                DisplayServer.CursorSetShape(e.Value switch
                {
                    DisplayServer.WindowResizeEdge.Left or DisplayServer.WindowResizeEdge.Right => DisplayServer.CursorShape.Hsize,
                    DisplayServer.WindowResizeEdge.Top or DisplayServer.WindowResizeEdge.Bottom => DisplayServer.CursorShape.Vsize,
                    DisplayServer.WindowResizeEdge.TopLeft or DisplayServer.WindowResizeEdge.BottomRight => DisplayServer.CursorShape.Fdiagsize,
                    _ => DisplayServer.CursorShape.Bdiagsize,
                });
                _cursorSet = true;
                GetViewport().SetInputAsHandled();
            }
            else if (_cursorSet) { _cursorSet = false; DisplayServer.CursorSetShape(DisplayServer.CursorShape.Arrow); }
        }
    }
}
