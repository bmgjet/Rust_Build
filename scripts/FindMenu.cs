using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Find (Edit ▸ Find…, Ctrl+F, rebindable "view.find"): type part of a name to find any menu item, top bar
// button, keyboard action, window or Preferences setting; Enter / click runs or opens it. Words match in any order.
// The index is rebuilt each time Find opens (menus, windows and settings are read from the live UI), so new features
// show up without registering anywhere. Menu items run through their own menu handler (co-op viewer rules apply).
public partial class Main
{
    sealed class FindItem
    {
        public string Label, Where, Key = "", Search; public int Kind;   // Kind: 0 menu / button, 1 window / key action, 2 setting
        public Action Run; public Func<bool> Disabled; public Func<bool?> State;
    }

    CanvasLayer _findLayer; Control _findBox; LineEdit _findEdit; Tree _findTree; Label _findInfo;
    List<FindItem> _findAll = new(); readonly List<FindItem> _findShown = new();
    const int FindMax = 300;
    bool FindMenuOpen => _findLayer != null && _findLayer.Visible;

    void ToggleFind()
    {
        if (FindMenuOpen) { CloseFind(); return; }
        if (StartMenuVisible) return;
        BuildFind();
        _findAll = FindMenuFindIndex();
        var vs = GetViewport().GetVisibleRect().Size;
        float w = Mathf.Min(660, vs.X - 32), h = Mathf.Min(470, vs.Y - 110);
        _findBox.Position = new Vector2(Mathf.Round((vs.X - w) * 0.5f), 64);
        _findBox.Size = new Vector2(w, h);
        _findLayer.Visible = true;
        _findEdit.Text = "";
        FindFilter("");
        _findEdit.GrabFocus();
        GD.Print($"[find] open: {_findAll.Count} entries");
    }

    void CloseFind()
    {
        if (_findLayer == null) return;
        _findLayer.Visible = false;
        if (_findEdit.HasFocus()) _findEdit.ReleaseFocus();
    }

    void BuildFind()
    {
        if (_findLayer != null) return;
        _findLayer = new CanvasLayer { Name = "Find", Layer = 13, Visible = false };
        AddChild(_findLayer);
        var shade = new ColorRect { Color = new Color(0, 0, 0, 0.25f), MouseFilter = Control.MouseFilterEnum.Stop };
        shade.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        shade.GuiInput += ev => { if (ev is InputEventMouseButton mb && mb.Pressed) { CloseFind(); shade.AcceptEvent(); } };
        _findLayer.AddChild(shade);
        var panel = new PanelContainer { Name = "FindBox" };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.11f, 0.12f, 0.145f, 0.98f), BorderColor = new Color(0.4f, 0.55f, 0.75f),
            BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 5, CornerRadiusTopRight = 5, CornerRadiusBottomLeft = 5, CornerRadiusBottomRight = 5,
            ContentMarginLeft = 10, ContentMarginRight = 10, ContentMarginTop = 10, ContentMarginBottom = 8,
            ShadowColor = new Color(0, 0, 0, 0.45f), ShadowSize = 8,
        });
        _findLayer.AddChild(panel);
        _findBox = panel;
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 6);
        panel.AddChild(vb);
        _findEdit = new LineEdit { PlaceholderText = "Find a menu item, button, tool, window or setting…", ClearButtonEnabled = true };
        _findEdit.AddThemeFontSizeOverride("font_size", 16);
        _findEdit.TextChanged += FindFilter;
        _findEdit.GuiInput += FindKey;
        vb.AddChild(_findEdit);
        _findTree = new Tree
        {
            HideRoot = true, Columns = 3, SelectMode = Tree.SelectModeEnum.Row, FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill, ColumnTitlesVisible = false,
        };
        _findTree.SetColumnExpand(0, true); _findTree.SetColumnExpandRatio(0, 5);
        _findTree.SetColumnExpand(1, true); _findTree.SetColumnExpandRatio(1, 4); _findTree.SetColumnClipContent(1, true);
        _findTree.SetColumnExpand(2, false); _findTree.SetColumnCustomMinimumWidth(2, 96);
        _findTree.ItemMouseSelected += (pos, btn) => { if (btn == (long)MouseButton.Left) FindRunSelected(); };
        vb.AddChild(_findTree);
        _findInfo = new Label { Modulate = new Color(1, 1, 1, 0.6f) };
        _findInfo.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_findInfo);
    }

    void FindKey(InputEvent ev)
    {
        if (ev is not InputEventKey k || !k.Pressed) return;
        int n = _findShown.Count, cur = FindSelIx();
        switch (k.Keycode)
        {
            case Key.Escape: CloseFind(); break;
            case Key.Enter or Key.KpEnter: FindRunSelected(); break;
            case Key.Down: FindSelect(Math.Min(n - 1, cur + 1)); break;
            case Key.Up: FindSelect(Math.Max(0, cur - 1)); break;
            case Key.Pagedown: FindSelect(Math.Min(n - 1, cur + 10)); break;
            case Key.Pageup: FindSelect(Math.Max(0, cur - 10)); break;
            default:
                if (k.CtrlPressed && KB("view.find", k)) { CloseFind(); break; }
                return;
        }
        _findEdit.AcceptEvent();
    }

    int FindSelIx() { var s = _findTree.GetSelected(); return s == null ? -1 : s.GetIndex(); }
    void FindSelect(int ix)
    {
        var root = _findTree.GetRoot();
        if (root == null || ix < 0 || ix >= root.GetChildCount()) return;
        var it = root.GetChild(ix);
        it.Select(0);
        _findTree.ScrollToItem(it);
    }

    void FindRunSelected()
    {
        int ix = FindSelIx();
        if (ix < 0 || ix >= _findShown.Count) return;
        FindRun(_findShown[ix]);
    }

    void FindRun(FindItem it)
    {
        if (it.Disabled?.Invoke() == true) { if (_status != null) _status.Text = $"\"{it.Label}\" is not available right now"; return; }
        CloseFind();
        GD.Print($"[find] run '{it.Label}' ({it.Where})");
        Callable.From(() =>
        {
            try { it.Run(); }
            catch (Exception e) { GD.PrintErr($"[find] '{it.Label}' failed: {e.Message}"); }
        }).CallDeferred();
    }

    // ---------------- matching ----------------
    void FindFilter(string q)
    {
        q = (q ?? "").Trim().ToLowerInvariant();
        var toks = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<FindItem> hits;
        if (toks.Length == 0) hits = _findAll.OrderBy(i => i.Kind).ThenBy(i => i.Where, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Label, StringComparer.OrdinalIgnoreCase);
        else
        {
            int Score(FindItem i)
            {
                string l = i.Label.ToLowerInvariant();
                if (l.StartsWith(q)) return 0;
                if (l.Contains(q)) return 1;
                if (toks.All(t => l.Contains(t))) return 2;
                return 3;
            }
            hits = _findAll.Where(i => toks.All(t => i.Search.Contains(t)))
                .Select(i => (i, s: Score(i))).OrderBy(x => x.s).ThenBy(x => x.i.Kind).ThenBy(x => x.i.Label.Length).Select(x => x.i);
        }
        _findShown.Clear();
        int total = 0;
        foreach (var h in hits) { total++; if (_findShown.Count < FindMax) _findShown.Add(h); }
        _findTree.Clear();
        var root = _findTree.CreateItem();
        var dim = new Color(0.62f, 0.68f, 0.76f); var keyC = new Color(1f, 0.83f, 0.47f); var off = new Color(0.5f, 0.5f, 0.5f);
        foreach (var h in _findShown)
        {
            var it = root.CreateChild();
            bool? st = h.State?.Invoke();
            it.SetText(0, (st == true ? "✓ " : "") + h.Label);
            it.SetText(1, h.Where);
            it.SetText(2, h.Key);
            it.SetTooltipText(0, h.Where + " ▸ " + h.Label);
            it.SetTooltipText(1, h.Where);
            it.SetCustomColor(1, dim);
            it.SetCustomColor(2, keyC);
            if (h.Disabled?.Invoke() == true) it.SetCustomColor(0, off);
        }
        if (_findShown.Count > 0) FindSelect(0);
        _findInfo.Text = total == 0 ? "Nothing found" : $"{total} found{(total > FindMax ? $" (first {FindMax} shown)" : "")}  ·  ↑ ↓ choose, Enter runs, Esc closes";
    }

    static string FindNorm(string s) => new string((s ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    // ---------------- index ----------------
    List<FindItem> FindMenuFindIndex()
    {
        var l = new List<FindItem>();
        var menuKbs = new HashSet<string>(); var labels = new HashSet<string>();
        void Add(FindItem it) { it.Search = (it.Label + " " + it.Where + " " + it.Search).ToLowerInvariant(); l.Add(it); }
        // menus
        if (_menuBar != null)
            for (int i = 0; i < _menuBar.GetMenuCount(); i++)
            {
                var pm = _menuBar.GetMenuPopup(i);
                if (pm != null) FindWalkMenu(pm, TopBarTitle(_menuBar.GetMenuTitle(i)), 0, Add, menuKbs, labels);   // TopBar.cs: without the ▾
            }
        // top bar buttons
        if (_toolbar != null)
            foreach (var b in _toolbar.FindChildren("*", "Button", true, false).OfType<Button>())
            {
                if (b == _tbFind || string.IsNullOrWhiteSpace(b.Text)) continue;
                var bb = b;
                labels.Add(FindNorm(b.Text));
                Add(new FindItem { Label = b.Text, Where = "Top bar", Kind = 0, Search = b.TooltipText, Run = () => bb.EmitSignal(BaseButton.SignalName.Pressed), State = b.ToggleMode ? () => bb.ButtonPressed : null });
            }
        // windows, and the buttons / check boxes inside them (opens the window and points at the control)
        var openers = new Dictionary<string, Action>();
        foreach (var it in l) { string k = FindNorm(it.Label); if (it.Kind == 0 && !openers.ContainsKey(k)) openers[k] = it.Run; }
        foreach (var p in _floatPanels.ToList())
        {
            if (!GodotObject.IsInstanceValid(p) || p == _prefsPanel || p == _keysPanel) continue;
            string t = FindWinTitle(p);
            if (string.IsNullOrWhiteSpace(t)) continue;
            var pp = p;
            openers.TryGetValue(FindNorm(t), out var opener);
            Action open = () =>
            {
                if (!pp.Visible) { if (opener != null) opener(); if (!pp.Visible) pp.Visible = true; }
                pp.MoveToFront(); KeepPanelsOnScreen();
            };
            if (p.Visible) Add(new FindItem { Label = t, Where = "Window (open): bring to front", Kind = 1, Run = open });
            else if (opener == null) Add(new FindItem { Label = t, Where = "Window: open", Kind = 1, Run = open });
            var seen = new HashSet<string>();
            foreach (var b in p.FindChildren("*", "BaseButton", true, false).OfType<Button>())
            {
                if (b is OptionButton || b.GetParent()?.Name == "TitleBar") continue;
                string txt = (b.Text ?? "").Trim();
                if (txt.Length < 3 || txt.Length > 60 || txt.Contains('\n') || !seen.Add(txt)) continue;
                var bb = b;
                Add(new FindItem { Label = txt, Where = t + " window", Kind = 1, Search = b.TooltipText, Run = () => { open(); Callable.From(() => FindFlash(bb)).CallDeferred(); } });
            }
        }
        // keyboard actions that have no menu item
        KBEnsure();
        foreach (var b in _kbList)
        {
            if (b.Held || b.Cur == Key.None || b.Id == "view.find" || menuKbs.Contains(b.Id) || b.Scope is not (ScEditor or ScSel)) continue;
            var bb = b;
            Add(new FindItem { Label = b.Label, Where = b.Scope == ScSel ? "Keyboard action (needs a selection)" : "Keyboard action", Key = KeyText(b.Cur), Kind = 1, Search = b.Group, Run = () => FindSendKey(bb.Cur) });
        }
        // Preferences: every heading, row label, check box and button, plus each key binding (opens the Keybindings page filtered to it)
        if (_prefsTabs == null) BuildPreferencesPanel();
        if (_prefsTabs != null)
            for (int t = 0; t < _prefsTabs.GetTabCount(); t++)
            {
                var page = _prefsTabs.GetTabControl(t);
                string tab = page.Name;
                if (tab == "Keybindings") continue;
                Add(new FindItem { Label = tab, Where = "Preferences page", Kind = 2, Run = () => FindOpenPref(tab, null) });
                var seen = new HashSet<string>();
                foreach (var c in page.FindChildren("*", "Control", true, false).OfType<Control>())
                {
                    string txt = c is Label lb ? lb.Text : c is CheckBox cb ? cb.Text : c is Button bt && c is not OptionButton ? bt.Text : null;
                    if (string.IsNullOrWhiteSpace(txt)) continue;
                    txt = txt.Trim();
                    if (txt.Length < 3 || txt.Length > 70 || txt.Contains('\n') || txt is "Open" or "Change…" or "Apply" || !seen.Add(txt)) continue;
                    var cc = c;
                    Add(new FindItem { Label = txt.TrimEnd(':'), Where = "Preferences ▸ " + tab, Kind = 2, Search = c.TooltipText, Run = () => FindOpenPref(tab, cc) });
                }
            }
        foreach (var b in _kbList)
        {
            var bb = b;
            Add(new FindItem { Label = "Change key: " + b.Label, Where = "Preferences ▸ Keybindings", Key = KeyText(b.Cur), Kind = 2, Search = b.Group, Run = () => FindOpenPref("Keybindings", null, bb.Label) });
        }
        return l;
    }

    void FindWalkMenu(PopupMenu pm, string path, int depth, Action<FindItem> add, HashSet<string> menuKbs, HashSet<string> labels)
    {
        if (depth > 5) return;
        RefreshMenu(pm);   // Menus.cs: check marks + co-op disabled state
        _menuMap.TryGetValue(pm, out var map);
        for (int ix = 0; ix < pm.ItemCount; ix++)
        {
            if (pm.IsItemSeparator(ix)) continue;
            string text = pm.GetItemText(ix);
            if (string.IsNullOrWhiteSpace(text)) continue;
            var sub = pm.GetItemSubmenuNode(ix);
            if (sub != null) { FindWalkMenu(sub, path + " ▸ " + text, depth + 1, add, menuKbs, labels); continue; }
            long id = pm.GetItemId(ix);
            MenuEntry e = null;
            if (map != null && map.TryGetValue(id, out var me)) { e = me; if (MenuKbId(me) is string kb) menuKbs.Add(kb); }
            var acc = pm.GetItemAccelerator(ix);
            var popup = pm;
            labels.Add(FindNorm(text));
            add(new FindItem
            {
                Label = text, Where = path, Kind = 0, Key = acc == Key.None ? "" : KeyText(acc),
                Run = () => popup.EmitSignal(PopupMenu.SignalName.IdPressed, id),
                Disabled = () => { RefreshMenu(popup); int i2 = popup.GetItemIndex((int)id); return i2 >= 0 && popup.IsItemDisabled(i2); },
                State = e?.Checked == null ? null : () => { try { return e.Checked(); } catch { return false; } },
            });
        }
    }

    static string FindWinTitle(PanelContainer p)
    {
        var bar = p.GetNodeOrNull<Control>("FloatRoot/TitleBar");
        var lbl = bar?.FindChildren("*", "Label", true, false).OfType<Label>().FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Text));
        string t = lbl?.Text ?? p.Name;
        int dash = t.IndexOf(" — ", StringComparison.Ordinal);
        return dash > 0 ? t.Substring(0, dash) : t;
    }

    void FindSendKey(Key combo)
    {
        var code = KCode(combo);
        InputEventKey Ev(bool down) => new()
        {
            Keycode = code, PhysicalKeycode = code, Pressed = down,
            CtrlPressed = KHas(combo, KeyModifierMask.MaskCtrl), AltPressed = KHas(combo, KeyModifierMask.MaskAlt), ShiftPressed = KHas(combo, KeyModifierMask.MaskShift),
            Unicode = KIsTypedChar(code) ? (long)code : 0,
        };
        GetViewport().GuiReleaseFocus();
        Input.ParseInputEvent(Ev(true));
        Input.ParseInputEvent(Ev(false));
    }

    void FindOpenPref(string tab, Control c, string kbFilter = null)
    {
        if (_prefsPanel == null) BuildPreferencesPanel();
        if (!_prefsPanel.Visible || SettingsTabName() != tab) OpenSettings(tab);
        _prefsPanel.MoveToFront();
        if (kbFilter != null && _kbFilter != null) { _kbFilter.Text = kbFilter; KBRefreshRows(); }
        if (c == null || !GodotObject.IsInstanceValid(c)) return;
        var row = c.GetParent() is HBoxContainer hb ? hb : c;
        Callable.From(() => FindFlash(row)).CallDeferred();
    }

    // scroll the control into view and flash it
    static void FindFlash(Control c)
    {
        if (c == null || !GodotObject.IsInstanceValid(c) || !c.IsInsideTree()) return;
        for (Node n = c.GetParent(); n != null; n = n.GetParent()) if (n is ScrollContainer sc) { sc.EnsureControlVisible(c); break; }
        c.Modulate = new Color(1f, 0.85f, 0.4f);
        var tw = c.CreateTween();
        tw.TweenProperty(c, "modulate", Colors.White, 1.4).SetDelay(0.4);
    }
}
