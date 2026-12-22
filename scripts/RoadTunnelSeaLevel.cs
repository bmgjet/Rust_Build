using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Road tunnel portals never at or below sea level: the portal floor stays RtlSeaFloor above the water (the
// concrete ramp's outer end lies up to 1.2 m below the floor, so its low edge is still RtlSeaMargin above the sea), and
// the ground under the approach (apron, ramp, road out of the cutting or down the embankment) must be at least
// RtlSeaMargin above the sea. Checked by RtlSolve for every candidate (auto search, two-point tool, procedural step).
public partial class Main
{
    const float RtlSeaMargin = 1.5f, RtlSeaFloor = RtlSeaMargin + 1.2f;

    string RtlSeaWhy(RtlPlan pl)
    {
        foreach (var it in pl.Items.Where(t => t.Kind == "exit"))
        {
            if (it.Pos.Y < RtlSeaFloor) return "a portal floor would be at or below sea level";
            float len = Mathf.Max(it.ApronEnd, RtlRampZ0 + RtlRampSize.Z);
            for (float z = 0f; z <= len; z += 3f)
                foreach (float x in new[] { -6f, 0f, 6f })
                {
                    var w = RtlWorld(it, new Vector3(x, 0, z));
                    if (RtlGround(w.X, w.Z) < RtlSeaMargin) return "a portal approach would be at or below sea level";
                }
        }
        return null;
    }

    // verifier part: every exit of the given plans (lowest floor, lowest approach ground)
    (float floor, float approach) RtlSeaStats(IEnumerable<RtlPlan> plans)
    {
        float f = float.MaxValue, a = float.MaxValue;
        foreach (var it in plans.SelectMany(p => p.Items.Where(t => t.Kind == "exit")))
        {
            f = Mathf.Min(f, it.Pos.Y);
            float len = Mathf.Max(it.ApronEnd, RtlRampZ0 + RtlRampSize.Z);
            for (float z = 0f; z <= len; z += 3f) { var w = RtlWorld(it, new Vector3(0, 0, z)); a = Mathf.Min(a, RtlGround(w.X, w.Z)); }
        }
        return (f, a);
    }
}
