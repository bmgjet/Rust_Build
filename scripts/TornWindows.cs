using Godot;
using System;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Floating windows on other monitors. Drag a tool window by its title bar out of the editor window and it becomes a real OS window (a
// borderless native Window, force_native, transient to the editor so it stays above it and minimises with it) that
// follows the cursor onto any monitor; drag it back over the editor and drop it there to dock it again. The panel itself
// moves into the Window, so its title bar, ✕, resize grips, contents and every Visible toggle keep working; the Window
// shows / hides with the panel (and the UI layer: play mode, cinematic preview), takes the editor's UI scale and the default theme; keys its controls don't use go to the
// editor (shortcuts). Saved in prefs [wintorn]: monitor + position on that monitor (+ its size): on the next start the
// window comes back there; a monitor that is gone (also while running) docks it into the editor instead. Display servers
// without movable OS windows (Wayland, mobile) keep every window inside the editor as before.
public partial class Main
{
    sealed class TornWin { public Window W; public PanelContainer P; }
    readonly Dictionary<PanelContainer, TornWin> _torn = new();
    Dictionary<string, string> _tornPrefs;   // name -> "screen,x,y,screenW,screenH"
    PanelContainer _tdPanel;                  // title-bar drag in progress
    Vector2I _tdGrab;                         // cursor − window top-left (screen pixels)
    bool _tdManual, _tdPending;               // _tdManual: torn out mid-drag, the editor window still holds the mouse
    UiInputRelay _tdEater;
    ServerSpawnsTicker _uiVerifyTicker;
    double _tornCheckT;
    float _uiK = 1f;
    Vector2I _trMouse0, _trWin0; Rect2 _trR0; PanelContainer _trPanel; bool _trDown;
    int _tornCount, _dockCount;
    Vector2I? _dbgScreenMouse;   // verifier: pretend the OS cursor is here (screen pixels)
    Vector2I ScreenMouse() => _dbgScreenMouse ?? DisplayServer.MouseGetPosition();

    void UiVerifyTickerEnsure()
    {
        if (_uiVerifyTicker != null) return;
        _uiVerifyTicker = new ServerSpawnsTicker { Name = "Ui9Ticker", OnTick = _ => { TornTick(); MinimapMoveTick(); } };
        AddChild(_uiVerifyTicker);
    }

    static bool TornSupported()
    {
        string n = DisplayServer.GetName();
        return DisplayServer.HasFeature(DisplayServer.Feature.Subwindows) && n != "Wayland" && n != "headless" && !OS.HasFeature("mobile");
    }

    bool TornAllowed(PanelContainer p) => TornSupported() && p.GetParent() == _uiLayer && !StartMenuVisible;

    // Screen pixels per UI unit of the editor window (canvas_items stretch).
    float UiScale()
    {
        var vs = GetViewport().GetVisibleRect().Size; var ws = DisplayServer.WindowGetSize();
        if (vs.X > 1f && ws.X > 1) _uiK = ws.X / vs.X;
        return _uiK;
    }

    static Rect2I MainWinRect() => new(DisplayServer.WindowGetPosition(), DisplayServer.WindowGetSize());
    static Vector2I TornPx(Control p, float k) => new(Mathf.CeilToInt(p.Size.X * k), Mathf.CeilToInt(p.Size.Y * k));
    Vector2I PanelScreenPos(Control p) => DisplayServer.WindowGetPosition() + (Vector2I)(p.GlobalPosition * UiScale()).Round();

    // The torn-out window holding this control, if any.
    TornWin TornOf(Node n)
    {
        for (; n != null; n = n.GetParent()) if (n is PanelContainer pc && _torn.TryGetValue(pc, out var t)) return t;
        return null;
    }

    // A point given in a control's own viewport → editor view coordinates (differs when the control is torn out).
    Vector2 ToMainView(Control c, Vector2 global)
    {
        var t = TornOf(c);
        if (t == null) return global;
        float k = UiScale();
        return (Vector2)(t.W.Position - DisplayServer.WindowGetPosition()) / k + global;
    }

    // LibOverUi hook: an editor view point covered by a torn-out window (a drop there must not place anything).
    bool TornCovers(Vector2 viewPos)
    {
        if (_torn.Count == 0) return false;
        var s = DisplayServer.WindowGetPosition() + (Vector2I)(viewPos * UiScale()).Round();
        foreach (var t in _torn.Values) if (GodotObject.IsInstanceValid(t.W) && t.W.Visible && new Rect2I(t.W.Position, t.W.Size).HasPoint(s)) return true;
        return false;
    }

    // LibShowMenu hook: a context menu for a control in a torn-out window opens in that window (native popup).
    bool TornPopup(PopupMenu m, Control src, Vector2 global)
    {
        var t = TornOf(src);
        if (t == null)
        {
            if (m.GetParent() != _uiLayer) m.Reparent(_uiLayer, false);
            return false;
        }
        if (m.GetParent() != t.W) m.Reparent(t.W, false);
        float k = UiScale();
        m.ContentScaleFactor = k;
        m.Position = t.W.Position + (Vector2I)(global * k).Round();
        m.Popup();
        return true;
    }

    // MakeFloating title-bar hook; true = handled here (the bar's own drag code doesn't see it).
    bool FloatBarInput(PanelContainer panel, Control bar, InputEvent ev)
    {
        bool torn = _torn.TryGetValue(panel, out var t);
        if (ev is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            var m = ScreenMouse();
            if (mb.Pressed)
            {
                _tdPanel = panel; _tdManual = false;
                _tdGrab = m - (torn ? t.W.Position : PanelScreenPos(panel));
                if (!torn) return false;
                bar.AcceptEvent();
                return true;
            }
            if (!torn) { _tdPanel = null; return false; }
            if (_tdPanel == panel) TornDragEnd(panel, m);
            _tdPanel = null;
            bar.AcceptEvent();
            return true;
        }
        if (ev is InputEventMouseMotion mm)
        {
            if ((mm.ButtonMask & MouseButtonMask.Left) == 0) return true;   // moving needs the button held (a drag cut by a tear-out stays stale in the bar)
            if (_tdPanel != panel) return torn;
            var m = ScreenMouse();
            if (torn) { t.W.Position = TornKeepOnScreen(m - _tdGrab, t.W.Size, m); bar.AcceptEvent(); return true; }
            if (!_tdPending && !MainWinRect().HasPoint(m) && TornAllowed(panel))
            {
                _tdPending = true;
                Callable.From(() => { _tdPending = false; if (_tdPanel == panel) TearOut(panel, ScreenMouse() - _tdGrab, true); }).CallDeferred();
                return true;
            }
            return _tdPending;
        }
        return false;
    }

    void TearOut(PanelContainer panel, Vector2I pos, bool dragging)
    {
        if (!GodotObject.IsInstanceValid(panel) || _torn.ContainsKey(panel) || !panel.IsInsideTree()) return;
        UiVerifyTickerEnsure();
        float k = UiScale();
        string title = panel.GetNodeOrNull("FloatRoot/TitleBar")?.FindChildren("*", "Label", true, false) is { Count: > 0 } ls && ls[0] is Label l ? l.Text : panel.Name;
        var w = new Window { Visible = false };   // force_native can only change while hidden (a new Window starts visible)
        w.Name = "Torn" + panel.Name; w.Title = title; w.Borderless = true; w.Transient = true; w.ForceNative = true; w.Unresizable = true;
        w.WrapControls = false; w.ContentScaleFactor = k; w.MinSize = Vector2I.One;
        w.CloseRequested += () => panel.Visible = false;
        AddChild(w);
        w.AddChild(new UiInputRelay { Name = "KeysToEditor", OnUnhandledKey = TornForwardKey });
        panel.Reparent(w, false);
        panel.Position = Vector2.Zero;
        _torn[panel] = new TornWin { W = w, P = panel };
        w.Size = TornPx(panel, k);
        w.Position = TornKeepOnScreen(pos, w.Size, dragging ? ScreenMouse() : pos + w.Size / 2);   // WindowShrinkReset.cs: on a monitor
        w.Visible = panel.Visible;
        if (dragging) { _tdManual = true; TornEaterEnsure(); }
        _tornCount++;
        GD.Print($"[torn] '{panel.Name}' → own window at {pos} ({w.Size.X}x{w.Size.Y}, screen {TornScreen(w)})");
    }

    void Dock(PanelContainer panel, Vector2 viewPos)
    {
        if (!_torn.Remove(panel, out var t)) return;
        if (GodotObject.IsInstanceValid(panel) && GodotObject.IsInstanceValid(_uiLayer))
        {
            if (panel.GetParent() != _uiLayer) panel.Reparent(_uiLayer, false);
            panel.Position = ClampWinPos(panel, viewPos);
            panel.MoveToFront();
            LoadWinPos(); _winPos[panel.Name] = panel.Position;
        }
        TornPrefsLoad(); _tornPrefs.Remove(panel.Name);
        if (GodotObject.IsInstanceValid(t.W)) t.W.QueueFree();
        _dockCount++;
        GD.Print($"[torn] '{panel.Name}' docked at {viewPos}");
    }

    void TornDragEnd(PanelContainer panel, Vector2I m)
    {
        if (!_torn.ContainsKey(panel)) return;
        if (MainWinRect().HasPoint(m))
        {
            var at = (Vector2)(m - _tdGrab - DisplayServer.WindowGetPosition()) / UiScale();
            Callable.From(() => { Dock(panel, at); SavePrefs(); }).CallDeferred();
            return;
        }
        TornRemember(panel);
        SavePrefs();
    }

    void TornEaterEnsure()
    {
        if (_tdEater != null) return;
        _tdEater = new UiInputRelay { Name = "TornDragEater", OnInput = TornEaterInput };
        AddChild(_tdEater);
    }

    // While a window torn out mid-drag follows the cursor, the editor window's mouse events belong to that drag.
    bool TornEaterInput(InputEvent e)
    {
        if (!_tdManual || e is not InputEventMouse) return false;
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && !mb.Pressed) TornManualEnd();
        return true;
    }

    void TornManualEnd()
    {
        _tdManual = false;
        var p = _tdPanel; _tdPanel = null;
        if (p != null && _torn.TryGetValue(p, out var t) && GodotObject.IsInstanceValid(t.W)) { t.W.Position = TornKeepOnScreen(ScreenMouse() - _tdGrab, t.W.Size, ScreenMouse()); TornDragEnd(p, ScreenMouse()); }
    }

    // Keys the torn-out window's controls didn't use: to the editor (its focused text field lets go first).
    void TornForwardKey(InputEvent e)
    {
        if (e is not InputEventKey || !IsInsideTree()) return;
        var root = GetTree().Root;
        root.GuiReleaseFocus();
        root.PushInput(e, false);
    }

    // WinResizeTo hook: a torn-out window grows from its left / top edge by moving the OS window (cursor in screen pixels).
    bool TornResize(PanelContainer p, int sides, Rect2 r0, Vector2 d)
    {
        if (!_torn.TryGetValue(p, out var t)) return false;
        float k = UiScale();
        var m = ScreenMouse();
        if (!_trDown || _trPanel != p || _trR0 != r0) { _trDown = true; _trPanel = p; _trR0 = r0; _trMouse0 = m; _trWin0 = t.W.Position; }
        var ds = (Vector2)(m - _trMouse0) / k;
        float l = 0f, tp = 0f, r = r0.Size.X, b = r0.Size.Y;
        if ((sides & SideL) != 0) l += ds.X;
        if ((sides & SideR) != 0) r += ds.X;
        if ((sides & SideT) != 0) tp += ds.Y;
        if ((sides & SideB) != 0) b += ds.Y;
        var sz = WinClampSize(p, new Vector2(r - l, b - tp));
        float x = (sides & SideL) != 0 ? r0.Size.X - sz.X : 0f, y = (sides & SideT) != 0 ? r0.Size.Y - sz.Y : 0f;
        _winSize[p.Name] = sz;
        p.Size = sz; p.Position = Vector2.Zero;
        t.W.Position = _trWin0 + new Vector2I(Mathf.RoundToInt(x * k), Mathf.RoundToInt(y * k));
        t.W.Size = TornPx(p, k);
        return true;
    }

    void TornTick()
    {
        if (!Input.IsMouseButtonPressed(MouseButton.Left)) { _trDown = false; if (_tdManual) TornManualEnd(); }
        if (_torn.Count == 0) return;
        float k = UiScale();
        List<PanelContainer> lost = null;
        foreach (var (p, t) in _torn)
        {
            if (!GodotObject.IsInstanceValid(p) || !GodotObject.IsInstanceValid(t.W) || p.GetParent() != t.W) { (lost ??= new()).Add(p); continue; }
            bool show = p.Visible && _uiLayer.Visible;   // play mode / cinematic preview hide the UI layer: these too
            if (t.W.Visible != show) t.W.Visible = show;
            if (!show) continue;
            if (!Mathf.IsEqualApprox(t.W.ContentScaleFactor, k)) t.W.ContentScaleFactor = k;
            if (p.Position != Vector2.Zero) p.Position = Vector2.Zero;
            var px = TornPx(p, k);
            if (t.W.Size != px) t.W.Size = px;
        }
        if (lost != null)
            foreach (var p in lost)
            {   // moved elsewhere by other code (e.g. Preferences over the start screen): forget the window
                var t = _torn[p]; _torn.Remove(p);
                if (GodotObject.IsInstanceValid(t.W)) t.W.QueueFree();
            }
        if (_tdManual && _tdPanel != null && _torn.TryGetValue(_tdPanel, out var dt)) dt.W.Position = TornKeepOnScreen(ScreenMouse() - _tdGrab, dt.W.Size, ScreenMouse());
        double now = Time.GetTicksMsec() / 1000.0;
        if (now < _tornCheckT || _tdPanel != null) return;
        _tornCheckT = now + 1.0;
        List<PanelContainer> off = null;
        foreach (var (p, t) in _torn) if (t.W.Visible && !TornOnScreen(t.W.Position + t.W.Size / 2)) (off ??= new()).Add(p);
        if (off != null) foreach (var p in off) { GD.Print($"[torn] '{p.Name}' is on no monitor any more → docked"); Dock(p, TornDockPos(p)); SavePrefs(); }
    }

    static bool TornOnScreen(Vector2I pt)
    {
        for (int i = 0; i < DisplayServer.GetScreenCount(); i++)
            if (new Rect2I(DisplayServer.ScreenGetPosition(i), DisplayServer.ScreenGetSize(i)).HasPoint(pt)) return true;
        return false;
    }

    Vector2 TornDockPos(PanelContainer p)
    {
        LoadWinPos();
        if (_winPos.TryGetValue(p.Name, out var v)) return v;
        return _winDefault.TryGetValue(p.Name, out var d) ? d : new Vector2(80, 80);
    }

    // View ▸ Windows ▸ Reset Window Positions hook: every window back into the editor.
    void TornDockAll()
    {
        foreach (var p in new List<PanelContainer>(_torn.Keys)) Dock(p, TornDockPos(p));
        TornPrefsLoad(); _tornPrefs.Clear();
    }

    // ---------------------------------------------------------------- prefs [wintorn]
    void TornPrefsLoad()
    {
        if (_tornPrefs != null) return;
        _tornPrefs = new();
        var cf = new ConfigFile();
        if (cf.Load(PrefsPath) != Error.Ok || !cf.HasSection("wintorn")) return;
        foreach (var k in cf.GetSectionKeys("wintorn")) _tornPrefs[k] = cf.GetValue("wintorn", k).AsString();
    }

    void TornRemember(PanelContainer p)
    {
        if (!_torn.TryGetValue(p, out var t) || !GodotObject.IsInstanceValid(t.W)) return;
        TornPrefsLoad();
        int sc = TornScreen(t.W);   // WindowShrinkReset.cs: a hidden torn window has no OS window to ask
        var rel = t.W.Position - DisplayServer.ScreenGetPosition(sc); var ss = DisplayServer.ScreenGetSize(sc);
        _tornPrefs[p.Name] = $"{sc},{rel.X},{rel.Y},{ss.X},{ss.Y}";
    }

    // SavePrefsUiPolish hook.
    void SaveTornWindows(ConfigFile cf)
    {
        TornPrefsLoad();
        foreach (var p in _torn.Keys) TornRemember(p);
        foreach (var kv in _tornPrefs) cf.SetValue("wintorn", kv.Key, kv.Value);
    }

    // OnFloatingMade hook: a window that was on another monitor goes back there (after its remembered [winpos] is applied).
    void TornRestore(PanelContainer panel)
    {
        TornPrefsLoad();
        if (!_tornPrefs.TryGetValue(panel.Name, out var v)) return;
        UiVerifyTickerEnsure();
        Callable.From(() =>
        {
            if (!GodotObject.IsInstanceValid(panel) || _torn.ContainsKey(panel) || !panel.IsInsideTree()) return;
            if (!TornAllowed(panel) || !TornPlace(v, panel, out var pos))
            {
                _tornPrefs.Remove(panel.Name);
                GD.Print($"[torn] '{panel.Name}': its monitor is gone (or no OS windows here) → stays in the editor");
                return;
            }
            TearOut(panel, pos, false);
        }).CallDeferred();
    }

    // Saved monitor + position → screen position; false when that monitor no longer exists.
    bool TornPlace(string v, Control panel, out Vector2I pos)
    {
        pos = default;
        var a = v.Split(',');
        if (a.Length < 5 || !int.TryParse(a[0], out int sc) || !int.TryParse(a[1], out int x) || !int.TryParse(a[2], out int y)
            || !int.TryParse(a[3], out int sw) || !int.TryParse(a[4], out int sh)) return false;
        if (sc < 0 || sc >= DisplayServer.GetScreenCount()) return false;
        var sp = DisplayServer.ScreenGetPosition(sc); var ss = DisplayServer.ScreenGetSize(sc);
        if ((ss.X != sw || ss.Y != sh) && sw > 0 && sh > 0) { x = x * ss.X / sw; y = y * ss.Y / sh; }   // that monitor's resolution changed: same relative spot
        var px = TornPx(panel, UiScale());
        x = Math.Clamp(x, 0, Math.Max(0, ss.X - Math.Min(px.X, ss.X)));
        y = Math.Clamp(y, 0, Math.Max(0, ss.Y - Math.Min(px.Y, ss.Y)));
        pos = sp + new Vector2I(x, y);
        return true;
    }
}
