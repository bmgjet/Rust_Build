using Godot;
using System;
using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

// spray40: one reusable skin ID picker for every field that takes a skin / Workshop ID (Entity Data skin, wallpaper Custom ID,
// Building Planner / Inspector wallpapers, dig loot, spawn loadout, save editor, Spray Decals, play mode spray can). Next to the
// field: ★ saves the current ID (click again to forget it), ▾ opens "Saved" (with optional names) and "Recent" (the last 12 IDs
// used, automatic). Entries show the Workshop picture + name (misc29's cached fetch) and fill the field on click. One store for
// all maps (RustBuildData/skin_ids.cfg). Kinds keep sprays, wallpapers and item skins apart: the Workshop tags decide when known
// (and item fields can show only skins for their item), else the kind the ID was used as.
public partial class Main
{
    public const int SkKItem = 0, SkKSpray = 1, SkKWall = 2;
    sealed class SkinEntry { public ulong Id; public string Name = "", Tags = ""; public int Kind; public bool Saved; public long Used, SavedAt; }
    List<SkinEntry> _skIds;
    readonly List<(Button star, Func<ulong> cur)> _skStars = new();
    Godot.Timer _skPickTimer;
    PopupPanel _skPickPop;
    const int SkRecentMax = 12;
    static string SkIdsPath => UserFile("skin_ids.cfg");
    static readonly string[] SkKindName = { "item skins", "sprays", "wallpapers" };

    // ---------------------------------------------------------------- store
    List<SkinEntry> SkIds()
    {
        if (_skIds != null) return _skIds;
        _skIds = new();
        try
        {
            var cf = new ConfigFile();
            if (cf.Load(SkIdsPath) == Error.Ok)
                foreach (var v in Json.ParseString((string)cf.GetValue("skin_ids", "list", "[]")).AsGodotArray())
                {
                    if (v.VariantType != Variant.Type.Dictionary) continue;
                    var d = v.AsGodotDictionary();
                    string G(string k) => d.ContainsKey(k) ? d[k].ToString() : "";
                    if (!ulong.TryParse(G("id"), out var id) || id == 0 || _skIds.Any(e => e.Id == id)) continue;
                    _skIds.Add(new SkinEntry { Id = id, Name = G("name"), Tags = G("tags"), Kind = int.TryParse(G("kind"), out var k) ? Math.Clamp(k, 0, 2) : 0,
                        Saved = G("saved") is "true" or "True", Used = long.TryParse(G("used"), out var u) ? u : 0, SavedAt = long.TryParse(G("savedat"), out var sa) ? sa : 0 });
                }
        }
        catch (Exception ex) { GD.Print("[skinpick] " + ex.Message); }
        return _skIds;
    }
    void SkIdsSave()
    {
        var l = SkIds();
        // recent-only entries: keep the newest 12 of each kind
        var drop = new HashSet<SkinEntry>();
        for (int k = 0; k < 3; k++) foreach (var e in l.Where(e => !e.Saved && SkIdKind(e) == k).OrderByDescending(e => e.Used).Skip(SkRecentMax)) drop.Add(e);
        l.RemoveAll(e => drop.Contains(e) || (!e.Saved && e.Used == 0));
        var arr = new Godot.Collections.Array();
        foreach (var e in l) arr.Add(new Godot.Collections.Dictionary { ["id"] = e.Id.ToString(), ["name"] = e.Name, ["tags"] = e.Tags, ["kind"] = e.Kind.ToString(), ["saved"] = e.Saved ? "true" : "false", ["used"] = e.Used.ToString(), ["savedat"] = e.SavedAt.ToString() });
        try { var cf = new ConfigFile(); cf.SetValue("skin_ids", "list", Json.Stringify(arr)); cf.Save(SkIdsPath); } catch { }
    }
    static long SkNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    SkinEntry SkIdGet(ulong id, int kind, bool create)
    {
        var e = SkIds().FirstOrDefault(x => x.Id == id);
        if (e == null && create && id != 0) { e = new SkinEntry { Id = id, Kind = kind }; _skIds.Add(e); }
        return e;
    }
    // tags from the workshop answer (kept in the store so lists filter before the lookup finishes)
    string SkIdTags(SkinEntry e)
    {
        if (_ws.TryGetValue(e.Id, out var w) && w.State == 2 && w.Tags != "" && w.Tags != e.Tags) e.Tags = w.Tags;
        return e.Tags;
    }
    int SkIdKind(SkinEntry e)
    {
        string t = SkIdTags(e);
        if (t == "") return e.Kind;
        if (t.Contains("Spray", StringComparison.OrdinalIgnoreCase)) return SkKSpray;
        if (t.Contains("Wallpaper", StringComparison.OrdinalIgnoreCase)) return SkKWall;
        return SkKItem;
    }
    static string SkNorm(string s) => new string((s ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    bool SkIdForItem(SkinEntry e, string item)
    {
        string t = SkIdTags(e), n = SkNorm(item);
        if (t == "" || n == "") return true;
        return t.Split(';').Select(SkNorm).Any(g => g.Length > 0 && (g == n || g.Contains(n) || n.Contains(g)));
    }
    string SkIdTitle(ulong id) => _ws.TryGetValue(id, out var w) && w.State == 2 && w.Title != "" ? w.Title : "";

    // an ID was used in a skin field (typed and confirmed, picked, sprayed)
    public void SkIdUse(ulong id, int kind)
    {
        if (id == 0) return;
        var e = SkIdGet(id, kind, true);
        if (SkIdTags(e) == "") e.Kind = kind;
        e.Used = SkNow();
        SkIdsSave();
        WsRequest(id);
    }
    public bool SkIdSaved(ulong id) => id != 0 && SkIdGet(id, 0, false)?.Saved == true;
    public void SkIdSetSaved(ulong id, int kind, bool saved, string name = null)
    {
        if (id == 0) return;
        var e = SkIdGet(id, kind, true);
        if (saved && !e.Saved) { e.SavedAt = SkNow(); if (SkIdTags(e) == "") e.Kind = kind; }
        e.Saved = saved;
        if (name != null) e.Name = name.Trim();
        else if (saved && e.Name == "") e.Name = SkIdTitle(id);
        if (e.Used == 0 && saved) e.Used = SkNow();
        SkIdsSave();
        WsRequest(id);
        SkStarsRefresh();
    }
    List<SkinEntry> SkIdList(int kind, bool saved, string item)
    {
        var q = SkIds().Where(e => (saved ? e.Saved : e.Used > 0) && SkIdKind(e) == kind && (item == null || SkIdForItem(e, item)));
        return saved ? q.OrderByDescending(e => e.SavedAt).ToList() : q.OrderByDescending(e => e.Used).Take(SkRecentMax).ToList();
    }

    // ---------------------------------------------------------------- the control
    // ★ + ▾ buttons for any skin field: cur() = the field's ID, fill(id) puts an ID in the field (and applies it like typing would).
    HBoxContainer SkinPickerButtons(int kind, Func<ulong> cur, Action<ulong> fill, Func<string> item = null)
    {
        var hb = new HBoxContainer { Name = "SkinPick" }; hb.AddThemeConstantOverride("separation", 0);
        var star = new Button { Text = "☆", Flat = true, FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(22, 0), Name = "Star",
            TooltipText = "Save this skin ID in your Saved list (click again to remove it)" };
        star.Pressed += () => { ulong id = cur(); if (id == 0) return; SkIdSetSaved(id, kind, !SkIdSaved(id)); };
        var more = new Button { Text = "▾", Flat = true, FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(20, 0), Name = "More",
            TooltipText = $"Saved and recent {SkKindName[kind]}: click one to use it" };
        more.Pressed += () => SkPickOpen(more, kind, cur, fill, item);
        hb.AddChild(star); hb.AddChild(more);
        _skStars.Add((star, cur));
        if (_skPickTimer == null) { _skPickTimer = new Godot.Timer { Name = "SkinPickTimer", WaitTime = 0.3, Autostart = true }; _skPickTimer.Timeout += SkStarsRefresh; AddChild(_skPickTimer); }
        SkStarsRefresh();
        return hb;
    }
    void SkStarsRefresh()
    {
        for (int i = _skStars.Count - 1; i >= 0; i--)
        {
            var (b, cur) = _skStars[i];
            if (!GodotObject.IsInstanceValid(b)) { _skStars.RemoveAt(i); continue; }
            if (!b.IsVisibleInTree()) continue;
            ulong id = 0; try { id = cur(); } catch { }
            bool on = SkIdSaved(id);
            string t = on ? "★" : "☆";
            if (b.Text != t) b.Text = t;
            b.Disabled = id == 0;
            b.Modulate = on ? new Color(1f, 0.85f, 0.35f) : Colors.White;
        }
    }

    // a LineEdit skin field: buttons after it (inside misc29's badge row when there is one); typed IDs count as used on Enter /
    // leaving the field; submit = picking also sends Enter (fields that apply on Enter).
    void SkinPickerEdit(LineEdit le, int kind, Func<string> item = null, bool submit = true)
    {
        if (le == null) return;
        var parent = le.GetParent();
        if (parent == null) return;
        string atFocus = le.Text;
        le.FocusEntered += () => atFocus = le.Text;
        le.FocusExited += () => { if (le.Text != atFocus) SkIdUse(WsParse(le.Text), kind); };
        le.TextSubmitted += t => { atFocus = t; SkIdUse(WsParse(t), kind); };
        void Fill(ulong id)
        {
            if (!GodotObject.IsInstanceValid(le)) return;
            string t = id.ToString();
            le.Text = t; atFocus = t;
            le.EmitSignal(LineEdit.SignalName.TextChanged, t);
            if (submit && GodotObject.IsInstanceValid(le)) le.EmitSignal(LineEdit.SignalName.TextSubmitted, t);
            SkIdUse(id, kind);
        }
        var btns = SkinPickerButtons(kind, () => GodotObject.IsInstanceValid(le) ? WsParse(le.Text) : 0, Fill, item);
        if (parent is HBoxContainer hb)
        {
            int at = le.GetIndex() + 1;
            if (at < hb.GetChildCount() && hb.GetChild(at) is Button badge && badge.Flat) at++;   // misc29's workshop badge stays next to the field
            hb.AddChild(btns); hb.MoveChild(btns, at);
            if (hb.CustomMinimumSize.X > 0) hb.CustomMinimumSize = new Vector2(hb.CustomMinimumSize.X + 42, hb.CustomMinimumSize.Y);
        }
        else
        {
            int ix = le.GetIndex();
            var w = new HBoxContainer { SizeFlagsHorizontal = le.SizeFlagsHorizontal, SizeFlagsVertical = le.SizeFlagsVertical };
            w.AddThemeConstantOverride("separation", 2);
            parent.RemoveChild(le); w.AddChild(le); le.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; w.AddChild(btns);
            parent.AddChild(w); parent.MoveChild(w, ix);
        }
    }

    // wallpaper lists (Building Planner, Inspector): picking adds "Custom <id>" and selects it like the Custom ID… dialog does
    HBoxContainer SkinPickerWp(HBoxContainer row, OptionButton o, Func<int> cat)
    {
        void Fill(ulong id)
        {
            if (!GodotObject.IsInstanceValid(o)) return;
            _bsCustomWp.Add((long)id);
            BsRefillWpLists();
            BsSelectMeta(o, (long)id);
            o.EmitSignal(OptionButton.SignalName.ItemSelected, o.Selected);
            SkIdUse(id, SkKWall);
        }
        o.ItemSelected += _ => { long v = BsMeta(o); if (v > 0 && !BsKnownWp(cat(), v)) SkIdUse((ulong)v, SkKWall); };
        row.AddChild(SkinPickerButtons(SkKWall, () => GodotObject.IsInstanceValid(o) ? (ulong)WsWpId(o, cat()) : 0, Fill));
        return row;
    }

    void SkPickOpen(Control anchor, int kind, Func<ulong> cur, Action<ulong> fill, Func<string> item)
    {
        if (_skPickPop != null && GodotObject.IsInstanceValid(_skPickPop)) _skPickPop.QueueFree();
        var pop = _skPickPop = new PopupPanel { Name = "SkinPickPopup", Transient = true };
        pop.AddThemeStyleboxOverride("panel", SkPickStyle());
        pop.AddChild(SkinPickerPanel(kind, cur, id => { pop.Hide(); fill(id); }, item, false));
        pop.PopupHide += () => { if (GodotObject.IsInstanceValid(pop)) pop.QueueFree(); };
        var win = anchor.GetWindow();
        win.AddChild(pop);
        var r = anchor.GetGlobalRect();
        Vector2 off = win == GetTree().Root ? Vector2.Zero : (Vector2)win.Position;
        var vs = GetTree().Root.GetVisibleRect().Size;
        var size = new Vector2I(380, 10);
        var pos = new Vector2(r.Position.X - 24, r.End.Y + 2) + off;
        pos.X = Mathf.Clamp(pos.X, 4, Math.Max(4, vs.X - size.X - 4)); pos.Y = Mathf.Clamp(pos.Y, 4, Math.Max(4, vs.Y - 420));
        pop.Popup(new Rect2I((Vector2I)pos, size));
    }

    static StyleBoxFlat SkPickStyle()
    {
        var sb = new StyleBoxFlat { BgColor = new Color(0.12f, 0.13f, 0.15f, 0.97f), BorderColor = new Color(0.35f, 0.38f, 0.45f) };
        sb.SetBorderWidthAll(1); sb.SetCornerRadiusAll(4); sb.SetContentMarginAll(8);
        return sb;
    }

    // Saved + Recent lists (popup content, or inline in play mode's spray picker). pick(id) = an entry was clicked.
    VBoxContainer SkinPickerPanel(int kind, Func<ulong> cur, Action<ulong> pick, Func<string> item, bool inline)
    {
        var vb = new VBoxContainer { Name = "SkinPickPanel", CustomMinimumSize = new Vector2(inline ? 420 : 370, 0) };
        vb.AddThemeConstantOverride("separation", 3);
        string itemName = null; try { itemName = item?.Invoke(); } catch { }
        bool onlyItem = !string.IsNullOrEmpty(itemName);
        // current ID: save with a name
        var top = new HBoxContainer { Name = "Top" }; top.AddThemeConstantOverride("separation", 4);
        var curLbl = new Label { Name = "Cur", ClipText = true, CustomMinimumSize = new Vector2(110, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        var nameEd = new LineEdit { Name = "SaveName", PlaceholderText = "name (optional)", CustomMinimumSize = new Vector2(120, 0) };
        var saveB = new Button { Name = "Save", FocusMode = Control.FocusModeEnum.None };
        top.AddChild(curLbl); top.AddChild(nameEd); top.AddChild(saveB);
        vb.AddChild(top);
        var savedHead = new Label { Text = "Saved" }; savedHead.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.45f));
        vb.AddChild(savedHead);
        var savedBox = new VBoxContainer { Name = "Saved" }; savedBox.AddThemeConstantOverride("separation", 1);
        var ss = new ScrollContainer { CustomMinimumSize = new Vector2(0, inline ? 110 : 150), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        ss.AddChild(savedBox); savedBox.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        vb.AddChild(ss);
        var rh = new HBoxContainer();
        var recentHead = new Label { Text = "Recent", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; recentHead.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.45f));
        rh.AddChild(recentHead);
        var only = new CheckBox { Name = "OnlyItem", Text = $"Only for {itemName}", ButtonPressed = true, Visible = onlyItem, FocusMode = Control.FocusModeEnum.None, TooltipText = "Show only Workshop skins made for this item (IDs the Workshop doesn't describe always show)" };
        rh.AddChild(only);
        var clr = new Button { Text = "Clear", Flat = true, FocusMode = Control.FocusModeEnum.None, TooltipText = $"Forget the recent {SkKindName[kind]} (saved ones stay)" };
        rh.AddChild(clr);
        vb.AddChild(rh);
        var recentBox = new VBoxContainer { Name = "Recent" }; recentBox.AddThemeConstantOverride("separation", 1);
        var rs = new ScrollContainer { CustomMinimumSize = new Vector2(0, inline ? 110 : 150), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        rs.AddChild(recentBox); recentBox.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        vb.AddChild(rs);

        string sig = null; bool renaming = false;
        void Row(VBoxContainer box, SkinEntry e, bool saved)
        {
            var r = new HBoxContainer { Name = "R" + e.Id }; r.AddThemeConstantOverride("separation", 2);
            string title = SkIdTitle(e.Id);
            string nm = e.Name != "" ? e.Name : title != "" ? title : "Workshop item";
            var b = new Button { Name = "Pick", Text = $"{nm}   {e.Id}", Alignment = HorizontalAlignment.Left, ClipText = true, Flat = true, ExpandIcon = false, FocusMode = Control.FocusModeEnum.None,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 34), TooltipText = $"{nm}\nskin {e.Id}{(e.Tags != "" ? "\n" + e.Tags.Replace(";", ", ") : "")}\nClick to use it" };
            b.AddThemeConstantOverride("icon_max_width", 30);
            if (_ws.TryGetValue(e.Id, out var w) && w.Tex != null) b.Icon = w.Tex;
            ulong id = e.Id;
            b.Pressed += () => pick(id);
            r.AddChild(b);
            if (saved)
            {
                var ren = new Button { Name = "Rename", Text = "✎", Flat = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "Rename" };
                ren.Pressed += () =>
                {
                    var ed = new LineEdit { Text = e.Name != "" ? e.Name : title, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SelectAllOnFocus = true };
                    r.AddChild(ed); r.MoveChild(ed, 0); b.Visible = false; ren.Visible = false; renaming = true;
                    void Done() { if (!GodotObject.IsInstanceValid(ed)) return; e.Name = ed.Text.Trim(); SkIdsSave(); sig = null; renaming = false; }
                    ed.TextSubmitted += _ => Done(); ed.FocusExited += Done;
                    ed.GrabFocus();
                };
                r.AddChild(ren);
            }
            var del = new Button { Name = "Remove", Text = "✕", Flat = true, FocusMode = Control.FocusModeEnum.None, TooltipText = saved ? "Remove from Saved" : "Remove from Recent" };
            del.Pressed += () => { if (saved) e.Saved = false; else e.Used = 0; SkIdsSave(); SkStarsRefresh(); sig = null; };
            r.AddChild(del);
            box.AddChild(r);
        }
        void Fill(VBoxContainer box, List<SkinEntry> l, bool saved, string empty)
        {
            foreach (var c in box.GetChildren()) { box.RemoveChild(c); c.QueueFree(); }
            foreach (var e in l) { WsRequest(e.Id); Row(box, e, saved); }
            if (l.Count == 0) box.AddChild(new Label { Text = empty, Modulate = new Color(1, 1, 1, 0.6f), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) });
        }
        void Refresh()
        {
            if (!GodotObject.IsInstanceValid(vb)) return;
            if (renaming) return;
            string filter = onlyItem && only.ButtonPressed ? itemName : null;
            var sl = SkIdList(kind, true, filter); var rl = SkIdList(kind, false, filter);
            ulong c = 0; try { c = cur(); } catch { }
            string s = $"{c}|{SkIdSaved(c)}|{filter}|" + string.Join(",", sl.Concat(rl).Select(e => $"{e.Id}:{e.Name}:{e.Saved}:{(_ws.TryGetValue(e.Id, out var w) ? w.State + (w.Tex != null ? 9 : 0) : 0)}")) + "|" + SkIdTitle(c);
            if (s == sig) return;
            sig = s;
            Fill(savedBox, sl, true, $"No saved {SkKindName[kind]} yet: put an ID in the field and click ★ (or Save here).");
            Fill(recentBox, rl, false, $"IDs you use show here (the last {SkRecentMax}).");
            bool sv = SkIdSaved(c);
            string t = SkIdTitle(c);
            curLbl.Text = c == 0 ? "No ID in the field" : (t != "" ? t : "ID") + "  " + c;
            nameEd.Visible = c != 0 && !sv; saveB.Disabled = c == 0;
            saveB.Text = sv ? "Saved ★ (remove)" : "★ Save";
            if (nameEd.Visible && nameEd.Text == "" && !nameEd.HasFocus()) nameEd.PlaceholderText = t != "" ? t : "name (optional)";
        }
        saveB.Pressed += () =>
        {
            ulong c = 0; try { c = cur(); } catch { }
            if (c == 0) return;
            if (SkIdSaved(c)) SkIdSetSaved(c, kind, false);
            else SkIdSetSaved(c, kind, true, nameEd.Text.Trim() != "" ? nameEd.Text.Trim() : null);
            nameEd.Text = ""; sig = null; Refresh();
        };
        only.Toggled += _ => { sig = null; Refresh(); };
        clr.Pressed += () => { foreach (var e in SkIds().Where(e => SkIdKind(e) == kind)) e.Used = 0; SkIdsSave(); sig = null; Refresh(); };
        var tm = new Godot.Timer { WaitTime = 0.4, Autostart = true };
        tm.Timeout += () => { if (vb.IsVisibleInTree()) Refresh(); };
        vb.AddChild(tm);
        Refresh();
        return vb;
    }
}
