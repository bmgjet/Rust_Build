using System;
using System.Collections.Generic;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>
    /// Rails that cross each other away from a junction. The game's junction lead-ins (RailJunction.TryAlignConnection) can
    /// swing a monument's two entrance rails across each other just before they join the main line; the Rail Terrain step
    /// then gives each rail its own height (4 m apart on a slope), the ground follows the last one, and the other rail
    /// floats while the rail bed under the lower one is cut. Inside the Rail Terrain step both rails are levelled to one
    /// height at the crossing (their mean), blended along each rail over enough nodes to stay under MaxGrade, before every
    /// terrain pass, so the crossing is at grade and the ground under it fits both.
    /// </summary>
    public static class RailCross
    {
        public static bool On = true;
        public static float MaxGrade = 0.03f, NodeSpacing = 7.5f;
        public static int MinNodes = 8;
        public static string LastLog = "";

        public sealed class Crossing { public PathList A, B; public int IA, IB; public float TA, TB; public Vector3 At; }

        /// <summary>Crossings in x / z (segment intersections), not at a rail's end (junction ends sit on the other rail).</summary>
        public static List<Crossing> Find(IList<PathList> rails)
        {
            var list = new List<Crossing>();
            if (!On || rails == null) return list;
            for (int a = 0; a < rails.Count; a++)
                for (int b = a + 1; b < rails.Count; b++)
                {
                    Vector3[] P = rails[a]?.Path?.Points, Q = rails[b]?.Path?.Points;
                    if (P == null || Q == null || P.Length < 2 || Q.Length < 2) continue;
                    for (int i = 0; i + 1 < P.Length; i++)
                        for (int j = 0; j + 1 < Q.Length; j++)
                        {
                            if (!Seg(P[i], P[i + 1], Q[j], Q[j + 1], out float t, out float u) || (t >= 1f && i + 2 < P.Length) || (u >= 1f && j + 2 < Q.Length)) continue;   // a crossing on a node counts once
                            Vector3 at = Vector3.Lerp(P[i], P[i + 1], t);
                            if (NearEnd(P, at) || NearEnd(Q, at)) continue;
                            list.Add(new Crossing { A = rails[a], B = rails[b], IA = i, IB = j, TA = t, TB = u, At = at });
                        }
                }
            return list;
        }

        /// <summary>Levels each crossing: both rails get the mean height there, blended over the nodes the grade needs.</summary>
        public static void Level(List<Crossing> crossings, IList<PathList> rails)
        {
            if (crossings == null || crossings.Count == 0) return;
            foreach (var c in crossings)
            {
                float ya = Y(c.A, c.IA, c.TA), yb = Y(c.B, c.IB, c.TB), m = (ya + yb) * 0.5f;
                Shift(c.A, c.IA + c.TA, m - ya, rails);
                Shift(c.B, c.IB + c.TB, m - yb, rails);
            }
            foreach (var r in rails) r?.Path?.RecalculateTangents();
        }

        public static string Note(List<Crossing> crossings)
        {
            if (crossings == null || crossings.Count == 0) return "";
            var parts = new List<string>();
            foreach (var c in crossings) parts.Add($"{c.A.Name} x {c.B.Name} at ({c.At.x:0}, {c.At.z:0})");
            return $"{crossings.Count} rail crossing(s) levelled: " + string.Join(", ", parts);
        }

        static float Y(PathList r, int i, float t) => Mathf.Lerp(r.Path.Points[i].y, r.Path.Points[i + 1].y, t);

        static int Nodes(float dy) => Math.Max(MinNodes, Mathf.CeilToInt(Mathf.Abs(dy) / (MaxGrade * NodeSpacing)));

        // the rail's nodes around `at` move by dy (faded out over Nodes(dy)); its own ends stay (monument / junction ends).
        // A moved node that another rail ends on (a junction) takes that rail's end along, faded out up that rail.
        static void Shift(PathList r, float at, float dy, IList<PathList> rails)
        {
            if (Mathf.Abs(dy) < 1e-3f) return;
            var pts = r.Path.Points;
            int n = Nodes(dy);
            for (int k = 0; k < pts.Length; k++)
            {
                float f = Mathf.Abs(k - at) / n;
                if (f >= 1f) continue;
                if ((k == 0 && !r.Path.Circular) || (k == pts.Length - 1 && !r.Path.Circular)) continue;
                float d = dy * (1f - Mathf.SmoothStep(0f, 1f, f));
                pts[k].y += d;
                foreach (var o in rails)
                {
                    var q = o?.Path?.Points;
                    if (o == r || q == null || q.Length < 2 || o.Path.Circular) continue;
                    var at2 = new Vector2(pts[k].x, pts[k].z);
                    if ((new Vector2(q[0].x, q[0].z) - at2).sqrMagnitude < 0.01f) Follow(q, 0, 1, d);
                    if ((new Vector2(q[^1].x, q[^1].z) - at2).sqrMagnitude < 0.01f) Follow(q, q.Length - 1, -1, d);
                }
            }
        }

        static void Follow(Vector3[] q, int end, int dir, float dy)
        {
            int n = Nodes(dy);
            for (int j = 0; j < n; j++)
            {
                int k = end + dir * j;
                if (k < 0 || k >= q.Length) break;
                q[k].y += dy * (1f - Mathf.SmoothStep(0f, 1f, j / (float)n));
            }
        }

        static bool NearEnd(Vector3[] p, Vector3 at)
        {
            if (Vector3.Distance(p[0], p[^1]) < 0.1f) return false;   // circular: no ends
            float d0 = new Vector2(p[0].x - at.x, p[0].z - at.z).magnitude, d1 = new Vector2(p[^1].x - at.x, p[^1].z - at.z).magnitude;
            return d0 < 1f || d1 < 1f;
        }

        static bool Seg(Vector3 a, Vector3 b, Vector3 c, Vector3 d, out float t, out float u)
        {
            t = u = 0f;
            float rx = b.x - a.x, rz = b.z - a.z, sx = d.x - c.x, sz = d.z - c.z, den = rx * sz - rz * sx;
            if (Mathf.Abs(den) < 1e-6f) return false;
            float qx = c.x - a.x, qz = c.z - a.z;
            t = (qx * sz - qz * sx) / den; u = (qx * rz - qz * rx) / den;
            return t >= 0f && t <= 1f && u >= 0f && u <= 1f;
        }
    }
}
