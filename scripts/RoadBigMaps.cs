using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// road54: road ends and road bridge ends on 6000 m maps.
public partial class Main
{
    public bool RoadBigMapsOn = true;   // the verifier compares with the old behaviour
    readonly HashSet<Inst> _roadBigMapsMoved = new();   // poles / signs bridge50 moved on purpose (the bridge checks don't count them as lifted)

    // ---------------------------------------------------------------- road ends (RoadEnds.cs hooks)
    // seed 202 (6000 m): Road 29, a 25 m spur from Road 17 to a monument, was cut short before the monument by the road clean-up;
    // its new open end lay 18 m from Road 17, so the join moved it there, and the 45 m ease moved the whole spur, its other end
    // (on Road 17) too: the next pass / Double Check joined that one back and moved the first end off again (5.5 m left).
    static float RoadBigMapsLen(MapIO.VectorData[] n) { float l = 0f; for (int i = 0; i + 1 < n.Length; i++) l += new Vector2(n[i + 1].x - n[i].x, n[i + 1].z - n[i].z).Length(); return l; }

    // a spur shorter than 40 m whose other end is on the same road already: a dead end, not a join (joining makes a loop on that road)
    bool RoadBigMapsStub(MapIO.PathData r, bool atStart, MapIO.PathData who)
    {
        var n = r.nodes; if (RoadBigMapsLen(n) >= 2f * RoadEndsReach) return false;
        var o = atStart ? n[^1] : n[0];
        return RoadEndsNearest(new List<MapIO.PathData> { who }, r, new Vector3(o.x, o.y, o.z), 3f, out _, out _);
    }

    // the ease of a moved end stops before half the road's length
    static void RoadBigMapsEaseCap(MapIO.VectorData[] n, ref float len, ref float lenY)
    {
        float h = Mathf.Max(1f, RoadBigMapsLen(n) * 0.5f);
        len = Mathf.Min(len, h); lenY = Mathf.Min(lenY, h);
    }
}
