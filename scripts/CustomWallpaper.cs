using Godot;
using System;
using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

// misc24: custom wallpaper ID. Every wallpaper list (Building
// Planner slots, Inspector sides) ends with "Custom ID…": it asks for a skin / workshop item ID (digits only), adds "Custom <id>"
// to the lists and picks it. The ID is stored like any other wallpaper (w0 / w1 of the block's <bskins> record, saved with the
// map) and RustBuildHelper's SetWallpaper passes it to the game unchanged. The editor draws the plain wallpaper model for IDs it
// doesn't know. IDs already used on the map's blocks show as "Custom <id>" too.
public partial class Main
{
    const long BsCustomMeta = -3;
    readonly SortedSet<long> _bsCustomWp = new();

    bool BsKnownWp(int cat, long id) => id < 0 || BsWallpapers(cat).Any(w => (long)w.Id == id);

    IEnumerable<long> BsCustomWpIds(int cat)
    {
        var s = new SortedSet<long>(_bsCustomWp);
        foreach (var r in _bs.Values) { if (r.W0 > 0) s.Add(r.W0); if (r.W1 > 0) s.Add(r.W1); }
        return s.Where(id => !BsKnownWp(cat, id));
    }

    // Hook (end of BsFillWp): the custom IDs + "Custom ID…".
    void BsFillWpCustom(OptionButton o, int cat)
    {
        foreach (var id in BsCustomWpIds(cat)) BsAdd(o, $"Custom {id}", id);
        BsAdd(o, "Custom ID…", BsCustomMeta);
    }

    static bool BsParseWpId(string s, out long id)
    {
        id = 0; s = (s ?? "").Trim();
        return s.Length > 0 && s.All(char.IsAsciiDigit) && ulong.TryParse(s, out var u) && u > 0 && u <= long.MaxValue && (id = (long)u) > 0;
    }

    // ItemSelected of a wallpaper list: "Custom ID…" asks first; `prev` is selected again on Cancel.
    void BsWpPicked(OptionButton o, int cat, long prev, Action<long> apply)
    {
        long v = BsMeta(o);
        if (v != BsCustomMeta) { apply(v); return; }
        BsSelectMeta(o, prev);
        BsAskWpId(id =>
        {
            _bsCustomWp.Add(id);
            BsRefillWpLists();
            BsSelectMeta(o, id); apply(id);
        });
    }

    void BsRefillWpLists()
    {
        for (int s = 0; s < 4; s++)
            if (_bsUiWp[s] != null) { long keep = _bsPickWp[s]; BsFillWp(_bsUiWp[s], BsSlotCat[s], true); BsSelectMeta(_bsUiWp[s], keep); }
        _bsInKey = null;   // the Inspector rows refill on the next sync
        BuildingSkinsSyncInsp();
    }

    ConfirmationDialog _bsWpDlg;
    void BsAskWpId(Action<long> ok)
    {
        _bsWpDlg?.QueueFree();
        var d = _bsWpDlg = new ConfirmationDialog { Title = "Custom wallpaper ID", OkButtonText = "Use" };
        var v = new VBoxContainer();
        v.AddChild(new Label { Text = "Wallpaper skin ID (the number of a wallpaper skin or workshop item):", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(340, 0) });
        var le = new LineEdit { CustomMinimumSize = new Vector2(340, 0), PlaceholderText = "e.g. 2992563384" };
        var err = new Label { Modulate = new Color(1f, 0.55f, 0.5f), Text = "" };
        v.AddChild(le); v.AddChild(err); d.AddChild(v);
        v.AddChild(WorkshopSkinsWsBadge(() => BsParseWpId(le.Text, out var wid) ? (ulong)wid : 0, false));   // WorkshopSkins.cs
        SkinPickerEdit(le, SkKWall, null, false);   // SkinPicker.cs: saved / recent wallpaper IDs
        d.RegisterTextEnter(le);
        void Check() { bool good = BsParseWpId(le.Text, out _); d.GetOkButton().Disabled = !good; err.Text = le.Text.Trim().Length == 0 || good ? "" : "Numbers only (a whole number above 0)."; }
        le.TextChanged += _ => Check();
        Check();
        AddChild(d);
        d.Confirmed += () => { bool good = BsParseWpId(le.Text, out long id); d.QueueFree(); _bsWpDlg = null; if (good) { SkIdUse((ulong)id, SkKWall); ok(id); } };
        d.Canceled += () => { d.QueueFree(); _bsWpDlg = null; };
        d.PopupCentered();
        le.GrabFocus();
    }
}
