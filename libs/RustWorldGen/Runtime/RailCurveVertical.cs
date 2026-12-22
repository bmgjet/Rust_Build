using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace RustWorldGen
{
    /// <summary>
    /// track52: vertical kinks. The game's train is a rigid body between its two bogies (TrainCar.SetTheRestFromFrontWheelData:
    /// the car points from the rear wheel to the front wheel, both on the track; bogies only turn about the vertical). On a dip
    /// its overhanging ends sink below the track ahead / behind, on a crest its middle sinks towards the track: the underside meets
    /// the track bed below a vertical radius set by the cars (Main.RailTrackBedLimit measures it from the cars' meshes). Rails are kept
    /// above <see cref="MinVertical"/>: the height profile round a kink is eased (nodes within a window that grows up to a
    /// reach, like rail46's ramps), junction nodes, bridge decks and the ends of open rails stay.
    /// </summary>
    public static partial class RailCurve
    {
        public static string LastVLog = "";

        /// <summary>Vertical radius near nodes n0..n1 (others 1e9): the grades over 2 <see cref="Arm"/> m before and after each sample of the track.</summary>
        public static float[] NodeVertical(IList<SN.Vector3> p, bool closed, int n0, int n1, bool[] dip = null)
        {
            int n = p.Count; var res = new float[n];
            Array.Fill(res, 1e9f);
            if (n < 3) return res;
            n0 = Math.Max(0, n0); n1 = Math.Min(n - 1, n1);
            if (closed)
            {   // measured on a copy that runs on past the closing node
                int extra = Math.Min(n - 1, 8);
                var q = new List<SN.Vector3>(n + 2 * extra);
                for (int i = n - 1 - extra; i < n - 1; i++) q.Add(p[i]);
                for (int i = 0; i < n; i++) q.Add(p[i]);
                for (int i = 1; i <= extra; i++) q.Add(p[i]);
                var dq = new bool[q.Count];
                var rq = Vert(q, n0 + extra, n1 + extra, Tangents2(q, p, extra), StepSize(p), dq);
                for (int i = n0; i <= n1; i++) { res[i] = rq[i + extra]; if (dip != null) dip[i] = dq[i + extra]; }
                if (n0 == 0 || n1 == n - 1)
                {
                    bool d0 = rq[extra] / VLimit(dq[extra]) <= rq[extra + n - 1] / VLimit(dq[extra + n - 1]);
                    float m = d0 ? rq[extra] : rq[extra + n - 1]; bool dm = d0 ? dq[extra] : dq[extra + n - 1];
                    if (n0 == 0) { res[0] = m; if (dip != null) dip[0] = dm; }
                    if (n1 == n - 1) { res[n - 1] = m; if (dip != null) dip[n - 1] = dm; }
                }
                return res;
            }
            return Vert(p, n0, n1, null, -1f, dip);
        }

        /// <summary>Ratio of each node's vertical radius to the limit for its kind (dip / crest): under 1 = too sharp.</summary>
        public static float[] NodeVerticalRatio(IList<SN.Vector3> p, bool closed, int n0, int n1, out bool[] dip)
        {
            dip = new bool[p.Count];
            var r = NodeVertical(p, closed, n0, n1, dip);
            for (int i = 0; i < r.Length; i++) r[i] /= VLimit(dip[i]);
            return r;
        }

        /// <summary>The car the vertical limits are measured for: wheelbase and the longest overhang past a wheel (the locomotive).</summary>
        public static float CarWheelbase = 13.5f, CarOverhang = 3.8f;

        // the locomotive placed along the track (both bogies on it, its body the chord between them, TrainCar): on a dip the track
        // past its overhanging ends rises above the chord, on a crest the track under its middle rises above it. Each deviation is
        // given as the radius of the circle that would cause it (o (L + o) / 2d at the ends, L² / 8d in the middle), so a
        // circular dip / crest reads its own radius and a short kink reads what the car feels.
        static float[] Vert(IList<SN.Vector3> p, int n0, int n1, SN.Vector3[] t, float step, bool[] dip = null)
        {
            int n = p.Count; var res = new float[n];
            Array.Fill(res, 1e9f);
            float L = CarWheelbase, o = CarOverhang, reach = L * 0.5f + o + 0.5f;
            int lo = Math.Max(0, n0), hi = Math.Min(n - 1, n1); float d0 = 0f, d1 = 0f;
            while (lo > 0 && d0 < reach + 1f) { d0 += H(p[lo], p[lo - 1]); lo--; }
            while (hi < n - 1 && d1 < reach + 1f) { d1 += H(p[hi], p[hi + 1]); hi++; }
            var s = new List<SN.Vector3>(); var par = new List<float>();
            Samples(p, false, lo, hi - 1, s, par, t, step);
            if (s.Count < 3) return res;
            var arc = new float[s.Count];
            for (int i = 1; i < s.Count; i++) arc[i] = arc[i - 1] + H(s[i], s[i - 1]);
            float Y(int k, float d) => At(s, arc, k, d).Y;
            for (int k = 0; k < s.Count; k++)
            {
                if (arc[k] < reach || arc[k] > arc[^1] - reach) continue;
                int i = (int)MathF.Round(par[k]);
                if (i < n0 || i > n1) continue;
                float c = arc[k], yF = Y(k, c + L * 0.5f), yR = Y(k, c - L * 0.5f), m = (yF - yR) / L;
                float dMid = s[k].Y - (yF + yR) * 0.5f;
                float dEnd = MathF.Max(Y(k, c + L * 0.5f + o) - (yF + m * o), Y(k, c - L * 0.5f - o) - (yR - m * o));
                float rc = dMid > 1e-5f ? L * L / (8f * dMid) : 1e9f, rd = dEnd > 1e-5f ? o * (L + o) / (2f * dEnd) : 1e9f;
                bool dp = rd / VLimit(true) < rc / VLimit(false);
                float rv = dp ? rd : rc;
                if (rv / VLimit(dp) < res[i] / VLimit(dip != null && dip[i])) { res[i] = rv; if (dip != null) dip[i] = dp; }
            }
            return res;
        }

        /// <summary>
        /// At each dense sample: how far the locomotive's underside comes down towards the track there on this profile (the track
        /// above the car's chord under its middle on a crest, past its ends on a dip), m. 0 on a straight grade.
        /// </summary>
        public static float[] Sag(List<SN.Vector3> s)
        {
            var d = new float[s.Count];
            if (s.Count < 3) return d;
            var arc = new float[s.Count];
            for (int i = 1; i < s.Count; i++) arc[i] = arc[i - 1] + H(s[i], s[i - 1]);
            float L = CarWheelbase, o = CarOverhang, e = L * 0.5f + o;
            float Y(int k, float a) => At(s, arc, k, Math.Clamp(a, 0f, arc[^1])).Y;
            int Idx(int k, float a) { while (k > 0 && arc[k] > a) k--; while (k < s.Count - 1 && arc[k] < a) k++; return k; }
            for (int k = 0; k < s.Count; k++)
            {
                float c = arc[k];
                if (c < L * 0.5f || c > arc[^1] - L * 0.5f) continue;
                float yF = Y(k, c + L * 0.5f), yR = Y(k, c - L * 0.5f), m = (yF - yR) / L;
                d[k] = MathF.Max(d[k], s[k].Y - (yF + yR) * 0.5f);
                if (c + e <= arc[^1]) { int j = Idx(k, c + e); d[j] = MathF.Max(d[j], Y(k, c + e) - (yF + m * o)); }
                if (c - e >= 0f) { int j = Idx(k, c - e); d[j] = MathF.Max(d[j], Y(k, c - e) - (yR - m * o)); }
            }
            // a car's end / middle reaches a little either side of the exact point
            var r = (float[])d.Clone();
            for (int k = 0; k < s.Count; k++) for (int j = Math.Max(0, k - 4); j <= Math.Min(s.Count - 1, k + 4); j++) r[k] = MathF.Max(r[k], d[j]);
            return r;
        }

        /// <summary>Dense samples (≤ 0.5 m) of the track as the game builds it from the nodes.</summary>
        public static List<SN.Vector3> Dense(IList<SN.Vector3> p, bool closed, List<float> par = null)
        {
            var s = new List<SN.Vector3>(); par ??= new List<float>();
            if (p.Count >= 2) Samples(p, closed, 0, p.Count - 2, s, par);
            return s;
        }

        /// <summary>Horizontal radius at each dense sample (circle through the points ± <see cref="Arm"/> m along the track).</summary>
        public static float[] DenseRadius(List<SN.Vector3> s) => s.Count < 3 ? new float[s.Count] : SampleRadius(s, out _);

        /// <summary>
        /// Eases every dip / crest whose vertical radius is under <see cref="MinVertical"/> / <see cref="MinCrest"/>: the heights of the nodes within a window
        /// round the kink take passes of the game's ¼ ½ ¼ smoothing (faded towards the window ends) until the radius holds; the
        /// window grows up to <paramref name="reach"/> m each way. Nodes at the ends (<paramref name="lockHead"/> / <paramref name="lockTail"/>)
        /// and where <paramref name="lockedAt"/> says so keep their height. A closed track keeps its first node. Returns the kinks eased.
        /// </summary>
        public static int SmoothVertical(List<SN.Vector3> p, bool closed, int lockHead, int lockTail, Func<SN.Vector3, bool> lockedAt, float reach = 150f, Func<SN.Vector3, bool> focus = null)
        {
            var log = new List<string>(); int fixedN = 0, shift = 0;
            var skip = new HashSet<long>();
            if (p.Count < 5) { LastVLog = ""; return 0; }
            for (int iter = 0; iter < 48; iter++)
            {
                int n = p.Count;
                bool Lk(int i) => (!closed && (i < lockHead || i > n - 1 - lockTail)) || (lockedAt != null && lockedAt(p[i]));
                var vr = NodeVerticalRatio(p, closed, 0, n - 1, out var dips);
                int worst = -1; float wq = 1f;
                for (int i = 0; i < n; i++) if (vr[i] < wq && !skip.Contains(Key(p[i])) && (focus == null || focus(p[i]))) { wq = vr[i]; worst = i; }
                if (worst < 0) break;
                float wr = wq * VLimit(dips[worst]); string kind = dips[worst] ? "dip" : "crest";
                if (closed)
                {   // the kink to the middle of the list (turned back at the end)
                    int m = n - 1, sh = ((worst - m / 2) % m + m) % m;
                    if (sh != 0)
                    {
                        var q = new List<SN.Vector3>(n);
                        for (int i = 0; i < m; i++) q.Add(p[(i + sh) % m]);
                        q.Add(q[0]); p.Clear(); p.AddRange(q);
                        worst = ((worst - sh) % m + m) % m; shift = (shift + sh) % m;
                    }
                }
                var at = p[worst];
                string why = SmoothAt(p, closed, worst, Lk, reach, out float win);
                if (why == null) { fixedN++; log.Add($"{kind} R {wr:0} m at ({at.X:0}, {at.Y:0.0}, {at.Z:0}) eased over ±{win:0} m"); }
                else { skip.Add(Key(at)); log.Add($"{kind} R {wr:0} m at ({at.X:0}, {at.Y:0.0}, {at.Z:0}) left: {why}"); }
            }
            if (closed && shift != 0)
            {
                int m = p.Count - 1; var q = new List<SN.Vector3>(p.Count);
                for (int i = 0; i < m; i++) q.Add(p[((i - shift) % m + m) % m]);
                q.Add(q[0]); p.Clear(); p.AddRange(q);
            }
            LastVLog = string.Join("; ", log);
            return fixedN;
        }

        // the window round the kink (it stops at a fixed node, which then keeps its grade too) takes a cubic in distance along the
        // track that leaves both ends at the track's own grade there; the window grows until the car's radius holds
        static string SmoothAt(List<SN.Vector3> p, bool closed, int c, Func<int, bool> Lk, float reach, out float used)
        {
            used = 0f;
            int n = p.Count;
            var y0 = new float[n]; for (int i = 0; i < n; i++) y0[i] = p[i].Y;
            var s = new float[n]; for (int i = 1; i < n; i++) s[i] = s[i - 1] + H(p[i], p[i - 1]);
            bool lc = Lk(c), canA = true, canB = true;
            if (lc) { if (c + 1 < n && !Lk(c + 1)) canA = false; else if (c > 0 && !Lk(c - 1)) canB = false; else return "the kink is on fixed nodes (a bridge deck, a junction or the end of the track)"; }
            int pa = -1, pb = -1;
            for (float win = 10f; ; win = MathF.Min(reach, win * 1.4f))
            {
                int a = c, b = c;
                if (canA) while (a > 0 && s[c] - s[a] < win && (a == c || !Lk(a))) a--;
                if (canB) while (b < n - 1 && s[b] - s[c] < win && (b == c || !Lk(b))) b++;
                if (b - a >= 2 && (a != pa || b != pb))
                {
                    pa = a; pb = b;
                    float Gr(int i, int j) => (y0[j] - y0[i]) / MathF.Max(0.01f, s[j] - s[i]);
                    float ga = a > 0 ? Gr(a - 1, a) : Gr(a, a + 1), gb = b < n - 1 ? Gr(b, b + 1) : Gr(b - 1, b);
                    float S = s[b] - s[a];
                    for (int i = a + 1; i < b; i++)
                    {
                        float t = (s[i] - s[a]) / S, t2 = t * t, t3 = t2 * t;
                        var q = p[i]; q.Y = (2f * t3 - 3f * t2 + 1f) * y0[a] + (t3 - 2f * t2 + t) * S * ga + (-2f * t3 + 3f * t2) * y0[b] + (t3 - t2) * S * gb; p[i] = q;
                    }
                    var vr = NodeVerticalRatio(p, closed, a - 3, b + 3, out _);
                    float mr = 1e9f; for (int i = Math.Max(0, a - 3); i <= Math.Min(n - 1, b + 3); i++) mr = MathF.Min(mr, vr[i]);
                    if (mr >= 1f) { used = win; return null; }
                    for (int i = a + 1; i < b; i++) { var q = p[i]; q.Y = y0[i]; p[i] = q; }
                }
                if (win >= reach || (a == 0 && b == n - 1)) break;
            }
            return $"no smooth slope within {reach:0} m (a fixed node, a bridge deck or the end of the track)";
        }
    }
}
