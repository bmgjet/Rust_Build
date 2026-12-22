using Godot;
using System;
using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

// skin37: Tools ▸ Entities ▸ Spray Decals — pick a spray (the game's built-in ones, the map's custom pictures, or any skin /
// Workshop ID), then click surfaces to spray it (ghost under the cursor, [ ] turn, - = size, Esc stops). Each spray is a map
// entity (spray.decal.prefab) with its skin; one undo step per spray; "Apply to Selected" changes selected sprays.
public partial class Main
{
    PanelContainer _sprWin;
    ItemList _sprList; LineEdit _sprIdEdit; SpinBox _sprSize, _sprRot; CheckButton _sprPlaceBtn; Label _sprNote;
    ulong _sprSkin; int _sprImg; bool _sprPlace, _sprSync;
    MeshInstance3D _sprGhost;
    readonly List<(ulong skin, int img)> _sprRows = new();

    public void ToggleSprayWindow()
    {
        if (_sprWin == null) SprBuildWindow();
        _sprWin.Visible = !_sprWin.Visible;
        if (_sprWin.Visible) { _sprWin.MoveToFront(); SprUiRefresh(); }
        else SprSetPlace(false);
    }

    void SprBuildWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _sprWin = new PanelContainer { Name = "SprayDecals", Position = new Vector2(80, 120), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 5);
        vb.AddChild(new Label { Text = "Spray" });
        _sprList = new ItemList { CustomMinimumSize = new Vector2(330, 250), FocusMode = Control.FocusModeEnum.None, MaxColumns = 0, IconMode = ItemList.IconModeEnum.Top, FixedIconSize = new Vector2I(56, 56), FixedColumnWidth = 92, SameColumnWidth = true };
        _sprList.ItemSelected += ix => { if (_sprSync) return; int i = (int)ix; if (i >= 0 && i < _sprRows.Count) { (_sprSkin, _sprImg) = _sprRows[i]; _sprSync = true; _sprIdEdit.Text = _sprImg == 0 && _sprSkin != 0 ? _sprSkin.ToString() : ""; _sprSync = false; SprGhostMat(); SprNote(); } };
        vb.AddChild(_sprList);
        var ir = new HBoxContainer(); ir.AddThemeConstantOverride("separation", 4);
        ir.AddChild(new Label { Text = "Skin ID", TooltipText = "Any spray skin ID or Steam Workshop spray (ID or link)" });
        _sprIdEdit = new LineEdit { CustomMinimumSize = new Vector2(170, 0), PlaceholderText = "Workshop ID or link" };
        _sprIdEdit.TextChanged += t => { if (_sprSync) return; ulong v = WsParse(t); if (v != 0) { _sprSkin = v; _sprImg = 0; _sprSync = true; _sprList.DeselectAll(); _sprSync = false; SprGhostMat(); SprNote(); } };
        ir.AddChild(_sprIdEdit);
        vb.AddChild(ir);
        WsWatchEdit(_sprIdEdit, true);   // WorkshopSkins.cs
        SkinPickerEdit(_sprIdEdit, SkKSpray, null, false);   // SkinPicker.cs: saved / recent sprays
        var g = new HBoxContainer(); g.AddThemeConstantOverride("separation", 6);
        g.AddChild(new Label { Text = "Size" });
        _sprSize = new SpinBox { MinValue = 0.25, MaxValue = 8, Step = 0.05, Value = 1, Suffix = "m", TooltipText = "Width of the spray (the game sprays 1 m; - and = change it while spraying)" };
        g.AddChild(_sprSize);
        g.AddChild(new Label { Text = "Turn" });
        _sprRot = new SpinBox { MinValue = -180, MaxValue = 180, Step = 5, Value = 0, Suffix = "°", TooltipText = "Turn on the surface ([ and ] while spraying)" };
        g.AddChild(_sprRot);
        vb.AddChild(g);
        var bb = new HBoxContainer(); bb.AddThemeConstantOverride("separation", 4);
        _sprPlaceBtn = new CheckButton { Text = "Spray on Click", FocusMode = Control.FocusModeEnum.None, TooltipText = "Click surfaces in the view to spray (Esc stops)" };
        _sprPlaceBtn.Toggled += on => { if (!_sprSync) SprSetPlace(on); };
        bb.AddChild(_sprPlaceBtn);
        var ap = new Button { Text = "Apply to Selected", FocusMode = Control.FocusModeEnum.None, TooltipText = "Give the selected sprays this spray" };
        ap.Pressed += () => { int n = SprApplySelected(); SprMsg(n > 0 ? $"{n} spray(s) changed" : "Select sprays first"); };
        bb.AddChild(ap);
        var ed = new Button { Text = "Skin Creator…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Make your own spray from a picture" };
        ed.Pressed += () => { if (_skWin == null || !_skWin.Visible) ToggleSkinEditor(); };
        bb.AddChild(ed);
        vb.AddChild(bb);
        _sprNote = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(330, 0), Modulate = new Color(0.85f, 0.85f, 0.75f) };
        vb.AddChild(_sprNote);
        _sprWin.AddChild(vb);
        _uiLayer.AddChild(_sprWin);
        MakeFloating(_sprWin, "Spray Decals", 350, 0);
        _sprWin.VisibilityChanged += () => { if (!_sprWin.Visible) SprSetPlace(false); };
        SkEnsureTick();
    }

    void SprSetPlace(bool on)
    {
        _sprPlace = on;
        if (_sprPlaceBtn != null) { _sprSync = true; _sprPlaceBtn.ButtonPressed = on; _sprSync = false; }
        if (!on && _sprGhost != null) _sprGhost.Visible = false;
        SprNote();
    }
    void SprPickImage(int img)
    {
        if (_sprWin == null || !_sprWin.Visible) ToggleSprayWindow();
        _sprImg = img; _sprSkin = SkById(img)?.Ws ?? 0;
        SprUiRefresh(); SprSetPlace(true); SprGhostMat();
    }
    void SprMsg(string t) { if (_sprNote != null) _sprNote.Text = t; }
    void SprNote()
    {
        if (_sprNote == null) return;
        string n = _sprImg == 0 && _sprSkin != 0 ? SprayPickerStatus(_sprSkin) : SkSkinName(_sprSkin, _sprImg);   // SprayPicker.cs: loading / offline
        string game = _sprImg > 0 && _sprSkin == 0 ? " — no Workshop ID: the game shows its default spray" : "";
        _sprNote.Text = $"{n.TrimEnd('.')}{game}." + (_sprPlace ? "\nClick a surface to spray · [ ] turn · - = size · Esc stops" : "");
    }

    void SprUiRefresh()
    {
        if (_sprWin == null || !_sprWin.Visible) return;
        _sprSync = true;
        try
        {
            _sprRows.Clear(); _sprList.Clear();
            foreach (var b in SkBuiltins()) { _sprRows.Add((b.Id, 0)); _sprList.AddItem(b.Name, b.Icon); _sprList.SetItemTooltip(_sprList.ItemCount - 1, b.Id == 0 ? b.Name : $"{b.Name} (skin {b.Id})"); }
            foreach (var i in _skLib.Where(i => i.Type == SkSpray)) { _sprRows.Add((i.Ws, i.Id)); _sprList.AddItem(i.Name + (i.Ws == 0 ? " *" : ""), SkTex(i)); _sprList.SetItemTooltip(_sprList.ItemCount - 1, i.Ws == 0 ? "Your picture (no Workshop ID: Rust Build only)" : $"Your picture, Workshop item {i.Ws}"); }
            int k = _sprRows.FindIndex(r => r.img == _sprImg && (r.img != 0 || r.skin == _sprSkin));
            if (k >= 0) _sprList.Select(k);
        }
        finally { _sprSync = false; }
        SprNote();
    }

    int SprApplySelected()
    {
        var ops = new List<IUndoable>();
        foreach (var ins in ActiveSelection().Where(SkIsSpray)) SkSetSprayRaw(ins, _sprSkin, _sprImg, ops);
        if (ops.Count > 0) { Push(new CompositeOp("change sprays", ops)); foreach (var ins in ActiveSelection().Where(SkIsSpray)) SkApplyVisual(ins); }
        return ops.Count / 2;
    }

    // ---------------------------------------------------------------- viewport tool
    bool SprActive => _sprPlace && _sprWin?.Visible == true && !_playMode && world != null;

    // _UnhandledInput hook
    bool SprInput(InputEvent e)
    {
        if (!SprActive) return false;
        if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (k.Keycode == Key.Escape) { SprSetPlace(false); return true; }
            if (k.Keycode == Key.Bracketleft || k.Keycode == Key.Bracketright) { _sprRot.Value = Mathf.Wrap((float)_sprRot.Value + (k.Keycode == Key.Bracketleft ? -15 : 15), -180, 180); return true; }
            if (k.Keycode == Key.Minus || k.Keycode == Key.Equal) { _sprSize.Value = Mathf.Clamp((float)_sprSize.Value * (k.Keycode == Key.Minus ? 0.9f : 1.1f), 0.25f, 8f); return true; }
        }
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && mb.Pressed && !_captured)
        {
            if (!SkSurfaceAt(mb.Position, out var hit, out var nrm)) { SprMsg("Nothing under the cursor."); return true; }
            var r = SprPlaceAt(hit, nrm, _cam.GlobalBasis.Y);
            if (r.StartsWith("fail")) SprMsg(r[5..]);
            return true;
        }
        return false;
    }

    public string SprPlaceAt(Vector3 hit, Vector3 normal, Vector3 upHint)
    {
        if (CoopViewOnly) return "fail View only: you can't place sprays";
        var ops = new List<IUndoable>();
        var ins = SkPlaceSpray(hit, normal, upHint, (float)(_sprRot?.Value ?? 0), (float)(_sprSize?.Value ?? 1), _sprSkin, _sprImg, ops);
        if (ins == null) return "fail The spray prefab is not in your Rust client.";
        Push(new CompositeOp("spray", ops));
        SprayPickerUsed();   // SprayPicker.cs: recent list
        SkUiRefresh();
        return "ok " + NetIdOf(ins);
    }


    void SprGhostMat()
    {
        if (_sprGhost == null) return;
        var tex = SkSprayTex(_sprSkin, _sprImg, out _);
        _sprGhost.MaterialOverride = SkDecalMat(tex, 0.6f);
        if (SkDecalsOk)   // v0.14: the ghost is projected like the spray will be (CustomImages.cs SkMakeDecal)
        {
            _sprGhost.Layers = 0;
            var d = _sprGhost.GetNodeOrNull<Decal>("Decal");
            if (d == null) { d = SkMakeDecal(); d.Name = "Decal"; _sprGhost.AddChild(d); }
            SkDecalSet(d, tex, 0.6f);
        }
    }

    // per frame (SkTick)
    void SprTick()
    {
        if (!SprActive || _cam == null) { if (_sprGhost != null && _sprGhost.Visible) _sprGhost.Visible = false; return; }
        if (_sprGhost == null || !GodotObject.IsInstanceValid(_sprGhost))
        {
            _sprGhost = new MeshInstance3D { Name = "SprayGhost", Mesh = SkQuad, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            AddChild(_sprGhost); SprGhostMat();
        }
        var mp = GetViewport().GetMousePosition();
        bool overUi = GetViewport().GuiGetHoveredControl() != null;
        if (overUi || _captured || !SkSurfaceAt(mp, out var hit, out var nrm)) { _sprGhost.Visible = false; return; }
        _sprGhost.GlobalTransform = new Transform3D(SkSprayBasis(nrm, _cam.GlobalBasis.Y, (float)_sprRot.Value, (float)_sprSize.Value), SkDecalsOk ? hit : hit + nrm * 0.004f);
        _sprGhost.Visible = true;
    }
}
