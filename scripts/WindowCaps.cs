using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Windows never cover the whole screen unless they take focus from the editor. Tool windows (every
// MakeFloating panel) are non-modal: at most 45 % of the screen wide (700 px on small screens) and 85 % high. The
// Bundle Explorer may use up to 90 % of the screen so long asset paths fit. A window whose content is taller gets its
// content wrapped in a vertical scroll area; UiFix's widening stops at the width cap.
// Modal ones (progress, loading, start screen, OS dialogs) are separate layers / Windows and are left alone.
// DebugWindowOverflow reports a non-modal window over the cap.
public partial class Main
{
    float MaxWinW(PanelContainer p = null)
    {
        var vs = GetViewport().GetVisibleRect().Size;
        bool wide = p != null && p.Name == "BundleExplorer";
        return Mathf.Min(vs.X - 16f, Mathf.Max(vs.X * (wide ? 0.90f : 0.45f), wide ? 1000f : 700f));
    }
    float MaxWinH() => GetViewport().GetVisibleRect().Size.Y * 0.85f;

    // UiFixTick hook (every 4th frame, visible windows).
    void CapWindowHeight(PanelContainer p)
    {
        var pad = p.GetNodeOrNull<MarginContainer>("FloatRoot/Pad");
        if (pad == null || _shrunk.Contains(p)) return;   // WindowShrinkReset.cs: already scrolls
        float maxH = MaxWinH();
        var sc = pad.GetNodeOrNull<ScrollContainer>("CapScroll");
        var pMin = p.GetCombinedMinimumSize();
        if (sc == null)
        {
            if (pMin.Y <= maxH + 0.5f) { if (p.Size.Y > maxH + 0.5f) p.Size = new Vector2(p.Size.X, 0); return; }
            var kids = pad.GetChildren().OfType<Control>().ToList();
            if (kids.Count == 0) return;
            sc = new ScrollContainer { Name = "CapScroll", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, FollowFocus = true, SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            var inner = new VBoxContainer { Name = "CapInner", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            inner.AddThemeConstantOverride("separation", 0);
            sc.AddChild(inner);
            pad.AddChild(sc);
            foreach (var k in kids) k.Reparent(inner, false);
            GD.Print($"[ui] window '{p.Name}' taller than {maxH:F0}px ({pMin.Y:F0}): content scrolls");
        }
        var innerBox = sc.GetChild<Control>(0);
        float chrome = p.GetCombinedMinimumSize().Y - sc.GetCombinedMinimumSize().Y;
        float want = Mathf.Max(80f, Mathf.Min(innerBox.GetCombinedMinimumSize().Y, maxH - chrome));
        if (Mathf.Abs(sc.CustomMinimumSize.Y - want) > 0.5f)
        {
            sc.CustomMinimumSize = new Vector2(0, want);
            p.Size = new Vector2(p.Size.X, 0);   // shrink to the new minimum
        }
        else if (p.Size.Y > maxH + 0.5f) p.Size = new Vector2(p.Size.X, 0);
    }

    // UiFixTick hook: a window wider than the cap narrows its flexible wide parts (lists, trees, text boxes, wrapping
    // labels, previews, tab pages) — they scroll, wrap or scale; rows of fixed buttons are left alone.
    readonly Dictionary<PanelContainer, int> _capWTries = new();
    void CapWindowWidth(PanelContainer p)
    {
        float maxW = MaxWinW(p);
        float over = p.GetCombinedMinimumSize().X - maxW;
        // often only the window's own minimum is over the cap: lower that first, the parts keep their size if they fit
        if (over > 0.5f && p.CustomMinimumSize.X > maxW)
        {
            p.CustomMinimumSize = new Vector2(maxW, p.CustomMinimumSize.Y);
            over = p.GetCombinedMinimumSize().X - maxW;
        }
        if (over <= 0.5f) { if (p.Size.X > maxW + 0.5f) p.Size = new Vector2(0, p.Size.Y); return; }
        _capWTries.TryGetValue(p, out int tries);
        if (tries >= 6) return;
        _capWTries[p] = tries + 1;
        int n = 0;
        WalkAll(p, x =>
        {
            if (x is not Control c || c.CustomMinimumSize.X <= 240f) return;
            bool flexible = c is Tree or ItemList or RichTextLabel or TextEdit or ScrollContainer or TabContainer or ProgressBar or LineEdit or HSlider
                || (c is TextureRect tr && tr.ExpandMode == TextureRect.ExpandModeEnum.IgnoreSize) || (c is Label l && l.AutowrapMode != TextServer.AutowrapMode.Off);
            if (!flexible) return;
            float nx = Mathf.Max(220f, c.CustomMinimumSize.X - over - 2f);
            if (c is TextureRect) c.CustomMinimumSize = new Vector2(nx, Mathf.Min(c.CustomMinimumSize.Y, nx));
            else c.CustomMinimumSize = new Vector2(nx, c.CustomMinimumSize.Y);
            n++;
        });
        if (p.CustomMinimumSize.X > maxW) p.CustomMinimumSize = new Vector2(maxW, p.CustomMinimumSize.Y);
        p.Size = new Vector2(0, p.Size.Y);
        if (n > 0) GD.Print($"[ui] window '{p.Name}' narrowed {n} part(s) by {over:F0}px (cap {maxW:F0}px)");
    }

    // UiFix.WindowOverflowIssues hook: non-modal windows over the size cap.
    void WindowCapIssues(Control win, Rect2 wr, List<string> res)
    {
        if (win is not PanelContainer pc || !_floatPanels.Contains(pc)) return;
        float mw = MaxWinW(pc), mh = MaxWinH();
        if (wr.Size.X > mw + 1) res.Add($"covers too much width ({wr.Size.X:F0} > {mw:F0}px, non-modal)");
        if (wr.Size.Y > mh + 1) res.Add($"covers too much height ({wr.Size.Y:F0} > {mh:F0}px, non-modal)");
    }
}
