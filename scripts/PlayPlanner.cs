using Godot;
using System.Linq;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Play mode building plan (hotbar 7): the editor planner's rules (BuildingPlanner.cs) aimed from the player's eyes with the
// game's reach sphere (Construction.maxplaceDistance 4 m, BuildingReach.cs). LMB builds, R rotates, RMB / [ ] change the
// block (Shift+RMB back), G changes the grade. Blocks are real map edits (one undo step each, like the editor tool) and get
// their play colliders at once, so the player can walk on what was just built.
public partial class Main
{
    const int ToolPlanner = 6;
    const string PpModel = "assets/prefabs/tools/planner/building_planner.worldmodel.prefab";
    bool _ppOn; Label _ppLbl;

    // PiSelect hook: the planner is (not) the held item.
    void PlayPlannerSelect(bool on)
    {
        if (on == _ppOn) { if (!on && _bpGhost != null && !_bpMode) BpClearGhost(); return; }
        _ppOn = on;
        if (on)
        {
            if (BpCatalog().Count == 0) { _ppOn = false; PiToast("no building blocks in the bundles"); return; }
            if (_bpSel < 0 || _bpSel >= _bpCatalog.Count) _bpSel = 0;
            if (BpCurrent?.Name != "Foundation") { var f = BpDefNamed("foundation.prefab"); if (f != null && !_ppPicked) _bpSel = _bpCatalog.IndexOf(f); }
        }
        else { BpClearGhost(); _bpEyeU = null; }
        if (_ppLbl != null && GodotObject.IsInstanceValid(_ppLbl)) _ppLbl.Visible = on;
    }
    bool _ppPicked;

    void PlayPlannerExit() { _ppOn = false; _bpEyeU = null; BpClearGhost(); if (_ppLbl != null && GodotObject.IsInstanceValid(_ppLbl)) _ppLbl.Visible = false; }

    // PlayItemsTick hook: solve the placement under the crosshair and move the ghost.
    void PlayPlannerTick()
    {
        if (!_ppOn || _player == null) return;
        var def = BpCurrent;
        if (def == null) return;
        BpEnsureGhost(def);
        PiRay(out var from, out var dir);
        _bpEyeU = BpMirror(from);
        BpShow(def, BpAcquire(def, from, dir, _bpRot));
        if (_ppLbl == null || !GodotObject.IsInstanceValid(_ppLbl))
        {
            _ppLbl = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, HorizontalAlignment = HorizontalAlignment.Center };
            _ppLbl.AddThemeFontSizeOverride("font_size", 16); _ppLbl.AddThemeConstantOverride("outline_size", 5); _ppLbl.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f));
            _ppLbl.SetAnchorsPreset(Control.LayoutPreset.CenterBottom); _ppLbl.GrowHorizontal = Control.GrowDirection.Both; _ppLbl.GrowVertical = Control.GrowDirection.Begin;
            _ppLbl.OffsetTop = -150; _ppLbl.OffsetBottom = -124; _ppLbl.OffsetLeft = -420; _ppLbl.OffsetRight = 420;
            _piHud?.AddChild(_ppLbl);
        }
        _ppLbl.Visible = true;
        _ppLbl.Text = $"{def.Name} [{GradeNames[_bpGrade]}]{(_bpRot != Vector3.Zero ? $" {_bpRot.Y:F0}°" : "")} — {(_bpLastOk ? "LMB to build" : _bpLastErr)}\nR rotate · RMB / [ ] block · G grade";
        _ppLbl.Modulate = _bpLastOk ? new Color(0.75f, 1f, 0.7f) : new Color(1f, 0.7f, 0.65f);
    }

    // PlayItemsInput hook: true = used.
    bool PlayPlannerInput(InputEvent e)
    {
        if (!_ppOn) return false;
        if (e is InputEventMouseButton mb && mb.Pressed && Input.MouseMode == Input.MouseModeEnum.Captured)
        {
            if (mb.ButtonIndex == MouseButton.Left) { PlayPlannerPlace(); return true; }
            if (mb.ButtonIndex == MouseButton.Right) { BpSelect(_bpSel + (mb.ShiftPressed ? -1 : 1)); _ppPicked = true; return true; }
        }
        if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (k.Keycode == Key.R) { BpRotate(k.ShiftPressed ? -1f : 1f); return true; }
            if (k.Keycode == Key.G) { BpSetGrade((_bpGrade + (k.ShiftPressed ? GradeNames.Length - 1 : 1)) % GradeNames.Length); return true; }
            if (KB("bp.prev", k)) { BpSelect(_bpSel - 1); _ppPicked = true; return true; }
            if (KB("bp.next", k)) { BpSelect(_bpSel + 1); _ppPicked = true; return true; }
        }
        return false;
    }

    Inst PlayPlannerPlace()
    {
        PlayPlannerTick();
        int vs0 = _volSpecs.Count;
        var ins = BpPlaceNow();
        if (ins == null) { PiToast("Can't build: " + _bpLastErr); return null; }
        _piInstByNode[ins.Node] = ins;
        PlayAddSpecs(vs0);
        PiToast($"built {BpCurrent?.Name} ({GradeNames[_bpGrade]})");
        return ins;
    }

    // New collider specs (a block placed while playing) join the play-mode grid and bodies at once.
    void PlayAddSpecs(int vs0)
    {
        for (int i = vs0; i < _volSpecs.Count; i++)
        {
            var s = _volSpecs[i];
            if (s.Trigger || !s.Enabled || s.Host == null || !GodotObject.IsInstanceValid(s.Host) || !s.Host.IsInsideTree() || !s.Host.IsVisibleInTree() || !PlayCollides(s)) continue;
            var p = s.Host.GlobalTransform * s.Center;
            var key = ((int)Mathf.Floor(p.X / PlayCell), (int)Mathf.Floor(p.Z / PlayCell));
            if (!_specGrid.TryGetValue(key, out var l)) _specGrid[key] = l = new System.Collections.Generic.List<VolSpec>();
            l.Add(s);
        }
        RefreshPlayBodies(true);
    }
}
