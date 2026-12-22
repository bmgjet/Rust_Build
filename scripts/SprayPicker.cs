using Godot;
using System;
using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

// spray40: play mode spray picker (R with the Spray Can): the game's sprays and the map's pictures, plus a field for any skin /
// Workshop ID or link with a preview of the real picture (WorkshopSprays.cs), and the shared Saved / Recent lists (SkinPicker.cs).
public partial class Main
{
    LineEdit _sprayPickerId; TextureRect _sprayPickerPrev; Label _sprayPickerNote;

    PopupPanel SprayPickerBuildPlayPicker()
    {
        var pp = new PopupPanel { Title = "Choose a spray", Name = "SprayPicker" };
        pp.AddThemeStyleboxOverride("panel", SkPickStyle());
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 4);
        vb.AddChild(new Label { Text = "Choose a spray" });
        var list = new ItemList { CustomMinimumSize = new Vector2(440, 200), MaxColumns = 0, IconMode = ItemList.IconModeEnum.Top, FixedIconSize = new Vector2I(56, 56), FixedColumnWidth = 92, SameColumnWidth = true, Name = "L" };
        list.ItemActivated += ix => SkPlayPicked((int)ix);
        list.ItemSelected += ix => SkPlayPicked((int)ix);
        vb.AddChild(list);
        var hb = new HBoxContainer(); hb.AddThemeConstantOverride("separation", 6);
        _sprayPickerPrev = new TextureRect { Name = "Preview", CustomMinimumSize = new Vector2(84, 84), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered };
        hb.AddChild(_sprayPickerPrev);
        var col = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        col.AddChild(new Label { Text = "Any spray: skin ID, Workshop ID or link" });
        var ir = new HBoxContainer(); ir.AddThemeConstantOverride("separation", 4);
        _sprayPickerId = new LineEdit { Name = "Id", PlaceholderText = "e.g. 2909757521 or a Workshop link", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _sprayPickerId.TextSubmitted += t => SprayPickerPlayUse(t);
        ir.AddChild(_sprayPickerId);
        var use = new Button { Name = "Use", Text = "Use", FocusMode = Control.FocusModeEnum.None, TooltipText = "Spray with this ID" };
        use.Pressed += () => SprayPickerPlayUse(_sprayPickerId.Text);
        ir.AddChild(use);
        col.AddChild(ir);
        _sprayPickerNote = new Label { Name = "Note", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0), Modulate = new Color(0.85f, 0.85f, 0.75f) };
        col.AddChild(_sprayPickerNote);
        hb.AddChild(col);
        vb.AddChild(hb);
        vb.AddChild(SkinPickerPanel(SkKSpray, () => _sprayPickerId != null && GodotObject.IsInstanceValid(_sprayPickerId) ? WsParse(_sprayPickerId.Text) : 0, id => SprayPickerPlayUse(id.ToString()), null, true));
        var tm = new Godot.Timer { WaitTime = 0.3, Autostart = true };
        tm.Timeout += () => { if (pp.Visible) SprayPickerPlayPreview(); };
        vb.AddChild(tm);
        pp.AddChild(vb);
        pp.PopupHide += () => { if (_playMode) Input.MouseMode = Input.MouseModeEnum.Captured; };
        AddChild(pp);
        return pp;
    }

    void SprayPickerPlayPickerShown()
    {
        if (_sprayPickerId == null) return;
        bool ws = _sprImg == 0 && _sprSkin != 0 && SkBuiltins().All(b => b.Id != _sprSkin);
        _sprayPickerId.Text = ws ? _sprSkin.ToString() : "";
        SprayPickerPlayPreview();
        Callable.From(() => { if (GodotObject.IsInstanceValid(_sprayPickerId)) _sprayPickerId.GrabFocus(); }).CallDeferred();
    }

    void SprayPickerPlayPreview()
    {
        if (_sprayPickerPrev == null || !GodotObject.IsInstanceValid(_sprayPickerPrev)) return;
        ulong id = WsParse(_sprayPickerId.Text);
        if (id == 0) { _sprayPickerPrev.Texture = null; _sprayPickerNote.Text = "Type or paste an ID, then Enter (or pick a saved / recent one below)."; return; }
        var tex = SkSprayTex(id, 0, out _);
        if (_sprayPickerPrev.Texture != tex) _sprayPickerPrev.Texture = tex;
        _sprayPickerNote.Text = SprayPickerStatus(id);
    }

    // what the spray picture of an ID is right now (play picker, Spray Decals note)
    string SprayPickerStatus(ulong id)
    {
        if (id == 0) return "";
        if (SkBuiltins().FirstOrDefault(b => b.Id == id) is { } b) return b.Name + " (a game spray)";
        if (_skLib.FirstOrDefault(x => x.Ws == id) is { } w) return w.Name + " (your picture)";
        string t = SkIdTitle(id); if (t == "") t = "Workshop " + id;
        return WorkshopSpraysState(id) switch
        {
            2 => t + (WorkshopSpraysSource(id) == "game" ? " (picture from the game's Workshop download)" : " (Workshop picture)"),
            3 => $"{t}: no picture found (not a Rust Workshop item?). Sprays still save this ID",
            4 => $"{t}: offline, no picture. Sprays still save this ID",
            _ => t + ": loading the picture",
        };
    }

    public string SprayPickerPlayUse(string text)
    {
        ulong v = WsParse(text);
        if (v == 0) { if (_sprayPickerNote != null) _sprayPickerNote.Text = "That's not a skin ID: numbers, or a Workshop link ending in id=…"; return "fail no id"; }
        _sprSkin = v; _sprImg = 0;
        SkIdUse(v, SkKSpray);
        SkSprayTex(v, 0, out _);
        _skPlayPick?.Hide();
        PiToast("Spray: " + SkSkinName(v, 0));
        SprUiRefresh();
        return "ok " + v;
    }

    // a spray was placed (play mode or Spray Decals): workshop IDs join the recent list
    void SprayPickerUsed()
    {
        if (_sprImg == 0 && _sprSkin != 0 && SkBuiltins().All(b => b.Id != _sprSkin)) SkIdUse(_sprSkin, SkKSpray);
    }
}
