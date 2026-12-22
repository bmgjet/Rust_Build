using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// UI size on big / high-DPI screens. The UI is laid out on a
// 1600×900 canvas (project.godot, stretch canvas_items / expand) that Godot stretches to the window, so every panel
// took the same share of a 6K screen as of a laptop: ×3.7 there, almost twice Windows' own 200 %, and the canvas stayed
// ~1660×900, so windows ran into the screen caps exactly as on a laptop.
// Fit to screen (Preferences ▸ General, on by default): the stretch is capped at the screen's DPI scale (DPI / 96, at
// least 1.25 so 1080p laptops keep the old size exactly); the UI scale slider multiplies on top as before. It follows
// the main window (other monitor, un-maximize). When the canvas changes size, windows on the right / bottom half keep
// their distance to that edge (saved positions too: [general] uiCanvas is the canvas they were saved on).
public partial class Main
{
    bool _uiFit = true;
    Vector2 _uiCanvasSaved;   // canvas the [winpos] entries were saved on (zero = unknown / old prefs)
    const float UiFitMinTarget = 1.25f;

    static Vector2 UiBaseCanvas => new((int)ProjectSettings.GetSetting("display/window/size/viewport_width", 1600), (int)ProjectSettings.GetSetting("display/window/size/viewport_height", 900));

    // Factor on the content scale so the stretched UI is no bigger than the screen's DPI scale; 1 = no change.
    float UiFitFactor()
    {
        if (!_uiFit) return 1f;
        var ws = DisplayServer.WindowGetSize();
        var b = UiBaseCanvas;
        if (ws.X < 2 || ws.Y < 2 || b.X < 1 || b.Y < 1) return 1f;
        float stretch = Mathf.Min(ws.X / b.X, ws.Y / b.Y);
        int dpi = 96;
        try { dpi = DisplayServer.ScreenGetDpi(DisplayServer.WindowGetCurrentScreen()); } catch { }
        float target = Mathf.Max(UiFitMinTarget, dpi / 96f);
        return stretch > target ? target / stretch : 1f;
    }

    // The canvas the plain stretch gives this window (no fit): window / (stretch × UI scale).
    Vector2 UiCanvasUnfitted()
    {
        var ws = DisplayServer.WindowGetSize(); var b = UiBaseCanvas;
        float k = Mathf.Min(ws.X / b.X, ws.Y / b.Y) * Mathf.Clamp(_uiScale, 0.25f, 4f);
        return k > 0.01f ? new Vector2(ws.X / k, ws.Y / k) : Vector2.Zero;
    }

    float UiContentScale() => Mathf.Clamp(_uiScale * UiFitFactor(), 0.25f, 4f);

    void UiFitLoadPrefs(ConfigFile cf)
    {
        _uiFit = (bool)cf.GetValue("general", "uiFit", _uiFit);
        var v = cf.GetValue("general", "uiCanvas", Vector2.Zero);
        _uiCanvasSaved = v.VariantType == Variant.Type.Vector2 ? v.AsVector2() : Vector2.Zero;
    }

    void UiFitSavePrefs(ConfigFile cf)
    {
        cf.SetValue("general", "uiFit", _uiFit);
        cf.SetValue("general", "uiCanvas", GetViewport().GetVisibleRect().Size);
    }

    // ApplyPrefs tail: content scale, the window follow hook, windows re-anchored to the new canvas.
    bool _uiFitHooked;
    void UiFitApply()
    {
        var w = GetWindow();
        if (w == null) return;
        if (!_uiFitHooked) { _uiFitHooked = true; w.SizeChanged += () => Callable.From(UiFitApply).CallDeferred(); }
        var before = GetViewport().GetVisibleRect().Size;
        float k = UiContentScale();
        if (!Mathf.IsEqualApprox(w.ContentScaleFactor, k)) { w.ContentScaleFactor = k; GD.Print($"[ui] content scale {k:0.###} (UI scale {_uiScale * 100:F0} %, fit {UiFitFactor():0.###}) → canvas {GetViewport().GetVisibleRect().Size}"); }
        var after = GetViewport().GetVisibleRect().Size;
        if (before.DistanceTo(after) > 1f && before.X > 1f) UiReanchor(before, after);
    }

    // A position on `from` moved to `to`: right / bottom half windows keep their distance to that edge.
    static Vector2 UiAnchorPos(Vector2 pos, Vector2 size, Vector2 from, Vector2 to)
    {
        var c = pos + size * 0.5f;
        float x = c.X > from.X * 0.5f ? pos.X + (to.X - from.X) : pos.X;
        float y = c.Y > from.Y * 0.5f ? pos.Y + (to.Y - from.Y) : pos.Y;
        return new Vector2(x, y);
    }

    void UiReanchor(Vector2 from, Vector2 to)
    {
        int n = 0;
        _winHold.Clear();   // CompactWindows.cs: sizes held on the old canvas no longer apply
        foreach (var p in _floatPanels)
        {
            if (!GodotObject.IsInstanceValid(p) || _torn.ContainsKey(p)) continue;
            // a smaller canvas (other monitor, window made smaller): windows built for the big one fit the new caps
            if (to.Y < from.Y - 1f)
            {
                float maxH = MaxWinH(), maxW = MaxWinW(p);
                if (p.Size.Y > maxH || p.Size.X > maxW) p.Size = new Vector2(Mathf.Min(p.Size.X, maxW), Mathf.Min(p.Size.Y, maxH));
                if (_winSize != null && _winSize.TryGetValue(p.Name, out var ws0) && (ws0.Y > maxH || ws0.X > maxW)) _winSize[p.Name] = new Vector2(Mathf.Min(ws0.X, maxW), Mathf.Min(ws0.Y, maxH));
            }
            p.Position = ClampWinPos(p, UiAnchorPos(p.Position, p.Size, from, to)); n++;
        }
        if (_winPos != null)
            foreach (var k in _winPos.Keys.ToList())
                if (!_floatPanels.Any(p => GodotObject.IsInstanceValid(p) && p.Name == k)) _winPos[k] = UiAnchorPos(_winPos[k], UiSavedSize(k), from, to);
        if (_winPos != null) _uiCanvasSaved = to;   // before LoadWinPos: keep the canvas they were saved on, it moves them
        if (n > 0) GD.Print($"[ui] canvas {from} → {to}: {n} windows re-anchored");
    }

    Vector2 UiSavedSize(string name) => _winSize != null && _winSize.TryGetValue(name, out var s) ? s : new Vector2(320, 300);

    // LoadWinPos tail: positions saved on another canvas (other UI scale / screen) move with their edge.
    void UiFitLoadWinPos()
    {
        var now = GetViewport().GetVisibleRect().Size;
        if (_uiCanvasSaved.X < 1f && _uiFit)
        {
            _uiCanvasSaved = UiCanvasUnfitted();   // prefs from before fitting: saved on the plain stretch
            // sizes were chosen to squeeze windows onto that crowded canvas (Brush Options dragged to 606 px with a
            // scroll bar on 6K): once the canvas is bigger they open at their own size again; sizes set from now on stay
            if (now.Y > _uiCanvasSaved.Y + 1f) { LoadWinSizes(); if (_winSize.Count > 0) GD.Print($"[ui] {_winSize.Count} window sizes from the smaller canvas dropped"); _winSize.Clear(); }
        }
        if (_winPos == null || _uiCanvasSaved.X < 1f || now.X < 1f || _uiCanvasSaved.DistanceTo(now) <= 1f) return;
        foreach (var k in _winPos.Keys.ToList()) _winPos[k] = UiAnchorPos(_winPos[k], UiSavedSize(k), _uiCanvasSaved, now);
        GD.Print($"[ui] {_winPos.Count} saved window positions moved from canvas {_uiCanvasSaved} to {now}");
        _uiCanvasSaved = now;
    }

    // Preferences ▸ General row (UiScaleSettingsRow).
    void UiFitSettingsRow(VBoxContainer g)
    {
        var cb = new CheckBox { Text = "Fit to screen", ButtonPressed = _uiFit, FocusMode = Control.FocusModeEnum.None };
        cb.Toggled += on => { _uiFit = on; UiFitApply(); SavePrefs(); };
        SRow(g, "UI size", cb, "On: text and windows keep the size Windows' display scaling gives them, however big the screen (a 6K screen no longer shows laptop-sized windows). UI scale then makes everything larger or smaller from there. Off: the UI stretches with the window as before.");
    }
}
