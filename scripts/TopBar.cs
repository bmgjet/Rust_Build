using Godot;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Top bar:
// a full-width dark strip (TopBarBg) behind the menu bar row with every control as a rounded pill: the menus (File ▾ …),
// the tool buttons and the gizmo modes centred together, the grid address, fullscreen button, compass and (borderless /
// own title bar) the window buttons at the right. The parts are still the old MenuBar (Menus.cs), Toolbar (Main.cs
// BuildToolbar, GizmoBar) and labels, so every menu entry, shortcut and verifier keeps working; this file only styles and
// lays them out. Auto-hide (CameraInput.cs TopBarTick, Preferences ▸ Auto-hide the top bar, on by default) fades the
// strip with them. Clicks on the strip's empty parts drag the window in borderless mode (OwnTitleBar.cs TitleBarHit
// takes a Panel as empty bar).
public partial class Main
{
    const float TopBarH = 40f, TopBarGap = 8f;
    Panel _topBarBg;
    ColorRect _topBarSep;
    int _topBarStyled = -1;
    const string TopBarArrow = " ▾";

    static StyleBoxFlat TopBarPill(Color bg, Color line, int r = 13) => new()
    {
        BgColor = bg, BorderColor = line, BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
        CornerRadiusTopLeft = r, CornerRadiusTopRight = r, CornerRadiusBottomLeft = r, CornerRadiusBottomRight = r,
        ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 2, ContentMarginBottom = 2, AntiAliasing = true,
    };
    static readonly StyleBoxFlat TbPillNormal = TopBarPill(new Color(0.13f, 0.16f, 0.21f, 0.92f), new Color(0.42f, 0.52f, 0.64f, 0.55f));
    static readonly StyleBoxFlat TbPillHover = TopBarPill(new Color(0.19f, 0.24f, 0.31f, 0.96f), new Color(0.55f, 0.68f, 0.82f, 0.8f));
    static readonly StyleBoxFlat TbPillPressed = TopBarPill(new Color(0.16f, 0.36f, 0.62f, 0.96f), new Color(0.55f, 0.75f, 1f, 0.9f));
    static readonly StyleBoxFlat TbPillActive = TopBarPill(new Color(0.20f, 0.42f, 0.70f, 0.95f), new Color(0.62f, 0.80f, 1f, 0.95f));
    static readonly StyleBoxFlat TbPillDisabled = TopBarPill(new Color(0.11f, 0.13f, 0.16f, 0.7f), new Color(0.3f, 0.34f, 0.4f, 0.4f));
    static readonly StyleBoxFlat TbPillLabel = TopBarPill(new Color(0.09f, 0.11f, 0.15f, 0.85f), new Color(0.35f, 0.42f, 0.52f, 0.45f));

    float TopBarY(Control c) => c == null ? 4f : Mathf.Round((TopBarH - c.GetCombinedMinimumSize().Y) * 0.5f);

    // Hook: after BuildMenuBar (Menus.cs) — the strip behind the row and the menu pills.
    void TopBarInit()
    {
        if (_menuLayer == null || _menuBar == null || _topBarBg != null) return;
        _topBarBg = new Panel { Name = "TopBarBg", MouseFilter = Control.MouseFilterEnum.Pass };
        _topBarBg.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.07f, 0.10f, 0.84f), BorderColor = new Color(0.35f, 0.55f, 0.72f, 0.35f), BorderWidthBottom = 1,
            ShadowColor = new Color(0, 0, 0, 0.35f), ShadowSize = 6, ShadowOffset = new Vector2(0, 2),
        });
        _menuLayer.AddChild(_topBarBg);
        _menuLayer.MoveChild(_topBarBg, 0);
        _topBarSep = new ColorRect { Name = "TopBarSep", Color = new Color(0.5f, 0.62f, 0.75f, 0.45f), MouseFilter = Control.MouseFilterEnum.Ignore, Size = new Vector2(1, 22) };
        _menuLayer.AddChild(_topBarSep);
        _menuBar.Flat = false;
        foreach (var (k, sb) in new (string, StyleBox)[] { ("normal", TbPillNormal), ("hover", TbPillHover), ("pressed", TbPillPressed), ("disabled", TbPillDisabled), ("focus", new StyleBoxEmpty()),
                                        ("normal_mirrored", TbPillNormal), ("hover_mirrored", TbPillHover), ("pressed_mirrored", TbPillPressed), ("disabled_mirrored", TbPillDisabled) })
            _menuBar.AddThemeStyleboxOverride(k, sb);
        _menuBar.AddThemeConstantOverride("h_separation", 4);
        _menuBar.AddThemeColorOverride("font_color", new Color(0.9f, 0.93f, 0.97f));
        _menuBar.AddThemeColorOverride("font_hover_color", Colors.White);
        _menuBar.AddThemeColorOverride("font_pressed_color", Colors.White);
        for (int i = 0; i < _menuBar.GetMenuCount(); i++)
        {
            string t = _menuBar.GetMenuTitle(i);
            if (!t.EndsWith(TopBarArrow)) _menuBar.SetMenuTitle(i, t + TopBarArrow);
        }
    }

    // A menu title without the ▾ (FindMenu.cs paths read "File ▸ Open…").
    static string TopBarTitle(string t) => t != null && t.EndsWith(TopBarArrow) ? t[..^TopBarArrow.Length] : t;

    void TopBarStyleButton(BaseButton b)
    {
        if (b is not Button btn || b.HasMeta("tbPill")) return;
        b.SetMeta("tbPill", true);
        btn.Flat = false;
        if (_menuBar != null) btn.AddThemeFontSizeOverride("font_size", _menuBar.GetThemeFontSize("font_size"));   // the same size as the menu pills
        btn.AddThemeStyleboxOverride("normal", TbPillNormal);
        btn.AddThemeStyleboxOverride("hover", TbPillHover);
        btn.AddThemeStyleboxOverride("pressed", TbPillPressed);
        btn.AddThemeStyleboxOverride("hover_pressed", TbPillPressed);
        btn.AddThemeStyleboxOverride("disabled", TbPillDisabled);
        btn.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
        btn.AddThemeColorOverride("font_color", new Color(0.9f, 0.93f, 0.97f));
        btn.AddThemeColorOverride("font_hover_color", Colors.White);
        btn.AddThemeColorOverride("font_pressed_color", Colors.White);
        btn.AddThemeColorOverride("font_hover_pressed_color", Colors.White);
        btn.AddThemeColorOverride("font_focus_color", new Color(0.9f, 0.93f, 0.97f));
    }

    // An active tool / mode: the accent pill (Main.cs TbHighlight, the gizmo mode buttons' toggles).
    // Called every frame per button (TbHighlight, TopBarLayout): the state applied last is remembered, so an unchanged
    // button costs a dictionary lookup instead of HasMeta + GetThemeStylebox.
    static readonly Dictionary<Button, bool> Pf2TbActive = new();
    static void TopBarActive(Button b, bool on)
    {
        if (b == null) return;
        if (Pf2TbActive.TryGetValue(b, out bool pf2Was) && pf2Was == on) return;
        if (!b.HasMeta("tbPill")) return;
        var want = on ? TbPillActive : TbPillNormal;
        if (b.GetThemeStylebox("normal") != want) { b.AddThemeStyleboxOverride("normal", want); b.AddThemeStyleboxOverride("hover", on ? TbPillActive : TbPillHover); }
        if (Pf2TbActive.Count > 512) Pf2TbActive.Clear();   // freed buttons
        Pf2TbActive[b] = on;
    }

    // Readouts whose text changes (compass heading + camera position, grid cell, Global / Local) get a fixed width, sized
    // for their widest text, so nothing in the bar moves or wraps while the camera moves. The compass shows
    // heading and position on two lines (narrower: the whole bar fits one row on a 1080p screen).
    bool _topBarFixed;
    const string TopBarCompassTemplate = "(-9999, 9999, -9999)", TopBarGridTemplate = "Grid WW88";
    void TopBarFixWidths()
    {
        if (_topBarFixed) return;
        static float W(Control c, string t)
        {
            var f = c.GetThemeFont("font"); int fs = c.GetThemeFontSize("font_size");
            return f == null ? 0f : Mathf.Ceil(f.GetStringSize(t, HorizontalAlignment.Left, -1, fs).X);
        }
        if (_compass != null)
        {
            _compass.AddThemeFontSizeOverride("font_size", 12);
            _compass.AddThemeConstantOverride("line_spacing", -2);
            _compass.HorizontalAlignment = HorizontalAlignment.Center;
            _compass.VerticalAlignment = VerticalAlignment.Center;
            _compass.CustomMinimumSize = new Vector2(W(_compass, TopBarCompassTemplate) + 20f, 0);
        }
        if (_gridLabel != null)
        {
            _gridLabel.HorizontalAlignment = HorizontalAlignment.Center;
            _gridLabel.CustomMinimumSize = new Vector2(W(_gridLabel, TopBarGridTemplate) + 20f, 0);
        }
        if (_fsBtn != null) _fsBtn.AddThemeFontSizeOverride("font_size", 12);   // the ⛶ glyph made its pill taller than the others
        if (_gzSpaceBtn != null) _gzSpaceBtn.CustomMinimumSize = new Vector2(Mathf.Max(W(_gzSpaceBtn, "Global"), W(_gzSpaceBtn, "Local")) + 20f, 0);
        _topBarFixed = _compass != null && _gridLabel != null && _gzSpaceBtn != null;
    }

    // Per frame (LayoutUiPolish). Left: the menus. Centre: the tools (Prefabs, Nearby, Terrain Tool, Terrain Painter).
    // Right, from the edge in: the window buttons (borderless / own title bar), the fullscreen button (next to ─ in
    // borderless, the last button otherwise), the compass / camera position, the grid cell, then the gizmo modes (Move,
    // Rotate, Scale, Global / Local). Every part has a fixed width, so nothing moves as the camera or the mode changes.
    readonly List<BaseButton> _pf2TbBtns = new();
    int _pf2TbSig = -1;
    ulong _pf2TbListMs, _pf2TbLayMs;
    Control _pf2TbCompass, _pf2TbGrid, _pf2TbFs;
    readonly Vector2[] _pf2TbMinNow = new Vector2[8], _pf2TbMinWas = new Vector2[8];
    void TopBarLayout()
    {
        if (_topBarBg == null) TopBarInit();
        if (_topBarBg == null) return;
        TopBarFixWidths();
        var vs = GetViewport().GetVisibleRect().Size;
        // the gizmo modes: their own group on the right (out of the toolbar once; its leading separator not needed)
        if (_gzBar != null && _toolbar != null && _gzBar.GetParent() == _toolbar)
        {
            _toolbar.RemoveChild(_gzBar); _toolbar.GetParent().AddChild(_gzBar);
            if (_gzBar.GetChildCount() > 0 && _gzBar.GetChild(0) is VSeparator lead) lead.Visible = false;
            _gzBar.Visible = _toolbar.Visible; _gzBar.Modulate = _toolbar.Modulate;
            _topBarStyled = -1;
        }
        // the buttons and separators of the two bars: listed again when a bar's child count changes, a listed button was
        // freed, the gizmo bar moved (above) or a second passed (it was four FindChildren calls a frame)
        ulong pf2Now = Time.GetTicksMsec();
        int pf2Sig = (_toolbar != null ? _toolbar.GetChildCount() + 1 : 0) * 4096 + (_gzBar != null ? _gzBar.GetChildCount() + 1 : 0);
        bool pf2Relist = pf2Sig != _pf2TbSig || _topBarStyled < 0 || pf2Now - _pf2TbListMs >= 1000;
        if (!pf2Relist)
            foreach (var b in _pf2TbBtns) if (!GodotObject.IsInstanceValid(b)) { pf2Relist = true; break; }
        if (pf2Relist)
        {
            _pf2TbSig = pf2Sig; _pf2TbListMs = pf2Now;
            _pf2TbBtns.Clear();
            var groups = new List<Control>(); if (_toolbar != null) groups.Add(_toolbar); if (_gzBar != null) groups.Add(_gzBar);
            foreach (var g in groups)
            {
                foreach (var n in g.FindChildren("*", "BaseButton", true, false)) if (n is BaseButton bb) _pf2TbBtns.Add(bb);
                foreach (var n in g.FindChildren("*", "VSeparator", true, false))
                    if (n is VSeparator sp && !sp.HasThemeStyleboxOverride("separator")) sp.AddThemeStyleboxOverride("separator", new StyleBoxLine { Color = new Color(0.5f, 0.62f, 0.75f, 0.45f), Vertical = true, GrowBegin = -8, GrowEnd = -8 });
            }
            if (_pf2TbBtns.Count != _topBarStyled) { foreach (var b in _pf2TbBtns) TopBarStyleButton(b); _topBarStyled = _pf2TbBtns.Count; }
            _pf2TbCompass = null; _pf2TbGrid = null; _pf2TbFs = null;   // checked again below
        }
        foreach (var b in _pf2TbBtns) if (b is Button tb && tb.ToggleMode) TopBarActive(tb, tb.ButtonPressed);
        if (_compass != null && _pf2TbCompass != _compass) { _pf2TbCompass = _compass; if (_compass is Label lb && !lb.HasThemeStyleboxOverride("normal")) lb.AddThemeStyleboxOverride("normal", TbPillLabel); }
        if (_gridLabel != null && _pf2TbGrid != _gridLabel) { _pf2TbGrid = _gridLabel; if (_gridLabel is Label lb2 && !lb2.HasThemeStyleboxOverride("normal")) lb2.AddThemeStyleboxOverride("normal", TbPillLabel); }
        if (_fsBtn != null && _pf2TbFs != _fsBtn) { _pf2TbFs = _fsBtn; TopBarStyleButton(_fsBtn); }
        float h = TopBarH;
        _topBarBg.Visible = _menuBar.Visible; _topBarBg.Modulate = _menuBar.Modulate;
        if (_topBarSep != null) _topBarSep.Visible = false;
        // the layout itself only when something it reads changed (viewport size, the window buttons' reserve, a part's
        // minimum size, the compass shown or not), and 4 times a second anyway
        var pf2Min = _pf2TbMinNow;
        pf2Min[0] = _fsBtn != null ? _fsBtn.GetCombinedMinimumSize() : new Vector2(-1, -1);
        pf2Min[1] = _compass != null && _compass.Visible ? _compass.GetCombinedMinimumSize() : new Vector2(-1, -1);
        pf2Min[2] = _gridLabel != null ? _gridLabel.GetCombinedMinimumSize() : new Vector2(-1, -1);
        pf2Min[3] = _gzBar != null ? _gzBar.GetCombinedMinimumSize() : new Vector2(-1, -1);
        pf2Min[4] = _menuBar.GetCombinedMinimumSize();
        pf2Min[5] = _toolbar != null ? _toolbar.GetCombinedMinimumSize() : new Vector2(-1, -1);
        pf2Min[6] = vs;
        pf2Min[7] = new Vector2(TitleBarReserve, 0f);
        bool pf2Same = pf2Now - _pf2TbLayMs < 250;
        for (int i = 0; i < pf2Min.Length && pf2Same; i++) if (pf2Min[i] != _pf2TbMinWas[i]) pf2Same = false;
        if (pf2Same) return;
        _pf2TbLayMs = pf2Now;
        System.Array.Copy(pf2Min, _pf2TbMinWas, pf2Min.Length);
        _topBarBg.Position = Vector2.Zero; _topBarBg.Size = new Vector2(vs.X, h);
        float Y(Vector2 sz) => Mathf.Round((h - sz.Y) * 0.5f);
        void Put(Control c, float x)
        {
            var sz = c.GetCombinedMinimumSize();
            var p = new Vector2(Mathf.Round(x), Y(sz));
            if (c.Position != p) c.Position = p;
            if (c is Container && c.Size != sz) c.Size = sz;   // containers keep an old, bigger size: the pills stretched to it
        }
        // right-hand side, from the edge in
        float x = vs.X - TitleBarReserve - 6f;
        if (_fsBtn != null) { x -= _fsBtn.GetCombinedMinimumSize().X; Put(_fsBtn, x); x -= 8f; }
        // menus at the left
        var mw = _menuBar.GetCombinedMinimumSize();
        // the gizmo modes come first: what does not fit beside the menus (big UI scale) goes to the rows below
        bool Shown(Control c) => c != null && c.Visible;
        float W(Control c) => c.GetCombinedMinimumSize().X;
        float room = x - (8f + mw.X + 12f);
        var below = new List<Control>();
        bool gzUp = _gzBar == null || W(_gzBar) + 12f <= room; if (gzUp && _gzBar != null) room -= W(_gzBar) + 12f;
        bool cpUp = !Shown(_compass) || W(_compass) + 8f <= room; if (cpUp && Shown(_compass)) room -= W(_compass) + 8f;
        bool grUp = _gridLabel == null || W(_gridLabel) + 12f <= room;
        if (cpUp && Shown(_compass)) { x -= W(_compass); Put(_compass, x); x -= 8f; }
        if (grUp && _gridLabel != null) { x -= W(_gridLabel); Put(_gridLabel, x); x -= 12f; }
        if (gzUp && _gzBar != null) { x -= W(_gzBar); Put(_gzBar, x); x -= 12f; }
        if (!gzUp) below.Add(_gzBar);
        if (!grUp) below.Add(_gridLabel);
        if (!cpUp) below.Add(_compass);
        float rightStart = x;
        _menuBar.Size = mw;
        var mp = new Vector2(8f, Y(mw));
        if (_menuBar.Position != mp) _menuBar.Position = mp;
        float leftEnd = 8f + mw.X + 12f;
        // tools in the centre (moved aside only as far as needed to stay clear of the two sides)
        if (_toolbar != null)
        {
            var ts = _toolbar.GetCombinedMinimumSize();
            bool oneRow = below.Count == 0 && rightStart - leftEnd >= ts.X;
            if (oneRow) Put(_toolbar, Mathf.Clamp((vs.X - ts.X) * 0.5f, leftEnd, rightStart - ts.X));
            else if (below.Count > 0)
            {
                below.Insert(0, _toolbar);
                float rx = 8f, ry = h, rh = 0f;   // rows from the left
                foreach (var c in below)
                {
                    var sz = c.GetCombinedMinimumSize();
                    if (rx > 8f && rx + sz.X > vs.X - 8f) { rx = 8f; ry += rh + 4f; rh = 0f; }
                    var p = new Vector2(Mathf.Round(rx), ry);
                    if (c.Position != p) c.Position = p;
                    if (c is Container && c.Size != sz) c.Size = sz;
                    rx += sz.X + 12f; rh = Mathf.Max(rh, sz.Y);
                }
                _topBarBg.Size = new Vector2(vs.X, ry + rh + 6f);
            }
            else
            {
                var p = new Vector2(Mathf.Round((vs.X - ts.X) * 0.5f), h);   // narrow window: a second row, inside the strip
                if (_toolbar.Position != p) _toolbar.Position = p;
                if (_toolbar.Size != ts) _toolbar.Size = ts;
                _topBarBg.Size = new Vector2(vs.X, h + ts.Y + 6f);
            }
        }
    }
}
