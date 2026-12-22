using Godot;
using System;
using System.Runtime.InteropServices;

namespace RustBuild;

// Dark OS title bars.
//  - Windows: DWM immersive dark mode + caption / text colours. The old boot code passed Godot's window ID (0) where DWM
//    wants the HWND, so it never applied; now the native handle (DisplayServer.WindowGetNativeHandle).
//  - Linux / X11: the window manager draws the title bar. GNOME (Mutter), Budgie, Cinnamon, MATE (Marco) and other GTK
//    based WMs pick the dark variant from the _GTK_THEME_VARIANT="dark" window property; KDE (KWin) colours it from
//    _KDE_NET_WM_COLOR_SCHEME (a colour scheme file: BreezeDark when installed). Both are set with libX11 on Godot's own
//    display connection. Under a Wayland session the editor runs through XWayland (project setting
//    display_server/driver.linuxbsd = x11), where the same properties apply. A WM without either hint keeps its theme.
// Applied to the main window at boot (torn-out tool windows, TornWindows.cs, are borderless: no OS title bar).
public partial class Main
{
    static string _darkTitleResult = "not applied";

    void DarkTitleBar(Window w)
    {
        if (w == null) return;
        int id = w.GetWindowId();
        if (id < 0) return;   // embedded window: no OS title bar
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var hwnd = (IntPtr)DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle, id);
                if (hwnd == IntPtr.Zero) { _darkTitleResult = "windows: no HWND"; return; }
                int caption = (0x21 << 16) | (0x1F << 8) | 0x1D, text = (0xD8 << 16) | (0xD8 << 8) | 0xD8;   // #1D1F21, light text
                _darkTitleResult = "windows: " + DwmDark.Apply(hwnd, caption, text);
            }
            else if (OperatingSystem.IsLinux() && DisplayServer.GetName() == "X11")
            {
                var dpy = (IntPtr)DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.DisplayHandle, id);
                var win = (ulong)DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle, id);
                if (dpy == IntPtr.Zero || win == 0) { _darkTitleResult = "x11: no display/window handle"; return; }
                _darkTitleResult = "x11: " + XDark.Apply(dpy, win, KdeDarkScheme());
            }
            else _darkTitleResult = $"{DisplayServer.GetName()}: not supported (window manager theme)";
        }
        catch (Exception ex) { _darkTitleResult = "failed: " + ex.Message; }
        GD.Print($"[titlebar] window {id}: {_darkTitleResult}");
    }

    static string KdeDarkScheme()
    {
        foreach (var dir in new[] { System.Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? System.IO.Path.Combine(System.Environment.GetEnvironmentVariable("HOME") ?? "", ".local/share"), "/usr/share", "/usr/local/share" })
        {
            var f = System.IO.Path.Combine(dir, "color-schemes", "BreezeDark.colors");
            if (System.IO.File.Exists(f)) return f;
        }
        return null;
    }

    static class DwmDark
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19, DWMWA_CAPTION_COLOR = 35, DWMWA_TEXT_COLOR = 36;

        public static string Apply(IntPtr hwnd, int caption, int text)
        {
            int on = 1;
            int r = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
            if (r != 0) r = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref on, sizeof(int));   // Windows 10 before 20H1
            int rc = DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));   // Windows 11 only
            DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
            return $"dark mode {(r == 0 ? "on" : $"hr=0x{r:X8}")}, caption colour {(rc == 0 ? "set" : "n/a (Windows 10)")}";
        }
    }

    static class XDark
    {
        const string Lib = "libX11.so.6";
        [DllImport(Lib)] static extern ulong XInternAtom(IntPtr display, string name, bool onlyIfExists);
        [DllImport(Lib)] static extern int XChangeProperty(IntPtr display, ulong w, ulong property, ulong type, int format, int mode, byte[] data, int nelements);
        [DllImport(Lib)] static extern int XFlush(IntPtr display);
        const int PropModeReplace = 0;

        public static string Apply(IntPtr dpy, ulong win, string kdeScheme)
        {
            ulong utf8 = XInternAtom(dpy, "UTF8_STRING", false);
            var v = System.Text.Encoding.UTF8.GetBytes("dark");
            XChangeProperty(dpy, win, XInternAtom(dpy, "_GTK_THEME_VARIANT", false), utf8, 8, PropModeReplace, v, v.Length);
            string res = "_GTK_THEME_VARIANT=dark";
            if (kdeScheme != null)
            {
                var s = System.Text.Encoding.UTF8.GetBytes(kdeScheme);
                XChangeProperty(dpy, win, XInternAtom(dpy, "_KDE_NET_WM_COLOR_SCHEME", false), XInternAtom(dpy, "STRING", false), 8, PropModeReplace, s, s.Length);
                res += ", _KDE_NET_WM_COLOR_SCHEME=" + kdeScheme;
            }
            XFlush(dpy);
            return res;
        }
    }

    // Verifier: what the main window got (Windows: reads DWMWA_USE_IMMERSIVE_DARK_MODE back).
    string DarkTitleState()
    {
        string s = $"{DisplayServer.GetName()}: {_darkTitleResult}";
        if (OperatingSystem.IsWindows())
        {
            var hwnd = (IntPtr)DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle, 0);
            s += $" | readback dark={DwmRead.Get(hwnd, 20)}";
        }
        return s;
    }

    static class DwmRead
    {
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
        public static int Get(IntPtr hwnd, int attr) => DwmGetWindowAttribute(hwnd, attr, out int v, sizeof(int)) == 0 ? v : -1;
    }
}
