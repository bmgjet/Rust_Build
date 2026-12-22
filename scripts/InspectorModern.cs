using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Modern windows: one theme for the whole editor (rounded dark cards, soft borders, accent focus,
// switch-style toggles), the Inspector's title bar names the selection and has two switches — Lock (pinned: stays
// selectable and editable in the inspector but cannot be moved or deleted) and Hide (the prefab is hidden, the selection
// stays until you select something else) — and the transform boxes apply as soon as a value is entered (Enter, Tab or
// leaving the box), so there is no Apply Transform button. X / Y / Z headers in red / green / blue.
// Window status and debug text goes to the console only (CompactWindows.cs), so windows never change size.
public partial class Main
{
    readonly HashSet<Inst> _inspPinned = new();                                    // editor-only: cannot be moved / deleted
    readonly Dictionary<Inst, Transform3D> _pinnedXf = new();
    Inst _selHiddenKeep;                                                          // hidden from the inspector while selected
    CheckButton _inspLockSw, _inspHideSw; Label _inspTitleLbl; bool _inspSwSync;

    bool InstPinned(Inst i) => i != null && _inspPinned.Contains(i);

    static Theme ModernTheme()
    {
        var t = new Theme();
        Color bg = new(0.105f, 0.118f, 0.14f, 0.97f), card = new(0.15f, 0.165f, 0.195f), cardHi = new(0.19f, 0.21f, 0.25f), cardPress = new(0.12f, 0.135f, 0.16f);
        Color border = new(0.27f, 0.3f, 0.36f), accent = new(0.35f, 0.62f, 1f), text = new(0.9f, 0.93f, 0.97f), dim = new(0.62f, 0.67f, 0.74f);
        StyleBoxFlat Box(Color c, int r = 7, Color? b = null, int bw = 1, int mx = 10, int my = 6) => new()
        {
            BgColor = c, BorderColor = b ?? border, BorderWidthLeft = bw, BorderWidthRight = bw, BorderWidthTop = bw, BorderWidthBottom = bw,
            CornerRadiusTopLeft = r, CornerRadiusTopRight = r, CornerRadiusBottomLeft = r, CornerRadiusBottomRight = r,
            ContentMarginLeft = mx, ContentMarginRight = mx, ContentMarginTop = my, ContentMarginBottom = my, AntiAliasing = true,
        };
        t.SetStylebox("panel", "PanelContainer", Box(bg, 10, new Color(0.24f, 0.27f, 0.33f), 1, 4, 4));
        t.SetStylebox("panel", "Panel", Box(bg, 10, new Color(0.24f, 0.27f, 0.33f), 1, 4, 4));
        foreach (var cls in new[] { "Button", "OptionButton", "MenuButton" })
        {
            t.SetStylebox("normal", cls, Box(card)); t.SetStylebox("hover", cls, Box(cardHi, 7, new Color(0.36f, 0.42f, 0.52f)));
            t.SetStylebox("pressed", cls, Box(cardPress, 7, accent)); t.SetStylebox("disabled", cls, Box(new Color(0.13f, 0.14f, 0.16f), 7, new Color(0.2f, 0.22f, 0.26f)));
            t.SetStylebox("focus", cls, Box(new Color(0, 0, 0, 0), 7, accent, 1));
            t.SetStylebox("hover_pressed", cls, Box(cardPress, 7, accent));
            t.SetColor("font_color", cls, text); t.SetColor("font_hover_color", cls, Colors.White); t.SetColor("font_pressed_color", cls, accent.Lightened(0.3f)); t.SetColor("font_disabled_color", cls, dim * new Color(1, 1, 1, 0.6f));
        }
        var le = Box(new Color(0.075f, 0.085f, 0.1f), 6, new Color(0.22f, 0.25f, 0.3f), 1, 8, 5);
        foreach (var cls in new[] { "LineEdit", "SpinBox", "TextEdit" })
        {
            t.SetStylebox("normal", cls, le); t.SetStylebox("focus", cls, Box(new Color(0.075f, 0.085f, 0.1f), 6, accent, 1, 8, 5)); t.SetStylebox("read_only", cls, Box(new Color(0.1f, 0.11f, 0.13f), 6, new Color(0.2f, 0.22f, 0.26f), 1, 8, 5));
            t.SetColor("font_color", cls, text); t.SetColor("caret_color", cls, accent);
        }
        foreach (var cls in new[] { "CheckBox", "CheckButton" })
        {
            var flat = Box(new Color(0, 0, 0, 0), 6, new Color(0, 0, 0, 0), 0, 4, 3);
            t.SetStylebox("normal", cls, flat); t.SetStylebox("pressed", cls, flat); t.SetStylebox("hover", cls, Box(new Color(1, 1, 1, 0.05f), 6, new Color(0, 0, 0, 0), 0, 4, 3)); t.SetStylebox("hover_pressed", cls, Box(new Color(1, 1, 1, 0.05f), 6, new Color(0, 0, 0, 0), 0, 4, 3)); t.SetStylebox("focus", cls, new StyleBoxEmpty());
            t.SetColor("font_color", cls, text); t.SetColor("font_pressed_color", cls, text); t.SetColor("font_hover_color", cls, Colors.White);
        }
        t.SetStylebox("panel", "PopupMenu", Box(new Color(0.12f, 0.135f, 0.16f, 0.99f), 8, border, 1, 6, 6));
        t.SetStylebox("hover", "PopupMenu", Box(new Color(0.22f, 0.32f, 0.48f), 5, new Color(0, 0, 0, 0), 0, 6, 3));
        t.SetStylebox("panel", "TooltipPanel", Box(new Color(0.09f, 0.1f, 0.12f, 0.98f), 7, border, 1, 9, 6));
        t.SetStylebox("panel", "TabContainer", Box(new Color(0.12f, 0.13f, 0.155f), 8, border, 1, 8, 8));
        t.SetStylebox("tab_selected", "TabContainer", Box(card, 7, accent, 1, 12, 5)); t.SetStylebox("tab_unselected", "TabContainer", Box(new Color(0.11f, 0.12f, 0.14f), 7, border, 1, 12, 5));
        t.SetStylebox("tab_hovered", "TabContainer", Box(cardHi, 7, border, 1, 12, 5));
        t.SetStylebox("panel", "ItemList", Box(new Color(0.085f, 0.095f, 0.11f), 7, border, 1, 6, 6)); t.SetStylebox("panel", "Tree", Box(new Color(0.085f, 0.095f, 0.11f), 7, border, 1, 6, 6));
        t.SetStylebox("selected", "ItemList", Box(new Color(0.2f, 0.32f, 0.5f), 5, new Color(0, 0, 0, 0), 0)); t.SetStylebox("selected", "Tree", Box(new Color(0.2f, 0.32f, 0.5f), 5, new Color(0, 0, 0, 0), 0));
        t.SetStylebox("slider", "HSlider", Box(new Color(0.2f, 0.22f, 0.27f), 3, new Color(0, 0, 0, 0), 0, 0, 2));
        t.SetStylebox("grabber_area", "HSlider", Box(accent * new Color(1, 1, 1, 0.75f), 3, new Color(0, 0, 0, 0), 0, 0, 2));
        t.SetStylebox("grabber_area_highlight", "HSlider", Box(accent, 3, new Color(0, 0, 0, 0), 0, 0, 2));
        t.SetStylebox("background", "ProgressBar", Box(new Color(0.12f, 0.13f, 0.155f), 5, border, 1, 0, 0)); t.SetStylebox("fill", "ProgressBar", Box(accent, 5, new Color(0, 0, 0, 0), 0, 0, 0));
        t.SetColor("font_color", "Label", text);
        return t;
    }

    // Startup hook (after the UI is built): the theme for every window.
    void ModernThemeApply()
    {
        // the windows live under CanvasLayers, which stop theme inheritance: the styles go into the default theme itself
        // (as the check box icons in UiThemeAndWindows.cs), so every control everywhere picks them up
        try { ThemeDB.GetDefaultTheme()?.MergeWith(ModernTheme()); } catch (Exception e) { GD.PrintErr("[theme] " + e.Message); }
    }

    // BuildInspector hook (after MakeFloating): title switches, live transform boxes, coloured axes, no Apply button.
    void InspectorModernize(VBoxContainer vb)
    {
        // the Apply Transform button goes: a value applies on Enter, Tab or when the box loses focus
        foreach (var b in vb.GetChildren().OfType<Button>().Where(x => x.Text == "Apply Transform").ToList()) { vb.RemoveChild(b); b.QueueFree(); }
        foreach (var le in new[] { _inspX, _inspY, _inspZ, _inspRotX, _inspRotY, _inspRotZ, _inspScaleX, _inspScaleY, _inspScaleZ })
        {
            if (le == null) continue;
            le.Alignment = HorizontalAlignment.Center; le.SelectAllOnFocus = true;
            le.TooltipText = "Type a value: it applies on Enter, Tab or when you leave the box (Ctrl+Z undoes it).";
            le.FocusExited += () => { if (le.HasMeta("wpDirty")) { le.RemoveMeta("wpDirty"); ApplyInspectorTransform(); } };
            le.TextChanged += _ => le.SetMeta("wpDirty", true);
            le.TextSubmitted += _ => le.RemoveMeta("wpDirty");
        }
        // X / Y / Z header colours
        var grid = _inspX?.GetParent() as GridContainer;
        if (grid != null)
            foreach (var l in grid.GetChildren().OfType<Label>())
            {
                var c = l.Text switch { "X" => new Color(0.95f, 0.36f, 0.33f), "Y" => new Color(0.45f, 0.88f, 0.4f), "Z" => new Color(0.35f, 0.62f, 1f), _ => (Color?)null };
                if (c != null) { l.AddThemeColorOverride("font_color", c.Value); l.HorizontalAlignment = HorizontalAlignment.Center; l.AddThemeFontSizeOverride("font_size", 15); }
            }
        // title bar: "Inspector — name", Lock and Hide switches before the close button
        var bar = _insp.GetNodeOrNull("FloatRoot/TitleBar");
        var hb = bar?.FindChild("TitleExtras", true, false) as HBoxContainer;   // MakeFloating: the window's own title controls
        if (hb == null) return;
        _inspTitleLbl = bar.FindChildren("*", "Label", true, false).OfType<Label>().FirstOrDefault();
        CheckButton Sw(string text, string tip, Action<bool> on)
        {
            var s = new CheckButton { Text = text, FocusMode = Control.FocusModeEnum.None, TooltipText = tip };
            s.AddThemeFontSizeOverride("font_size", 12);
            s.Toggled += v => { if (!_inspSwSync) on(v); };
            return s;
        }
        _inspLockSw = Sw("🔒", "Lock: the prefab keeps its place — it can't be moved or deleted (it stays selectable and you can still look at it here). Editor only, not saved.", InspSetPinned);
        _inspHideSw = Sw("👁", "Hide: the prefab is not drawn (Edit ▸ Hide / Lock ▸ Unhide All shows it again). Editor only, not saved.", InspSetHidden);
        hb.AddChild(_inspLockSw); hb.AddChild(_inspHideSw);
    }

    // The title bar's window buttons (? – ✕): one size, rounded hover, ✕ turns red under the mouse.
    static StyleBoxFlat _tbHover, _tbPress, _tbCloseHover; static StyleBoxEmpty _tbNone;
    static void TitleButtonStyle(Button b)
    {
        StyleBoxFlat Sb(Color c) => new() { BgColor = c, CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6, ContentMarginLeft = 4, ContentMarginRight = 4, AntiAliasing = true };
        _tbHover ??= Sb(new Color(1, 1, 1, 0.09f)); _tbPress ??= Sb(new Color(1, 1, 1, 0.16f)); _tbCloseHover ??= Sb(new Color(0.85f, 0.25f, 0.25f, 0.85f)); _tbNone ??= new StyleBoxEmpty();
        bool close = b.Text == "✕";
        b.Flat = false;
        b.CustomMinimumSize = new Vector2(26, 22);
        b.FocusMode = Control.FocusModeEnum.None;
        b.AddThemeStyleboxOverride("normal", _tbNone); b.AddThemeStyleboxOverride("focus", _tbNone); b.AddThemeStyleboxOverride("disabled", _tbNone);
        b.AddThemeStyleboxOverride("hover", close ? _tbCloseHover : _tbHover); b.AddThemeStyleboxOverride("pressed", close ? _tbCloseHover : _tbPress); b.AddThemeStyleboxOverride("hover_pressed", close ? _tbCloseHover : _tbPress);
        b.AddThemeFontSizeOverride("font_size", 13);
        b.AddThemeColorOverride("font_color", new Color(0.72f, 0.77f, 0.85f)); b.AddThemeColorOverride("font_hover_color", Colors.White); b.AddThemeColorOverride("font_pressed_color", Colors.White);
    }

    void InspSetPinned(bool on)
    {
        var list = ActiveSelection().Where(InstAlive).ToList();
        foreach (var i in list)
        {
            if (on) { _inspPinned.Add(i); _pinnedXf[i] = i.Node.GlobalTransform; }
            else { _inspPinned.Remove(i); _pinnedXf.Remove(i); }
        }
        GD.Print($"[lock] {(on ? "locked in place" : "unlocked")} {list.Count} prefab(s): {(on ? "they can't be moved or deleted" : "they can be moved and deleted again")}");
    }

    void InspSetHidden(bool on)
    {
        var list = ActiveSelection().Where(InstAlive).ToList();
        if (on) { SetHidden(list, true); _selHiddenKeep = _selected; foreach (var i in list) _selHiddenSel.Add(i); }
        else { SetHidden(list, false); if (_selHiddenKeep == _selected) _selHiddenKeep = null; foreach (var i in list) _selHiddenSel.Remove(i); }
        SelectionToolsChanged();
        GD.Print($"[hide] {(on ? "hid" : "showed")} {list.Count} prefab(s)");
    }

    // Per frame: pinned prefabs snap back if anything moved them; the inspector's title and switches follow the selection.
    void InspectorModernTick()
    {
        HiddenSelectTick();   // HiddenSelect.cs
        if (_pinnedXf.Count > 0)
            foreach (var (i, xf) in _pinnedXf.ToList())
            {
                if (!InstAlive(i)) { _pinnedXf.Remove(i); _inspPinned.Remove(i); continue; }
                if (!i.Node.GlobalTransform.IsEqualApprox(xf)) i.Node.GlobalTransform = xf;
            }
        if (_selHiddenKeep != null && _selHiddenKeep != _selected) _selHiddenKeep = null;
        if (_insp == null || !_insp.Visible || _inspLockSw == null) return;
        var s = InstAlive(_selected) ? _selected : null;
        _inspSwSync = true;
        _inspLockSw.ButtonPressed = s != null && _inspPinned.Contains(s);
        _inspHideSw.ButtonPressed = s != null && _selHidden.Contains(s);
        _inspSwSync = false;
        _inspLockSw.Disabled = _inspHideSw.Disabled = s == null;
    }
}
