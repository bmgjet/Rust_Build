using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Dig Loot Areas window (DigLoot.cs): area list (top wins), the selected area's settings, paint tools, its loot table and a
// searchable item list with icons (click an item to add it).
public partial class Main
{
    PanelContainer _digWin;
    bool _digUiDirty = true, _digUiSync;
    ItemList _digList, _digItemList;
    LineEdit _digName, _digSearch;
    ColorPickerButton _digColor;
    CheckBox _digOn, _digOvChk;
    SpinBox _digNothing, _digDensity, _digRadiusSpin;
    Label _digInfo, _digStatus, _digTotal;
    VBoxContainer _digRows, _digSettings;
    readonly List<Button> _digToolBtns = new();
    readonly List<LootVendingItemRef> _digShown = new();
    readonly Queue<(int ix, string sn)> _digIconQueue = new();
    readonly Dictionary<string, Texture2D> _digSwatches = new();
    readonly List<(Label pct, int ix)> _digPctLabels = new();
    sealed class LootVendingItemRef { public string Short, Name; }

    public void ToggleDigWindow()
    {
        if (_digWin == null) DigBuildWindow();
        _digWin.Visible = !_digWin.Visible;
        if (_digWin.Visible) { _digWin.MoveToFront(); DigEnsureGrid(); if (_digSel < 0 && _digAreas.Count > 0) _digSel = _digAreas[0].Id; _digUiDirty = true; DigFillItems(); }
        else { _digTool = 0; DigToolButtons(); }
        GD.Print($"[dig] window={_digWin.Visible}");
    }

    void DigBuildWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _digWin = new PanelContainer { Name = "DigLootAreas", Position = new Vector2(70, 100), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 5);
        vb.AddChild(new Label { Text = "Areas (the top one wins where they overlap)" });
        _digList = new ItemList { CustomMinimumSize = new Vector2(0, 96), FocusMode = Control.FocusModeEnum.None, TooltipText = "Click an area to edit and paint it" };
        _digList.ItemSelected += ix => { if (_digUiSync) return; int i = (int)ix; if (i >= 0 && i < _digAreas.Count) { _digSel = _digAreas[i].Id; _digUiDirty = true; } };
        vb.AddChild(_digList);
        var lb = new HBoxContainer(); lb.AddThemeConstantOverride("separation", 4);
        Button B(string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; lb.AddChild(b); return b; }
        B("New Area", "Add an area at the top of the list", () => { var r = DigAddArea(null); if (r.StartsWith("fail")) DigMsg("Open a map first"); else if (_digTool == 0) { _digTool = 1; DigToolButtons(); } });
        B("Delete", "Delete the selected area", () => { if (DigSelArea != null) DigDelete(_digSel); });
        B("Move Up", "Higher in the list wins where areas overlap", () => DigMove(_digSel, -1));
        B("Move Down", "", () => DigMove(_digSel, 1));
        vb.AddChild(lb);

        _digSettings = new VBoxContainer(); _digSettings.AddThemeConstantOverride("separation", 4);
        var g = new GridContainer { Columns = 4 }; g.AddThemeConstantOverride("h_separation", 8); g.AddThemeConstantOverride("v_separation", 4);
        void Cell(string label, Control c, string tip) { g.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass }); c.TooltipText = tip; g.AddChild(c); }
        _digName = new LineEdit { CustomMinimumSize = new Vector2(160, 0) };
        _digName.TextChanged += t => { if (!_digUiSync) { DigSet("Rename dig area", "name", a => a.Name = t); DigFillList(); } };
        Cell("Name", _digName, "Shown in the list and in the server's rustbuild.dig command");
        _digColor = new ColorPickerButton { CustomMinimumSize = new Vector2(60, 0), EditAlpha = false };
        _digColor.ColorChanged += c => { if (!_digUiSync) { DigSet("Dig area colour", "col", a => a.Col = new Color(c.R, c.G, c.B)); DigFillList(); } };
        Cell("Colour", _digColor, "Colour of the area on the terrain while this window is open");
        _digNothing = new SpinBox { MinValue = 0, MaxValue = 100, Step = 1, Suffix = "%", CustomMinimumSize = new Vector2(100, 0), SelectAllOnFocus = true };
        _digNothing.ValueChanged += v => { if (!_digUiSync) { DigSet("Dig chance of nothing", "nothing", a => a.Nothing = (float)v); DigUpdatePct(); } };
        Cell("Chance of nothing", _digNothing, "Share of digs in this area that find nothing at all");
        _digDensity = new SpinBox { MinValue = 0, MaxValue = 2000, Step = 1, Suffix = "/km²", CustomMinimumSize = new Vector2(100, 0), SelectAllOnFocus = true };
        _digDensity.ValueChanged += v => { if (!_digUiSync) DigSet("Dig spots per km²", "density", a => a.Density = (float)v); };
        Cell("Extra dig spots", _digDensity, "Metal detector spots the server plugin keeps in this area on top of the game's own (per km², 0 = only the game's own)");
        _digSettings.AddChild(g);
        _digOn = new CheckBox { Text = "Enabled (off: the game's own loot here)", FocusMode = Control.FocusModeEnum.None };
        _digOn.Toggled += on => { if (!_digUiSync) { DigSet(on ? "Enable dig area" : "Disable dig area", null, a => a.On = on); DigFillList(); } };
        _digSettings.AddChild(_digOn);

        var tb = new HBoxContainer(); tb.AddThemeConstantOverride("separation", 4);
        tb.AddChild(new Label { Text = "Tool" });
        string[] tools = { "Off", "Paint", "Erase", "Rectangle", "Circle" };
        string[] tips = { "Camera only: clicks select prefabs as usual", "Click and drag on the terrain to paint the area (hold Shift to erase)", "Click and drag to erase", "Drag a rectangle to fill (Shift: erase)", "Drag from the centre to fill a circle (Shift: erase)" };
        for (int i = 0; i < tools.Length; i++)
        {
            int t = i;
            var b = new Button { Text = tools[i], ToggleMode = true, TooltipText = tips[i], FocusMode = Control.FocusModeEnum.None };
            b.Pressed += () => { _digTool = t; DigToolButtons(); };
            _digToolBtns.Add(b); tb.AddChild(b);
        }
        _digSettings.AddChild(tb);
        var rb = new HBoxContainer(); rb.AddThemeConstantOverride("separation", 6);
        rb.AddChild(new Label { Text = "Brush radius" });
        _digRadiusSpin = new SpinBox { MinValue = 1, MaxValue = 500, Step = 1, Value = _digRadius, Suffix = "m", CustomMinimumSize = new Vector2(90, 0), SelectAllOnFocus = true, TooltipText = "Size of the paint / erase brush" };
        _digRadiusSpin.ValueChanged += v => _digRadius = (float)v;
        rb.AddChild(_digRadiusSpin);
        var clr = new Button { Text = "Clear Area", FocusMode = Control.FocusModeEnum.None, TooltipText = "Erase all of the selected area's painting" }; clr.Pressed += DigClearSel; rb.AddChild(clr);
        _digOvChk = new CheckBox { Text = "Show on terrain", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None }; _digOvChk.Toggled += on => _digShowOverlay = on; rb.AddChild(_digOvChk);
        _digSettings.AddChild(rb);
        _digInfo = new Label { Modulate = new Color(1, 1, 1, 0.75f) };
        _digSettings.AddChild(_digInfo);
        _digSettings.AddChild(new HSeparator());

        var body = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; body.AddThemeConstantOverride("separation", 8);
        var left = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsStretchRatio = 2.4f };
        var lh = new HBoxContainer(); lh.AddChild(new Label { Text = "Loot table", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _digTotal = new Label { Modulate = new Color(1, 1, 1, 0.7f) }; lh.AddChild(_digTotal);
        left.AddChild(lh);
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 240), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _digRows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(_digRows); left.AddChild(scroll);
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(190, 0) };
        right.AddChild(new Label { Text = "Items (click to add)" });
        _digSearch = new LineEdit { PlaceholderText = "Search..." }; _digSearch.TextChanged += _ => DigFillItems();
        right.AddChild(_digSearch);
        _digItemList = new ItemList { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(190, 220), FixedIconSize = new Vector2I(24, 24), TooltipText = "Click an item to add it to the selected area's loot table" };
        _digItemList.ItemClicked += (ix, _, btn) => { if (btn == (long)MouseButton.Left && ix >= 0 && ix < _digShown.Count) DigAddItem(_digShown[(int)ix].Short); };
        right.AddChild(_digItemList);
        body.AddChild(left); body.AddChild(right);
        _digSettings.AddChild(body);
        vb.AddChild(_digSettings);
        _digStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(600, 0), Modulate = new Color(1, 1, 1, 0.8f) };
        _digStatus.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_digStatus);
        _digWin.AddChild(vb);
        _uiLayer.AddChild(_digWin);
        MakeFloating(_digWin, "Dig Loot Areas", 640, 0);
        _digWin.VisibilityChanged += () => { if (!_digWin.Visible) { _digTool = 0; DigToolButtons(); DigShapeViz(false, default, default, 0); if (_digCursor != null) _digCursor.Visible = false; } };
        GetTree().ProcessFrame += DigTick;
        DigToolButtons();
    }

    void DigMsg(string m) { if (_digStatus != null) _digStatus.Text = m; GD.Print("[dig] " + m); }
    void DigToolButtons() { for (int i = 0; i < _digToolBtns.Count; i++) _digToolBtns[i].SetPressedNoSignal(i == _digTool); }

    Texture2D DigSwatch(Color c)
    {
        string k = c.ToHtml(false);
        if (_digSwatches.TryGetValue(k, out var t)) return t;
        var img = Image.CreateEmpty(14, 14, false, Image.Format.Rgba8); img.Fill(c);
        return _digSwatches[k] = ImageTexture.CreateFromImage(img);
    }

    void DigFillList()
    {
        if (_digList == null) return;
        _digUiSync = true;
        _digList.Clear();
        for (int i = 0; i < _digAreas.Count; i++)
        {
            var a = _digAreas[i];
            int ix = _digList.AddItem($"{a.Name}   —  {DigKm2(a):0.###} km², {a.Items.Count} item{(a.Items.Count == 1 ? "" : "s")}{(a.On ? "" : "  (off)")}", DigSwatch(a.Col));
            if (a.Id == _digSel) _digList.Select(ix);
        }
        _digUiSync = false;
    }

    void DigRebuildUi()
    {
        _digUiDirty = false;
        if (_digWin == null) return;
        DigFillList();
        var a = DigSelArea;
        _digSettings.Visible = a != null;
        _digUiSync = true;
        if (a != null)
        {
            if (_digName.Text != a.Name) _digName.Text = a.Name;
            _digColor.Color = a.Col; _digOn.ButtonPressed = a.On; _digNothing.Value = a.Nothing; _digDensity.Value = a.Density;
        }
        _digUiSync = false;
        DigFillRows();
        DigInfoText();
        if (a == null) DigMsg(_digAreas.Count == 0 ? "Click New Area, pick a tool and paint on the terrain. Players who dig with a metal detector there get the area's loot (with the RustBuildHelper server plugin)." : "Select an area");
    }

    void DigInfoText()
    {
        var a = DigSelArea; if (a == null || _digInfo == null) return;
        int n = DigCount(a);
        _digInfo.Text = $"{n:N0} cells of {DigCell:0.#} m painted = {DigKm2(a):0.###} km²{(a.Density > 0 ? $", about {Math.Round(a.Density * DigKm2(a)):0} extra dig spots" : "")}";
    }

    void DigFillRows()
    {
        foreach (var c in _digRows.GetChildren()) { _digRows.RemoveChild(c); c.QueueFree(); }
        _digPctLabels.Clear();
        var a = DigSelArea; if (a == null) return;
        var head = new HBoxContainer();
        void H(string t, int w, string tip = "") => head.AddChild(new Label { Text = t, CustomMinimumSize = new Vector2(w, 0), TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
        H("", 24); H("Item", 120); H("Min", 62); H("Max", 62); H("Weight", 70, "The higher the weight, the more often this item is picked"); H("Chance", 52); H("Skin", 74, "Workshop skin ID (0 = default)"); H("Name", 74, "Custom item name (empty = the game's)");
        _digRows.AddChild(head);
        int id = a.Id;
        for (int i = 0; i < a.Items.Count; i++)
        {
            var it = a.Items[i]; int ix = i;
            var r = new HBoxContainer { Name = $"Row{i}" }; r.AddThemeConstantOverride("separation", 3);
            r.AddChild(new TextureRect { Texture = OfIcon(it.Short), CustomMinimumSize = new Vector2(24, 24), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered });
            r.AddChild(new Label { Text = ItemName(it.Short), CustomMinimumSize = new Vector2(120, 0), TooltipText = it.Short, ClipText = true });
            SpinBox Sp(int v, int min, int max, string key, Action<DigItem, int> set)
            {
                var s = new SpinBox { MinValue = min, MaxValue = max, Step = 1, Value = v, CustomMinimumSize = new Vector2(62, 0), SelectAllOnFocus = true };
                s.ValueChanged += x => { DigSet("Dig loot " + key, $"{key}{ix}_", ar => { if (ix < ar.Items.Count) set(ar.Items[ix], (int)x); }); DigUpdatePct(); };
                r.AddChild(s); return s;
            }
            Sp(it.Min, 1, 1000000, "min", (d, x) => { d.Min = x; if (d.Max < x) d.Max = x; });
            Sp(it.Max, 1, 1000000, "max", (d, x) => d.Max = Math.Max(x, d.Min));
            Sp(it.Weight, 0, 1000000, "weight", (d, x) => d.Weight = x).CustomMinimumSize = new Vector2(70, 0);
            var pct = new Label { CustomMinimumSize = new Vector2(52, 0) }; r.AddChild(pct); _digPctLabels.Add((pct, ix));
            var skin = new LineEdit { Text = it.Skin.ToString(), CustomMinimumSize = new Vector2(74, 0), SelectAllOnFocus = true };
            skin.TextChanged += t => { if (ulong.TryParse(t.Trim(), out var s) || t.Trim() == "") DigSet("Dig loot skin", $"skin{ix}_", ar => { if (ix < ar.Items.Count) ar.Items[ix].Skin = t.Trim() == "" ? 0 : s; }); };
            r.AddChild(skin);
            WsWatchEdit(skin, true);   // WorkshopSkins.cs: workshop icon
            SkinPickerEdit(skin, SkKItem, () => ItemName(it.Short), false);   // SkinPicker.cs: saved / recent skin IDs
            var nm = new LineEdit { Text = it.Name, CustomMinimumSize = new Vector2(74, 0), PlaceholderText = "default" };
            nm.TextChanged += t => DigSet("Dig loot name", $"name{ix}_", ar => { if (ix < ar.Items.Count) ar.Items[ix].Name = t; });
            r.AddChild(nm);
            LootItemDetailsRowButton(r, it.Short, () => it.X, s => DigSet("Dig loot item details", null, ar => { if (ix < ar.Items.Count) ar.Items[ix].X = s ?? ""; }, true), true, true);   // LootItemDetailsUi.cs
            var del = new Button { Text = "✕", TooltipText = "Remove", FocusMode = Control.FocusModeEnum.None };
            del.Pressed += () => DigSet("Remove dig loot item", null, ar => { if (ix < ar.Items.Count) ar.Items.RemoveAt(ix); }, true);
            r.AddChild(del);
            _digRows.AddChild(r);
        }
        if (a.Items.Count == 0) _digRows.AddChild(new Label { Text = "No items: digs here give the game's own loot (only the chance of nothing applies).\nClick items in the list on the right to add them.", AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = new Color(1, 1, 1, 0.7f) });
        DigUpdatePct();
    }

    // each item's share of the digs (after the chance of nothing)
    void DigUpdatePct()
    {
        var a = DigSelArea; if (a == null) return;
        long tot = a.Items.Where(i => i.Weight > 0).Sum(i => (long)i.Weight);
        double keep = 1.0 - a.Nothing / 100.0;
        foreach (var (pct, ix) in _digPctLabels)
            if (ix < a.Items.Count) pct.Text = tot > 0 && a.Items[ix].Weight > 0 ? $"{100.0 * keep * a.Items[ix].Weight / tot:0.#} %" : "0 %";
        if (_digTotal != null) _digTotal.Text = a.Items.Count == 0 ? "" : $"total weight {tot}, nothing {a.Nothing:0.#} %";
    }

    void DigFillItems()
    {
        if (_digItemList == null) return;
        string f = (_digSearch.Text ?? "").Trim().ToLowerInvariant();
        _digItemList.Clear(); _digShown.Clear(); _digIconQueue.Clear();
        foreach (var it in ItemCatalog())
        {
            if (f.Length > 0 && !it.Name.ToLowerInvariant().Contains(f) && !it.Short.Contains(f)) continue;
            _digShown.Add(new LootVendingItemRef { Short = it.Short, Name = it.Name });
            int ix = _digItemList.AddItem(it.Name);
            _digItemList.SetItemTooltip(ix, it.Short);
            if (_ofIcons.TryGetValue(it.Short, out var t)) { if (t != null) _digItemList.SetItemIcon(ix, t); }
            else _digIconQueue.Enqueue((ix, it.Short));
        }
        if (_digShown.Count == 0) _digItemList.AddItem(bundles == null ? "(game files not loaded)" : "(no match)");
    }

    void DigTick()
    {
        if (_digWin == null || !IsInsideTree() || !_digWin.Visible) return;
        if (_digUiDirty) DigRebuildUi();
        // item icons a few per frame (each is a PNG read)
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (_digIconQueue.Count > 0 && sw.ElapsedMilliseconds < 4)
        {
            var (ix, sn) = _digIconQueue.Dequeue();
            var t = OfIcon(sn);
            if (t != null && ix < _digItemList.ItemCount && _digItemList.GetItemTooltip(ix) == sn) _digItemList.SetItemIcon(ix, t);
        }
        DigCursorTick();
        if (_digStroke != null && Engine.GetProcessFrames() % 10 == 0) DigInfoText();
        if (_digTool != 0 && DigSelArea != null && _digStroke == null && _cam != null)
        {
            var mp = GetViewport().GetMousePosition();
            if (Engine.GetProcessFrames() % 6 == 0 && RayTerrain(_cam.ProjectRayOrigin(mp), _cam.ProjectRayNormal(mp), out var h))
            {
                var at = DigAreaAt(h.X, h.Z);
                _digStatus.Text = $"({h.X:0}, {-h.Z:0}): {(at == null ? "no dig area — the game's loot" : at.Name)}.  {(_digTool <= 2 ? "Drag to " + (_digTool == 2 ? "erase" : "paint (Shift erases)") : "Drag to fill (Shift erases), Esc cancels")}; hold the right mouse button to fly.";
            }
        }
    }
}
