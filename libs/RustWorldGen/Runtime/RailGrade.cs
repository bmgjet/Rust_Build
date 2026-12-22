using System;
using System.Collections.Generic;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>
    /// rail57: the steepest grade a rail may climb. The game's Rail Terrain step lays the track on the smoothed ground with no
    /// limit, so on steep terrain (a real-world height map, mountains) rails climbed 30–47 % and trains stuck at the foot of
    /// the climb (the cars' undersides hit the dip). Inside the Rail Terrain step, after each smoothing pass, every rail's
    /// profile is brought under <c>rail.maxgrade</c>: where two neighbouring nodes climb more than the grade allows, both move
    /// towards each other (sweeps both ways until it holds), so hills are cut and dips filled about evenly; the ground then
    /// follows the rail as usual (cuttings and embankments). Ends on another rail take its height (junctions), other ends
    /// (monuments, dead ends) stay; a rail whose fixed ends are further apart in height than the grade allows over its length
    /// gets the grade it needs. Main lines first, so branches meet the main line's new height.
    /// </summary>
    public static class RailGrade
    {
        public static bool On = true;
        public static string LastLog = "";

        public static void Limit(IList<PathList> rails)
        {
            LastLog = "";
            float g = Tune.F("rail.maxgrade") / 100f;
            if (!On || !Tune.B("rail.grade.on") || rails == null || g <= 0f || g >= 0.6f) return;   // gen58: a mode, off = the game's rails following the land
            var log = new List<string>(); int moved = 0; float most = 0f;
            foreach (var r in rails)
            {
                var p = r?.Path?.Points; if (p == null || p.Length < 3) continue;
                bool circ = r.Path.Circular; int n = p.Length;
                bool lock0 = false, lock1 = false;
                if (!circ)
                {
                    lock0 = true; lock1 = true;   // monument / junction / dead ends keep their height (junction ends: the other rail's)
                    Snap(rails, r, 0); Snap(rails, r, n - 1);
                }
                var ds = new float[n];
                float L = 0f;
                for (int i = 1; i < n; i++) { ds[i] = Mathf.Max(0.01f, new Vector2(p[i].x - p[i - 1].x, p[i].z - p[i - 1].z).magnitude); L += ds[i]; }
                float ge = g;
                if (!circ) { float need = Mathf.Abs(p[n - 1].y - p[0].y) / Mathf.Max(1f, L); if (need > g) ge = need * 1.02f; }
                var y = new float[n]; for (int i = 0; i < n; i++) y[i] = p[i].y;
                var y0 = (float[])y.Clone();
                int segs = circ ? n - 1 : n - 1;   // closed: the last node is the first one again
                for (int sweep = 0; sweep < 4000; sweep++)
                {
                    float worst = 0f;
                    bool fwd = (sweep & 1) == 0;
                    for (int s = 0; s < segs; s++)
                    {
                        int k = fwd ? s + 1 : segs - s;   // segment (k-1, k)
                        int a = k - 1, b = k;
                        float lim = ge * ds[b], d = y[b] - y[a], ex = Mathf.Abs(d) - lim;
                        if (ex <= 1e-3f) continue;
                        worst = Mathf.Max(worst, ex);
                        bool la = !circ && a == 0 && lock0, lb = !circ && b == n - 1 && lock1;
                        float sg = Mathf.Sign(d);
                        if (la && lb) continue;
                        if (la) y[b] -= sg * ex;
                        else if (lb) y[a] += sg * ex;
                        else { y[b] -= sg * ex * 0.5f; y[a] += sg * ex * 0.5f; }
                        if (circ && b == n - 1) y[0] = y[b];
                        if (circ && a == 0) y[n - 1] = y[0];
                    }
                    if (worst <= 1e-3f) break;
                }
                int c = 0; float m = 0f;
                for (int i = 0; i < n; i++)
                {
                    float dv = Mathf.Abs(y[i] - y0[i]);
                    if (dv > 0.05f) c++;
                    m = Mathf.Max(m, dv);
                    p[i].y = y[i];
                }
                if (c > 0) { moved++; most = Mathf.Max(most, m); log.Add($"{r.Name} {c} nodes up to {m:0.0} m{(ge > g + 1e-4f ? $" (its ends need {ge * 100:0} %)" : "")}"); }
            }
            if (moved > 0) LastLog = $"{moved} rail(s) kept under {g * 100:0.#} % (cuttings / embankments): " + string.Join(", ", log);
        }

        static void Snap(IList<PathList> rails, PathList self, int k)
        {
            var e = self.Path.Points[k];
            foreach (var o in rails)
            {
                if (o == self || o?.Path?.Points == null) continue;
                var q = o.Path.Points;
                for (int i = 0; i < q.Length; i++)
                    if (Mathf.Abs(q[i].x - e.x) < 0.1f && Mathf.Abs(q[i].z - e.z) < 0.1f) { self.Path.Points[k].y = q[i].y; return; }
            }
        }
    }
}
