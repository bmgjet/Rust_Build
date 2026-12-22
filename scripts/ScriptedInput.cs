using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Scripted input and window helpers shared by the built-in profilers, the window tour and the website capture tools:
// synthetic mouse / key events, frame waits, window lookups (moved out of the verifiers that first used them).
public partial class Main
{

    void LvLookAt(Vector3 target, Vector3 eye)
    {
        var fwd = (target - eye).Normalized();
        _yaw = Mathf.Atan2(-fwd.X, -fwd.Z); _pitch = Mathf.Asin(Mathf.Clamp(fwd.Y, -1f, 1f));
        _cam.GlobalPosition = eye; _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
    }

    void LvDrag(Vector2 a, Vector2 b, int steps = 8)
    {
        LvMove(a, a); LvBtn(a, MouseButton.Left, true); LvPath(a, b, steps); LvBtn(b, MouseButton.Left, false);
    }

    void LvPath(Vector2 a, Vector2 b, int steps)
    {
        var prev = a;
        for (int s = 1; s <= steps; s++) { var p = a.Lerp(b, s / (float)steps); LvMove(p, prev); prev = p; }
    }

    void LvKey(Key k, bool down)
    {
        Input.ParseInputEvent(new InputEventKey { Keycode = k, PhysicalKeycode = k, Pressed = down });
        Input.FlushBufferedEvents();
    }

    void LvMove(Vector2 p, Vector2 prev)
    {
        var st = GetViewport().GetScreenTransform(); var w = st * p;
        Input.ParseInputEvent(new InputEventMouseMotion { Position = w, GlobalPosition = w, Relative = w - st * prev, ButtonMask = Input.GetMouseButtonMask() });
        Input.FlushBufferedEvents();
    }

    void LvBtn(Vector2 p, MouseButton b, bool down, bool dbl = false)
    {
        var w = GetViewport().GetScreenTransform() * p;
        var flag = b == MouseButton.Left ? MouseButtonMask.Left : b == MouseButton.Right ? MouseButtonMask.Right : MouseButtonMask.Middle;
        var mask = Input.GetMouseButtonMask(); mask = down ? mask | flag : mask & ~flag;
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = b, Pressed = down, DoubleClick = dbl, Position = w, GlobalPosition = w, ButtonMask = mask });
        Input.FlushBufferedEvents();
    }

    Task LvFrames(int n)
    {
        var tcs = new TaskCompletionSource();
        int left = n;
        void Step() { if (--left <= 0) { GetTree().ProcessFrame -= Step; tcs.SetResult(); } }
        GetTree().ProcessFrame += Step;
        return tcs.Task;
    }

    // Capture helper: one brush frame of the active Terrain Tool (kind 0) or Terrain Painter (kind 1) stroke at a viewport
    // position, with the brush ring drawn there (the real strokes follow the OS cursor, which a script must not move).
    // end = commit the stroke as one undo step and give the ring back to the mouse.
    bool _brushScripted;

    static string SweepName(Node n) =>
        n is Window w ? $"dialog '{(string.IsNullOrEmpty(w.Title) ? w.Name : w.Title)}'" : n.GetNodeOrNull("FloatRoot/TitleBar")?.FindChildren("*", "Label", true, false).FirstOrDefault() is Label l ? $"'{l.Text}'" : $"'{n.Name}'";

    // Visible top-level UI: floating windows plus Godot Windows (file dialogs, confirmation dialogs, popups).
    HashSet<Node> SweepVisible()
    {
        var set = new HashSet<Node>();
        foreach (var p in _floatPanels) if (GodotObject.IsInstanceValid(p) && p.Visible) set.Add(p);
        if (_uiLayer != null)
            foreach (var c in _uiLayer.GetChildren()) if (c is Control ctl && ctl.Visible && c is PanelContainer) set.Add(c);
        foreach (var w in GetTree().Root.FindChildren("*", "Window", true, false).OfType<Window>())
            if (w.Visible && w is not PopupMenu) set.Add(w);
        return set;
    }

    static string WindowTourTitle(Control pc) => pc.GetNodeOrNull<Label>("FloatRoot/TitleBar")?.Text ?? pc.FindChildren("*", "Label", true, false).OfType<Label>().FirstOrDefault()?.Text ?? pc.Name;

    IEnumerable<Control> WindowTourOpenWindows()
    {
        foreach (var n in GetTree().Root.FindChildren("*", "", true, false))
        {
            if (n is PanelContainer pc && pc.IsVisibleInTree() && pc.GetNodeOrNull("FloatRoot") != null) yield return pc;
        }
    }

    public string DebugUiOpen(string key)
    {
        var e = WindowTourMenuLeaves().FirstOrDefault(x => x.path.Contains(key, StringComparison.OrdinalIgnoreCase));
        if (e.e == null) return "no menu " + key;
        e.e.Run(); return "ran " + e.path;
    }

    // every menu item that runs something, as "Top/Sub/Item" paths (MenuSpec)
    List<(string path, MenuEntry e)> WindowTourMenuLeaves()
    {
        var res = new List<(string, MenuEntry)>();
        void Walk(string pre, List<MenuEntry> items) { foreach (var e in items) { if (e.IsSep) continue; string p = pre + "/" + e.Label; if (e.Sub != null) Walk(p, e.Sub); else if (e.Run != null) res.Add((p, e)); } }
        foreach (var (t, items) in MenuSpec()) Walk(t, items);
        return res;
    }
}
