using Godot;
using System;

namespace RustBuild;

// View ▸ Window Mode: Windowed (the system frame), Borderless Windowed and Fullscreen, remembered in prefs [window2] mode.
// Borderless Windowed takes the system frame away and uses Rust Build's own title bar (OwnTitleBar.cs) on every system:
// drag the empty part of the menu bar to move, double-click or □ to fill the monitor's usable area (the taskbar stays
// visible) and back, window edges resize, ─ □ ✕ at the top right. Alt+Enter toggles Fullscreen and comes back to the
// mode it was in.
public partial class Main
{
    public const int WinWindowed = 0, WinBorderless = 1, WinFullscreen = 2;
    // Borderless Windowed is the default. A mode picked in View ▸ Window Mode / Alt+Enter is remembered as
    // chosen ([window2] chosen); prefs written before that always held "windowed" without anyone picking it, so prefs
    // without the flag start borderless too.
    int _winMode = WinBorderless, _winModeBack = WinBorderless;
    bool _winModeChosen;
    Rect2I? _bwRestore;   // borderless: the window's rect before it filled the screen

    bool BorderlessWindowed => _winMode == WinBorderless;

    void WindowModeLoadPrefs(ConfigFile cf)
    {
        _winModeChosen = (bool)cf.GetValue("window2", "chosen", false);
        _winMode = _winModeChosen ? Math.Clamp((int)(long)cf.GetValue("window2", "mode", (long)WinBorderless), 0, 2) : WinBorderless;
        _winModeBack = _winMode == WinFullscreen ? WinBorderless : _winMode;
        Callable.From(() => SetWindowMode(_winMode, false)).CallDeferred();
    }
    void WindowModeSavePrefs(ConfigFile cf) { cf.SetValue("window2", "mode", (long)_winMode); cf.SetValue("window2", "chosen", _winModeChosen); }

    public void SetWindowMode(int mode, bool save = true)
    {
        var w = GetWindow();
        if (w == null || Cli.Active) return;
        mode = Math.Clamp(mode, 0, 2);
        if (mode != WinFullscreen) _winModeBack = mode;
        _winMode = mode;
        switch (mode)
        {
            case WinFullscreen:
                w.Mode = Window.ModeEnum.Fullscreen;
                break;
            case WinBorderless:
                if (w.Mode is Window.ModeEnum.Fullscreen or Window.ModeEnum.ExclusiveFullscreen or Window.ModeEnum.Maximized) w.Mode = Window.ModeEnum.Windowed;
                TitleBarApply();          // own title bar on (OwnTitleBar.cs checks BorderlessWindowed)
                w.Borderless = true;
                BorderlessFill(true);     // starts filling the screen like a maximized window
                break;
            default:
                if (w.Mode is Window.ModeEnum.Fullscreen or Window.ModeEnum.ExclusiveFullscreen) w.Mode = Window.ModeEnum.Windowed;
                if (_bwRestore is Rect2I r && w.Mode == Window.ModeEnum.Windowed) { w.Position = r.Position; w.Size = r.Size; }
                _bwRestore = null;
                TitleBarApply();          // back to the system frame (or the Linux dark title bar)
                if (!_ownTitleOn) w.Borderless = false;
                break;
        }
        GD.Print($"[win] window mode: {new[] { "windowed", "borderless windowed", "fullscreen" }[mode]}");
        if (save) { _winModeChosen = true; SavePrefs(); }
    }

    // Borderless: fill the usable area of the monitor the window is on (true), or go back to the rect it had (false).
    void BorderlessFill(bool fill)
    {
        var w = GetWindow();
        int scr = w.CurrentScreen;
        var usable = DisplayServer.ScreenGetUsableRect(scr);
        if (fill)
        {
            if (_bwRestore == null && w.Size.X < usable.Size.X - 8) _bwRestore = new Rect2I(w.Position, w.Size);
            w.Position = usable.Position; w.Size = usable.Size;
        }
        else
        {
            var r = _bwRestore ?? new Rect2I(usable.Position + usable.Size / 8, usable.Size * 3 / 4);
            w.Position = r.Position; w.Size = r.Size; _bwRestore = null;
        }
    }

    // Borderless: does the window fill its screen's usable area (the "maximized" look)?
    bool BorderlessFilled()
    {
        var w = GetWindow();
        var u = DisplayServer.ScreenGetUsableRect(w.CurrentScreen);
        return Math.Abs(w.Position.X - u.Position.X) < 4 && Math.Abs(w.Position.Y - u.Position.Y) < 4 && Math.Abs(w.Size.X - u.Size.X) < 8 && Math.Abs(w.Size.Y - u.Size.Y) < 8;
    }

    void ToggleFullscreenMode() => SetWindowMode(_winMode == WinFullscreen ? _winModeBack : WinFullscreen);
}
