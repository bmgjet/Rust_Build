using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using SN = System.Numerics;

namespace RustWorldGen
{
    /// <summary>
    /// rail51: the rail generator steps widen bends tighter than "rail.curve.minradius" (RailCurve) before the terrain, topology
    /// and meshes follow the rails. The ring's spikes (the game's ring search joins its legs at the tip, so a ring node on a
    /// peninsula leaves an out-and-back loop that the smoothing only rounds to a 7–10 m hairpin) become a U across the neck.
    /// Junction lead-ins (16 nodes) and monument lead-outs stay where they are.
    /// </summary>
    public static class RailCurveGen
    {
        public static readonly List<string> Log = new();
        public static bool StraightenOn = true;   // verifier switch

        public static void Apply(PathList rail, string step, int lockHead, int lockTail, Func<Vector3, bool> ok, float extra = 0f)
        {
            float minR = Tune.F("rail.curve.minradius");
            if (minR <= 0f) return;
            minR += extra;
            if (rail?.Path?.Points == null || rail.Path.Points.Length < 5) return;
            var pts = rail.Path.Points;
            bool closed = rail.Path.Circular;
            var l = pts.Select(v => new SN.Vector3(v.x, v.y, v.z)).ToList();
            float half = World.Size * 0.5f - 20f;
            var straight = Straighten(l, closed, lockHead, lockTail, minR, half, out string slog);
            var before = RailCurve.Tight(l, closed, minR);
            if (before.Count == 0 && straight.Count == 0) return;
            int n = before.Count == 0 ? 0 : RailCurve.Fix(l, closed, minR, lockHead, lockTail, q => straight.Contains(Key(q)),
                q => Mathf.Abs(q.X) < half && Mathf.Abs(q.Z) < half && (ok == null || ok(new Vector3(q.X, q.Y, q.Z))),
                (x, z) => Mathf.Max(TerrainMeta.HeightMap.GetHeight(new Vector3(x, 0f, z)), 1f));
            string log1 = before.Count == 0 ? "" : RailCurve.LastLog;
            if (before.Count > 0 && RailCurve.Tight(l, closed, minR).Count > 0)
            {   // no room on easy ground: steep ground and coast margins allowed too (the rail terrain step cuts / fills them), never sea, lakes or monuments
                n += RailCurve.Fix(l, closed, minR, lockHead, lockTail, q => straight.Contains(Key(q)), q => Mathf.Abs(q.X) < half && Mathf.Abs(q.Z) < half && Open(q),
                    (x, z) => Mathf.Max(TerrainMeta.HeightMap.GetHeight(new Vector3(x, 0f, z)), 1f));
                log1 += " | 2nd pass on steep ground: " + RailCurve.LastLog;
            }
            RailCurve.LastLog = log1;
            string msg = $"[rail51] {step} {rail.Name}: {slog}{before.Count} bend(s) under {minR:0} m, {n} widened — {RailCurve.LastLog}";
            Debug.Log(msg);
            lock (Log) Log.Add(msg);
            if (n == 0 && straight.Count == 0) return;
            var np = l.Select(q => new Vector3(q.X, q.Y, q.Z)).ToArray();
            if (closed) np[^1] = np[0];
            rail.Path = new PathInterpolator(np);
            rail.Path.RecalculateTangents();
        }

        static long Key(SN.Vector3 v) => ((long)MathF.Round(v.X * 4f) << 32) ^ (uint)(int)MathF.Round(v.Z * 4f);

        /// <summary>
        /// Where the rail crosses a river it runs straight from bank to bank and on (river width + 70 m each side), so the
        /// Bridges step's straight deck meets it without a kink; the bends at both ends of the straight are widened by the
        /// radius pass (heights blend between the two ends, as smoothed). Not done where the rail curves more than 15 m off that straight line or crosses at a shallow angle.
        /// Returns the keys of the nodes on the straights (they stay put).
        /// </summary>
        static HashSet<long> Straighten(List<SN.Vector3> l, bool closed, int lockHead, int lockTail, float minR, float half, out string log)
        {
            var keys = new HashSet<long>(); var seen = new HashSet<long>(); log = "";
            var rivers = TerrainMeta.Path?.Rivers;
            if (!StraightenOn || rivers == null || rivers.Count == 0 || l.Count < 8) return keys;
            int done = 0, skipped = 0;
            foreach (var rv in rivers)
            {
                var rp = rv?.Path?.Points; if (rp == null || rp.Length < 2) continue;
                for (int pass = 0; pass < 8; pass++)
                {
                    // first crossing not yet straightened
                    int hit = -1; float ht = 0f, sinA = 0f, rw = rv.Width;
                    for (int i = 0; i + 1 < l.Count && hit < 0; i++)
                        for (int j = 0; j + 1 < rp.Length; j++)
                        {
                            if (!Cross(l[i], l[i + 1], rp[j], rp[j + 1], out float t)) continue;
                            if (keys.Contains(Key(l[i])) || keys.Contains(Key(l[i + 1])) || seen.Contains(Key(l[i]))) continue;
                            var a = SN.Vector2.Normalize(new SN.Vector2(l[i + 1].X - l[i].X, l[i + 1].Z - l[i].Z)); var b = new Vector2(rp[j + 1].x - rp[j].x, rp[j + 1].z - rp[j].z).normalized;
                            hit = i; ht = t; sinA = MathF.Abs(a.X * b.y - a.Y * b.x); break;
                        }
                    if (hit < 0) break;
                    var arc = new float[l.Count];
                    for (int i = 1; i < l.Count; i++) arc[i] = arc[i - 1] + SN.Vector3.Distance(l[i], l[i - 1]);
                    float sc = arc[hit] + (arc[hit + 1] - arc[hit]) * ht, reach = (rw + 70f) / MathF.Max(sinA, 0.3f);
                    int i0 = hit, i1 = hit + 1;
                    while (i0 > 0 && arc[i0] > sc - reach) i0--;
                    while (i1 < l.Count - 1 && arc[i1] < sc + reach) i1++;
                    bool bad = sinA < 0.3f || i0 < Math.Max(1, lockHead) || i1 > l.Count - 1 - Math.Max(1, lockTail) || i1 - i0 < 2;
                    float off = 0f;
                    if (!bad)
                    {
                        var A = l[i0]; var B = l[i1]; var d = new SN.Vector2(B.X - A.X, B.Z - A.Z); float dl = d.Length(); d /= MathF.Max(dl, 1e-4f);
                        for (int i = i0 + 1; i < i1; i++) off = MathF.Max(off, MathF.Abs((l[i].X - A.X) * d.Y - (l[i].Z - A.Z) * d.X));
                        bad = off > 15f || dl < 10f;
                        if (!bad)
                        {
                            int m = Math.Max(2, (int)MathF.Round(dl / 7.5f));
                            var inner = new List<SN.Vector3>();
                            for (int k = 1; k < m; k++)
                            {
                                float f = k / (float)m; var q = SN.Vector3.Lerp(A, B, f);
                                if (MathF.Abs(q.X) > half || MathF.Abs(q.Z) > half) { bad = true; break; }
                                inner.Add(q);
                            }
                            if (!bad)
                            {
                                l.RemoveRange(i0 + 1, i1 - i0 - 1); l.InsertRange(i0 + 1, inner);
                                keys.Add(Key(A)); keys.Add(Key(B)); foreach (var q in inner) keys.Add(Key(q));
                                if (closed) l[^1] = l[0];
                                done++;
                                continue;
                            }
                        }
                    }
                    // leave this crossing as it is (not found again)
                    seen.Add(Key(l[hit]));
                    skipped++;
                }
            }
            if (done + skipped > 0) log = $"{done} river crossing(s) straightened{(skipped > 0 ? $", {skipped} left (bend / angle)" : "")}; ";
            return keys;
        }

        static bool Cross(SN.Vector3 a, SN.Vector3 b, Vector3 c, Vector3 d, out float t)
        {
            t = 0f;
            float rx = b.X - a.X, rz = b.Z - a.Z, sx = d.x - c.x, sz = d.z - c.z, den = rx * sz - rz * sx;
            if (MathF.Abs(den) < 1e-6f) return false;
            float qx = c.x - a.X, qz = c.z - a.Z;
            t = (qx * sz - qz * sx) / den; float u = (qx * rz - qz * rx) / den;
            return t >= 0f && t <= 1f && u >= 0f && u <= 1f;
        }

        static bool Open(SN.Vector3 q)
        {
            if (TerrainMeta.HeightMap.GetHeight(new Vector3(q.X, 0f, q.Z)) < 1.5f) return false;
            int t = TerrainMeta.TopologyMap.GetTopology(TerrainMeta.NormalizeX(q.X), TerrainMeta.NormalizeZ(q.Z), 5f);
            return (t & (128 | 1024 | 16384 | 65536)) == 0;   // ocean, monument, river, lake
        }

        /// <summary>Costmap test for new rail nodes: walkable cells only.</summary>
        public static Func<Vector3, bool> Walkable(PathFinder pf, int res) => v => pf.IsWalkable(PathFinder.GetPoint(v, res));

        /// <summary>New nodes keep this far from other rails (m).</summary>
        public static Func<Vector3, bool> Clear(IEnumerable<PathList> others, float dist)
        {
            var pts = others.Where(o => o?.Path?.Points != null).SelectMany(o => o.Path.Points).ToArray();
            float d2 = dist * dist;
            return v => { foreach (var q in pts) { float dx = q.x - v.x, dz = q.z - v.z; if (dx * dx + dz * dz < d2) return false; } return true; };
        }
    }
}
