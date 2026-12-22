using Godot;
using System;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Roll-up windows. Every window (batch 22; first only those whose ✕ ends a mode) gets a "–" button left of the ✕: the window shrinks to its title bar
// (still draggable, torn-out windows too; the ✕ still ends the mode as before); "+" or a double-click on the title opens it
// again at its remembered size. A rolled bar dropped near the top or bottom edge snaps to it. Remembered per window in
// prefs [winroll]. Hooks: OnFloatingMade (attach), WinResizeTick (keep the bar height, hide the grips), OnFloatDragEnd
// (snap), SavePrefsUiPolish (save).
public partial class Main
{
    readonly HashSet<PanelContainer> _rollable = new();
    readonly HashSet<PanelContainer> _rolled = new();
    readonly Dictionary<PanelContainer, float> _rollMinY = new();   // a panel's own minimum height, parked while rolled up
    readonly HashSet<PanelContainer> _rollBottom = new();   // rolled at the bottom edge: stays on it while the bar height settles
    readonly Dictionary<PanelContainer, Button> _rollBtns = new();
    readonly Dictionary<PanelContainer, Vector2> _rollPrev = new();   // size before rolling up (windows without a chosen size open like that again)
    HashSet<string> _rollPrefs;
    const float RollSnapPx = 48f;

    void RollPrefsLoad()
    {
        if (_rollPrefs != null) return;
        _rollPrefs = new();
        var cf = new ConfigFile();
        if (cf.Load(PrefsPath) != Error.Ok || !cf.HasSection("winroll")) return;
        foreach (var k in cf.GetSectionKeys("winroll")) if (cf.GetValue("winroll", k).AsBool()) _rollPrefs.Add(k);
    }

    // SavePrefsUiPolish hook.
    void SaveWinRolls(ConfigFile cf)
    {
        RollPrefsLoad();
        if (cf.HasSection("winroll")) cf.EraseSection("winroll");
        foreach (var n in _rollPrefs) cf.SetValue("winroll", n, true);
        foreach (var (k, v) in _foldPrefs) cf.SetValue("winfold", k, v);
    }

    // ---------------------------------------------------------------- collapsible sections inside a window
    // A flat "▸ Title" toggle that shows / hides body; open or closed is remembered (prefs [winfold] key). The window
    // fits its height to the new content (a remembered height would leave a gap or cut the list off; width stays).
    readonly Dictionary<string, bool> _foldPrefs = new();
    readonly Dictionary<Button, Func<string>> _foldTitles = new();
    bool _foldLoaded;

    Button FoldHeader(PanelContainer win, string key, Func<string> title, Control body, bool defOpen)
    {
        if (!_foldLoaded)
        {
            _foldLoaded = true;
            var cf = new ConfigFile();
            if (cf.Load(PrefsPath) == Error.Ok && cf.HasSection("winfold")) foreach (var k in cf.GetSectionKeys("winfold")) _foldPrefs[k] = cf.GetValue("winfold", k).AsBool();
        }
        bool open = _foldPrefs.TryGetValue(key, out var v) ? v : defOpen;
        var b = new Button { Flat = true, ToggleMode = true, ButtonPressed = open, FocusMode = Control.FocusModeEnum.None, Alignment = HorizontalAlignment.Left, TooltipText = "Show / hide this part of the window" };
        _foldTitles[b] = title;
        b.Toggled += on =>
        {
            body.Visible = on; FoldRetitle(b);
            _foldPrefs[key] = on;
            WinFitHeight(win);
            SavePrefs();
        };
        body.Visible = open; FoldRetitle(b);
        return b;
    }

    void FoldRetitle(Button b) { if (_foldTitles.TryGetValue(b, out var f)) b.Text = (b.ButtonPressed ? "▾ " : "▸ ") + f(); }

    // the window's height follows its content again (keeps the chosen width)
    void WinFitHeight(PanelContainer p)
    {
        if (p == null || !GodotObject.IsInstanceValid(p)) return;
        LoadWinSizes();
        if (_winSize.TryGetValue(p.Name, out var ws)) _winSize[p.Name] = new Vector2(ws.X, 0);
        p.Size = new Vector2(p.Size.X, 0);
        Callable.From(() => { if (GodotObject.IsInstanceValid(p) && !RollIs(p)) p.Size = new Vector2(p.Size.X, 0); }).CallDeferred();   // after the minimum size settled
    }

    // OnFloatingMade hook.
    void RollAttach(PanelContainer panel, Button close)
    {
        if (_rollable.Contains(panel)) return;   // every window (batch 22)
        var hb = close?.GetParent() as HBoxContainer;
        var bar = panel.GetNodeOrNull<Control>("FloatRoot/TitleBar");
        if (hb == null || bar == null) return;
        RollPrefsLoad();
        _rollable.Add(panel);
        var b = new Button { Text = "–", Flat = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "Roll up to the title bar (double-click the title does the same). Drag the bar to the top or bottom edge to keep it out of the way." };
        b.Pressed += () => { RollSet(panel, !RollIs(panel)); };
        hb.AddChild(b);
        hb.MoveChild(b, close.GetIndex());
        _rollBtns[panel] = b;
        bar.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && mb.Pressed && mb.DoubleClick)
                Callable.From(() => { if (GodotObject.IsInstanceValid(panel)) RollSet(panel, !RollIs(panel)); }).CallDeferred();
        };
        if (_rollPrefs.Contains(panel.Name)) Callable.From(() =>
        {
            if (!GodotObject.IsInstanceValid(panel)) return;
            RollSet(panel, true, false);
            // the remembered spot was clamped for the full height: put the bar back there once it has its bar height
            LoadWinPos();
            if (_winPos.TryGetValue(panel.Name, out var at))
                GetTree().CreateTimer(0.1).Timeout += () => { if (GodotObject.IsInstanceValid(panel) && RollIs(panel) && !_torn.ContainsKey(panel)) panel.Position = ClampWinPos(panel, at); };
        }).CallDeferred();
    }

    bool RollIs(PanelContainer p) => _rolled.Contains(p);

    void RollSet(PanelContainer p, bool on, bool save = true)
    {
        if (!_rollable.Contains(p) || RollIs(p) == on) return;
        var pad = p.GetNodeOrNull<Control>("FloatRoot/Pad");
        if (pad == null) return;
        float bottom = p.Position.Y + p.Size.Y;
        var vs = GetViewport().GetVisibleRect().Size;
        bool atBottom = !_torn.ContainsKey(p) && bottom >= vs.Y - 2f;
        if (on) _rolled.Add(p); else _rolled.Remove(p);
        pad.Visible = !on;
        if (on) { _rollMinY[p] = p.CustomMinimumSize.Y; p.CustomMinimumSize = new Vector2(p.CustomMinimumSize.X, 0); }
        else if (_rollMinY.Remove(p, out var my)) p.CustomMinimumSize = new Vector2(p.CustomMinimumSize.X, my);
        if (_rollBtns.TryGetValue(p, out var b)) { b.Text = on ? "+" : "–"; b.TooltipText = on ? "Open the window again (double-click the title does the same)." : "Roll up to the title bar (double-click the title does the same). Drag the bar to the top or bottom edge to keep it out of the way."; }
        if (_winGrips.TryGetValue(p, out var grips)) foreach (var g in grips) if (GodotObject.IsInstanceValid(g)) g.Visible = !on;
        LoadWinSizes();
        if (on) { _rollPrev[p] = p.Size; p.Size = new Vector2(p.Size.X, 0); }
        else
        {
            var want = _winSize.TryGetValue(p.Name, out var ws) ? ws : _rollPrev.Remove(p, out var pv) && pv.Y > 48f ? pv : _winDefSize.TryGetValue(p.Name, out var ds) ? ds : new Vector2(p.Size.X, 0);
            p.Size = WinClampSize(p, want);
        }
        // a window at the bottom edge rolls down onto it; a bar parked there opens upwards
        if (on) { if (atBottom) _rollBottom.Add(p); else _rollBottom.Remove(p); }
        else if (!_torn.ContainsKey(p) && (_rollBottom.Remove(p) || bottom >= vs.Y - 2f)) p.Position = new Vector2(p.Position.X, Mathf.Max(32f, vs.Y - p.Size.Y));
        p.Position = ClampWinPos(p, p.Position);
        p.GetNodeOrNull<Control>("FloatRoot")?.QueueRedraw();
        RollPrefsLoad();
        if (on) _rollPrefs.Add(p.Name); else _rollPrefs.Remove(p.Name);
        if (save) { LoadWinPos(); _winPos[p.Name] = p.Position; SavePrefs(); }
        GD.Print($"[ui] window '{p.Name}' {(on ? "rolled up" : "opened")} ({p.Size.X:F0}x{p.Size.Y:F0} at {p.Position.X:F0},{p.Position.Y:F0})");
    }

    // WinResizeTick hook: true = rolled up (only the title bar; grips hidden; the chosen size waits for the unroll)
    bool RollTick(PanelContainer p, Control[] grips)
    {
        if (!_rolled.Contains(p)) return false;
        float h = p.GetCombinedMinimumSize().Y;
        if (Mathf.Abs(p.Size.Y - h) > 0.5f)
        {
            p.Size = new Vector2(p.Size.X, h);
            if (_rollBottom.Contains(p) && !_torn.ContainsKey(p)) p.Position = new Vector2(p.Position.X, GetViewport().GetVisibleRect().Size.Y - p.Size.Y);
        }
        foreach (var g in grips) if (GodotObject.IsInstanceValid(g) && g.Visible) g.Visible = false;
        var vs = GetViewport().GetVisibleRect().Size;
        if (p.Position.X + p.Size.X > vs.X + 0.5f || p.Position.Y + p.Size.Y > vs.Y + 0.5f) p.Position = ClampWinPos(p, p.Position);
        return true;
    }

    // OnFloatDragEnd hook: a rolled bar dropped near the top / bottom edge snaps onto it
    void RollSnap(PanelContainer p)
    {
        if (!_rolled.Contains(p) || _torn.ContainsKey(p)) return;
        var vs = GetViewport().GetVisibleRect().Size;
        const float top = 32f;
        _rollBottom.Remove(p);
        if (p.Position.Y < top + RollSnapPx) p.Position = new Vector2(p.Position.X, top);
        else if (p.Position.Y + p.Size.Y > vs.Y - RollSnapPx) { p.Position = new Vector2(p.Position.X, vs.Y - p.Size.Y); _rollBottom.Add(p); }
    }
}
