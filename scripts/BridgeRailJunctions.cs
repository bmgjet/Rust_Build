using Godot;
using System.Collections.Generic;
using System.Linq;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// bridge57 (no rail bridge beside a road bridge): a branch joining the main line 10 m past a rail bridge's end
// was kept clear of the ramp like any other rail, so the bridge was skipped. Now a branch that joins on a ramp (not on the deck)
// is part of the line there: the rebuilt ramp keeps a node exactly at the junction, and the branch's end rides up with the ramp,
// eased back along the branch (≤ 3 % change, at least 8 nodes).
public partial class Main
{
    // distance along the way of the node another rail ends on (a junction), or null
    static float? BridgeGroundJoinS(PD o, List<Vector3> wp, float[] wc)
    {
        foreach (var e in new[] { o.nodes[0], o.nodes[^1] })
            for (int i = 0; i < wp.Count; i++)
                if (Mathf.Abs(wp[i].X - e.x) < 0.1f && Mathf.Abs(wp[i].Z - e.z) < 0.1f) return wc[i];
        return null;
    }

    sealed class RampJunction { public PD Rail; public int End; public VD At; }

    // the junctions in [s0, s1] of the old line: the new node list gets a node there (the nearest one within 3 m moved onto it,
    // else one inserted), at the new line's height
    List<RampJunction> BridgeRailJunctionsJoins(PD way, List<Vector3> wp, float[] wc, float s0, float s1, List<VD> nodes)
    {
        var res = new List<RampJunction>();
        foreach (var o in _world.paths)
        {
            if (o == way || o?.nodes == null || o.nodes.Length < 2 || !(o.name ?? "").StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase)) continue;
            for (int end = 0; end < 2; end++)
            {
                var e = end == 0 ? o.nodes[0] : o.nodes[^1];
                int wi = -1;
                for (int i = 0; i < wp.Count; i++) if (Mathf.Abs(wp[i].X - e.x) < 0.1f && Mathf.Abs(wp[i].Z - e.z) < 0.1f) { wi = i; break; }
                if (wi < 0 || wc[wi] < s0 || wc[wi] > s1) continue;
                // nearest new node / segment
                int best = 0; float bd = float.MaxValue;
                for (int k = 0; k < nodes.Count; k++) { float d = new Vector2(nodes[k].x - e.x, nodes[k].z - e.z).Length(); if (d < bd) { bd = d; best = k; } }
                VD at;
                if (bd < 3f) { at = new VD(e.x, nodes[best].y, e.z); nodes[best] = at; }
                else
                {   // between best and the neighbour on the junction's side
                    int nb = best + 1 < nodes.Count && (best == 0 || new Vector2(nodes[best + 1].x - e.x, nodes[best + 1].z - e.z).Length() < new Vector2(nodes[best - 1].x - e.x, nodes[best - 1].z - e.z).Length()) ? best + 1 : best - 1;
                    int a = System.Math.Min(best, nb), b = System.Math.Max(best, nb);
                    var pa = new Vector2(nodes[a].x, nodes[a].z); var pb = new Vector2(nodes[b].x, nodes[b].z);
                    float t = Mathf.Clamp((new Vector2(e.x, e.z) - pa).Dot(pb - pa) / Mathf.Max(1e-4f, (pb - pa).LengthSquared()), 0f, 1f);
                    at = new VD(e.x, Mathf.Lerp(nodes[a].y, nodes[b].y, t), e.z);
                    nodes.Insert(b, at);
                }
                // no other node within 3 m of the junction (big53: the track spline loops over a short gap)
                int ji = nodes.IndexOf(at);
                for (int q = nodes.Count - 1; q >= 0; q--)
                    if (q != ji && (q == ji - 1 || q == ji + 1 || q == ji - 2 || q == ji + 2) && q > 0 && q < nodes.Count - 1
                        && new Vector2(nodes[q].x - at.x, nodes[q].z - at.z).Length() < 3f) { nodes.RemoveAt(q); if (q < ji) ji--; }
                res.Add(new RampJunction { Rail = o, End = end, At = at });
            }
        }
        return res;
    }

    void BridgeRailJunctionsFollow(List<RampJunction> joins, List<IUndoable> ops)
    {
        foreach (var j in joins)
        {
            var pd = j.Rail; var pv = _pathVizes.FirstOrDefault(v => v.Data == pd); if (pv == null) continue;
            var n = CloneNodes(pd.nodes); int k0 = j.End == 0 ? 0 : n.Length - 1, dir = j.End == 0 ? 1 : -1;
            float dy = j.At.y - n[k0].y;
            if (Mathf.Abs(dy) < 0.02f) continue;
            int cnt = System.Math.Max(8, Mathf.CeilToInt(Mathf.Abs(dy) / (0.03f * 7.5f)));
            for (int s = 0; s < cnt; s++)
            {
                int k = k0 + dir * s; if (k < 0 || k >= n.Length) break;
                if (s > 0 && ((dir > 0 && k == n.Length - 1) || (dir < 0 && k == 0))) break;   // the branch's other end stays
                n[k].y += dy * (1f - Mathf.SmoothStep(0f, 1f, s / (float)cnt));
            }
            n[k0] = new VD(j.At.x, j.At.y, j.At.z);
            var op = new PathNodesOp(this, pv, "bridge: branch rides up the ramp", pd.nodes, n, pd.start, pd.end, pd.start, pd.end, -1, -1);
            op.DoRedo(); ops.Add(op);
            GD.Print($"[bridges] {pd.name}: its junction on the ramp moved {dy:+0.0;-0.0} m with the ramp");
        }
    }
}
