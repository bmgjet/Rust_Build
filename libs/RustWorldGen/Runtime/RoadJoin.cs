using System.Collections.Generic;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>
    /// paths51: a side road / trail that starts or ends on another road ends exactly on that road's centre line. The game's
    /// road layout joins a new road at a 7.5 m path-finder cell next to every 8th node of a road, and both roads are then
    /// smoothed on their own, so the join end can be up to ~12 m off the other road (beside it, a square end on the grass).
    /// Each open end (no monument there) within reach of another road is moved onto the nearest point of its centre line;
    /// the last stretch of the road follows smoothly (offset faded out over 3× the gap, 15–45 m).
    /// </summary>
    public static class RoadJoin
    {
        public const float Reach = 20f;

        /// <summary>Nearest point (x/z) on a road polyline other than <paramref name="self"/> within <paramref name="reach"/>.</summary>
        public static bool Nearest(IEnumerable<PathList> roads, PathList self, Vector3 p, float reach, out Vector3 at, out PathList who)
        {
            at = p; who = null; float best = reach * reach;
            foreach (var r in roads)
            {
                if (r == null || r == self || r.Path?.Points == null) continue;
                var pts = r.Path.Points;
                for (int i = 0; i + 1 < pts.Length; i++)
                {
                    Vector3 a = pts[i], b = pts[i + 1];
                    float dx = b.x - a.x, dz = b.z - a.z, l2 = dx * dx + dz * dz;
                    float t = l2 > 1e-6f ? Mathf.Clamp01(((p.x - a.x) * dx + (p.z - a.z) * dz) / l2) : 0f;
                    float qx = a.x + dx * t, qz = a.z + dz * t, d2 = (qx - p.x) * (qx - p.x) + (qz - p.z) * (qz - p.z);
                    if (d2 < best) { best = d2; at = new Vector3(qx, a.y + (b.y - a.y) * t, qz); who = r; }
                }
            }
            return who != null;
        }

        /// <summary>Moves the open ends of <paramref name="roads"/> onto the road they meet (others = every road on the map). Returns the number moved.</summary>
        public static int Snap(List<PathList> roads, List<PathList> others)
        {
            if (!Tune.B("road.layout.join")) return 0;
            int n = 0;
            for (int pass = 0; pass < 2; pass++)
                foreach (var r in roads)
                {
                    var pts = r?.Path?.Points;
                    if (pts == null || pts.Length < 2 || (pts[0] - pts[^1]).sqrMagnitude < 0.01f) continue;
                    for (int e = 0; e < 2; e++)
                    {
                        if (e == 0 ? r.Start : r.End) continue;   // a monument entrance
                        int i0 = e == 0 ? 0 : pts.Length - 1, dir = e == 0 ? 1 : -1;
                        if (!Nearest(others, r, pts[i0], Reach, out var at, out var who)) continue;
                        var wp = who.Path.Points;   // at the other road's own open end: two pieces of one road, not a junction
                        if ((wp[0] - wp[^1]).sqrMagnitude > 0.01f && (!who.Start && Vector2.Distance(new Vector2(at.x, at.z), new Vector2(wp[0].x, wp[0].z)) < 1f || !who.End && Vector2.Distance(new Vector2(at.x, at.z), new Vector2(wp[^1].x, wp[^1].z)) < 1f)) continue;
                        Vector3 off = new Vector3(at.x - pts[i0].x, 0f, at.z - pts[i0].z);
                        float gap = off.magnitude;
                        if (gap < 0.02f) continue;
                        float total = 0f; for (int i = 0; i + 1 < pts.Length; i++) total += Vector2.Distance(new Vector2(pts[i].x, pts[i].z), new Vector2(pts[i + 1].x, pts[i + 1].z));
                        float len = Mathf.Min(Mathf.Clamp(gap * 3f, 15f, 45f), Mathf.Max(1f, total * 0.5f)), s = 0f;   // road54: the ease never reaches the road's other end
                        for (int i = i0; i >= 0 && i < pts.Length; i += dir)
                        {
                            if (i != i0) s += Vector2.Distance(new Vector2(pts[i].x, pts[i].z), new Vector2(pts[i - dir].x, pts[i - dir].z));
                            if (s >= len) break;
                            float w = 1f - s / len; w = w * w * (3f - 2f * w);
                            pts[i] += off * w;
                        }
                        pts[i0] = new Vector3(at.x, pts[i0].y, at.z);
                        n++;
                    }
                    r.Path.RecalculateTangents();
                }
            return n;
        }
    }
}
