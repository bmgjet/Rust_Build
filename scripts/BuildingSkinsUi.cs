using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Building skins + wallpapers, part 2: Building Planner section, paint mode, Inspector rows, verifier (BuildingSkins.cs has the data).
public partial class Main
{
    OptionButton _bsUiSkin, _bsUiColour; readonly OptionButton[] _bsUiWp = new OptionButton[4];
    HBoxContainer _bsUiColourRow; CheckBox _bsUiPaint; Label _bsUiInfo; VBoxContainer _bsUiBody; Button _bsUiHead;
    int _bsUiGrade = -1;
    static readonly string[] BsSlotNames = { "Wall, soft side", "Wall, hard side", "Flooring", "Ceiling" };
    static readonly int[] BsSlotCat = { 1, 1, 2, 3 };

    static OptionButton BsOpt(string tip) => new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, FitToLongestItem = false, CustomMinimumSize = new Vector2(150, 0), TooltipText = tip };
    static HBoxContainer BsRow(string label, Control c)
    {
        var r = new HBoxContainer();
        r.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(118, 0) });
        r.AddChild(c);
        return r;
    }
    static void BsAdd(OptionButton o, string text, long meta, Texture2D icon = null)
    {
        if (icon != null) o.AddIconItem(icon, text); else o.AddItem(text);
        o.SetItemMetadata(o.ItemCount - 1, meta);
    }
    static long BsMeta(OptionButton o) => o.Selected >= 0 ? o.GetItemMetadata(o.Selected).AsInt64() : 0;
    static void BsSelectMeta(OptionButton o, long meta)
    {
        for (int i = 0; i < o.ItemCount; i++) if (o.GetItemMetadata(i).AsInt64() == meta) { o.Select(i); return; }
        if (o.ItemCount > 0) o.Select(0);
    }

    void BsFillWp(OptionButton o, int cat, bool leave)
    {
        o.Clear();
        if (leave) BsAdd(o, "— leave as is", -2);
        BsAdd(o, "None", -1);
        foreach (var w in BsWallpapers(cat)) BsAdd(o, w.Name, (long)w.Id, w.Id == 0 ? null : BsWpIcon(w));
        BsFillWpCustom(o, cat);   // CustomWallpaper.cs: custom IDs + "Custom ID…"
    }
    void BsFillColours(OptionButton o, bool leave)
    {
        o.Clear();
        if (leave) BsAdd(o, "— leave as is", -1);
        BsAdd(o, "Random", 0);
        BsSkins();
        for (int i = 0; i < (_bsColours?.Count ?? 0); i++) BsAdd(o, $"Colour {i + 1}", i + 1, BsSwatch(_bsColours[i]));
    }

    // ---------------------------------------------------------------- planner panel section (hook: BuildBpPanel)
    void BuildingSkinsPlannerUi(VBoxContainer box)
    {
        _bsUiHead = new Button { Text = "▾ Skins & wallpaper", Flat = true, Alignment = HorizontalAlignment.Left, TooltipText = "Building skins (Adobe, Brick, Shipping Container…) and wallpapers for the blocks you build, paint or select" };
        _bsUiBody = new VBoxContainer();
        _bsUiHead.Pressed += () => { _bsUiBody.Visible = !_bsUiBody.Visible; _bsUiHead.Text = (_bsUiBody.Visible ? "▾" : "▸") + " Skins & wallpaper"; };
        box.AddChild(_bsUiHead);
        _bsUiSkin = BsOpt("Building skin for blocks of the grade above (each grade remembers its own). \"Leave as is\": new blocks get the normal look, painted / selected blocks keep theirs");
        _bsUiSkin.ItemSelected += _ => { _bsPickSkin[Math.Clamp(_bpGrade, 0, 4)] = BsMeta(_bsUiSkin); BsUiColourVis(); };
        _bsUiBody.AddChild(BsRow("Skin", _bsUiSkin));
        _bsUiColour = BsOpt("Shipping Container colour (the game picks a random one when not set)");
        BsFillColours(_bsUiColour, true);
        _bsUiColour.ItemSelected += _ => _bsPickColour = BsMeta(_bsUiColour);
        _bsUiColourRow = BsRow("Container colour", _bsUiColour);
        _bsUiBody.AddChild(_bsUiColourRow);
        for (int s = 0; s < 4; s++)
        {
            int k = s;
            _bsUiWp[s] = BsOpt($"{BsSlotNames[s]} wallpaper. \"Leave as is\": new blocks get none, painted / selected blocks keep theirs. \"None\" removes it");
            BsFillWp(_bsUiWp[s], BsSlotCat[s], true);
            BsSelectMeta(_bsUiWp[s], _bsPickWp[s]);
            _bsUiWp[s].ItemSelected += _ => BsWpPicked(_bsUiWp[k], BsSlotCat[k], _bsPickWp[k], v => _bsPickWp[k] = v);   // CustomWallpaper.cs: Custom ID…
            _bsUiBody.AddChild(SkinPickerWp(WsRowBadge(BsRow(BsSlotNames[s], _bsUiWp[s]), () => (ulong)WsWpId(_bsUiWp[k], BsSlotCat[k])), _bsUiWp[k], () => BsSlotCat[k]));   // WorkshopSkins.cs: custom ID → workshop icon
        }
        _bsUiPaint = new CheckBox { Text = "Paint mode: click blocks to apply", ButtonPressed = _bsPaint, TooltipText = "Clicking a building block gives it the choices above instead of building (Ctrl+Z undoes)" };
        _bsUiPaint.Toggled += on => { _bsPaint = on; if (on) BpClearGhost(); };
        _bsUiBody.AddChild(_bsUiPaint);
        var row = new HBoxContainer();
        var apply = new Button { Text = "Apply → selection", TooltipText = "Give every selected building block the choices above (one undo step)" };
        apply.Pressed += () => { int n = BsEdit(_selection.Where(BsBlock), (i, r) => BsApplyPicks(i, r), "skin + wallpaper"); BsUiNote($"{n} block(s) changed"); };
        var clear = new Button { Text = "Clear → selection", TooltipText = "Normal look and no wallpaper on every selected building block (one undo step)" };
        clear.Pressed += () => { int n = BsEdit(_selection.Where(BsBlock), (i, r) => { r.Skin = 0; r.Colour = 0; r.W0 = r.W1 = -1; }, "clear skin + wallpaper"); BsUiNote($"{n} block(s) cleared"); };
        row.AddChild(apply); row.AddChild(clear);
        _bsUiBody.AddChild(row);
        _bsUiInfo = new Label { Text = "Drawn with the game's skins and wallpaper textures. On a server, RustBuildHelper applies them.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(290, 0), Modulate = new Color(0.75f, 0.8f, 0.85f) };
        _bsUiBody.AddChild(_bsUiInfo);
        box.AddChild(_bsUiBody);
        BuildingSkinsUiGrade();
    }

    void BsUiNote(string s) { if (_bsUiInfo != null) _bsUiInfo.Text = s; if (_status != null) _status.Text = s; }

    void BuildingSkinsUiGrade()
    {
        if (_bsUiSkin == null) return;
        _bsUiGrade = Math.Clamp(_bpGrade, 0, 4);
        _bsUiSkin.Clear();
        BsAdd(_bsUiSkin, "— leave as is", -1);
        BsAdd(_bsUiSkin, $"Default ({GradeNames[_bsUiGrade]})", 0);
        foreach (var s in BsSkinsFor(_bsUiGrade)) BsAdd(_bsUiSkin, s.Name, (long)s.Id, BsSkinIcon(s));
        _bsUiSkin.Disabled = _bsUiSkin.ItemCount <= 2 && _bsUiGrade == 0;
        BsSelectMeta(_bsUiSkin, _bsPickSkin[_bsUiGrade]);
        BsUiColourVis();
    }
    void BsUiColourVis()
    {
        if (_bsUiColourRow == null) return;
        long s = _bsPickSkin[Math.Clamp(_bpGrade, 0, 4)];
        _bsUiColourRow.Visible = s > 0 && BsSkins().TryGetValue((ulong)s, out var sk) && sk.Colour;
    }

    // Hook (BpTick): planner grade changes refresh the skin list; paint mode shows no ghost. True = skip the ghost.
    bool BuildingSkinsTick()
    {
        if (_bsUiSkin != null && _bsUiGrade != Math.Clamp(_bpGrade, 0, 4)) BuildingSkinsUiGrade();
        if (!_bsPaint) return false;
        if (_bpGhost != null) BpClearGhost();
        if (_bpStatus != null) { _bpStatus.Text = "Paint mode: click a building block to give it the skin and wallpaper choices.\n(untick Paint mode to build again)"; _bpStatus.Modulate = new Color(0.85f, 0.9f, 1f); }
        return true;
    }

    // Hook (BpMouseButton): paint the clicked block. True = the click was used.
    bool BuildingSkinsPaintClick(Vector2 at)
    {
        if (!_bsPaint || _bpBoatMode) return false;
        var ins = Pick(at);
        if (!BsBlock(ins)) { BsUiNote("Paint mode: click a building block"); return true; }
        int n = BsEdit(new[] { ins }, (i, r) => BsApplyPicks(i, r), "paint skin + wallpaper");
        BsUiNote(n > 0 ? $"Painted {System.IO.Path.GetFileNameWithoutExtension(InstPath(ins))}" : "Already like that (nothing to change)");
        return true;
    }

    // ---------------------------------------------------------------- inspector (one selected block)
    VBoxContainer _bsInsp; OptionButton _bsInSkin, _bsInColour; readonly OptionButton[] _bsInWp = new OptionButton[2]; readonly HBoxContainer[] _bsInWpRow = new HBoxContainer[2];
    HBoxContainer _bsInColourRow; string _bsInKey; bool _bsInSync;

    // v0.14: the rows act on every selected building block (other prefabs in the selection are left alone); they show the
    // clicked block, or the first selected block when the clicked prefab is not one
    Inst BsInspSrc() => BsBlock(_selected) ? _selected : ActiveSelection().FirstOrDefault(BsBlock);
    List<Inst> BsInspTargets()
    {
        var l = ActiveSelection().Where(BsBlock).ToList();
        var src = BsInspSrc();
        if (src != null && !l.Contains(src)) l.Add(src);
        return l;
    }

    void BuildingSkinsInspRow(VBoxContainer vb)
    {
        _bsInsp = new VBoxContainer { Visible = false };
        _bsInSkin = BsOpt("Building skin of this block (Ctrl+Z to undo)");
        _bsInSkin.ItemSelected += _ => { if (!_bsInSync) BsEdit(BsInspTargets(), (i, r) => { r.Skin = (ulong)Math.Max(0, BsMeta(_bsInSkin)); if (!(BsSkins().TryGetValue(r.Skin, out var s) && s.Colour)) r.Colour = 0; }, "block skin"); };
        _bsInsp.AddChild(BsRow("Skin", _bsInSkin));
        _bsInColour = BsOpt("Shipping Container colour");
        BsFillColours(_bsInColour, false);
        _bsInColour.ItemSelected += _ => { if (!_bsInSync) BsEdit(BsInspTargets(), (i, r) => r.Colour = (uint)Math.Max(0, BsMeta(_bsInColour)), "container colour"); };
        _bsInColourRow = BsRow("Container colour", _bsInColour);
        _bsInsp.AddChild(_bsInColourRow);
        for (int s = 0; s < 2; s++)
        {
            int side = s;
            _bsInWp[s] = BsOpt("Wallpaper on this side of the block (Ctrl+Z to undo)");
            _bsInWp[s].ItemSelected += _ => { if (_bsInSync || BsInspSrc() is not { } src) return; int cat = BsCategory(InstPath(src), side); BsWpPicked(_bsInWp[side], cat, BsOf(src)?.W(side) ?? -1, v => BsEdit(BsInspTargets().Where(b => BsCategory(InstPath(b), side) == cat), (i, r) => r.SetW(side, v), "wallpaper")); };   // CustomWallpaper.cs: Custom ID…
            _bsInWpRow[s] = SkinPickerWp(WsRowBadge(BsRow("Wallpaper", _bsInWp[s]), () => BsInspSrc() is { } b ? (ulong)WsWpId(_bsInWp[side], BsCategory(InstPath(b), side)) : 0), _bsInWp[side], () => BsInspSrc() is { } b2 ? BsCategory(InstPath(b2), side) : 0);   // WorkshopSkins.cs
            _bsInsp.AddChild(_bsInWpRow[s]);
        }
        vb.AddChild(_bsInsp);
    }

    void BuildingSkinsSyncInsp()
    {
        if (_bsInsp == null) return;
        var src = BsInspSrc();
        bool on = src != null;
        _bsInsp.Visible = on;
        if (!on) { _bsInKey = null; return; }
        string path = InstPath(src); int g = Math.Clamp(BlockGrade(src), 0, 4);
        var rec = BsOf(src) ?? new BsRec();
        _bsInSync = true;
        try
        {
            string key = path + "|" + g;
            if (key != _bsInKey)
            {
                _bsInKey = key;
                _bsInSkin.Clear();
                BsAdd(_bsInSkin, $"Default ({GradeNames[g]})", 0);
                var have = BlockInfoFor(null, path)?.Grades.Where(x => x.type == g && x.skin != 0).Select(x => x.skin).ToHashSet() ?? new HashSet<ulong>();
                foreach (var s in BsSkinsFor(g)) if (have.Contains(s.Id)) BsAdd(_bsInSkin, s.Name, (long)s.Id, BsSkinIcon(s));
                for (int side = 0; side < 2; side++)
                {
                    int cat = BsCategory(path, side), other = BsCategory(path, 1 - side);
                    _bsInWpRow[side].Visible = cat > 0;
                    if (cat == 0) continue;
                    ((Label)_bsInWpRow[side].GetChild(0)).Text = cat == 1 || cat == other ? $"{BsCatNames[cat]}, {(side == 0 ? "soft" : "hard")} side" : BsCatNames[cat];
                    BsFillWp(_bsInWp[side], cat, false);
                }
            }
            if (rec.Skin != 0 && !Enumerable.Range(0, _bsInSkin.ItemCount).Any(i => _bsInSkin.GetItemMetadata(i).AsInt64() == (long)rec.Skin))
                BsAdd(_bsInSkin, $"{BsSkinName(rec.Skin)} (not for {GradeNames[g]}: normal look)", (long)rec.Skin);
            BsSelectMeta(_bsInSkin, (long)rec.Skin);
            _bsInColourRow.Visible = rec.Skin != 0 && BsSkins().TryGetValue(rec.Skin, out var sk) && sk.Colour && BlockInfoFor(null, path)?.Grades.Any(x => x.type == g && x.skin == rec.Skin) == true;
            BsSelectMeta(_bsInColour, rec.Colour);
            for (int side = 0; side < 2; side++) if (_bsInWpRow[side].Visible) BsSelectMeta(_bsInWp[side], rec.W(side));
            bool ro = CoopViewOnly;
            _bsInSkin.Disabled = ro; _bsInColour.Disabled = ro; _bsInWp[0].Disabled = ro; _bsInWp[1].Disabled = ro;
        }
        finally { _bsInSync = false; }
    }




}
