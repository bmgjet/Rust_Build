using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// edit22:
//  • R (edit.rotate) on a group / placed custom prefab / any multi-selection turns it as ONE piece about the selection
//    pivot (same pivot as the gizmo: mean of the origins): positions orbit, world yaw adds. One prefab alone still turns
//    about its own up axis. One undo step, co-op synced through Push like every TransformOp.
//  • Shift+G (edit.drop) moved every member of a group to the ground on its own, breaking the group's shape. A group
//    whose members are all selected now drops by one shared delta: the largest per-member drop, so the member that is
//    deepest relative to the ground under it lands on it and no member ends up under the terrain at its origin.
//  • Terrain Tool ▸ Flatten: Alt+click only samples the terrain height into the "Flatten to height" field (terrain is
//    not changed). Alt is also the default box-select hold key (sel.boxmod), but box select is never active while the
//    Terrain Tool is on (its click branch returns first), and Alt+click is already the Clone Stamp's "pick source" —
//    so Alt means "sample" in every Terrain Tool mode. The old Alt = flatten to sea level became a "Sea level" button.
//  • Place Custom Prefab window: "Height offset" (m) added to the group height at the click (ghost, placed prefabs,
//    IO, paths; terrain copied with the prefab is not shifted). Remembered per custom prefab file ([custom] heightOffsets).
public partial class Main
{
    // ---------------------------------------------------------------- rotate / drop as one
    static Vector3 EditGroupTransformsPivot(List<Inst> targets)
    {
        if (targets.Count == 0) return Vector3.Zero;
        var sum = Vector3.Zero; foreach (var t in targets) sum += t.Node.GlobalPosition;
        return sum / targets.Count;
    }

    static void EditGroupTransformsOrbit(Inst ins, Vector3 piv, float deg, Vector3? axis = null)
    {
        var rot = new Basis(axis ?? Vector3.Up, Mathf.DegToRad(deg));
        var x = ins.Node.GlobalTransform;
        ins.Node.GlobalTransform = new GTransform(rot * x.Basis, piv + rot * (x.Origin - piv));
    }

    // group id -> shared Y delta, for groups whose every live member is in the drop list (a lone "Edit one" member drops alone)
    Dictionary<int, float> EditGroupTransformsGroupDrop(List<Inst> live)
    {
        var res = new Dictionary<int, float>();
        foreach (var g in live.Where(i => i.GroupId != 0).GroupBy(i => i.GroupId))
        {
            var mem = g.ToList();
            if (mem.Count < 2 || mem.Count != GroupSize(g.Key)) continue;
            bool any = false; float best = 0f;
            foreach (var ins in mem)
            {
                if (!InstanceBottomY(ins, out float bottom)) continue;
                var o = ins.Node.GlobalPosition;
                float d = SampleTerrain(o.X, o.Z) - bottom;
                if (!any || d > best) best = d; any = true;
            }
            if (any) res[g.Key] = best;
        }
        return res;
    }

    // ---------------------------------------------------------------- flatten height sample
    bool FlattenSample(Vector2 mouse)
    {
        if (_cam == null || !RayTerrain(_cam.ProjectRayOrigin(mouse), _cam.ProjectRayNormal(mouse), out var hit)) return false;
        _flattenHeight = Mathf.Snapped(hit.Y, 0.01f); _flattenFixed = true; SyncTerrainTools3();
        if (_status != null) _status.Text = $"Flatten height set to {_flattenHeight:F2} m (sampled; terrain not changed)";
        GD.Print($"[flatten] sampled {_flattenHeight:F2} m at ({hit.X:F1},{hit.Z:F1})");
        return true;
    }

    void EditGroupTransformsSeaLevelButton(HBoxContainer row)
    {
        var b = new Button { Name = "FlattenSeaLevel", Text = "Sea level", FocusMode = Control.FocusModeEnum.None, TooltipText = "Set the flatten height to sea level (0 m)" };
        b.Pressed += () => { _flattenHeight = 0f; _flattenFixed = true; SyncTerrainTools3(); };
        row.AddChild(b);
    }

    // ---------------------------------------------------------------- custom prefab height offset
    Godot.Collections.Dictionary _editFixesOffsets = new();
    SpinBox _editFixesOffSpin;
    static string EditGroupTransformsKey(string file) => string.IsNullOrEmpty(file) ? "" : System.IO.Path.GetFileName(file).ToLowerInvariant();

    float EditGroupTransformsOffset()
    {
        string k = EditGroupTransformsKey(_customGroupFile);
        return k.Length > 0 && _editFixesOffsets.TryGetValue(k, out var v) ? (float)(double)v : 0f;
    }

    void EditGroupTransformsSetOffset(float v)
    {
        string k = EditGroupTransformsKey(_customGroupFile);
        if (k.Length == 0) return;
        if (Mathf.IsZeroApprox(v)) _editFixesOffsets.Remove(k); else _editFixesOffsets[k] = (double)v;
        SavePrefs();
    }

    void EditGroupTransformsLoadPrefs(ConfigFile cf)
    {
        var v = cf.GetValue("custom", "heightOffsets", new Godot.Collections.Dictionary());
        _editFixesOffsets = v.VariantType == Variant.Type.Dictionary ? v.AsGodotDictionary() : new();
    }
    void EditGroupTransformsSavePrefs(ConfigFile cf) => cf.SetValue("custom", "heightOffsets", _editFixesOffsets);

    void EditGroupTransformsBuildOffsetRow(VBoxContainer box)
    {
        var r = new HBoxContainer();
        r.AddChild(new Label { Text = "Height offset" });
        _editFixesOffSpin = new SpinBox { Name = "CustomHeightOffset", MinValue = -200, MaxValue = 200, Step = 0.05, Suffix = "m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Raise (+) or lower (−) the custom prefab from the ground at the cursor, for prefabs saved with their anchor above or below their base. Remembered for each custom prefab." };
        _editFixesOffSpin.ValueChanged += v => EditGroupTransformsSetOffset((float)v);
        r.AddChild(_editFixesOffSpin);
        var z = new Button { Text = "0", FocusMode = Control.FocusModeEnum.None, TooltipText = "No offset" };
        z.Pressed += () => _editFixesOffSpin.Value = 0;
        r.AddChild(z);
        box.AddChild(r);
    }

    void EditGroupTransformsSyncOffset() => _editFixesOffSpin?.SetValueNoSignal(EditGroupTransformsOffset());





}
