using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using SN = System.Numerics;

namespace RustWorldGen
{
    /// <summary>
    /// track52: the ground in the train's way. The Rail Terrain step cuts / fills a 3 m flat each side of the rail, but
    ///   • on bends the long cars swing their ends out (and their middle in) past that flat, into the bank of a cutting;
    ///   • steps after it reshape ground over the rail (rocks and cliffs placed by the generator, monuments, roads, the edge
    ///     fade, the editor's own generators) and nothing put the rail bed back.
    /// The train's footprint (widest car + Train Test's clearance + the swing on the bend) is walked along the final track
    /// as the game builds it; wherever the ground there (bilinear, like the game's terrain collider) stands above the rail bed
    /// the texels round it are lowered onto the rail, with a 45° bank beyond. Right after the Rail Terrain step over the whole
    /// rail (with the rail profile eased where it is too sharp, RailCurve.SmoothVertical), after every later generator step
    /// only where that step raised the ground (the rail bed is protected like a monument), and once more by the editor at the
    /// end of New Procedural Map / Rerun / Set Up the Terrain over ground changed since the rail was laid and rails that moved.
    /// </summary>
    public static class RailBed
    {
        public static float Half = 1.8f;     // the widest car's half width (Main sets it from the cars' meshes)
        public static float Margin = 0.3f;   // Train Test's clearance
        public static float SwingK = 40f;    // a car's ends / middle swing about SwingK / R metres off the track on a bend of radius R
        public static float Tol = 0.6f;      // ground may stand this far above the rail inside the footprint: the game bakes the rail mesh (ballast, up to ~0.5 m) into the ground, the cars' undersides are 0.66 m up
        public static float BankSlope = 1f, BankMax = 16f;
        // gen58: under the track (sleepers ±TrackHalf) ground more than TrackTol over the rail line pokes up through it; it is cut to TrackBed, about where the
        // game bakes the ballast (0.1–0.3 m over the line on clean track, so that is left alone)
        public static float TrackHalf = 1.6f, TrackTol = 0.45f, TrackBed = 0.25f;
        public static bool On = true, Protect = true, VerticalOn = true, KeepOthers = true;
        public static int LastKept;   // texels where another rail's bed / bank stopped the lowering (last Clear)
        public static readonly List<string> Log = new();

        public sealed class Grid { public short[] H; public int Res; public float Size; public Func<float, float, bool> Hole; }
        public sealed class Rail { public SN.Vector3[] P; public bool Closed; public string Name; public bool Start, End; public float HalfWidth; }   // HalfWidth > 0: a road (Fill), its own width
        public sealed class Result
        {
            public int Samples, Over, Texels; public float Worst, Lowered; public SN.Vector3 WorstAt;
            public readonly List<SN.Vector3> At = new(); public readonly Dictionary<int, short> New = new();
            public override string ToString() => $"{Over} of {Samples} track samples with ground in the way (worst {Worst:0.00} m{(Over > 0 ? $" at ({WorstAt.X:0}, {WorstAt.Z:0})" : "")}), {Texels} texels lowered (up to {Lowered:0.0} m)";
        }

        public static float Hf(short s) => -500f + s * (1000f / 32766f);
        public static short Hs(float h) => (short)Math.Clamp(MathF.Floor((h + 500f) / 1000f * 32766f), short.MinValue, short.MaxValue);   // never above h

        static float Bil(Grid g, float x, float z, int[] cs)
        {
            int res = g.Res; float mps = g.Size / (res - 1), half = g.Size * 0.5f;
            float fj = Math.Clamp((x + half) / mps, 0f, res - 1.001f), fi = Math.Clamp((z + half) / mps, 0f, res - 1.001f);
            int j = (int)fj, i = (int)fi; float u = fj - j, v = fi - i;
            int c = i * res + j;
            cs[0] = c; cs[1] = c + 1; cs[2] = c + res; cs[3] = c + res + 1;
            var h = g.H;
            float a = Hf(h[c]) + (Hf(h[c + 1]) - Hf(h[c])) * u, b = Hf(h[c + res]) + (Hf(h[c + res + 1]) - Hf(h[c + res])) * u;
            return a + (b - a) * v;
        }

        /// <summary>Ground in the train's footprint lowered onto the rail (see the class). <paramref name="allow"/>(texel): may it change.</summary>
        public static Result Clear(Grid g, IList<Rail> rails, Func<int, bool> allow, bool apply)
        {
            var r = new Result();
            int res = g.Res; float mps = g.Size / (res - 1), half = g.Size * 0.5f;
            var h = g.H; var cs = new int[4];
            var need = new Dictionary<int, float>(); var own = new Dictionary<int, int>(); var ownK = new Dictionary<int, int>(); HashSet<int> core = null; var near = new Dictionary<int, float>();   // final56: which rail asked for each texel, from how near
            var trackNeed = new Dictionary<int, float>();   // gen59: texels under a rail's sleepers (no other rail's bank keeps a bump there)
            for (int ri = 0; ri < rails.Count; ri++)
            {
                var rl = rails[ri];
                if (rl?.P == null || rl.P.Length < 2) continue;
                var s = RailCurve.Dense(rl.P, rl.Closed); var rad = RailCurve.DenseRadius(s); var sag = RailCurve.Sag(s);
                for (int k = 0; k < s.Count; k++)
                {
                    var P = s[k]; var A = s[Math.Max(0, k - 1)]; var B = s[Math.Min(s.Count - 1, k + 1)];
                    float tx = B.X - A.X, tz = B.Z - A.Z, tl = MathF.Sqrt(tx * tx + tz * tz);
                    if (tl < 1e-5f) continue;
                    tx /= tl; tz /= tl;
                    float W = rl.HalfWidth > 0f ? rl.HalfWidth : Half + Margin + MathF.Min(3f, SwingK / MathF.Max(rad[k], 1f));   // gen63: a road, its own width
                    r.Samples++;
                    bool over = false;
                    int no = (int)MathF.Ceiling(W / 0.5f);
                    for (int io = -no; io <= no; io++)
                    {
                        float o = Math.Clamp(io * 0.5f, -W, W);
                        float x = P.X - tz * o, z = P.Z + tx * o;
                        if (MathF.Abs(x) >= half - 0.01f || MathF.Abs(z) >= half - 0.01f) continue;
                        if (g.Hole != null && g.Hole(x, z)) continue;
                        float gh = Bil(g, x, z, cs);
                        float tol = Tol - MathF.Max(0f, sag[k]);   // on a dip / crest the cars' undersides come closer
                        float bed = 0f;
                        if (rl.HalfWidth <= 0f && MathF.Abs(o) <= TrackHalf && TrackTol < tol) { tol = TrackTol; bed = TrackBed; }   // gen58: under the sleepers no bump through the track
                        float ex = gh - P.Y - tol;
                        if (ex <= 0f) continue;
                        over = true;
                        if (ex > r.Worst) { r.Worst = ex; r.WorstAt = new SN.Vector3(x, gh, z); }
                        foreach (int c in cs)
                        {   // final56: the nearest track sample sets the texel (min over samples cut steep track 1.2 m under its rail)
                            if (Hf(h[c]) <= P.Y + bed || (allow != null && !allow(c))) continue;
                            float qx = -half + (c % res) * mps - P.X, qz = -half + (c / res) * mps - P.Z, dd = qx * qx + qz * qz;
                            if (need.ContainsKey(c) && near.TryGetValue(c, out float nd) && nd <= dd) continue;
                            need[c] = P.Y + bed; own[c] = ri; ownK[c] = k; near[c] = dd;
                            if (bed > 0f) trackNeed[c] = P.Y + bed; else trackNeed.Remove(c);
                        }
                    }
                    if (over) { r.Over++; if (r.At.Count < 400) r.At.Add(P); }
                }
            }
            if (need.Count > 0)
            {   // the bank: nothing beyond stands more than BankSlope × the distance above a lowered texel
                int rb = (int)MathF.Ceiling(BankMax / mps);
                var cone = new Dictionary<int, float>(need); core = new HashSet<int>(need.Keys);
                foreach (var (c, hl) in need)
                {
                    int ci = c / res, cj = c % res;
                    for (int di = -rb; di <= rb; di++)
                        for (int dj = -rb; dj <= rb; dj++)
                        {
                            int ii = ci + di, jj = cj + dj;
                            if (ii < 0 || jj < 0 || ii >= res || jj >= res) continue;
                            float d = MathF.Sqrt(di * di + dj * dj) * mps;
                            if (d > BankMax || d < 1e-3f) continue;
                            int t = ii * res + jj; float lim = hl + d * BankSlope;
                            if (Hf(h[t]) <= lim || (allow != null && !allow(t))) continue;
                            if (g.Hole != null && g.Hole(-half + jj * mps, -half + ii * mps)) continue;
                            if (!cone.TryGetValue(t, out float v) || lim < v) { cone[t] = lim; own[t] = own[c]; ownK[t] = ownK[c]; }
                        }
                }
                need = cone;
            }
            LastKept = KeepOthers && need.Count > 0 ? Bound(g, rails, need, own, ownK, true, core) : 0;
            foreach (var (c, v) in trackNeed) if (need.TryGetValue(c, out float nv) && nv > v) need[c] = v;   // gen59: two rails side by side up a 40 % climb: the track beats the other rail's bank
            foreach (var (c, v) in need)
            {
                short ns = Hs(v);
                if (ns >= h[c]) continue;
                r.New[c] = ns; r.Texels++; r.Lowered = MathF.Max(r.Lowered, Hf(h[c]) - Hf(ns));
                if (apply) h[c] = ns;
            }
            return r;
        }

        // rail56: nothing is lowered under another rail's bed, nor into the 45° bank that holds it up. A branch laid 4–9 m beside
        // a main line climbing a hill and 8 m under it cut its own bank into the main line's ground: the main line flew 10 m up.
        // Raises the lowered heights in need to that floor; returns the texels changed. Each rail's own floor (its height less
        // 0.15 m under its footprint) is below what its own clearance asks, so only another rail's bed / bank stops a cut.
        // final56: the bound every rail puts on the texels in vals: floor (a cut never goes under a rail's bed or the 45° bank
        // holding it up) or ceiling (a fill never buries a rail nor stands over the 45° bank of its cutting). Returns texels changed.
        // own[texel]: the rail that asked for it (its own samples do not bound it: on a 40 % grade the next sample along is 0.8 m off)
        // gen63: "its own samples" are only the stretch near the sample that asked (OwnSpan along the path either way): a road that
        // doubles back 17 m beside itself and 20 m higher (bugs8 Road 0 at 233,507) filled its embankment over its own lower stretch.
        public static float OwnSpan = 40f;
        static int Bound(Grid g, IList<Rail> rails, Dictionary<int, float> vals, Dictionary<int, int> own, Dictionary<int, int> ownK, bool floor, HashSet<int> core = null)
        {
            int res = g.Res; float mps = g.Size / (res - 1), half = g.Size * 0.5f;
            const int Bk = 16; int nb = (res + Bk - 1) / Bk;
            var blocks = new HashSet<int>();
            foreach (int c in vals.Keys) blocks.Add((c / res) / Bk * nb + (c % res) / Bk);
            var bound = new Dictionary<int, float>();
            for (int ri = 0; ri < rails.Count; ri++)
            {
                var rl = rails[ri];
                if (rl?.P == null || rl.P.Length < 2) continue;
                float W = rl.HalfWidth > 0f ? rl.HalfWidth : Half + Margin, reach = W + BankMax; int rc = (int)MathF.Ceiling(reach / mps);
                var s = RailCurve.Dense(rl.P, rl.Closed);
                int spanK = (int)MathF.Ceiling(OwnSpan / 0.5f);   // RailCurve.Dense: 0.5 m samples
                for (int k = 0; k < s.Count; k += 4)   // 2 m
                {
                    var P = s[k];
                    int ci = (int)MathF.Round((P.Z + half) / mps), cj = (int)MathF.Round((P.X + half) / mps);
                    bool near = false;
                    for (int a = -1; a <= 1 && !near; a++) for (int b = -1; b <= 1 && !near; b++)
                    { int bi = ci / Bk + a, bj = cj / Bk + b; if (bi >= 0 && bj >= 0 && bi < nb && bj < nb && blocks.Contains(bi * nb + bj)) near = true; }
                    if (!near) continue;
                    for (int di = -rc; di <= rc; di++)
                        for (int dj = -rc; dj <= rc; dj++)
                        {
                            int ii = ci + di, jj = cj + dj;
                            if (ii < 0 || jj < 0 || ii >= res || jj >= res) continue;
                            int t = ii * res + jj;
                            if (!vals.TryGetValue(t, out float v)) continue;
                            if (own.TryGetValue(t, out int ow) && ow == ri)
                            {
                                int dk = ownK.TryGetValue(t, out int ok) ? Math.Abs(ok - k) : 0;
                                if (rl.Closed) dk = Math.Min(dk, s.Count - dk);
                                if (dk <= spanK || (core != null && core.Contains(t))) continue;   // its own track / road surface: always; only its bank gives way
                            }
                            float dx = -half + jj * mps - P.X, dz = -half + ii * mps - P.Z, d = MathF.Sqrt(dx * dx + dz * dz);
                            if (d > reach) continue;
                            float side = MathF.Max(0f, d - W) * BankSlope;
                            if (floor)
                            {
                                float f = P.Y - 0.15f - side;
                                if (f > v + 0.01f && (!bound.TryGetValue(t, out float o) || f > o)) bound[t] = f;
                            }
                            else
                            {
                                float f = P.Y - 0.05f + side;
                                if (f < v - 0.01f && (!bound.TryGetValue(t, out float o) || f < o)) bound[t] = f;
                            }
                        }
                }
            }
            foreach (var (t, f) in bound) vals[t] = f;
            return bound.Count;
        }

        public static float FillTol = 0.6f, FillSlope = 1f / 1.5f, FillMax = 40f;

        /// <summary>
        /// final56: ground fallen away under the track (a later step's cut beside or under it, a bank another rail's bed took):
        /// wherever the ground in the footprint stands more than <see cref="FillTol"/> under the rail it is filled back to the
        /// rail bed, with a 1 : 1.5 embankment beyond (raise only, never over another rail nor its cutting's bank).
        /// <paramref name="skipAt"/>(x, z): track not on the ground there (bridge decks, monuments); <paramref name="allow"/>(texel): may it change
        /// (river water, monuments). Result.Lowered holds the most raised.
        /// </summary>
        public static Result Fill(Grid g, IList<Rail> rails, Func<float, float, bool> skipAt, Func<int, bool> allow, bool apply)
        {
            var r = new Result();
            int res = g.Res; float mps = g.Size / (res - 1), half = g.Size * 0.5f;
            var h = g.H; var cs = new int[4];
            var need = new Dictionary<int, float>(); var own = new Dictionary<int, int>(); var ownK = new Dictionary<int, int>(); HashSet<int> core = null; var near = new Dictionary<int, float>();
            for (int ri = 0; ri < rails.Count; ri++)
            {
                var rl = rails[ri];
                if (rl?.P == null || rl.P.Length < 2) continue;
                float W = rl.HalfWidth > 0f ? rl.HalfWidth : Half + Margin;
                var s = RailCurve.Dense(rl.P, rl.Closed); var sag = RailCurve.Sag(s);
                for (int k = 0; k < s.Count; k++)
                {
                    var P = s[k]; var A = s[Math.Max(0, k - 1)]; var B = s[Math.Min(s.Count - 1, k + 1)];
                    float tx = B.X - A.X, tz = B.Z - A.Z, tl = MathF.Sqrt(tx * tx + tz * tz);
                    if (tl < 1e-5f) continue;
                    if ((g.Hole != null && g.Hole(P.X, P.Z)) || (skipAt != null && skipAt(P.X, P.Z))) continue;
                    tx /= tl; tz /= tl;
                    r.Samples++;
                    bool under = false;
                    float bed = P.Y - MathF.Max(0.05f, sag[k] - Tol + 0.1f);   // on a dip Clear wants the ground lower than the rail: never fill above what it allows
                    int no = (int)MathF.Ceiling(W / 0.5f);
                    for (int io = -no; io <= no; io++)
                    {
                        float o = Math.Clamp(io * 0.5f, -W, W);
                        float x = P.X - tz * o, z = P.Z + tx * o;
                        if (MathF.Abs(x) >= half - 0.01f || MathF.Abs(z) >= half - 0.01f) continue;
                        if (g.Hole != null && g.Hole(x, z)) continue;
                        float gh = Bil(g, x, z, cs), gap = P.Y - gh;
                        if (gap <= FillTol) continue;
                        under = true;
                        if (gap > r.Worst) { r.Worst = gap; r.WorstAt = new SN.Vector3(x, gh, z); }
                        foreach (int c in cs)
                        {   // the nearest track sample sets the texel (on a 40 % grade the samples sharing one texel are 1.2 m apart in height)
                            if (Hf(h[c]) >= bed || (allow != null && !allow(c))) continue;
                            float ex = -half + (c % res) * mps - P.X, ez = -half + (c / res) * mps - P.Z, dd = ex * ex + ez * ez;
                            if (need.ContainsKey(c) && near.TryGetValue(c, out float nd) && nd <= dd) continue;
                            need[c] = bed; own[c] = ri; ownK[c] = k; near[c] = dd;
                        }
                    }
                    if (under) { r.Over++; if (r.At.Count < 400) r.At.Add(P); }
                }
            }
            if (need.Count > 0)
            {   // the embankment: 1 : 1.5 down from the filled bed
                int rb = (int)MathF.Ceiling(FillMax / mps);
                var cone = new Dictionary<int, float>(need); core = new HashSet<int>(need.Keys);
                foreach (var (c, hl) in need)
                {
                    int ci = c / res, cj = c % res;
                    for (int di = -rb; di <= rb; di++)
                        for (int dj = -rb; dj <= rb; dj++)
                        {
                            int ii = ci + di, jj = cj + dj;
                            if (ii < 0 || jj < 0 || ii >= res || jj >= res) continue;
                            float d = MathF.Sqrt(di * di + dj * dj) * mps;
                            if (d > FillMax || d < 1e-3f) continue;
                            int t = ii * res + jj; float lim = hl - d * FillSlope;
                            if (Hf(h[t]) >= lim || (allow != null && !allow(t))) continue;
                            if (g.Hole != null && g.Hole(-half + jj * mps, -half + ii * mps)) continue;
                            if (!cone.TryGetValue(t, out float v) || lim > v) { cone[t] = lim; own[t] = own[c]; ownK[t] = ownK[c]; }
                        }
                }
                need = cone;
                LastKept = Bound(g, rails, need, own, ownK, false, core);
            }
            foreach (var (c, v) in need)
            {
                short ns = Hs(v);
                if (ns <= h[c]) continue;
                r.New[c] = ns; r.Texels++; r.Lowered = MathF.Max(r.Lowered, Hf(ns) - Hf(h[c]));
                if (apply) h[c] = ns;
            }
            return r;
        }

        /// <summary>
        /// Ground under rail whose heights changed (oldP → newP, same nodes across): where the old rail lay on its ground (within
        /// 1 m) the ground follows the new rail, flat <paramref name="flat"/> m each side, blended over <paramref name="fade"/> m;
        /// cut or fill. Returns texel → new height.
        /// </summary>
        public static Dictionary<int, short> Follow(Grid g, IList<SN.Vector3> oldP, IList<SN.Vector3> newP, bool closed, float flat = 3f, float fade = 5f)
        {
            var res0 = new Dictionary<int, short>();
            int n = newP.Count;
            if (oldP.Count != n || n < 2) return res0;
            int res = g.Res; float mps = g.Size / (res - 1), half = g.Size * 0.5f; var cs = new int[4];
            var on = new bool[n]; var moved = new bool[n];
            for (int i = 0; i < n; i++)
            {
                on[i] = MathF.Abs(oldP[i].Y - Bil(g, oldP[i].X, oldP[i].Z, cs)) < 1f;
                moved[i] = MathF.Abs(oldP[i].Y - newP[i].Y) > 0.02f;
            }
            if (!moved.Any(m => m)) return res0;
            var par = new List<float>();
            var s = RailCurve.Dense(newP, closed, par);
            var best = new Dictionary<int, (float d, float h)>();
            float reach = flat + fade;
            for (int k = 0; k + 1 < s.Count; k++)
            {
                int i = Math.Min(n - 2, (int)par[k]);
                if (!(on[i] && on[i + 1]) || !(moved[i] || moved[i + 1] || (i > 0 && moved[i - 1]) || (i + 2 < n && moved[i + 2]))) continue;
                var P = s[k]; var B = s[k + 1];
                float tx = B.X - P.X, tz = B.Z - P.Z, tl = MathF.Sqrt(tx * tx + tz * tz);
                if (tl < 1e-5f) continue;
                tx /= tl; tz /= tl;
                for (float o = -reach; o <= reach + 1e-3f; o += mps * 0.5f)
                {
                    float x = P.X - tz * o, z = P.Z + tx * o;
                    int ci = (int)MathF.Round((z + half) / mps), cj = (int)MathF.Round((x + half) / mps);
                    if (ci < 0 || cj < 0 || ci >= res || cj >= res) continue;
                    if (g.Hole != null && g.Hole(x, z)) continue;
                    int c = ci * res + cj; float ad = MathF.Abs(o);
                    if (best.TryGetValue(c, out var e) && e.d <= ad) continue;
                    float cur = Hf(g.H[c]);
                    float w = ad <= flat ? 1f : Math.Clamp(1f - (ad - flat) / fade, 0f, 1f); w = w * w * (3f - 2f * w);
                    best[c] = (ad, cur + (P.Y - cur) * w);
                }
            }
            foreach (var (c, e) in best) { short v = (short)Math.Clamp(MathF.Round((e.h + 500f) / 1000f * 32766f), short.MinValue, short.MaxValue); if (Math.Abs(v - g.H[c]) >= 1) res0[c] = v; }
            return res0;
        }

        // ---------------------------------------------------------------- inside the generator
        public static short[] RefH; public static int RefRes; public static long RefSerial; public static List<Rail> RefRails;
        public static int VertEased; public static string VertLog = "";
        static string prev; static bool built;

        /// <summary>A new run of the editor (New Procedural Map / Rerun / Set Up the Terrain): nothing from an earlier map.</summary>
        public static void Reset() { RefH = null; RefRails = null; built = false; prev = null; VertEased = 0; VertLog = ""; lock (Log) Log.Clear(); }
        /// <summary>GennyMods.Reset: a run of the generator starts (the rail bed of this editor run stays).</summary>
        public static void NewRun() => prev = null;

        static void Note(string s) { Debug.Log("[track52] " + s); lock (Log) Log.Add(s); }

        static Grid GridNow()
        {
            var hm = TerrainMeta.HeightMap;
            if (hm == null || !hm.src.IsCreated) return null;
            var am = TerrainMeta.AlphaMap;
            Func<float, float, bool> hole = null;
            if (am != null && am.src.IsCreated)
                hole = (x, z) => am.GetAlpha(TerrainMeta.NormalizeX(x), TerrainMeta.NormalizeZ(z)) < 0.5f;
            return new Grid { H = hm.src.Array, Res = hm.res, Size = TerrainMeta.Size.x, Hole = hole };
        }

        static List<Rail> RailsNow() => (TerrainMeta.Path?.Rails ?? new List<PathList>()).Where(r => r?.Path?.Points != null && r.Path.Points.Length >= 2)
            .Select(r => new Rail { P = r.Path.Points.Select(v => new SN.Vector3(v.x, v.y, v.z)).ToArray(), Closed = r.Path.Circular, Name = r.Name, Start = r.Start, End = r.End }).ToList();

        static bool Same(List<Rail> a, List<Rail> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].P.Length != b[i].P.Length) return false;
                if (SN.Vector3.Distance(a[i].P[0], b[i].P[0]) > 0.05f || SN.Vector3.Distance(a[i].P[^1], b[i].P[^1]) > 0.05f) return false;
            }
            return true;
        }

        static void Sync(short[] src)
        {
            var hm = TerrainMeta.HeightMap;
            if (hm.dst.IsCreated && !ReferenceEquals(hm.dst.Array, src)) Array.Copy(src, hm.dst.Array, src.Length);
        }

        /// <summary>GennyMods.BeforeStep (next = the step about to run) and Finish (next = null): the rail bed after the step that just ran.</summary>
        public static void Step(string next)
        {
            string done = prev; prev = next;
            if (!On || done == null) return;
            try
            {
                if (done == "GenerateRailTerrain") AfterRailTerrain();
                else if (built && Protect) AfterStep(done);
            }
            catch (Exception ex) { Debug.LogError("[track52] rail bed: " + ex); }
        }

        static void AfterRailTerrain()
        {
            var g = GridNow(); var rails = RailsNow();
            if (g == null || rails.Count == 0) return;
            if (VerticalOn) Vertical(g, rails);
            var r = Clear(g, rails, null, true);
            Sync(g.H);
            Note($"after the Rail Terrain step: {r}");
            RefH = (short[])g.H.Clone(); RefRes = g.Res; RefSerial++; RefRails = RailsNow(); built = true;
        }

        static void AfterStep(string step)
        {
            var g = GridNow();
            if (g == null || RefH == null || RefRes != g.Res || RefH.Length != g.H.Length) return;
            var rails = RailsNow();
            if (!Same(rails, RefRails)) return;
            var refH = RefH;
            var r = Clear(g, rails, c => g.H[c] > refH[c] + 1, true);
            if (r.Over == 0 && r.Texels == 0) return;
            Sync(g.H);
            Note($"after {step}: {r}");
        }

        /// <summary>Kinks in the rails' height profile eased (the ground under the eased stretches follows), before the bed is cleared.</summary>
        static void Vertical(Grid g, List<Rail> rails)
        {
            int eased = 0; var notes = new List<string>();
            var all = TerrainMeta.Path.Rails.Where(r => r?.Path?.Points is { Length: >= 2 }).ToList();
            foreach (var pl in all)
            {
                var pts = pl.Path.Points;
                if (pts.Length < 5) continue;
                var l = pts.Select(v => new SN.Vector3(v.x, v.y, v.z)).ToList();
                var old = l.ToArray();
                bool closed = pl.Path.Circular;
                var ends = all.Where(o => o != pl).SelectMany(o => new[] { o.Path.Points[0], o.Path.Points[^1] }).ToArray();
                bool Junction(SN.Vector3 q)
                {   // another rail starts / ends on this node: both keep their height there; rails over rivers (water + 2 m) / off the ground stay
                    foreach (var e in ends) { float dx = e.x - q.X, dz = e.z - q.Z; if (dx * dx + dz * dz < 2.25f) return true; }
                    return MathF.Abs(q.Y - TerrainMeta.HeightMap.GetHeight(new Vector3(q.X, 0f, q.Z))) > 1.5f;
                }
                int n = RailCurve.SmoothVertical(l, closed, closed ? 0 : 1, closed ? 0 : 1, Junction);
                if (n == 0) { if (RailCurve.LastVLog.Length > 0) notes.Add($"{pl.Name}: {RailCurve.LastVLog}"); continue; }
                eased += n; notes.Add($"{pl.Name}: {RailCurve.LastVLog}");
                var nw = l.ToArray();
                var f = Follow(g, old, nw, closed);
                foreach (var (c, v) in f) g.H[c] = v;
                for (int i = 0; i < pts.Length; i++) pts[i] = new Vector3(nw[i].X, nw[i].Y, nw[i].Z);
                pl.Path.RecalculateTangents();
            }
            VertEased += eased; VertLog = string.Join(" | ", notes);
            if (notes.Count > 0) Note($"rail profile: {eased} kink(s) eased (dips under {RailCurve.MinVertical:0} m, crests under {RailCurve.MinCrest:0} m) — {VertLog}");
        }
    }
}
