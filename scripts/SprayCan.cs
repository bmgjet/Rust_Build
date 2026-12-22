using Godot;
using System;
using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

// skin37: play mode spray can (hotbar slot "Spray Can"): LMB sprays the chosen spray on the surface in front of you (≤ 4.5 m,
// image up = your view's up, like SprayCan.CreateSpray), R picks the spray (built-in or the map's pictures). The sprays are real
// map entities while you play; leaving play mode asks whether to keep them (one undo step) or remove them.
public partial class Main
{
    const string SkCanModel = "assets/prefabs/tools/spraycan/spraycan.worldmodel.prefab";
    int ToolSpray => PiTools.Length - 1;
    readonly List<IUndoable> _skPlayOps = new();
    readonly List<Inst> _skPlaySprays = new();
    float _skPlayCd;
    PopupPanel _skPlayPick;
    AcceptDialog _skPlayAsk;

    // PlayItemsInput hook
    bool SprayCanPlayInput(InputEvent e)
    {
        if (_piSlot != ToolSpray) return false;
        if (e is InputEventKey k && k.Pressed && !k.Echo && k.Keycode == Key.R) { SkPlayOpenPicker(); return true; }
        if (e is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left && Input.MouseMode == Input.MouseModeEnum.Captured)
        {
            if (_skPlayCd > 0) return true;
            PiRay(out var from, out var dir);
            PiToast(SkPlaySpray(from, dir));
            return true;
        }
        return false;
    }

    // PlayItemsTick hook
    void SprayCanPlayTick(float dt) { if (_skPlayCd > 0) _skPlayCd -= dt; }

    public string SkPlaySpray(Vector3 from, Vector3 dir)
    {
        if (!SkSurfaceRay(from, dir, out var hit, out var nrm) || hit.DistanceTo(from) > 4.5f) return "Too far away to spray";
        var ins = SkPlaceSpray(hit, nrm, _cam.GlobalBasis.Y, 0f, 1f, _sprSkin, _sprImg, _skPlayOps);
        if (ins == null) return "No spray can in your Rust client";
        _skPlaySprays.Add(ins); _skPlayCd = 0.5f;
        SprayPickerUsed();   // SprayPicker.cs: recent list
        return $"Sprayed {SkSkinName(_sprSkin, _sprImg)} ({_skPlaySprays.Count} this time)";
    }

    void SkPlayOpenPicker()
    {
        if (_skPlayPick == null || !GodotObject.IsInstanceValid(_skPlayPick)) _skPlayPick = SprayPickerBuildPlayPicker();   // SprayPicker.cs: list + Workshop ID field + saved / recent
        var l = _skPlayPick.FindChild("L", true, false) as ItemList;
        l.Clear(); _sprRows.Clear();
        foreach (var b in SkBuiltins()) { _sprRows.Add((b.Id, 0)); l.AddItem(b.Name, b.Icon); }
        foreach (var i in _skLib.Where(i => i.Type == SkSpray)) { _sprRows.Add((i.Ws, i.Id)); l.AddItem(i.Name, SkTex(i)); }
        SprayPickerPlayPickerShown();
        Input.MouseMode = Input.MouseModeEnum.Visible;
        _skPlayPick.PopupCentered();
    }
    void SkPlayPicked(int i)
    {
        if (i < 0 || i >= _sprRows.Count) return;
        (_sprSkin, _sprImg) = _sprRows[i];
        _skPlayPick.Hide();
        PiToast("Spray: " + SkSkinName(_sprSkin, _sprImg));
        SprUiRefresh();
    }

    // PlayItemsExit hook (play mode is over: keep or remove the sprays made in it)
    void SprayCanPlayExit()
    {
        _skPlayPick?.Hide();
        int n = _skPlaySprays.Count(InstAlive);
        if (n == 0) { _skPlayOps.Clear(); _skPlaySprays.Clear(); return; }
        Callable.From(() =>
        {
            if (_skPlayOps.Count == 0) return;   // already decided
            _skPlayAsk?.QueueFree();
            var d = _skPlayAsk = new AcceptDialog { Title = "Sprays from play mode", DialogText = $"You sprayed {n} time(s) in play mode. Keep the sprays in the map?", OkButtonText = "Keep Them" };
            d.AddButton("Remove Them", true, "remove");
            d.Confirmed += () => SkPlayDecide(true);
            d.CustomAction += a => { d.Hide(); SkPlayDecide(false); };
            d.Canceled += () => SkPlayDecide(true);
            AddChild(d); d.PopupCentered();
        }).CallDeferred();
    }
    public string SkPlayDecide(bool keep)
    {
        _skPlayAsk?.Hide();
        if (_skPlayOps.Count == 0) return "nothing";
        int n = _skPlaySprays.Count(InstAlive);
        var op = new CompositeOp($"play mode sprays x{n}", _skPlayOps.ToList());
        if (keep) Push(op); else op.DoUndo();
        _skPlayOps.Clear(); _skPlaySprays.Clear();
        GD.Print($"[skins] play mode sprays: {n} {(keep ? "kept" : "removed")}");
        SkUiRefresh();
        return (keep ? "kept " : "removed ") + n;
    }
}
