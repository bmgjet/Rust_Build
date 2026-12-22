using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Tools ▸ Entities ▸ Player Spawn Loadout… (plug36): what a player gets when they spawn on the map — items with amount, skin
// (workshop badge) and place (clothing slot / belt / inventory), on the first spawn and / or on respawns, replacing or added
// to the game's rock and torch. Saved in the RustBuild data as <loadout first respawn mode><item short amount skin where slot/>
// (one undo step per change, co-op item kind "loadout"); RustBuildHelper (feature "loadout") gives it on the server.
public partial class Main
{
    public sealed class LoItem
    {
        public string Short = ""; public int Amount = 1; public ulong Skin; public string Where = "belt"; public int Slot = -1; public string X = "";   // X: LootItemDetails.cs item details
        public LoItem Clone() => (LoItem)MemberwiseClone();
    }
    public sealed class LoSet
    {
        public bool First = true, Respawn = true, Replace = true;
        public List<LoItem> Items = new();
        public LoSet Clone() => new() { First = First, Respawn = Respawn, Replace = Replace, Items = Items.Select(i => i.Clone()).ToList() };
        public XElement Xml() => new("loadout", new XAttribute("first", First ? 1 : 0), new XAttribute("respawn", Respawn ? 1 : 0), new XAttribute("mode", Replace ? "replace" : "add"),
            Items.Select(i => new XElement("item", new XAttribute("short", i.Short), new XAttribute("amount", i.Amount), new XAttribute("skin", i.Skin), new XAttribute("where", i.Where), new XAttribute("slot", i.Slot), string.IsNullOrEmpty(i.X) ? null : new XAttribute("x", i.X))));
        public static LoSet From(XElement e)
        {
            var s = new LoSet();
            if (e == null) return s;
            s.First = PF(e.Attribute("first"), 1) != 0; s.Respawn = PF(e.Attribute("respawn"), 1) != 0; s.Replace = (string)e.Attribute("mode") != "add";
            foreach (var x in e.Elements("item"))
            {
                string sn = (string)x.Attribute("short"); if (string.IsNullOrEmpty(sn)) continue;
                string w = (string)x.Attribute("where") ?? "belt";
                s.Items.Add(new LoItem { Short = sn, Amount = Math.Max(1, (int)PF(x.Attribute("amount"), 1)), Skin = ulong.TryParse((string)x.Attribute("skin"), out var k) ? k : 0, Where = w is "wear" or "main" ? w : "belt", Slot = (int)PF(x.Attribute("slot"), -1), X = (string)x.Attribute("x") ?? "" });
            }
            return s;
        }
        public string Sig() => Xml().ToString(SaveOptions.DisableFormatting);
    }
    public static readonly string[] LoWhere = { "wear", "belt", "main" };
    public static readonly string[] LoWhereName = { "Clothing", "Belt", "Inventory" };
    public static readonly int[] LoCap = { 8, 6, 24 };   // PlayerInventory containerWear / containerBelt / containerMain
    static readonly string[] LoCatNames = { "Weapon", "Construction", "Items", "Resources", "Attire", "Tool", "Medical", "Food", "Ammunition", "Traps", "Misc", "", "", "Component", "", "", "Electrical", "Fun" };   // ItemCategory

    LoSet _lo = new();
    readonly object CoopLoKey = new();
    int _loVer;

    void LoMapReset() { _lo = new LoSet(); _loVer++; _loUiDirty = true; }

    sealed class LoOp : IUndoable
    {
        readonly Main m; public LoSet Before, After; readonly string label; public string Key; public ulong At;
        public string Label => label;
        public LoOp(Main m, LoSet b, LoSet a, string label) { this.m = m; Before = b; After = a; this.label = label; }
        public void DoUndo() => m.LoSetAll(Before);
        public void DoRedo() => m.LoSetAll(After);
    }
    void LoSetAll(LoSet s) { _lo = s.Clone(); _loVer++; _loUiDirty = true; }

    // one undo step; key: edits of the same field within 2 s merge (typing in a box)
    void LoEdit(string label, Action<LoSet> change, string key = null, bool rebuild = true)
    {
        var before = _lo.Clone();
        change(_lo);
        if (before.Sig() == _lo.Sig()) return;
        var after = _lo.Clone();
        _loVer++;
        if (rebuild) _loUiDirty = true; else _loGridDirty = true;
        ulong now = Time.GetTicksMsec();
        if (key != null && _undoTop == _undoStack.Count && _undoTop > 0 && _undoStack[_undoTop - 1] is LoOp last && last.Key == key && now - last.At < 2000)
        { last.After = after; last.At = now; CoopMarkDirty(); return; }
        Push(new LoOp(this, before, after, label) { Key = key, At = now });
    }

    // where a newly added item goes: clothing to its slot row, weapons / tools / meds / food on the belt, the rest inside
    string LoDefaultWhere(string sn)
    {
        ItemCatalog();
        int cat = _itemByShort != null && _itemByShort.TryGetValue(sn, out var d) ? d.Cat : -1;
        return cat == 4 ? "wear" : cat is 0 or 5 or 6 or 7 ? "belt" : "main";
    }
    public string LoAddItem(string sn, int amount = 1)
    {
        if (string.IsNullOrEmpty(sn)) return "fail no item";
        LoEdit("Add loadout item", s => s.Items.Add(new LoItem { Short = sn, Amount = Math.Max(1, amount), Where = LoDefaultWhere(sn) }));
        return "ok " + _lo.Items.Count;
    }

    // planned placement: items with a slot take it, the others fill the free slots in list order (like the server)
    public List<(int item, int where, int slot)> LoLayout()
    {
        var res = new List<(int, int, int)>();
        var used = new[] { new bool[LoCap[0]], new bool[LoCap[1]], new bool[LoCap[2]] };
        for (int i = 0; i < _lo.Items.Count; i++)
        {
            var it = _lo.Items[i]; int w = Array.IndexOf(LoWhere, it.Where); if (w < 0) w = 1;
            if (it.Slot >= 0 && it.Slot < LoCap[w] && !used[w][it.Slot]) { used[w][it.Slot] = true; res.Add((i, w, it.Slot)); }
            else res.Add((i, w, -1));
        }
        for (int k = 0; k < res.Count; k++)
        {
            var (i, w, s) = res[k]; if (s >= 0) continue;
            int f = Array.IndexOf(used[w], false);
            if (f < 0) { w = 2; f = Array.IndexOf(used[2], false); }   // full: the server puts it anywhere it fits
            if (f >= 0) used[w][f] = true;
            res[k] = (i, w, f);
        }
        return res;
    }

    // ---------------------------------------------------------------- map data (MapExt.cs hooks)
    int LoWriteXml(XElement root)
    {
        if (_lo.Items.Count == 0) return 0;
        root.Add(_lo.Xml());
        GD.Print($"[loadout] wrote {_lo.Items.Count} spawn loadout item(s)");
        return 1;
    }
    void LoLoadXml(XElement root)
    {
        _lo = LoSet.From(root?.Element("loadout")); _loVer++; _loUiDirty = true;
        if (_lo.Items.Count > 0) GD.Print($"[loadout] loaded {_lo.Items.Count} spawn loadout item(s)");
    }

    // ---------------------------------------------------------------- co-op (item kind "loadout", one item)
    byte[] CoopLoBytes() => _lo.Items.Count == 0 && _lo.First && _lo.Respawn && _lo.Replace ? null : Utf8(_lo.Sig());
    void CoopRebuildLo(List<CoopMerge> merged)
    {
        var m = merged.FirstOrDefault();
        _lo = LoSet.From(m == null ? null : XElement.Parse(Utf8s(m.D))); _loVer++; _loUiDirty = true;
    }

    // ---------------------------------------------------------------- window
    PanelContainer _loWin;
    bool _loUiDirty = true, _loGridDirty;
    CheckBox _loFirst, _loRespawn;
    OptionButton _loMode, _loCat;
    LineEdit _loSearch;
    ItemList _loItems;
    VBoxContainer _loRows;
    GridContainer[] _loGrid;
    Label _loStatus;
    readonly List<ItemDef> _loShown = new();
    readonly Queue<(int ix, string sn)> _loIconQueue = new();
    static readonly int[] LoCatIds = { -1, 0, 4, 5, 6, 7, 8, 1, 2, 3, 13, 16, 9, 17, 10 };

    public void ToggleLoadoutWindow()
    {
        if (_loWin == null) LoBuildWindow();
        _loWin.Visible = !_loWin.Visible;
        if (_loWin.Visible) { _loWin.MoveToFront(); _loUiDirty = true; LoFillItems(); }
    }

    void LoBuildWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _loWin = new PanelContainer { Name = "SpawnLoadout", Position = new Vector2(90, 90), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
        vb.AddChild(new Label
        {
            Text = "What players get when they spawn on this map. Saved with the map; the RustBuildHelper server plugin gives it to them (Tools ▸ Utilities ▸ Server Plugin…).",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(720, 0), Modulate = new Color(1, 1, 1, 0.75f),
        });
        var ob = new HBoxContainer(); ob.AddThemeConstantOverride("separation", 10);
        _loFirst = new CheckBox { Text = "First spawn", FocusMode = Control.FocusModeEnum.None, TooltipText = "A player new to this server (or wiped) gets the loadout when they spawn the first time" };
        _loFirst.Toggled += on => LoEdit(on ? "Loadout on first spawn" : "No loadout on first spawn", s => s.First = on);
        _loRespawn = new CheckBox { Text = "Every respawn", FocusMode = Control.FocusModeEnum.None, TooltipText = "Players get the loadout each time they respawn after dying (not when they wake up in a sleeping bag or bed with their things)" };
        _loRespawn.Toggled += on => LoEdit(on ? "Loadout on respawn" : "No loadout on respawn", s => s.Respawn = on);
        _loMode = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "The game gives every new player a rock and a torch" };
        _loMode.AddItem("Instead of the rock and torch"); _loMode.AddItem("On top of the rock and torch");
        _loMode.ItemSelected += ix => LoEdit("Loadout mode", s => s.Replace = ix == 0);
        ob.AddChild(_loFirst); ob.AddChild(_loRespawn); ob.AddChild(_loMode);
        var clr = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None, TooltipText = "Remove all items (players get the game's rock and torch)" };
        clr.Pressed += () => LoEdit("Clear loadout", s => s.Items.Clear());
        var starter = new Button { Text = "Starter Kit", FocusMode = Control.FocusModeEnum.None, TooltipText = "Fill in a small starter kit: rock, torch, bandages, a stone hatchet and pickaxe, burlap clothes" };
        starter.Pressed += LoStarterKit;
        ob.AddChild(clr); ob.AddChild(starter);
        vb.AddChild(ob);

        var body = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; body.AddThemeConstantOverride("separation", 10);
        var left = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsStretchRatio = 2.2f }; left.AddThemeConstantOverride("separation", 4);
        left.AddChild(new Label { Text = "Items" });
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(520, 300), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _loRows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(_loRows); left.AddChild(scroll);
        left.AddChild(new Label { Text = "How it looks in the player's inventory" });
        _loGrid = new GridContainer[3];
        for (int w = 0; w < 3; w++)
        {
            var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 6);
            row.AddChild(new Label { Text = LoWhereName[w], CustomMinimumSize = new Vector2(70, 0) });
            _loGrid[w] = new GridContainer { Columns = w == 2 ? 6 : LoCap[w] };
            _loGrid[w].AddThemeConstantOverride("h_separation", 2); _loGrid[w].AddThemeConstantOverride("v_separation", 2);
            row.AddChild(_loGrid[w]);
            left.AddChild(row);
        }
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(220, 0) }; right.AddThemeConstantOverride("separation", 4);
        right.AddChild(new Label { Text = "Game items (click to add)" });
        _loCat = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        foreach (int c in LoCatIds) _loCat.AddItem(c < 0 ? "All categories" : LoCatNames[c]);
        _loCat.ItemSelected += _ => LoFillItems();
        right.AddChild(_loCat);
        _loSearch = new LineEdit { PlaceholderText = "Search...", ClearButtonEnabled = true }; _loSearch.TextChanged += _ => LoFillItems();
        right.AddChild(_loSearch);
        _loItems = new ItemList { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(220, 450), FixedIconSize = new Vector2I(28, 28), TooltipText = "Click an item to add it to the loadout" };
        _loItems.ItemClicked += (ix, _, btn) => { if (btn == (long)MouseButton.Left && ix >= 0 && ix < _loShown.Count) LoAddItem(_loShown[(int)ix].Short); };
        right.AddChild(_loItems);
        body.AddChild(left); body.AddChild(right);
        vb.AddChild(body);
        _loStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(720, 0), Modulate = new Color(1, 1, 1, 0.8f) };
        _loStatus.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_loStatus);
        _loWin.AddChild(vb);
        _uiLayer.AddChild(_loWin);
        MakeFloating(_loWin, "Player Spawn Loadout", 760, 0);
        GetTree().ProcessFrame += LoTick;
    }

    void LoStarterKit()
    {
        var kit = new (string sn, int n, string w)[] { ("rock", 1, "belt"), ("torch", 1, "belt"), ("stonehatchet", 1, "belt"), ("stone.pickaxe", 1, "belt"), ("bandage", 3, "belt"), ("burlap.shirt", 1, "wear"), ("burlap.trousers", 1, "wear"), ("burlap.shoes", 1, "wear") };
        ItemCatalog();
        LoEdit("Starter kit loadout", s => { s.Items.Clear(); foreach (var (sn, n, w) in kit) if (_itemByShort == null || _itemByShort.ContainsKey(sn)) s.Items.Add(new LoItem { Short = sn, Amount = n, Where = w }); });
    }

    void LoRebuildUi()
    {
        _loUiDirty = false;
        if (_loWin == null) return;
        _loFirst.SetPressedNoSignal(_lo.First); _loRespawn.SetPressedNoSignal(_lo.Respawn);
        _loMode.Select(_lo.Replace ? 0 : 1);
        foreach (var c in _loRows.GetChildren()) { _loRows.RemoveChild(c); c.QueueFree(); }
        var head = new HBoxContainer();
        void H(string t, int w, string tip = "") => head.AddChild(new Label { Text = t, CustomMinimumSize = new Vector2(w, 0), TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
        H("", 28); H("Item", 130); H("Amount", 74); H("Place", 96, "Clothing (worn), belt (hotbar) or inventory"); H("Slot", 64, "Which slot (Any = the first free one)"); H("Skin", 140, "Workshop skin ID (0 = default)");
        _loRows.AddChild(head);
        for (int i = 0; i < _lo.Items.Count; i++)
        {
            var it = _lo.Items[i]; int ix = i;
            var r = new HBoxContainer { Name = $"Row{i}" }; r.AddThemeConstantOverride("separation", 3);
            r.AddChild(new TextureRect { Texture = OfIcon(it.Short), CustomMinimumSize = new Vector2(28, 28), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered });
            r.AddChild(new Label { Text = ItemName(it.Short), CustomMinimumSize = new Vector2(130, 0), TooltipText = it.Short, ClipText = true });
            var amt = new SpinBox { MinValue = 1, MaxValue = 100000, Step = 1, Value = it.Amount, CustomMinimumSize = new Vector2(74, 0), SelectAllOnFocus = true };
            amt.ValueChanged += v => LoEdit("Loadout amount", s => { if (ix < s.Items.Count) s.Items[ix].Amount = (int)v; }, "amt" + ix, false);
            r.AddChild(amt);
            var where = new OptionButton { FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(96, 0) };
            foreach (var n in LoWhereName) where.AddItem(n);
            where.Select(Math.Max(0, Array.IndexOf(LoWhere, it.Where)));
            where.ItemSelected += w => LoEdit("Loadout place", s => { if (ix < s.Items.Count) { s.Items[ix].Where = LoWhere[w]; if (s.Items[ix].Slot >= LoCap[w]) s.Items[ix].Slot = -1; } });
            r.AddChild(where);
            var slot = new OptionButton { FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(64, 0) };
            int wi = Math.Max(0, Array.IndexOf(LoWhere, it.Where));
            slot.AddItem("Any");
            for (int k = 0; k < LoCap[wi]; k++) slot.AddItem((k + 1).ToString());
            slot.Select(it.Slot >= 0 && it.Slot < LoCap[wi] ? it.Slot + 1 : 0);
            slot.ItemSelected += k => LoEdit("Loadout slot", s => { if (ix < s.Items.Count) s.Items[ix].Slot = (int)k - 1; });
            r.AddChild(slot);
            var skin = new LineEdit { Text = it.Skin.ToString(), CustomMinimumSize = new Vector2(140, 0), SelectAllOnFocus = true };
            skin.TextChanged += t => { if (ulong.TryParse(t.Trim(), out var k) || t.Trim() == "") LoEdit("Loadout skin", s => { if (ix < s.Items.Count) s.Items[ix].Skin = t.Trim() == "" ? 0 : k; }, "skin" + ix, false); };
            r.AddChild(skin);
            WsWatchEdit(skin, true);   // WorkshopSkins.cs: workshop icon + name
            SkinPickerEdit(skin, SkKItem, () => ItemName(it.Short), false);   // SkinPicker.cs: saved / recent skin IDs
            LootItemDetailsRowButton(r, it.Short, () => it.X, s => LoEdit("Loadout item details", st => { if (ix < st.Items.Count) st.Items[ix].X = s ?? ""; }), true, false);   // LootItemDetailsUi.cs
            Button B(string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; r.AddChild(b); return b; }
            B("▲", "Move up", () => LoEdit("Move loadout item", s => { if (ix > 0) (s.Items[ix - 1], s.Items[ix]) = (s.Items[ix], s.Items[ix - 1]); })).Disabled = i == 0;
            B("▼", "Move down", () => LoEdit("Move loadout item", s => { if (ix + 1 < s.Items.Count) (s.Items[ix + 1], s.Items[ix]) = (s.Items[ix], s.Items[ix + 1]); })).Disabled = i == _lo.Items.Count - 1;
            B("✕", "Remove", () => LoEdit("Remove loadout item", s => { if (ix < s.Items.Count) s.Items.RemoveAt(ix); }));
            _loRows.AddChild(r);
        }
        if (_lo.Items.Count == 0) _loRows.AddChild(new Label { Text = "No items: players get the game's rock and torch.\nClick items in the list on the right to add them.", AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = new Color(1, 1, 1, 0.7f) });
        LoFillGrid();
        LoStatusText();
    }

    void LoFillGrid()
    {
        var lay = LoLayout();
        for (int w = 0; w < 3; w++)
        {
            foreach (var c in _loGrid[w].GetChildren()) { _loGrid[w].RemoveChild(c); c.QueueFree(); }
            for (int k = 0; k < LoCap[w]; k++)
            {
                var cell = new PanelContainer { CustomMinimumSize = new Vector2(38, 38) };
                cell.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.2f, 0.2f, 0.2f, 0.75f), CornerRadiusTopLeft = 2, CornerRadiusTopRight = 2, CornerRadiusBottomLeft = 2, CornerRadiusBottomRight = 2 });
                var hit = lay.FirstOrDefault(l => l.where == w && l.slot == k);
                if (lay.Any(l => l.where == w && l.slot == k))
                {
                    var it = _lo.Items[hit.item];
                    cell.TooltipText = $"{ItemName(it.Short)} x{it.Amount}{(it.Skin != 0 ? $" (skin {it.Skin})" : "")}";
                    cell.AddChild(new TextureRect { Texture = OfIcon(it.Short), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, MouseFilter = Control.MouseFilterEnum.Ignore });
                    if (it.Amount > 1) { var n = new Label { Text = "x" + it.Amount, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, MouseFilter = Control.MouseFilterEnum.Ignore }; n.AddThemeFontSizeOverride("font_size", 10); cell.AddChild(n); }
                }
                _loGrid[w].AddChild(cell);
            }
        }
    }

    void LoStatusText()
    {
        if (_loStatus == null) return;
        var lay = LoLayout();
        int lost = lay.Count(l => l.slot < 0);
        _loStatus.Text = _lo.Items.Count == 0 ? "Players get the game's rock and torch." :
            $"{_lo.Items.Count} item(s), {(_lo.Replace ? "instead of" : "on top of")} the rock and torch, {(_lo.First && _lo.Respawn ? "on every spawn" : _lo.First ? "on the first spawn only" : _lo.Respawn ? "on respawns only" : "never (tick First spawn or Every respawn)")}."
            + (lost > 0 ? $" {lost} item(s) don't fit." : "");
    }

    void LoFillItems()
    {
        if (_loItems == null) return;
        string f = (_loSearch.Text ?? "").Trim().ToLowerInvariant();
        int cat = LoCatIds[Math.Max(0, _loCat.Selected)];
        _loItems.Clear(); _loShown.Clear(); _loIconQueue.Clear();
        foreach (var it in ItemCatalog())
        {
            if (cat >= 0 && it.Cat != cat) continue;
            if (f.Length > 0 && !it.Name.ToLowerInvariant().Contains(f) && !it.Short.Contains(f)) continue;
            _loShown.Add(it);
            int ix = _loItems.AddItem(it.Name);
            _loItems.SetItemTooltip(ix, it.Short);
            if (_ofIcons.TryGetValue(it.Short, out var t)) { if (t != null) _loItems.SetItemIcon(ix, t); }
            else _loIconQueue.Enqueue((ix, it.Short));
        }
        if (_loShown.Count == 0) _loItems.AddItem(bundles == null ? "(game files not loaded)" : "(no match)");
    }

    void LoTick()
    {
        if (_loWin == null || !IsInsideTree() || !_loWin.Visible) return;
        if (_loUiDirty) LoRebuildUi();
        else if (_loGridDirty) { _loGridDirty = false; LoFillGrid(); LoStatusText(); }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (_loIconQueue.Count > 0 && sw.ElapsedMilliseconds < 4)
        {
            var (ix, sn) = _loIconQueue.Dequeue();
            var t = OfIcon(sn);
            if (t != null && ix < _loItems.ItemCount && _loItems.GetItemTooltip(ix) == sn) _loItems.SetItemIcon(ix, t);
        }
    }
}
