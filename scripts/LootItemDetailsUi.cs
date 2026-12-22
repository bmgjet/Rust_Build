using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Color = Godot.Color;

namespace RustBuild;

// loot49: the Item Details window. Opened from a loot / vending profile row, a spawn loadout row or a dig loot row; shows only
// what the item supports (read from its item prefab): skin, name, condition, note text, liquid, magazine, attachments,
// contents, cassette audio, photo. OK hands the canonical JSON (null = nothing set) back to the caller, which stores it with
// its own undo.
public partial class Main
{
    PanelContainer _lootItemDetailsWin; VBoxContainer _lootItemDetailsBody; Label _lootItemDetailsMsg;
    ItemX _lootItemDetailsX; string _lootItemDetailsShort; Action<string> _lootItemDetailsDone; bool _lootItemDetailsHideSkin, _lootItemDetailsHideName;
    FileDialog _lootItemDetailsDlg; bool _lootItemDetailsDlgAudio; AudioStreamPlayer _lootItemDetailsPlayer;

    public bool LootItemDetailsShown => _lootItemDetailsWin != null && _lootItemDetailsWin.Visible;

    void LootItemDetailsOpenDetails(string sn, string json, bool hideSkin, bool hideName, Action<string> done)
    {
        if (_lootItemDetailsWin == null) LootItemDetailsBuild();
        _lootItemDetailsShort = sn; _lootItemDetailsX = LootItemDetailsParse(json) ?? new ItemX(); _lootItemDetailsDone = done; _lootItemDetailsHideSkin = hideSkin; _lootItemDetailsHideName = hideName;
        _lootItemDetailsMsg.Text = "";
        LootItemDetailsStop();
        LootItemDetailsRebuild();
        _lootItemDetailsWin.Visible = true; _lootItemDetailsWin.MoveToFront();
        GD.Print($"[lootitems] details: {sn}");
    }

    void LootItemDetailsBuild()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _lootItemDetailsWin = new PanelContainer { Name = "ItemDetails", Position = new Vector2(Mathf.Max(10, vs.X / 2 - 210), 90), CustomMinimumSize = new Vector2(420, 0), Visible = false };
        var v = new VBoxContainer(); v.AddThemeConstantOverride("separation", 6);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(410, 430), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _lootItemDetailsBody = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; _lootItemDetailsBody.AddThemeConstantOverride("separation", 6);
        scroll.AddChild(_lootItemDetailsBody); v.AddChild(scroll);
        _lootItemDetailsMsg = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) };
        _lootItemDetailsMsg.AddThemeColorOverride("font_color", new Color(1f, 0.7f, 0.5f));
        v.AddChild(_lootItemDetailsMsg);
        var bot = new HBoxContainer(); bot.AddThemeConstantOverride("separation", 8);
        var ok = new Button { Text = "OK", CustomMinimumSize = new Vector2(90, 0), TooltipText = "Keep these details for this item" };
        ok.Pressed += LootItemDetailsOk;
        var clear = new Button { Text = "Clear All", TooltipText = "Remove every detail (a plain item again)" };
        clear.Pressed += () => { var keepSkin = _lootItemDetailsHideSkin ? _lootItemDetailsX.Skin : 0; var keepName = _lootItemDetailsHideName ? _lootItemDetailsX.Name : null; _lootItemDetailsX = new ItemX { Skin = keepSkin, Name = keepName }; LootItemDetailsStop(); LootItemDetailsRebuild(); };
        var cancel = new Button { Text = "Cancel" };
        cancel.Pressed += () => { LootItemDetailsStop(); _lootItemDetailsWin.Visible = false; };
        bot.AddChild(ok); bot.AddChild(clear); bot.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }); bot.AddChild(cancel);
        v.AddChild(bot);
        _lootItemDetailsWin.AddChild(v);
        MakeFloating(_lootItemDetailsWin, "Item Details", 420, 0);
        _lootItemDetailsDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, OkButtonText = "Use" };
        _lootItemDetailsDlg.FileSelected += f => { _lootItemDetailsDlg.Hide(); LootItemDetailsUseFile(f, _lootItemDetailsDlgAudio); };
        AddChild(_lootItemDetailsDlg);
        _lootItemDetailsPlayer = new AudioStreamPlayer(); AddChild(_lootItemDetailsPlayer);
    }

    void LootItemDetailsOk()
    {
        LootItemDetailsStop();
        string s = LootItemDetailsStr(_lootItemDetailsX);
        _lootItemDetailsWin.Visible = false;
        try { _lootItemDetailsDone?.Invoke(s); } catch (Exception ex) { GD.PrintErr($"[lootitems] {ex.Message}"); }
        GD.Print($"[lootitems] {_lootItemDetailsShort}: {(s ?? "plain item")}");
    }

    static Label LootItemDetailsHead(string t) { var l = new Label { Text = t }; l.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.45f)); return l; }
    static Label LootItemDetailsNote(string t) { var l = new Label { Text = t, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(390, 0) }; l.AddThemeFontSizeOverride("font_size", 11); l.AddThemeColorOverride("font_color", new Color(0.65f, 0.7f, 0.78f)); return l; }
    HBoxContainer LootItemDetailsRow(string label, int w = 110) { var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 6); r.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(w, 0) }); return r; }
    TextureRect LootItemDetailsIcon(string sn, int s) => new() { Texture = OfIcon(sn), CustomMinimumSize = new Vector2(s, s), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered };

    LineEdit LootItemDetailsSkinEdit(Func<ulong> get, Action<ulong> set, string forItem, int w)
    {
        var le = new LineEdit { Text = get() != 0 ? get().ToString() : "", PlaceholderText = "0 = default", CustomMinimumSize = new Vector2(w, 0), SelectAllOnFocus = true, TooltipText = "Workshop skin ID: the number at the end of the item's Steam Workshop link" };
        le.TextChanged += t => { t = t.Trim(); if (t.Length == 0) set(0); else if (ulong.TryParse(t, out var k)) set(k); };
        return le;
    }
    void LootItemDetailsSkinHooks(LineEdit le, string forItem) { WsWatchEdit(le, true); SkinPickerEdit(le, SkKItem, () => ItemName(forItem), false); }

    void LootItemDetailsRebuild()
    {
        foreach (var c in _lootItemDetailsBody.GetChildren()) { _lootItemDetailsBody.RemoveChild(c); c.QueueFree(); }
        string sn = _lootItemDetailsShort; var x = _lootItemDetailsX; var tr = LootItemDetailsTraitsOf(sn);
        var head = new HBoxContainer(); head.AddThemeConstantOverride("separation", 8);
        head.AddChild(LootItemDetailsIcon(sn, 40));
        var hn = new Label { Text = $"{ItemName(sn)}\n{sn}", VerticalAlignment = VerticalAlignment.Center }; hn.AddThemeFontSizeOverride("font_size", 14);
        head.AddChild(hn);
        _lootItemDetailsBody.AddChild(head);

        if (!_lootItemDetailsHideSkin)
        {
            var r = LootItemDetailsRow("Skin ID");
            var le = LootItemDetailsSkinEdit(() => x.Skin, k => x.Skin = k, sn, 150); r.AddChild(le); _lootItemDetailsBody.AddChild(r); LootItemDetailsSkinHooks(le, sn);
        }
        if (!_lootItemDetailsHideName)
        {
            var r = LootItemDetailsRow("Custom name");
            var le = new LineEdit { Text = x.Name ?? "", PlaceholderText = "the game's name", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MaxLength = 64 };
            le.TextChanged += t => x.Name = t; r.AddChild(le); _lootItemDetailsBody.AddChild(r);
        }
        if (tr.Cond)
        {
            var r = LootItemDetailsRow("Condition %");
            var sp = new SpinBox { MinValue = 0, MaxValue = 100, Step = 1, Value = x.Cond, CustomMinimumSize = new Vector2(90, 0), TooltipText = "0 = as the game spawns it" };
            sp.ValueChanged += val => x.Cond = (int)val; r.AddChild(sp); r.AddChild(new Label { Text = "0 = as the game spawns it", Modulate = new Color(1, 1, 1, 0.6f) }); _lootItemDetailsBody.AddChild(r);
        }
        if (tr.Text)
        {
            _lootItemDetailsBody.AddChild(new HSeparator()); _lootItemDetailsBody.AddChild(LootItemDetailsHead("Text on the note"));
            var te = new TextEdit { Text = x.Text ?? "", CustomMinimumSize = new Vector2(390, 110), WrapMode = TextEdit.LineWrappingMode.Boundary, PlaceholderText = "What the note says" };
            te.TextChanged += () => x.Text = te.Text; _lootItemDetailsBody.AddChild(te);
        }
        if (tr.LiquidMax > 0)
        {
            _lootItemDetailsBody.AddChild(new HSeparator()); _lootItemDetailsBody.AddChild(LootItemDetailsHead("Liquid inside"));
            var r = LootItemDetailsRow("Liquid", 60);
            var ob = new OptionButton { CustomMinimumSize = new Vector2(150, 0) };
            var liq = LootItemDetailsLiquids(); ob.AddItem("Empty");
            foreach (var l in liq) ob.AddItem(ItemName(l));
            ob.Select(Math.Max(0, liq.IndexOf(x.Liquid ?? "") + 1));
            var sp = new SpinBox { MinValue = 0, MaxValue = tr.LiquidMax, Step = 1, Value = x.LiquidAmount > 0 ? x.LiquidAmount : tr.LiquidMax, CustomMinimumSize = new Vector2(100, 0), Editable = x.Liquid != null };
            ob.ItemSelected += i => { x.Liquid = i > 0 ? liq[(int)i - 1] : null; sp.Editable = i > 0; if (i > 0 && x.LiquidAmount <= 0) x.LiquidAmount = (int)sp.Value; };
            sp.ValueChanged += val => x.LiquidAmount = (int)val;
            if (x.Liquid != null && x.LiquidAmount <= 0) x.LiquidAmount = tr.LiquidMax;
            r.AddChild(ob); r.AddChild(sp); r.AddChild(new Label { Text = $"of {tr.LiquidMax}" });
            _lootItemDetailsBody.AddChild(r);
        }
        if (tr.MagSize > 0)
        {
            _lootItemDetailsBody.AddChild(new HSeparator()); _lootItemDetailsBody.AddChild(LootItemDetailsHead("Magazine"));
            var r = LootItemDetailsRow("Ammo", 60);
            var ammo = LootItemDetailsAmmoFor(tr);
            var ob = new OptionButton { CustomMinimumSize = new Vector2(170, 0), ClipText = true, FitToLongestItem = false };
            ob.AddItem(tr.AmmoDefault != null ? $"{ItemName(tr.AmmoDefault)} (default)" : "Default");
            foreach (var a in ammo) ob.AddItem(ItemName(a));
            ob.Select(Math.Max(0, ammo.IndexOf(x.Ammo ?? "") + 1));
            ob.ItemSelected += i => x.Ammo = i > 0 ? ammo[(int)i - 1] : null;
            var sp = new SpinBox { MinValue = 0, MaxValue = Math.Max(1, tr.MagSize * 3), Step = 1, Value = x.AmmoAmount, CustomMinimumSize = new Vector2(80, 0), TooltipText = "Rounds loaded (0 = empty)" };
            sp.ValueChanged += val => x.AmmoAmount = (int)val;
            r.AddChild(ob); r.AddChild(sp); r.AddChild(new Label { Text = $"of {tr.MagSize}" });
            _lootItemDetailsBody.AddChild(r);
            _lootItemDetailsBody.AddChild(LootItemDetailsNote("More rounds fit with a bigger magazine attachment; what doesn't fit is left out."));
        }
        if (tr.ModCap > 0) LootItemDetailsListUi("Attachments", tr, true);
        if (tr.ContCap > 0) LootItemDetailsListUi(tr.ContOnly != null ? $"{ItemName(tr.ContOnly)} inside" : "Items inside", tr, false);
        if (tr.Cassette > 0)
        {
            _lootItemDetailsBody.AddChild(new HSeparator()); _lootItemDetailsBody.AddChild(LootItemDetailsHead("Recording on the cassette"));
            var m = LootItemDetailsGetMedia(x.Audio);
            double secs = m != null ? LootItemDetailsOggSeconds(m.Data) : -1;
            _lootItemDetailsBody.AddChild(new Label { Text = x.Audio == null ? "No recording (blank cassette)." : m == null ? "The audio file is missing (choose it again)." : $"{m.Name} — {(secs > 0 ? $"{secs:0.#} s, " : "")}{m.Data.Length / 1024.0:0.#} KB", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(390, 0) });
            if (m != null && secs > tr.Cassette * 1.2f) _lootItemDetailsBody.AddChild(LootItemDetailsNote($"Longer than this cassette holds ({tr.Cassette:0} s): it may be cut off in the game. A longer cassette type holds more."));
            var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 6);
            var pick = new Button { Text = "Choose .ogg…", TooltipText = $"An Ogg Vorbis file under 5 MB (this cassette holds {tr.Cassette:0} s). It is stored in the map." };
            pick.Pressed += () => LootItemDetailsPick(true);
            var play = new Button { Text = "▶ Play", Disabled = m == null };
            play.Pressed += () => { if (_lootItemDetailsPlayer.Playing) { LootItemDetailsStop(); play.Text = "▶ Play"; } else if (LootItemDetailsPlay(m)) play.Text = "■ Stop"; };
            var rm = new Button { Text = "✕", TooltipText = "No recording", Disabled = x.Audio == null };
            rm.Pressed += () => { LootItemDetailsStop(); x.Audio = null; LootItemDetailsRebuild(); };
            r.AddChild(pick); r.AddChild(play); r.AddChild(rm); _lootItemDetailsBody.AddChild(r);
        }
        if (tr.Photo)
        {
            _lootItemDetailsBody.AddChild(new HSeparator()); _lootItemDetailsBody.AddChild(LootItemDetailsHead("Picture on the photo"));
            var m = LootItemDetailsGetMedia(x.Photo);
            if (m != null)
            {
                var img = new Image();
                if (img.LoadJpgFromBuffer(m.Data) == Error.Ok)
                {
                    _lootItemDetailsBody.AddChild(new TextureRect { Texture = ImageTexture.CreateFromImage(img), CustomMinimumSize = new Vector2(390, 180), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered });
                    _lootItemDetailsBody.AddChild(new Label { Text = $"{m.Name} — {img.GetWidth()}×{img.GetHeight()}, {m.Data.Length / 1024.0:0.#} KB" });
                }
            }
            else _lootItemDetailsBody.AddChild(new Label { Text = x.Photo == null ? "No picture (blank photo)." : "The picture is missing (choose it again)." });
            var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 6);
            var pick = new Button { Text = "Choose Picture…", TooltipText = "PNG, JPG, WebP or BMP; stored in the map as a JPG (up to 1024 pixels wide)" };
            pick.Pressed += () => LootItemDetailsPick(false);
            var rm = new Button { Text = "✕", TooltipText = "No picture", Disabled = x.Photo == null };
            rm.Pressed += () => { x.Photo = null; LootItemDetailsRebuild(); };
            r.AddChild(pick); r.AddChild(rm); _lootItemDetailsBody.AddChild(r);
        }
        if (!tr.Any && _lootItemDetailsHideSkin && _lootItemDetailsHideName) _lootItemDetailsBody.AddChild(LootItemDetailsNote("This item has no other details (skin and name are set in the list)."));
        else if (!tr.Any) _lootItemDetailsBody.AddChild(LootItemDetailsNote("This item has no other details than a skin and a name."));
    }

    // attachments (mods) or contents
    void LootItemDetailsListUi(string title, ItemTreeRow tr, bool mods)
    {
        var x = _lootItemDetailsX;
        var list = mods ? (x.Mods ??= new()) : (x.Contents ??= new());
        int cap = mods ? tr.ModCap : tr.ContCap;
        _lootItemDetailsBody.AddChild(new HSeparator()); _lootItemDetailsBody.AddChild(LootItemDetailsHead($"{title} ({list.Count} of {cap})"));
        for (int i = 0; i < list.Count; i++)
        {
            var s = list[i]; int ix = i;
            var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 4);
            r.AddChild(LootItemDetailsIcon(s.Item, 26));
            r.AddChild(new Label { Text = ItemName(s.Item), CustomMinimumSize = new Vector2(mods ? 130 : 120, 0), ClipText = true, TooltipText = s.Item });
            if (!mods)
            {
                int st = LootItemDetailsTraits().TryGetValue(s.Item ?? "", out var st0) ? st0.Stack : 1;
                var sp = new SpinBox { MinValue = 1, MaxValue = Math.Max(1, st), Value = Math.Max(1, s.Amount), CustomMinimumSize = new Vector2(80, 0), TooltipText = "Amount" };
                sp.ValueChanged += val => s.Amount = (int)val; r.AddChild(sp);
            }
            var le = LootItemDetailsSkinEdit(() => s.Skin, k => s.Skin = k, s.Item, mods ? 120 : 90); le.PlaceholderText = "skin"; r.AddChild(le);
            var del = new Button { Text = "✕", TooltipText = "Remove" };
            del.Pressed += () => { list.RemoveAt(ix); LootItemDetailsRebuild(); };
            r.AddChild(del);
            _lootItemDetailsBody.AddChild(r);
            LootItemDetailsSkinHooks(le, s.Item);
        }
        if (list.Count >= cap) return;
        var add = new OptionButton { CustomMinimumSize = new Vector2(300, 0), ClipText = true, FitToLongestItem = false };
        add.AddItem(mods ? "Add an attachment…" : "Add an item…");
        List<string> choices;
        if (mods)
        {
            int used = 0; foreach (var m in list) if (LootItemDetailsTraits().TryGetValue(m.Item ?? "", out var mt)) used |= mt.Occupy;
            choices = LootItemDetailsModsFor(tr).Where(m => (LootItemDetailsTraits()[m].Occupy & used) == 0).ToList();
        }
        else choices = tr.ContOnly != null ? new List<string> { tr.ContOnly } : ItemCatalog().Select(i => i.Short).ToList();
        foreach (var c in choices) add.AddItem(ItemName(c));
        add.Disabled = choices.Count == 0;
        add.ItemSelected += i =>
        {
            if (i <= 0) return;
            string sn = choices[(int)i - 1];
            int st = LootItemDetailsTraits().TryGetValue(sn, out var t2) ? t2.Stack : 1;
            list.Add(new ItemX { Item = sn, Amount = mods ? 0 : Math.Max(1, Math.Min(st, cap == 1 ? st : 1)) });
            LootItemDetailsRebuild();
        };
        _lootItemDetailsBody.AddChild(add);
        if (mods && choices.Count == 0) _lootItemDetailsBody.AddChild(LootItemDetailsNote("No more attachments fit (one per slot)."));
    }

    void LootItemDetailsPick(bool audio)
    {
        _lootItemDetailsDlgAudio = audio;
        _lootItemDetailsDlg.ClearFilters();
        if (audio) { _lootItemDetailsDlg.Title = "Choose an Ogg Vorbis audio file for the cassette"; _lootItemDetailsDlg.AddFilter("*.ogg", "Ogg Vorbis audio"); }
        else { _lootItemDetailsDlg.Title = "Choose a picture for the photo"; _lootItemDetailsDlg.AddFilter("*.png, *.jpg, *.jpeg, *.webp, *.bmp", "Pictures"); }
        _lootItemDetailsDlg.PopupCentered(new Vector2I(820, 520));
    }

    // public for the verifier: put a file on the open item (audio = cassette, else photo); returns null or the error
    public string LootItemDetailsUseFile(string path, bool audio)
    {
        if (_lootItemDetailsX == null) return "no item open";
        byte[] d;
        try { d = System.IO.File.ReadAllBytes(path); } catch (Exception ex) { return _lootItemDetailsMsg.Text = "Cannot read the file: " + ex.Message; }
        string name = System.IO.Path.GetFileName(path);
        if (audio)
        {
            if (LootItemDetailsOggSeconds(d) < 0) return _lootItemDetailsMsg.Text = "Not an Ogg Vorbis (.ogg) file.";
            if (d.Length > LootItemDetailsMaxOgg) return _lootItemDetailsMsg.Text = $"The file is {d.Length / 1048576.0:0.0} MB: cassettes take files under 5 MB.";
            LootItemDetailsStop(); _lootItemDetailsX.Audio = LootItemDetailsAddMedia(d, "ogg", name);
        }
        else
        {
            var jpg = LootItemDetailsToJpg(d, out int w, out int h, out string err);
            if (jpg == null) return _lootItemDetailsMsg.Text = err;
            _lootItemDetailsX.Photo = LootItemDetailsAddMedia(jpg, "jpg", System.IO.Path.ChangeExtension(name, ".jpg"));
        }
        _lootItemDetailsMsg.Text = "";
        LootItemDetailsRebuild();
        return null;
    }

    bool LootItemDetailsPlay(ItemMediaFile m)
    {
        if (m?.Data == null) return false;
        try { var st = AudioStreamOggVorbis.LoadFromBuffer(m.Data); if (st == null) return false; _lootItemDetailsPlayer.Stream = st; _lootItemDetailsPlayer.Play(); return true; }
        catch (Exception ex) { _lootItemDetailsMsg.Text = "Cannot play it: " + ex.Message; return false; }
    }
    void LootItemDetailsStop() { if (_lootItemDetailsPlayer != null && _lootItemDetailsPlayer.Playing) _lootItemDetailsPlayer.Stop(); }

    // a "Details" button + summary label for a list row (loot / vending / loadout / dig)
    void LootItemDetailsRowButton(HBoxContainer r, string sn, Func<string> get, Action<string> set, bool hideSkin, bool hideName, bool inline = false)
    {
        var b = new Button { Text = "Details…", TooltipText = "Item details: skin, name, attachments, ammo, liquid, text, audio, picture… (what this item supports)", FocusMode = Control.FocusModeEnum.None };
        string sum = LootItemDetailsSummary(get());
        var l = new Label { Text = sum, CustomMinimumSize = new Vector2(0, 0), TooltipText = sum, ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        l.AddThemeFontSizeOverride("font_size", 11); l.AddThemeColorOverride("font_color", new Color(0.55f, 0.85f, 1f));
        if (sum.Length > 0) b.AddThemeColorOverride("font_color", new Color(0.55f, 0.85f, 1f));
        b.Pressed += () => LootItemDetailsOpenDetails(sn, get(), hideSkin, hideName, set);
        r.AddChild(b);
        if (inline) { r.AddChild(l); return; }
        if (sum.Length == 0) return;
        l.ClipText = false; l.AutowrapMode = TextServer.AutowrapMode.WordSmart; l.CustomMinimumSize = new Vector2(380, 0);
        r.Ready += () => Callable.From(() => { if (!IsInstanceValid(r)) return; var p = r.GetParent(); if (p == null) return; var pad = new MarginContainer(); pad.AddThemeConstantOverride("margin_left", 30); pad.AddChild(l); p.AddChild(pad); p.MoveChild(pad, r.GetIndex() + 1); }).CallDeferred();   // summary on its own line under the row
    }
}
