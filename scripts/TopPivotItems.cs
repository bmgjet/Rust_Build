using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Node = Godot.Node;

namespace RustBuild;

// misc29: IO items whose pivot is their top (ceiling light, hanging lights: the pivot is the ceiling mount where the wire starts,
// the lamp hangs below it) sank into the ground when placed on a surface: the pivot went onto the surface, so the lamp and its
// wire plug were underground. New placements of IO prefabs (ghost, click, library drop, IO window) are lifted by how far their
// visible meshes and IO plugs reach below the pivot, so the whole item stands on the surface. Paste and Duplicate keep the
// copied height; Drop to Ground already puts the lowest mesh on the ground.
public partial class Main
{
    readonly Dictionary<string, float> _hangLift = new(StringComparer.OrdinalIgnoreCase);
    const float HangLiftMin = 0.01f;
    // IO entities meant to sit in water or reach into the ground on purpose
    static readonly HashSet<string> HangLiftSkip = new() { "WaterPump", "WaterCatcher", "WaterWell", "ElectricWaterWheel", "PaddlingPool", "WaterTreatmentWaterCatcher", "WaterTreatmentWaterTank" };

    float HangLift(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return 0f;
        if (_hangLift.TryGetValue(path, out var v)) return v;
        v = 0f;
        try
        {
            var def = GetIODef(path);
            bool kind = (path.StartsWith("assets/prefabs/deployable/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("assets/prefabs/io/electric/", StringComparison.OrdinalIgnoreCase))
                && !path.Contains("/signs/", StringComparison.OrdinalIgnoreCase) && !path.Contains("/lootroom/", StringComparison.OrdinalIgnoreCase);   // hanging signs hang on purpose
            if (kind && def != null && !HangLiftSkip.Contains(def.Class) && LockKind(path) == 0)
            {
                float minY = HangMinY(path, def);
                if (minY < -HangLiftMin && minY > -20f) v = -minY;
            }
        }
        catch (Exception e) { GD.Print($"[lift] {path}: {e.Message}"); }
        if (v > 0f) GD.Print($"[lift] {System.IO.Path.GetFileName(path)}: parts reach {v:F2} m below the pivot → placed {v:F2} m higher");
        return _hangLift[path] = v;
    }

    // Lowest point below the pivot (prefab space, unrotated): visible meshes + IO plugs.
    float HangMinY(string path, IODef def)
    {
        float minY = float.MaxValue;
        if (def != null) foreach (var s in def.Inputs.Concat(def.Outputs)) minY = Mathf.Min(minY, s.Handle.Y);
        var go = ResolveDataGo(path);
        var node = go != null ? PlacePrefab(go, path, Vector3.Zero, 0f) : null;
        if (node != null)
        {
            try
            {
                foreach (var mi in node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>())
                {
                    if (mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly || mi.Mesh == null) continue;
                    var xf = Transform3D.Identity; bool vis = true;
                    for (Node n = mi; n != null && n != node; n = n.GetParent())
                        if (n is Node3D n3) { if (!n3.Visible) { vis = false; break; } xf = n3.Transform * xf; }
                    if (!vis) continue;
                    var b = xf * mi.GetAabb();
                    minY = Mathf.Min(minY, b.Position.Y);
                }
            }
            finally { node.Free(); }
        }
        return minY == float.MaxValue ? 0f : minY;
    }

    // ApplyPlacementSnap hook: the placement of _placePath goes up along its up axis.
    void HangLiftSnap(ref Transform3D xf)
    {
        if (_placePath == null || _lkSnapPending != null) return;
        float l = HangLift(_placePath);
        if (l > 0f) xf.Origin += xf.Basis.Y.Normalized() * l;
    }

}
