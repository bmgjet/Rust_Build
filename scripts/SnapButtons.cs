using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Inspector snap buttons. Works on the whole selection, one undo step, co-op synced like
// every other transform (Push → prefab record diff).
//  • Snap to ground / sea bed: origin on the terrain (re-pivoted monuments: origin the new-origin offset below it, MovedOrigins.cs).
//  • Snap to water surface (shown when the selection is over water): origin on the water surface — the sea (Rust sea level
//    y = 0), lakes / rivers from the map's water layer, or a prefab water body (pool) under it.
//  • Follow the terrain while moving (Keybindings gizmo.ground, default Alt, held): while a move drag runs (gizmo X / Z arrow,
//    XZ square, centre, or the prefab body), the moved prefabs stay on the ground under their new spot by the same rule as
//    Snap to ground. A group whose members are all moved keeps its shape: one shared height change, the largest any member
//    needs. Alt is also box select (sel.boxmod): in the Move gizmo mode an Alt press on a prefab or a horizontal move arrow
//    opens the box as usual, and once the mouse travels MqStartPx it turns into this move instead (an Alt click there still
//    cycles the prefabs under the cursor; an unselected prefab is selected first). An Alt press on empty ground, or in the
//    other modes, is box select; the Select mode (Gizmo.cs) boxes on a plain drag. A plain drag keeps its height
//    (NoAutoSnap.cs). Part of the drag's own undo step.
public partial class Main
{
    HBoxContainer _snapRow; Button _snapGroundBtn, _snapWaterBtn;
    string _snapKey; int _snapTick;

    // Water surface at a world (Godot) point, or the terrain height when there is no water above the ground.
    // sea = false: lakes, rivers and water bodies only (the whole-map web view takes the sea from the ocean topology).
    float WaterSurfaceAt(float x, float z, out bool overWater, bool sea = true)
    {
        float t = HeightAt(x, z), s = float.NegativeInfinity;
        if (sea && t < 0f) s = 0f;   // the sea
        var wb = PftWaterBlob()?.data;
        if (wb != null && wb.Length >= 8)
        {
            int res = (int)System.Math.Round(System.Math.Sqrt(wb.Length / 2.0));
            if (res * res * 2 == wb.Length && _heightSize > 0)
            {
                float mps = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
                float fj = Mathf.Clamp((x + half) / mps, 0f, res - 1.001f), fi = Mathf.Clamp((-z + half) / mps, 0f, res - 1.001f);   // web74: the water blob is in Unity row order (south first), z here is Godot z
                int j = (int)fj, i = (int)fi; float u = fj - j, v = fi - i;
                float W(int ii, int jj) => YOff + System.BitConverter.ToInt16(wb, (ii * res + jj) * 2) / 32766f * MaxH;
                float w = Mathf.Lerp(Mathf.Lerp(W(i, j), W(i, j + 1), u), Mathf.Lerp(W(i + 1, j), W(i + 1, j + 1), u), v);
                if (w > t + 0.05f) s = Mathf.Max(s, w);   // lake / river
            }
        }
        foreach (var mi in _waterBodies)
        {
            if (!GodotObject.IsInstanceValid(mi) || !mi.IsInsideTree() || !mi.IsVisibleInTree()) continue;
            var b = WorldAabb(mi);
            if (x < b.Position.X || x > b.End.X || z < b.Position.Z || z > b.End.Z) continue;
            if (!WaterBodyCovers(mi, x, z)) continue;   // its real outline, not its box (rotated / irregular lakes and swamps)
            float top = b.End.Y;
            if (top > t + 0.05f) s = Mathf.Max(s, top);
        }
        overWater = s > t + 0.05f;
        return overWater ? s : t;
    }

    // Is (x, z) (Godot) under the water body's own surface? Its mesh triangles seen from above, in world space, cached per
    // body and transform. The box alone made a rotated or irregular lake / swamp twice as big: in the whole-map web view
    // its water stuck out of the terrain round it.
    readonly Dictionary<ulong, (Transform3D xf, Vector2[] tri)> _waterBodyTris = new();
    bool WaterBodyCovers(MeshInstance3D mi, float x, float z)
    {
        var xf = mi.GlobalTransform;
        ulong id = mi.GetInstanceId();
        if (!_waterBodyTris.TryGetValue(id, out var c) || c.xf != xf)
        {
            var l = new List<Vector2>();
            if (mi.Mesh != null)
                for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
                {
                    var a = MeshArrays(mi.Mesh, s);
                    if (a.Count < (int)Mesh.ArrayType.Max) continue;   // GPU refused buffers (Vram.cs MeshArrays)
                    var v = a[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                    var ix = a[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.Nil ? null : a[(int)Mesh.ArrayType.Index].AsInt32Array();
                    int n = ix?.Length ?? v.Length;
                    for (int k = 0; k + 2 < n; k += 3)
                        for (int q = 0; q < 3; q++) { var p = xf * v[ix != null ? ix[k + q] : k + q]; l.Add(new Vector2(p.X, p.Z)); }
                }
            c = (xf, l.ToArray());
            _waterBodyTris[id] = c;
        }
        if (c.tri.Length < 3) return true;   // no readable mesh: keep the box
        var pt = new Vector2(x, z);
        for (int k = 0; k + 2 < c.tri.Length; k += 3)
        {
            Vector2 a0 = c.tri[k], b0 = c.tri[k + 1], c0 = c.tri[k + 2];
            float d1 = (pt - b0).Cross(a0 - b0), d2 = (pt - c0).Cross(b0 - c0), d3 = (pt - a0).Cross(c0 - a0);
            bool neg = d1 < 0 || d2 < 0 || d3 < 0, pos = d1 > 0 || d2 > 0 || d3 > 0;
            if (!(neg && pos)) return true;
        }
        return false;
    }

    bool InstOverWater(Inst ins) { var o = ins.Node.GlobalPosition; WaterSurfaceAt(o.X, o.Z, out bool w); return w; }

    // New transform that puts the instance on the ground (terrain / sea bed), or null when it can't be judged.
    GTransform? SnapGroundXf(Inst ins)
    {
        var xf = ins.Node.GlobalTransform;
        float dy = GroundOriginY(ins, xf.Origin.X, xf.Origin.Z) - xf.Origin.Y;
        if (!float.IsFinite(dy) || Mathf.Abs(dy) < 0.001f) return null;
        var after = xf; after.Origin += new Vector3(0, dy, 0);
        return after;
    }

    // Origin height (Godot Y) that puts the instance on the ground at (x, z).
    float GroundOriginY(Inst ins, float x, float z)
    {
        // The origin (where the gizmo sits) is the anchor the game places prefabs by: put it on the terrain. Re-pivoted monuments
        // (MovedOrigins.cs) keep their origin the new-origin offset below the ground. The lowest-mesh-point rule lifted rocks and
        // the anchor fit sank monuments.
        string p = InstPath(ins) ?? "";
        float sy = System.Math.Max(ins.Node.GlobalTransform.Basis.Y.Length(), 0.01f);
        float below = RepivotedMonuments.TryGetValue(p, out var rp) ? rp.NewGround * sy : 0f;
        // Bilinear between heightmap samples: the nearest-sample SampleTerrain made a drag up a slope climb in steps.
        float ground = _heightRaw != null && _heightRes >= 2 ? HeightBilinear(x, z) : SampleTerrain(x, z);
        return ground - below;
    }

    bool GroundFollowHeld => KBHeld("gizmo.ground");

    // Alt (sel.boxmod) press in the Move mode that may become a terrain-following move: on a horizontal move arrow or a prefab.
    bool _gdGizmo; Inst _gdHit; Vector2 _gdPress;

    void GroundDragArm(Vector2 mouse)
    {
        GroundDragDisarm();
        if (!GroundFollowHeld || _cam == null) return;
        _gdPress = mouse;
        if (GizmoActive && _gzMode == GzMode.Move && GizmoPick(mouse) is GzPart.X or GzPart.Z or GzPart.XZ or GzPart.Free) { _gdGizmo = true; return; }
        var hit = GzClickHit(PickAllFast(mouse, true), mouse);
        if (hit != null && !SelBlocked(hit)) _gdHit = hit;
    }

    void GroundDragDisarm() { _gdGizmo = false; _gdHit = null; }

    // Marquee mouse move: past MqStartPx from an armed press, drop the box and start the move from the press point.
    bool GroundDragFromMarquee(Vector2 mouse)
    {
        if (!_gdGizmo && _gdHit == null) return false;
        if ((mouse - _gdPress).Length() < MqStartPx) return false;
        bool giz = _gdGizmo; var hit = _gdHit;
        GroundDragDisarm();
        _marquee = false;
        if (_marqueeRect != null) _marqueeRect.Visible = false;
        if (_marqueeLine != null) _marqueeLine.Visible = false;
        if (giz)
        {
            if (!GizmoMouseDown(_gdPress)) return true;
            GizmoMouseMove(mouse);
            return true;
        }
        if (!InstAlive(hit)) return true;
        if (!_selection.Contains(hit)) Select(hit);
        BeginPrefabDrag(hit, _gdPress);
        MoveSelectedTo(mouse);
        return true;
    }

    // Put the moved prefabs on the ground under where they are now (called every mouse move of a drag while gizmo.ground is held).
    void GroundFollowApply(IEnumerable<Inst> moved)
    {
        var live = moved.Where(i => InstAlive(i) && !SelBlocked(i)).ToList();
        var groupDy = new Dictionary<int, float>();
        foreach (var g in live.Where(i => i.GroupId != 0).GroupBy(i => i.GroupId))
        {
            var mem = g.ToList();
            if (mem.Count < 2 || mem.Count != GroupSize(g.Key)) continue;
            bool any = false; float best = 0f;
            foreach (var ins in mem)
            {
                var o = ins.Node.GlobalPosition;
                float d = GroundOriginY(ins, o.X, o.Z) - o.Y;
                if (!float.IsFinite(d)) continue;
                if (!any || d > best) best = d;
                any = true;
            }
            if (any) groupDy[g.Key] = best;
        }
        foreach (var ins in live)
        {
            var o = ins.Node.GlobalPosition;
            float dy = ins.GroupId != 0 && groupDy.TryGetValue(ins.GroupId, out var gd) ? gd : GroundOriginY(ins, o.X, o.Z) - o.Y;
            if (!float.IsFinite(dy) || Mathf.Abs(dy) < 0.0005f) continue;
            ins.Node.GlobalPosition = o + new Vector3(0, dy, 0);
            ins.Modified = true;
        }
    }

    GTransform? SnapWaterXf(Inst ins)
    {
        var xf = ins.Node.GlobalTransform;
        float s = WaterSurfaceAt(xf.Origin.X, xf.Origin.Z, out bool over);
        if (!over || Mathf.Abs(s - xf.Origin.Y) < 0.001f) return null;
        var after = xf; after.Origin = new Vector3(xf.Origin.X, s, xf.Origin.Z);
        return after;
    }

    // mode 0 = ground / sea bed, 1 = water surface (prefabs not over water are left alone). One undo step.
    int SnapSelection(int mode)
    {
        if (CoopViewOnly) { CoopViewOnlyFlash("Editing is off: you are view-only."); return 0; }
        var live = ActiveSelection().Where(InstAlive).ToList();
        var ops = new List<IUndoable>();
        foreach (var ins in live)
        {
            var after = mode == 1 ? SnapWaterXf(ins) : SnapGroundXf(ins);
            if (after == null) continue;
            var before = ins.Node.GlobalTransform;
            ins.Node.GlobalTransform = after.Value; ins.Modified = true;
            ops.Add(new TransformOp(this, ins, before, after.Value));
        }
        string what = mode == 1 ? "snap to water surface" : "snap to ground";
        if (ops.Count > 0)
        {
            Push(ops.Count == 1 ? ops[0] : new CompositeOp($"{what} ({ops.Count})", ops));
            if (_selected != null) SelectNoRebuild(_selected);   // keeps the multi-selection (Select would reset it)
        }
        GD.Print($"[snap] {what}: {ops.Count} of {live.Count} prefab(s) moved");
        if (_status != null) _status.Text = ops.Count == 0 ? $"{char.ToUpper(what[0])}{what[1..]}: nothing to move." : $"{char.ToUpper(what[0])}{what[1..]}: {ops.Count} prefab(s) moved (Ctrl+Z undoes).";
        _snapKey = null;
        return ops.Count;
    }

    // UiPassInit hook: row under the category.
    void BuildSnapRow(VBoxContainer vb)
    {
        _snapRow = new HBoxContainer { Name = "InspSnapRow", Visible = false };
        _snapRow.AddThemeConstantOverride("separation", 4);
        _snapGroundBtn = new Button { Name = "SnapGround", Text = "Snap to ground", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Put the selected prefabs' origin (where the move arrows sit) on the ground. One undo step." };
        _snapGroundBtn.Pressed += () => SnapSelection(0);
        _snapWaterBtn = new Button { Name = "SnapWater", Text = "Snap to water", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Visible = false,
            TooltipText = "Put the selected prefabs' origin on the water surface (sea level, lake / river water or a pool under them). Prefabs not over water stay. One undo step." };
        _snapWaterBtn.Pressed += () => SnapSelection(1);
        _snapRow.AddChild(_snapGroundBtn); _snapRow.AddChild(_snapWaterBtn);
        vb.AddChild(_snapRow);
        int at = _catRow != null && _catRow.GetParent() == vb ? _catRow.GetIndex() + 1 : System.Math.Min(2, vb.GetChildCount() - 1);
        vb.MoveChild(_snapRow, at);
    }

    // UiInspectorTick hook: label / water button follow what is under the selection (sampled, re-checked a few times a second).
    void SnapRowTick(Inst s)
    {
        if (_snapRow == null) return;
        _snapRow.Visible = s != null;
        if (s == null) return;
        bool ed = !CoopViewOnly;
        _snapGroundBtn.Disabled = !ed; _snapWaterBtn.Disabled = !ed;
        var o = s.Node.GlobalPosition;
        string key = $"{s.GetHashCode()}|{_selection.Count}|{o.X:F1},{o.Z:F1}";
        if (key == _snapKey && ++_snapTick % 20 != 0) return;
        _snapKey = key;
        bool water = false; int k = 0;
        foreach (var ins in _selection.Count > 0 ? (IEnumerable<Inst>)_selection : new[] { s })
        {
            if (!InstAlive(ins)) continue;
            if (InstOverWater(ins)) { water = true; break; }
            if (++k >= 64) break;
        }
        string gt = water ? "Snap to sea bed" : "Snap to ground";
        if (_snapGroundBtn.Text != gt) _snapGroundBtn.Text = gt;
        if (_snapWaterBtn.Visible != water) { _snapWaterBtn.Visible = water; _insp?.ResetSize(); }
    }
}
