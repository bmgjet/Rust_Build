using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// Floating windows resize by dragging their corners or edges.
// Each MakeFloating panel gets eight invisible grips (top-level controls under FloatRoot, so the PanelContainer neither
// lays them out nor counts them in its minimum) with resize cursors; the bottom-right one draws a small grip mark.
// When a window opens, its lists / trees / text areas / previews are set to expand so the content follows the size.
// Sizes persist per window in prefs [winsize] (positions stay in [winpos]); the chosen size is re-applied every frame
// (content changes that shrink a window to its minimum don't undo it) and clamped to min 220×140 or the content
// minimum, max the non-modal caps (WindowCaps.cs) and the screen. Reset Window Positions also resets sizes.
public partial class Main
{
    const float WinMinW = 120f, WinMinH = 60f, GripCorner = 18f, GripEdge = 8f;
    const int SideL = 1, SideR = 2, SideT = 4, SideB = 8;
    static readonly (int sides, Control.CursorShape cur)[] GripDefs =
    {
        (SideL | SideT, Control.CursorShape.Fdiagsize), (SideR | SideT, Control.CursorShape.Bdiagsize),
        (SideL | SideB, Control.CursorShape.Bdiagsize), (SideR | SideB, Control.CursorShape.Fdiagsize),
        (SideL, Control.CursorShape.Hsize), (SideR, Control.CursorShape.Hsize), (SideT, Control.CursorShape.Vsize), (SideB, Control.CursorShape.Vsize),
    };
    Dictionary<string, Vector2> _winSize;                                  // prefs [winsize]
    readonly Dictionary<string, Vector2> _winDefSize = new();               // size when first built (reset target)
    readonly Dictionary<PanelContainer, Control[]> _winGrips = new();
    readonly HashSet<PanelContainer> _winFlexed = new();
    Vector2 _winVs;
    PanelContainer _winResizing;

    void LoadWinSizes()
    {
        if (_winSize != null) return;
        _winSize = new();
        var cf = new ConfigFile();
        if (cf.Load(PrefsPath) != Error.Ok || !cf.HasSection("winsize")) return;
        foreach (var k in cf.GetSectionKeys("winsize"))
        {
            var v = cf.GetValue("winsize", k);
            if (v.VariantType == Variant.Type.Vector2) _winSize[k] = v.AsVector2();
        }
    }

    // SavePrefsUiPolish hook.
    void SaveWinSizes(ConfigFile cf)
    {
        LoadWinSizes();
        foreach (var kv in _winSize) cf.SetValue("winsize", kv.Key, kv.Value);
    }

    // OnFloatingMade hook.
    void AddWindowGrips(PanelContainer panel)
    {
        LoadWinSizes();
        if (_winGrips.ContainsKey(panel)) return;
        var root = panel.GetNodeOrNull<Control>("FloatRoot");
        if (root == null) return;
        var grips = new Control[GripDefs.Length];
        for (int i = 0; i < GripDefs.Length; i++)
        {
            var (sides, cur) = GripDefs[i];
            var g = new Control { Name = "Grip" + i, TopLevel = true, MouseFilter = Control.MouseFilterEnum.Stop, MouseDefaultCursorShape = cur, FocusMode = Control.FocusModeEnum.None };
            bool drag = false; Vector2 start = default; Rect2 r0 = default;
            g.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
                {
                    if (mb.Pressed) { drag = true; start = g.GetGlobalTransform() * mb.Position; r0 = new Rect2(panel.Position, panel.Size); _winResizing = panel; panel.MoveToFront(); WinFlex(panel, true); }
                    else if (drag) { drag = false; _winResizing = null; WinSaveRect(panel); }
                    g.AcceptEvent();
                }
                else if (ev is InputEventMouseMotion mm && drag)
                {
                    WinResizeTo(panel, sides, r0, g.GetGlobalTransform() * mm.Position - start);
                    g.AcceptEvent();
                }
            };
            root.AddChild(g);
            grips[i] = g;
        }
        _winGrips[panel] = grips;
        // grip mark in the bottom-right padding (drawn by FloatRoot under the content, so it never paints over other windows)
        root.Draw += () => { if (RollIs(panel)) return; var c = new Color(0.6f, 0.72f, 0.9f, 0.55f); var s = root.Size; for (int k = 1; k <= 3; k++) root.DrawLine(new Vector2(s.X - 2 - k * 4, s.Y - 2), new Vector2(s.X - 2, s.Y - 2 - k * 4), c, 1.2f); };
        Callable.From(() => { if (GodotObject.IsInstanceValid(panel)) _winDefSize.TryAdd(panel.Name, panel.Size); }).CallDeferred();
    }

    Vector2 WinClampSize(PanelContainer p, Vector2 s)
    {
        var vs = GetViewport().GetVisibleRect().Size;
        var min = p.GetCombinedMinimumSize();
        s = WinShrinkCheck(p, s, ref min);   // WindowShrinkReset.cs: smaller than the content = content scrolls
        min = new Vector2(Mathf.Max(min.X, WinMinW), Mathf.Max(min.Y, WinMinH));
        var max = new Vector2(Mathf.Min(MaxWinW(p), vs.X - 8f), Mathf.Min(MaxWinH(), vs.Y - 40f));
        return new Vector2(Mathf.Clamp(s.X, min.X, Mathf.Max(min.X, max.X)), Mathf.Clamp(s.Y, min.Y, Mathf.Max(min.Y, max.Y)));
    }

    void WinResizeTo(PanelContainer p, int sides, Rect2 r0, Vector2 d)
    {
        if (TornResize(p, sides, r0, d)) return;   // TornWindows.cs: own OS window
        float l = r0.Position.X, t = r0.Position.Y, r = r0.End.X, b = r0.End.Y;
        if ((sides & SideL) != 0) l += d.X;
        if ((sides & SideR) != 0) r += d.X;
        if ((sides & SideT) != 0) t += d.Y;
        if ((sides & SideB) != 0) b += d.Y;
        var sz = WinClampSize(p, new Vector2(r - l, b - t));
        float x = (sides & SideL) != 0 ? r0.End.X - sz.X : r0.Position.X;
        float y = (sides & SideT) != 0 ? r0.End.Y - sz.Y : r0.Position.Y;
        var vs = GetViewport().GetVisibleRect().Size;
        x = Mathf.Clamp(x, 0f, Mathf.Max(0f, vs.X - sz.X));
        y = Mathf.Clamp(y, 32f, Mathf.Max(32f, vs.Y - sz.Y));
        _winSize[p.Name] = sz;
        p.Size = sz;
        p.Position = new Vector2(x, y);
    }

    void WinSaveRect(PanelContainer p)
    {
        LoadWinPos();
        _winPos[p.Name] = p.Position;
        _winSize[p.Name] = p.Size;
        SavePrefs();
        GD.Print($"[ui] window '{p.Name}' resized to {p.Size.X:F0}x{p.Size.Y:F0}");
    }

    // Let the content follow a bigger window: lists, trees, text areas, tab pages, scroll areas and big previews expand
    // (and the containers between them and the window), so the extra room goes to them instead of empty space.
    void WinFlex(PanelContainer p, bool again = false)
    {
        if (!_winFlexed.Add(p) && !again) return;
        var pad = p.GetNodeOrNull<Control>("FloatRoot/Pad");
        if (pad == null) return;
        var flex = new List<Control>();
        WalkAll(pad, n =>
        {
            if (n is not Control c || c.TopLevel) return;
            bool f = c is Tree or ItemList or TextEdit or TabContainer or GraphEdit or SubViewportContainer
                || (c is RichTextLabel rt && !rt.FitContent) || (c is ScrollContainer && c.Name != "CapScroll" && c.Name != "ShrinkScroll")
                || (c is TextureRect tr && tr.CustomMinimumSize.X >= 120f && tr.StretchMode is TextureRect.StretchModeEnum.KeepAspectCentered or TextureRect.StretchModeEnum.KeepAspect or TextureRect.StretchModeEnum.Scale);
            if (f && !flex.Any(x => x.IsAncestorOf(c))) flex.Add(c);
        });
        foreach (var c in flex)
        {
            if (c is TextureRect) c.SizeFlagsStretchRatio = 0.5f;   // previews take less of the extra room than lists
            for (Control n = c; n != null && n != pad; n = n.GetParent() as Control)
            {
                var par = n.GetParent();
                if (par is VBoxContainer) n.SizeFlagsVertical |= Control.SizeFlags.Expand | Control.SizeFlags.Fill;
                else if (par is HBoxContainer) { n.SizeFlagsHorizontal |= Control.SizeFlags.Expand | Control.SizeFlags.Fill; n.SizeFlagsVertical |= Control.SizeFlags.Fill; }
                else if (par is ScrollContainer sc && sc.Name != "CapScroll" && sc.Name != "ShrinkScroll") break;
            }
        }
        if (flex.Count > 0 && !again) GD.Print($"[ui] window '{p.Name}': {flex.Count} part(s) follow the window size");
    }

    // UiThemeAndWindowsTick hook: a window can open bigger than its content needs (text that wrapped while it was laid
    // out, a width cap), so the content fills it from the start and not only after the first resize. Once more after a
    // second for windows that add their content after opening.
    readonly Dictionary<PanelContainer, ulong> _winFlexAgain = new();
    void WinFlexOnOpen(PanelContainer p, ulong now)
    {
        if (!_winFlexAgain.TryGetValue(p, out var at)) { _winFlexAgain[p] = now + 1000; WinFlex(p); }
        else if (at != 0 && now >= at) { _winFlexAgain[p] = 0; WinFlex(p, true); }
    }

    // NoticeTick hook (runs after Main._Process): grips follow their windows, chosen sizes stay applied and on screen.
    void WinResizeTick()
    {
        if (_winGrips.Count == 0) return;
        var vs = GetViewport().GetVisibleRect().Size;
        bool vsChanged = vs != _winVs; _winVs = vs;
        List<PanelContainer> dead = null;
        foreach (var (p, grips) in _winGrips)
        {
            if (!GodotObject.IsInstanceValid(p)) { (dead ??= new()).Add(p); continue; }
            if (!p.IsVisibleInTree()) continue;
            if (RollTick(p, grips)) continue;   // WindowRollup.cs: rolled up to the title bar
            if (_winSize.TryGetValue(p.Name, out var want) && _winDefSize.ContainsKey(p.Name) && p != _winResizing)
            {
                WinFlex(p);
                var sz = WinClampSize(p, want);
                if ((p.Size - sz).LengthSquared() > 0.25f) p.Size = sz;
            }
            if (vsChanged || p.Position.X + p.Size.X > vs.X + 0.5f || p.Position.Y + p.Size.Y > vs.Y + 0.5f) p.Position = ClampWinPos(p, p.Position);
            var r = p.GetGlobalRect();
            for (int i = 0; i < grips.Length; i++)
            {
                var g = grips[i]; if (!GodotObject.IsInstanceValid(g)) continue;
                int s = GripDefs[i].sides;
                bool corner = (s & (SideL | SideR)) != 0 && (s & (SideT | SideB)) != 0;
                Vector2 pos, size;
                if (corner)
                {
                    size = new Vector2(GripCorner, GripCorner);
                    pos = new Vector2((s & SideL) != 0 ? r.Position.X - 5f : r.End.X - GripCorner + 5f, (s & SideT) != 0 ? r.Position.Y - 5f : r.End.Y - GripCorner + 5f);
                }
                else if ((s & (SideL | SideR)) != 0)
                {
                    size = new Vector2(GripEdge, Mathf.Max(0f, r.Size.Y - 2f * GripCorner));
                    pos = new Vector2((s & SideL) != 0 ? r.Position.X - 4f : r.End.X - GripEdge + 4f, r.Position.Y + GripCorner);
                }
                else
                {
                    size = new Vector2(Mathf.Max(0f, r.Size.X - 2f * GripCorner), (s & SideT) != 0 ? 5f : GripEdge);
                    pos = new Vector2(r.Position.X + GripCorner, (s & SideT) != 0 ? r.Position.Y - 3f : r.End.Y - GripEdge + 4f);
                }
                if (g.Position != pos) g.Position = pos;
                if (g.Size != size) g.Size = size;
            }
        }
        if (dead != null) foreach (var p in dead) { _winGrips.Remove(p); _winFlexAgain.Remove(p); }
    }

    // Reset Window Positions hook: sizes back to how each window first opened.
    void ResetWindowSizes()
    {
        LoadWinSizes();
        _winSize.Clear();
        foreach (var p in _floatPanels)
            if (GodotObject.IsInstanceValid(p)) p.Size = _winDefSize.TryGetValue(p.Name, out var d) ? WinClampSize(p, d) : Vector2.Zero;
    }


    async Task DbgWindowResize(string namesCsv, bool reset)
    {
        var names = new HashSet<string>((namesCsv ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var lines = new List<string>(); int fails = 0;
        async Task Frames(int n) { for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
        var vs = GetViewport().GetVisibleRect().Size;
        float k = DisplayServer.WindowGetSize().X / vs.X;
        void Mouse(Vector2 at, bool? press)
        {
            InputEvent e = press == null ? new InputEventMouseMotion { Position = at * k, GlobalPosition = at * k, ButtonMask = MouseButtonMask.Left }
                : new InputEventMouseButton { Position = at * k, GlobalPosition = at * k, ButtonIndex = MouseButton.Left, Pressed = press.Value, ButtonMask = press.Value ? MouseButtonMask.Left : 0 };
            Input.ParseInputEvent(e);
        }
        async Task Drag(Control g, Vector2 d)
        {
            var c = g.GetGlobalRect().GetCenter();
            Mouse(c, true); await Frames(1);
            for (int s = 1; s <= 4; s++) { Mouse(c + d * (s / 4f), null); await Frames(1); }
            Mouse(c + d, false); await Frames(2);
        }
        try
        {
            var panels = _winGrips.Keys.Where(p => GodotObject.IsInstanceValid(p) && p.IsVisibleInTree() && (names.Count == 0 || names.Contains(p.Name))).ToList();
            if (panels.Count == 0) { _dbgAsync = "FAIL no visible windows"; return; }
            foreach (var p in panels)
            {
                p.MoveToFront();
                p.Position = new Vector2(60, 60); await Frames(2);
                var s0 = p.Size; var flex0 = WinFlexSizes(p);
                await Drag(_winGrips[p][3], new Vector2(140, 110));   // bottom-right corner
                var s1 = p.Size;
                var cap = WinClampSize(p, s0 + new Vector2(140, 110));
                bool grew = s1.X >= Mathf.Min(cap.X, s0.X + 100) - 1 && s1.Y >= Mathf.Min(cap.Y, s0.Y + 80) - 1;
                var flex1 = WinFlexSizes(p);
                bool flexGrew = flex1 > flex0 + 1f;
                float x0 = p.Position.X;
                await Drag(_winGrips[p][4], new Vector2(-40, 0));   // left edge: wider to the left, right edge stays
                bool left = p.Position.X < x0 - 1f || p.Size.X >= MaxWinW(p) - 1f;
                var s2 = p.Size; var pos2 = p.Position;
                await Drag(_winGrips[p][3], new Vector2(-4000, -4000));   // tiny: stops at the minimum
                var min = p.Size;
                bool minOk = min.X >= WinMinW - 0.5f && min.Y >= WinMinH - 0.5f && (min - p.GetCombinedMinimumSize()).X >= -0.5f;
                await Drag(_winGrips[p][3], s2 - min);   // back to the big size
                var s3 = p.Size;
                p.Visible = false; await Frames(2); p.Visible = true; await Frames(3);
                bool restored = (p.Size - s3).Length() < 2f && _winSize.TryGetValue(p.Name, out var saved) && (saved - s3).Length() < 2f;
                bool ok = grew && left && minOk && restored;
                if (!ok) fails++;
                lines.Add($"{(ok ? "ok" : "FAIL")} {p.Name}: {s0.X:F0}x{s0.Y:F0} -> {s1.X:F0}x{s1.Y:F0} (content {(flexGrew ? "follows" : "same")}) left={left} min={min.X:F0}x{min.Y:F0} restored={restored} {p.Size.X:F0}x{p.Size.Y:F0}");
            }
            var cf = new ConfigFile();
            bool inPrefs = cf.Load(PrefsPath) == Error.Ok && panels.All(p => cf.HasSectionKey("winsize", p.Name));
            if (!inPrefs) fails++;
            lines.Add($"prefs [winsize] {(inPrefs ? "ok" : "MISSING")}");
            if (reset)
            {
                ResetWindowPositions(); await Frames(3);
                bool back = panels.All(p => !_winSize.ContainsKey(p.Name) && (!_winDefSize.TryGetValue(p.Name, out var d) || (p.Size - WinClampSize(p, d)).Length() < 2f));
                if (!back) fails++;
                lines.Add($"reset sizes {(back ? "ok" : "FAIL")}: " + string.Join(", ", panels.Select(p => $"{p.Name} {p.Size.X:F0}x{p.Size.Y:F0}")));
            }
            _dbgAsync = (fails == 0 ? "ok " : $"FAIL({fails}) ") + $"{panels.Count} windows\n" + string.Join("\n", lines);
        }
        catch (Exception ex) { _dbgAsync = "FAIL exception " + ex.Message; }
    }

    float WinFlexSizes(PanelContainer p)
    {
        float a = 0;
        WalkAll(p, n => { if (n is Tree or ItemList or TextEdit or RichTextLabel or ScrollContainer or TabContainer && n is Control c && c.IsVisibleInTree()) a += c.Size.X * c.Size.Y / 1000f; });
        return a;
    }
}

public partial class Main
{
}
