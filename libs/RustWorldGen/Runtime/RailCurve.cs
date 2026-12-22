using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace RustWorldGen
{
    /// <summary>
    /// rail51: the horizontal radius of a rail as the game's train follows it (GenerateRailMeshes.AddTrackSpline: the path
    /// nodes, PathInterpolator tangents, cubic Hermite with the path's StepSize) and a fix that replaces a too tight stretch
    /// with a smooth curve between two nodes further out, growing the stretch until the new curve and its joins are wide
    /// enough (a hairpin becomes a U across the neck of the loop). Shared by the rail generator steps and Train Test.
    /// The game's train is placed by TrainCar / CompleteTrain: a trailing car finds its place by walking back along the track
    /// from the car in front's front wheel in the direction its own body faces (TrainTrackSpline.IsForward); once the track
    /// there turns more than 90° away from that body the walk goes the wrong way and the train jams. Long cars also swing
    /// their ends far off the track on tight curves (into banks, rocks, poles).
    /// </summary>
    public static partial class RailCurve
    {
        /// <summary>Smallest horizontal radius a rail may have (m): the game's train with wagons jams below ~15 m (see TrainLimit), long cars swing ~1 m off the track at 25 m.</summary>
        public const float MinRadius = 25f;
        /// <summary>Radius is measured as the circle through points this far (m, along the track) before and after each point: a 10 m chord, about a bogie spacing.</summary>
        public const float Arm = 5f;
        /// <summary>
        /// A rail that ends on another one leaves it through the game's own junction shape (RailJunction: a switch and a
        /// lead-in that follows the main line 4–8 m to its side over the last 16 nodes, at most 20° of turn). Inside a bend of
        /// the main line that lead-in is up to 8 m tighter than the main line. The last <see cref="TurnoutNodes"/> nodes of an
        /// open rail may bend down to <see cref="TurnoutRadius"/>, still clear of the ~16 m where wagons jam.
        /// </summary>
        public const int TurnoutNodes = 16;
        public const float TurnoutRadius = 20f;
        /// <summary>
        /// Smallest vertical radius (m) at dips (track52): the locomotive's ends (2.9 / 3.8 m past its 13.5 m wheelbase, underside
        /// 0.66 m over the rail) touch the ground on a 48 m dip, and the game bakes the rail's mesh into the ground (up to 0.38 m over
        /// the rail): it touches on a ~103 m dip. Crests: its middle touches at ~69 m (<see cref="MinCrest"/>). Wagons need less.
        /// Measured as the car feels it (RailCurve52.Vert); the limits keep ~5 cm to spare.
        /// </summary>
        public const float MinVertical = 120f;
        public const float MinCrest = 80f;
        public static float VLimit(bool dip) => dip ? MinVertical : MinCrest;

        public static string LastLog = "";
        public static Action<string> Trace;

        // ------------------------------------------------------------------ the game's track spline
        static SN.Vector3[] Tangents(IList<SN.Vector3> p, bool closed)
        {
            int n = p.Count; var t = new SN.Vector3[n];
            for (int i = 0; i < n; i++)
            {
                int a = i - 1, b = i + 1;
                if (a < 0) a = closed ? n - 2 : 0;
                if (b > n - 1) b = closed ? 1 : n - 1;
                var d = p[b] - p[a]; float l = d.Length();
                t[i] = l > 1e-6f ? d / l : SN.Vector3.Zero;
            }
            return t;
        }

        static float StepSize(IList<SN.Vector3> p)
        {
            float len = 0f; for (int i = 0; i + 1 < p.Count; i++) len += SN.Vector3.Distance(p[i], p[i + 1]);
            return len / Math.Max(1, p.Count);
        }

        static SN.Vector3 Herm(SN.Vector3 a, SN.Vector3 b, SN.Vector3 ma, SN.Vector3 mb, float u)
        {
            float u2 = u * u, u3 = u2 * u;
            return (2f * u3 - 3f * u2 + 1f) * a + (u3 - 2f * u2 + u) * ma + (-2f * u3 + 3f * u2) * b + (u3 - u2) * mb;
        }

        /// <summary>Dense samples of the track over nodes lo..hi (segment indices), each with its node parameter (i + u).</summary>
        static void Samples(IList<SN.Vector3> p, bool closed, int lo, int hi, List<SN.Vector3> pts, List<float> par, SN.Vector3[] t = null, float step = -1f)
        {
            t ??= Tangents(p, closed); if (step < 0f) step = StepSize(p);
            lo = Math.Max(0, lo); hi = Math.Min(p.Count - 2, hi);
            for (int i = lo; i <= hi; i++)
            {
                float seg = SN.Vector3.Distance(p[i], p[i + 1]);
                int k = Math.Max(2, (int)MathF.Ceiling(seg / 0.5f));
                for (int j = 0; j < k; j++) { float u = j / (float)k; pts.Add(Herm(p[i], p[i + 1], t[i] * step, t[i + 1] * step, u)); par.Add(i + u); }
            }
            if (hi >= lo) { pts.Add(p[hi + 1]); par.Add(hi + 1); }
        }

        static float H(SN.Vector3 a, SN.Vector3 b) { float dx = a.X - b.X, dz = a.Z - b.Z; return MathF.Sqrt(dx * dx + dz * dz); }

        static float Circum(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
        {
            float ab = H(a, b), bc = H(b, c), ca = H(c, a);
            float cr = MathF.Abs((b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X));
            return cr < 1e-7f ? 1e9f : ab * bc * ca / (2f * cr);
        }

        /// <summary>Horizontal radius at every sample: circle through the points <see cref="Arm"/> m before / after along the track.</summary>
        static float[] SampleRadius(List<SN.Vector3> s, out float[] arc)
        {
            int n = s.Count; arc = new float[n]; var r = new float[n];
            for (int i = 1; i < n; i++) arc[i] = arc[i - 1] + H(s[i], s[i - 1]);
            int lo = 0, hi = 0;
            for (int i = 0; i < n; i++)
            {
                r[i] = 1e9f;
                if (arc[i] < Arm || arc[i] > arc[n - 1] - Arm) continue;
                while (lo < i && arc[lo + 1] <= arc[i] - Arm) lo++;
                if (hi < i) hi = i;
                while (hi < n - 1 && arc[hi] < arc[i] + Arm) hi++;
                r[i] = Circum(At(s, arc, lo, arc[i] - Arm), s[i], At(s, arc, hi - 1, arc[i] + Arm));
            }
            return r;
        }

        static SN.Vector3 At(List<SN.Vector3> s, float[] arc, int k, float d)
        {
            k = Math.Clamp(k, 0, s.Count - 2);
            while (k > 0 && arc[k] > d) k--;
            while (k < s.Count - 2 && arc[k + 1] < d) k++;
            float l = arc[k + 1] - arc[k];
            return l < 1e-6f ? s[k] : SN.Vector3.Lerp(s[k], s[k + 1], Math.Clamp((d - arc[k]) / l, 0f, 1f));
        }

        /// <summary>Smallest horizontal radius of the track near each node (the half segments either side of it).</summary>
        public static float[] NodeRadius(IList<SN.Vector3> p, bool closed) => NodeRadius(p, closed, 0, p.Count - 1, null, -1f);

        static float[] NodeRadius(IList<SN.Vector3> p, bool closed, int n0, int n1, SN.Vector3[] t, float step)
        {
            int n = p.Count; var res = new float[n];
            for (int i = 0; i < n; i++) res[i] = 1e9f;
            if (n < 3) return res;
            if (closed && n0 <= 0 && n1 >= n - 1)
            {
                // a closed track: measured on a copy that runs on past the closing node so the join is measured too
                int extra = Math.Min(n - 1, 8);
                var q = new List<SN.Vector3>(n + 2 * extra);
                for (int i = n - 1 - extra; i < n - 1; i++) q.Add(p[i]);
                for (int i = 0; i < n; i++) q.Add(p[i]);
                for (int i = 1; i <= extra; i++) q.Add(p[i]);
                var rq = NodeRadius(q, false, extra, extra + n - 1, Tangents2(q, p, extra), StepSize(p));
                for (int i = 0; i < n; i++) res[i] = rq[i + extra];
                res[0] = res[n - 1] = MathF.Min(res[0], res[n - 1]);
                return res;
            }
            var s = new List<SN.Vector3>(); var par = new List<float>();
            Samples(p, closed, n0 - 3, n1 + 2, s, par, t, step);
            var r = SampleRadius(s, out _);
            for (int k = 0; k < s.Count; k++)
            {
                int i = (int)MathF.Round(par[k]);
                if (i >= n0 && i <= n1 && i < n && r[k] < res[i]) res[i] = r[k];
            }
            return res;
        }

        // tangents of the unrolled copy of a closed track = the closed track's own tangents
        static SN.Vector3[] Tangents2(List<SN.Vector3> q, IList<SN.Vector3> p, int extra)
        {
            var tp = Tangents(p, true); int n = p.Count; var t = new SN.Vector3[q.Count];
            for (int i = 0; i < q.Count; i++) { int j = ((i - extra) % (n - 1) + (n - 1)) % (n - 1); t[i] = tp[j]; }
            return t;
        }

        /// <summary>Stretches tighter than <paramref name="minR"/>: first / last node, smallest radius and where.</summary>
        public static List<(int i0, int i1, float r, SN.Vector3 at)> Tight(IList<SN.Vector3> p, bool closed, float minR, bool turnouts = false)
        {
            var all = TightAll(p, closed, minR);
            if (!turnouts || closed) return all;
            all.RemoveAll(t => t.r >= TurnoutRadius && (t.i1 < TurnoutNodes || t.i0 > p.Count - 1 - TurnoutNodes));
            return all;
        }

        static List<(int i0, int i1, float r, SN.Vector3 at)> TightAll(IList<SN.Vector3> p, bool closed, float minR)
        {
            var list = new List<(int, int, float, SN.Vector3)>();
            if (p.Count < 3) return list;
            var r = NodeRadius(p, closed);
            int n = p.Count, k = 0;
            while (k < n)
            {
                if (r[k] >= minR) { k++; continue; }
                int s = k; float mr = r[k]; int mi = k;
                while (k + 1 < n && r[k + 1] < minR) { k++; if (r[k] < mr) { mr = r[k]; mi = k; } }
                list.Add((s, k, mr, p[mi]));
                k++;
            }
            if (closed && list.Count > 1 && list[0].Item1 == 0 && list[^1].Item2 == n - 1)
            {   // the stretch over the closing node counted once
                var a = list[0]; var b = list[^1];
                list[0] = (b.Item1, a.Item2, MathF.Min(a.Item3, b.Item3), a.Item3 <= b.Item3 ? a.Item4 : b.Item4);
                list.RemoveAt(list.Count - 1);
            }
            return list;
        }

        /// <summary>Vertical radius near each node (crest or dip) as the locomotive feels it (track52: RailCurve52.cs; was measured 2× too wide).</summary>
        public static float[] NodeVertical(IList<SN.Vector3> p, bool closed) => NodeVertical(p, closed, 0, p.Count - 1);

        // ------------------------------------------------------------------ the fix
        /// <summary>
        /// Widens every stretch tighter than <paramref name="minR"/>. A closed track (first node == last node) is turned
        /// so the stretch is away from its ends. <paramref name="lockHead"/> / <paramref name="lockTail"/> nodes at the ends and
        /// nodes where <paramref name="lockedAt"/> says so stay where they are (junction lead-ins, bridge decks). <paramref name="ok"/>: a new node may go there (land, inside the map,
        /// clear of other rails). <paramref name="ground"/>: height for a new node at (x, z), or null to blend the heights of
        /// the two ends. Returns the number of stretches widened; <see cref="LastLog"/> lists what happened.
        /// </summary>
        public static int Fix(List<SN.Vector3> p, bool closed, float minR, int lockHead, int lockTail, Func<SN.Vector3, bool> lockedAt, Func<SN.Vector3, bool> ok, Func<float, float, float> ground, int maxGrow = 40, Func<SN.Vector3, bool> focus = null)
        {
            var log = new List<string>(); int fixedN = 0;
            var skip = new HashSet<long>();
            Func<int, bool> locked = closed && lockedAt == null ? null : i => (!closed && (i < lockHead || i > p.Count - 1 - lockTail)) || (lockedAt != null && lockedAt(p[i]));
            for (int iter = 0; iter < 64 && p.Count >= 5; iter++)
            {
                var r = NodeRadius(p, closed);
                int worst = -1; float wr = minR;
                for (int i = 0; i < p.Count; i++)
                {
                    if (r[i] >= wr || skip.Contains(Key(p[i])) || (focus != null && !focus(p[i]))) continue;
                    if (!closed && (i == 0 || i == p.Count - 1)) continue;
                    if (locked != null && locked(i) && (i == 0 || locked(i - 1)) && (i == p.Count - 1 || locked(i + 1))) continue;   // inside a locked stretch: nothing can move
                    wr = r[i]; worst = i;
                }
                if (worst < 0) break;
                int shift = 0;
                if (closed)
                {   // turn the ring so the stretch is in the middle
                    int n = p.Count - 1; shift = ((worst - n / 2) % n + n) % n;
                    var q = new List<SN.Vector3>(p.Count);
                    for (int i = 0; i < n; i++) q.Add(p[(i + shift) % n]);
                    q.Add(q[0]);
                    p.Clear(); p.AddRange(q); worst = ((worst - shift) % n + n) % n;
                }
                var at = p[worst];
                string why = Widen(p, worst, minR, locked, ok, ground, maxGrow, out int a, out int b);
                if (why == null) { fixedN++; log.Add($"R {wr:0.0} m at ({at.X:0}, {at.Z:0}) widened over nodes {a}-{b}"); continue; }
                // no room for a curve: an out-and-back loop through this bend is cut off instead
                var c0 = at;
                if (CutLoops(p, closed, locked, log, q => { float dx = q.X - c0.X, dz = q.Z - c0.Z; return dx * dx + dz * dz < 40f * 40f && (focus == null || focus(q)); }) > 0) { fixedN++; continue; }
                skip.Add(Key(at)); log.Add($"R {wr:0.0} m at ({at.X:0}, {at.Z:0}) left: {why}");
            }
            LastLog = string.Join("; ", log);
            return fixedN;
        }

        /// <summary>
        /// Out-and-back loops: the track comes back within 12 m of itself after a long way round (the game's ring search
        /// leaves these where a ring node sits on a point of land: the ring runs out to it and back over the same cells).
        /// Only for a bend that can't be widened (the loop must pass near it): the loop is cut out and the two ends joined;
        /// the bend left at the join is widened by the radius pass.
        /// </summary>
        static int CutLoops(List<SN.Vector3> p, bool closed, Func<int, bool> locked, List<string> log, Func<SN.Vector3, bool> focus)
        {
            int cuts = 0;
            for (int pass = 0; pass < 8; pass++)
            {
                int n = closed ? p.Count - 1 : p.Count;
                if (n < 8) break;
                var s = new float[p.Count];
                for (int i = 1; i < p.Count; i++) s[i] = s[i - 1] + H(p[i], p[i - 1]);
                float L = s[^1];
                int bi = -1, bj = -1; bool bwd = false; float bex = 0f, bd = 0f;
                for (int i = 0; i < n; i++)
                    for (int j = i + 2; j < n; j++)
                    {
                        float d = H(p[i], p[j]);
                        if (d >= 12f) continue;
                        float f = s[j] - s[i], b = closed ? L - f : float.MaxValue, ex = MathF.Min(f, b);
                        if (ex < 3f * d + 40f || ex <= bex) continue;
                        if (closed && ex > L * 0.45f) continue;
                        bool back = closed && b < f;
                        if (locked != null) { bool lk = false; for (int k = back ? (j + 1) % n : i + 1; k != (back ? i : j) && !lk; k = (k + 1) % n) lk = locked(k); if (lk) continue; }
                        if (focus != null) { bool fc = false; for (int k = back ? j : i; k != (back ? i : j) && !fc; k = (k + 1) % n) fc = focus(p[k]); if (!fc) continue; }
                        bi = i; bj = j; bwd = back; bex = ex; bd = d;
                    }
                if (bi < 0) break;
                var at = p[bi];
                if (!bwd) p.RemoveRange(bi + 1, bj - bi - 1);
                else
                {   // the loop runs over the closing node: keep j … end, 0 … i
                    var q = new List<SN.Vector3>();
                    for (int k = bj; k < n; k++) q.Add(p[k]);
                    for (int k = 0; k <= bi; k++) q.Add(p[k]);
                    q.Add(q[0]);
                    p.Clear(); p.AddRange(q);
                }
                cuts++;
                log.Add($"loop of {bex:0} m out and back at ({at.X:0}, {at.Z:0}) cut ({bd:0} m across)");
            }
            return cuts;
        }

        static long Key(SN.Vector3 v) => ((long)MathF.Round(v.X * 2f) << 32) ^ (uint)(int)MathF.Round(v.Z * 2f);

        static float Spacing(IList<SN.Vector3> p, int a, int b)
        {
            float l = 0f; int n = 0;
            for (int i = Math.Max(0, a - 6); i < Math.Min(p.Count - 1, b + 6); i++) { l += SN.Vector3.Distance(p[i], p[i + 1]); n++; }
            return n > 0 ? Math.Clamp(l / n, 2f, 10f) : 7.5f;
        }

        static string Widen(List<SN.Vector3> p, int i, float minR, Func<int, bool> locked, Func<SN.Vector3, bool> ok, Func<float, float, float> ground, int maxGrow, out int a, out int b)
        {
            int n = p.Count;
            bool Lk(int k) => locked != null && locked(k);
            if (Lk(i)) i = i > 0 && !Lk(i - 1) ? i - 1 : i + 1;   // the bend at a fixed node is eased on its free side
            a = i - 1; b = i + 1;
            string why = "no room for a wider curve";
            float spacing = Spacing(p, a, b);
            for (int g = 0; g <= maxGrow * 2; g++)
            {
                bool canA = a > 1 && !Lk(a), canB = b < n - 2 && !Lk(b);
                if (g > 0)
                {
                    if (!canA && !canB) { why = "it runs into a fixed part of the track (a junction, a bridge deck or an end)"; break; }
                    // grow both sides; a side that cannot grow lets the other grow twice
                    if (canA) a--; else if (canB) b++;
                    if (canB) b++; else if (canA) a--;
                }
                if (a < 1 || b > n - 2) { why = "too near the end of the track"; break; }
                var best = Curve(p, a, b, minR, ok, ground, spacing, out float bestR);
                if (Trace != null) Trace($"  grow {g}: nodes {a}-{b} gap {H(p[a], p[b]):0} best R {bestR:0.0}");
                if (best != null)
                {
                    p.RemoveRange(a + 1, b - a - 1);
                    p.InsertRange(a + 1, best);
                    if (ground != null) SmoothY(p, a - 8, a + best.Count + 9, Lk);
                    b = a + best.Count + 1;
                    return null;
                }
            }
            return why;
        }

        /// <summary>The widest Hermite curve from node a to node b (tangents of the track just outside them), as new inner nodes, or null.</summary>
        static List<SN.Vector3> Curve(List<SN.Vector3> p, int a, int b, float minR, Func<SN.Vector3, bool> ok, Func<float, float, float> ground, float spacing, out float bestR)
        {
            bestR = 0f; List<SN.Vector3> best = null;
            SN.Vector3 A = p[a], B = p[b];
            var ta = Flat(p[a] - p[a - 1]); var tb = Flat(p[b + 1] - p[b]);
            float d = H(A, B);
            if (d < 1f || ta == SN.Vector3.Zero || tb == SN.Vector3.Zero) return null;
            var trial = new List<SN.Vector3>(p.Count + 64);
            foreach (float k in new[] { 0.3f, 0.45f, 0.6f, 0.75f, 0.9f, 1.05f, 1.25f, 1.5f, 1.8f, 2.1f, 2.5f })
            {
                float h = d * k;
                // dense curve, then nodes every ~spacing along it
                var dense = new List<SN.Vector3>(256); var arc = new List<float>(256);
                for (int j = 0; j <= 240; j++)
                {
                    var q = Herm(A, B, ta * h, tb * h, j / 240f);
                    dense.Add(q); arc.Add(j == 0 ? 0f : arc[^1] + H(q, dense[^2]));
                }
                float L = arc[^1];
                int m = Math.Max(2, (int)MathF.Round(L / spacing));
                var inner = new List<SN.Vector3>(m);
                bool good = true; int kk = 0;
                for (int j = 1; j < m && good; j++)
                {
                    float s = L * j / m;
                    while (kk < dense.Count - 2 && arc[kk + 1] < s) kk++;
                    float l = arc[kk + 1] - arc[kk];
                    var q = l < 1e-6f ? dense[kk] : SN.Vector3.Lerp(dense[kk], dense[kk + 1], (s - arc[kk]) / l);
                    q.Y = ground != null ? ground(q.X, q.Z) : A.Y + (B.Y - A.Y) * (s / L);
                    if (ok != null && !ok(q)) good = false;
                    inner.Add(q);
                }
                if (!good) continue;
                if (ok != null) for (int j = 0; j < dense.Count && good; j += 8) good = ok(dense[j]);
                if (!good) continue;
                trial.Clear();
                for (int j = 0; j <= a; j++) trial.Add(p[j]);
                trial.AddRange(inner);
                for (int j = b; j < p.Count; j++) trial.Add(p[j]);
                int e = a + inner.Count + 1;
                var r = NodeRadius(trial, false, Math.Max(1, a - 3), Math.Min(trial.Count - 2, e + 3), null, -1f);
                float mr = 1e9f; for (int j = Math.Max(1, a - 3); j <= Math.Min(trial.Count - 2, e + 3); j++) mr = MathF.Min(mr, r[j]);
                if (mr > bestR) { bestR = mr; best = inner; }
            }
            return bestR >= minR * 1.06f ? best : null;   // a little to spare: later steps (bridges, heights) nudge the nodes
        }

        static SN.Vector3 Flat(SN.Vector3 v) { v.Y = 0f; float l = v.Length(); return l > 1e-6f ? v / l : SN.Vector3.Zero; }

        /// <summary>The game's height smoothing (64 passes of ¼ ½ ¼) over nodes lo..hi, faded out over 4 nodes at both ends.</summary>
        static void SmoothY(List<SN.Vector3> p, int lo, int hi, Func<int, bool> locked)
        {
            lo = Math.Max(1, lo); hi = Math.Min(p.Count - 2, hi);
            if (hi <= lo) return;
            for (int it = 0; it < 64; it++)
                for (int i = lo; i <= hi; i++)
                {
                    if (locked != null && locked(i)) continue;
                    float w = Math.Clamp(Math.Min(i - lo + 1, hi - i + 1) / 4f, 0f, 1f); w = w * w * (3f - 2f * w);
                    var q = p[i]; float y = (p[i - 1].Y + 2f * q.Y + p[i + 1].Y) * 0.25f;
                    q.Y += (y - q.Y) * w; p[i] = q;
                }
        }
    }
}
