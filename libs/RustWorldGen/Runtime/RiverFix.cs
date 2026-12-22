using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace RustWorldGen
{
    /// <summary>
    /// River water map + banks from the river paths alone (engine independent: the generator runs it on TerrainMeta's maps,
    /// the editor on its own arrays after its last terrain steps, e.g. Bridges).
    ///   • Water: the game's AddToWaterMap only writes cells whose centre lies under a river mesh triangle, and only where the
    ///     ground under it is lower than the water at that moment. Upstream (5–8 m wide: two water-map cells) the cells beside
    ///     the mesh stay empty and the game's bilinear water level drops under the ground: no water. Where a rail / road
    ///     embankment was baked over the river before the water map, and a later step dug the channel back, there is none
    ///     at all. Every cell up to one cell past the mesh edge gets the river's water level (max, never lowered).
    ///   • Banks: the ground just outside the mesh is raised back to the water (RiverBank.cs), so the mesh never ends in the
    ///     air over dry ground.
    /// Cells are Unity row-major (z * res + x), world x / z = -size/2 + index * size/(res-1); heights in metres.
    /// The mesh is the game's: cubic hermite through the nodes, top-aligned at node height + meshOffset, half width
    /// PathList.GetRadius(scaleWidthWithLength) with the game's 1D simplex noise.
    /// </summary>
    public static class RiverFix
    {
        public sealed class River { public SN.Vector3[] Nodes; public float Width, RandomScale = 0.75f, MeshOffset; }

        public sealed class Result
        {
            public readonly Dictionary<int, float> Height = new(), Water = new(), Lower = new();
            public readonly HashSet<int> Covered = new();   // gen60: cells under a river mesh or one cell past its edge (any water level)
            public float Most, Deepest;
            public override string ToString() => $"{Water.Count} water texels filled, {Height.Count} bank texels raised (up to {Most:0.00} m)" + (Lower.Count > 0 ? $", {Lower.Count} bed texels under the water (up to {Deepest:0.00} m)" : "");
        }

        public static float Flat = 4f, Slope = 0.5f, Lift = 0.3f, Step = 1.5f, SeaLevel = 1f, InBand = 6f, InSlope = 1f, BedFrom = 1f, BedMin = 0.3f, BedSlope = 0.5f, BedMax = 1.5f;

        public static Result Run(IList<River> rivers, int res, float size, Func<int, float> height, Func<int, float> water, Func<int, bool> keepBank, Func<int, bool> keepBed = null)
        {
            var r = new Result();
            if (rivers == null || rivers.Count == 0 || res < 2 || size <= 0f) return r;
            float mps = size / (res - 1), half = size * 0.5f, band = Flat + 8f / Slope;
            var best = new Dictionary<int, (float edge, float water)>();
            foreach (var rv in rivers)
            {
                if (rv?.Nodes == null || rv.Nodes.Length < 2 || rv.Width <= 0f) continue;
                var path = new Curve(rv.Nodes);
                if (path.Length < 1f) continue;
                for (float d = 0f; d <= path.Length; d += Step)
                {
                    SN.Vector3 p = path.Hermite(d);
                    float rad = Radius(d, path.Length, rv.Width * 0.5f, rv.RandomScale), wl = p.Y + rv.MeshOffset, reach = rad + band;
                    int x0 = Math.Max(0, (int)MathF.Floor((p.X - reach + half) / mps)), x1 = Math.Min(res - 1, (int)MathF.Ceiling((p.X + reach + half) / mps));
                    int z0 = Math.Max(0, (int)MathF.Floor((p.Z - reach + half) / mps)), z1 = Math.Min(res - 1, (int)MathF.Ceiling((p.Z + reach + half) / mps));
                    for (int z = z0; z <= z1; z++)
                    {
                        float wz = -half + z * mps - p.Z;
                        for (int x = x0; x <= x1; x++)
                        {
                            float wx = -half + x * mps - p.X, o = MathF.Sqrt(wx * wx + wz * wz);
                            if (o > reach) continue;
                            float edge = o - rad; int c = z * res + x;
                            if (!best.TryGetValue(c, out var b) || edge < b.edge) best[c] = (edge, wl);
                        }
                    }
                }
            }
            foreach (var kv in best)
            {
                var (edge, wl) = kv.Value;
                if (edge <= mps) r.Covered.Add(kv.Key);
                if (wl < SeaLevel) continue;   // river mouth at the sea
                int c = kv.Key;
                if (edge <= mps)
                {
                    if (water(c) < wl - 0.01f) r.Water[c] = wl;
                    if (edge <= 0f)
                    {   // bridge57: inside the mesh edge the channel falls away no steeper than 1 : 1 (a bridge cut the edges of a
                        // river 3 m under its water: the water's edge stood over a pit). Natural channels are gentler: untouched.
                        float hi = height(c);
                        if (keepBed != null && edge < -BedFrom && !keepBed(c))
                        {   // gen58: no ground through the water inside the river (a road crossing it without a bridge filled the bed
                            // 30 m along with its terrain fade): the bed at least BedMin under the water, deeper inwards
                            float bmax = wl - MathF.Min(BedMax, BedMin + (-edge - BedFrom) * BedSlope);
                            if (hi > bmax + 0.05f) { r.Lower[c] = bmax; r.Deepest = MathF.Max(r.Deepest, hi - bmax); continue; }
                        }
                        if (edge < -InBand) continue;
                        float wi = wl + Lift + edge * InSlope;
                        if (wi > hi + 0.05f && !keepBank(c)) { r.Height[c] = wi; r.Most = MathF.Max(r.Most, wi - hi); }
                        continue;
                    }
                }
                float want = wl + Lift - MathF.Max(0f, edge - Flat) * Slope, h = height(c);
                if (want <= h || keepBank(c)) continue;
                r.Height[c] = want; r.Most = MathF.Max(r.Most, want - h);
            }
            EdgePass(rivers, res, size, height, keepBank, r);
            return r;
        }

        /// <summary>
        /// gen60: the ground at the mesh edge itself. The cells either side of the edge were set (the bed inside, the bank
        /// outside at the water), but the game's terrain is bilinear between them, so at the edge it still came out 0.2–0.8 m
        /// under the water and you saw under the river. Along both edges of every river, where the bilinear ground at the edge
        /// is under the water the four cells around that point are raised by what is missing (bank cells first, never on
        /// rails / monuments / the sea), a few passes.
        /// </summary>
        public static float EdgeMargin = 0.2f, EdgeOut = 0.5f;
        static void EdgePass(IList<River> rivers, int res, float size, Func<int, float> height, Func<int, bool> keepBank, Result r)
        {
            float mps = size / (res - 1), half = size * 0.5f;
            float Hc(int c) => r.Height.TryGetValue(c, out var v) ? v : r.Lower.TryGetValue(c, out var lo) ? lo : height(c);
            var edges = new List<(float x, float z, float wl)>();
            foreach (var rv in rivers)
            {
                if (rv?.Nodes == null || rv.Nodes.Length < 2 || rv.Width <= 0f) continue;
                var path = new Curve(rv.Nodes);
                if (path.Length < 1f) continue;
                for (float d = 0f; d <= path.Length; d += 0.5f)
                {
                    SN.Vector3 p = path.Hermite(d), t = path.Tangent(d);
                    float rad = Radius(d, path.Length, rv.Width * 0.5f, rv.RandomScale), wl = p.Y + rv.MeshOffset;
                    if (wl < SeaLevel) continue;
                    // gen61: the edge itself and EdgeOut past it (the mesh's last strip reaches a little further than the radius)
                    foreach (float rr in new[] { rad, rad + EdgeOut })
                    {
                        edges.Add((p.X + t.Z * rr, p.Z - t.X * rr, wl));
                        edges.Add((p.X - t.Z * rr, p.Z + t.X * rr, wl));
                    }
                }
            }
            for (int pass = 0; pass < 4; pass++)
            {
                int raised = 0;
                foreach (var (x, z, wl) in edges)
                {
                    float fx = (x + half) / mps, fz = (z + half) / mps;
                    if (fx < 0 || fz < 0 || fx >= res - 1 || fz >= res - 1) continue;
                    int j = (int)fx, i = (int)fz; float u = fx - j, v = fz - i;
                    int c00 = i * res + j, c10 = c00 + 1, c01 = c00 + res, c11 = c01 + 1;
                    float h = (Hc(c00) * (1 - u) + Hc(c10) * u) * (1 - v) + (Hc(c01) * (1 - u) + Hc(c11) * u) * v;
                    float miss = wl + EdgeMargin - h;
                    if (miss <= 0.01f) continue;
                    // raise the corners by what is missing (weighted towards the lowest), never above the water + Lift
                    foreach (int c in new[] { c00, c10, c01, c11 })
                    {
                        if (keepBank(c)) continue;
                        float hv = Hc(c), nv = MathF.Min(wl + Lift, hv + miss * 1.6f);
                        if (nv <= hv + 0.005f) continue;
                        r.Lower.Remove(c); r.Height[c] = nv; r.Most = MathF.Max(r.Most, nv - height(c)); raised++;
                    }
                }
                if (raised == 0) break;
            }
        }

        /// <summary>PathList.GetRadius(scaleWidthWithLength: true).</summary>
        public static float Radius(float distance, float length, float baseRadius, float randomScale)
        {
            float t = MathF.Sqrt(MathF.Max(0f, length - distance) / 100f);
            float endMul = length > 0f ? Lerp(3f, 1f, t) : 1f;
            baseRadius = baseRadius * Lerp(1f, 8f, distance / 1000f) * endMul;
            return Lerp(baseRadius, baseRadius * randomScale, Simplex1D(distance * 0.005f) * 0.5f + 1f);
        }

        internal static float Lerp(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

        // PathInterpolator after RecalculateTangents: ±1 neighbour tangents, cubic hermite with tangent * StepSize.
        public sealed class Curve
        {
            readonly SN.Vector3[] P, T; public readonly float Length; readonly float step;
            public Curve(SN.Vector3[] pts)
            {
                P = pts; int n = pts.Length; T = new SN.Vector3[n];
                bool circ = SN.Vector3.Distance(pts[0], pts[^1]) < 0.1f;
                for (int i = 0; i < n; i++)
                {
                    int a = i - 1, b = i + 1;
                    if (a < 0) a = circ ? n - 2 : 0;
                    if (b > n - 1) b = circ ? 1 : n - 1;
                    var d = pts[b] - pts[a];
                    T[i] = d.LengthSquared() > 1e-12f ? SN.Vector3.Normalize(d) : SN.Vector3.Zero;
                }
                for (int i = 0; i < n - 1; i++) Length += SN.Vector3.Distance(pts[i], pts[i + 1]);
                step = Length / n;
            }
            public SN.Vector3 Tangent(float d)
            {
                var t = Hermite(Math.Min(Length, d + 0.5f)) - Hermite(Math.Max(0f, d - 0.5f)); t.Y = 0f;
                return t.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(t) : SN.Vector3.UnitZ;
            }
            public SN.Vector3 Hermite(float d)
            {
                float f = Length <= 0f ? 0f : d / Length * (P.Length - 1);
                if (f <= 0f) return P[0];
                if (f >= P.Length - 1) return P[^1];
                int i = (int)f; float s = f - i, s2 = s * s, s3 = s2 * s;
                return (2 * s3 - 3 * s2 + 1) * P[i] + (s3 - 2 * s2 + s) * (T[i] * step) + (-2 * s3 + 3 * s2) * P[i + 1] + (s3 - s2) * (T[i + 1] * step);
            }
        }

        // NativeNoise.Simplex1D (RustNative sdnoise1) in managed code, so the editor needs no native library.
        static readonly byte[] Perm = {
            151,160,137,91,90,15,131,13,201,95,96,53,194,233,7,225,140,36,103,30,69,142,8,99,37,240,21,10,23,190,6,148,247,120,234,75,0,26,197,62,94,252,219,203,117,
            35,11,32,57,177,33,88,237,149,56,87,174,20,125,136,171,168,68,175,74,165,71,134,139,48,27,166,77,146,158,231,83,111,229,122,60,211,133,230,220,105,92,41,
            55,46,245,40,244,102,143,54,65,25,63,161,1,216,80,73,209,76,132,187,208,89,18,169,200,196,135,130,116,188,159,86,164,100,109,198,173,186,3,64,52,217,226,
            250,124,123,5,202,38,147,118,126,255,82,85,212,207,206,59,227,47,16,58,17,182,189,28,42,223,183,170,213,119,248,152,2,44,154,163,70,221,153,101,155,167,
            43,172,9,129,22,39,253,19,98,108,110,79,113,224,232,178,185,112,104,218,246,97,228,251,34,242,193,238,210,144,12,191,179,162,241,81,51,145,235,249,14,239,
            107,49,192,214,31,181,199,106,157,184,84,204,176,115,121,50,45,127,4,150,254,138,236,205,93,222,114,67,29,24,72,243,141,128,195,78,66,215,61,156,180 };

        public static float Simplex1D(float x)
        {
            static int Fl(float v) => v >= 0f ? (int)v : (int)v - 1;
            float r = 0f; int i0 = Fl(x);
            float x0 = x - i0, t0 = 1f - x0 * x0;
            if (t0 > 0f) r += ((Perm[i0 & 0xFF] & 1) == 0 ? 1f : -1f) * x0 * t0 * t0 * t0;
            int i1 = i0 + 1; float x1 = x - i1, t1 = 1f - x1 * x1;
            if (t1 > 0f) r += ((Perm[i1 & 0xFF] & 1) == 0 ? 1f : -1f) * x1 * t1 * t1 * t1;
            return r * 2.4074075f;
        }
    }

    /// <summary>
    /// Road surfaces (Hierarchy &lt; 2, the roads the game builds a mesh for): the game's road mesh is snapped to the ground
    /// at both edges and runs straight across between them (PathList.CreateMesh snapToTerrain), so where the ground in the
    /// middle of the road stands above that line (steep climbs, cliff sides: the road bed bulges up to ~1 m) the middle of
    /// the road is under the ground. Inside the road (1 m in from each edge) the ground above the edge-to-edge line is
    /// lowered to it; the edges stay, so the game's mesh lands exactly where it did. Only lowers; never on rails or
    /// monuments (their own road pieces).
    /// </summary>
    public static class RoadFix
    {
        public sealed class Road { public SN.Vector3[] Nodes; public float Width, RandomScale = 1f; }

        public static float Step = 0.75f, Inset = 1f, Tolerance = 0.05f;

        /// <summary>Samples where the ground stands more than <paramref name="over"/> above the game's road mesh (edge-to-edge line).</summary>
        public static (int buried, int samples, float worst, SN.Vector3 at) Check(IList<Road> roads, Func<float, float, float> heightAt, float over = 0.15f)
        {
            int buried = 0, n = 0; float worst = 0f; SN.Vector3 at = default;
            foreach (var rd in roads)
            {
                if (rd?.Nodes == null || rd.Nodes.Length < 2 || rd.Width <= 0f) continue;
                var path = new RiverFix.Curve(rd.Nodes);
                for (float d = 0f; d <= path.Length; d += 2f)
                {
                    SN.Vector3 p = path.Hermite(d), t = path.Tangent(d), s = new SN.Vector3(t.Z, 0f, -t.X);
                    float bw = rd.Width * 0.5f, hw = RiverFix.Lerp(bw, bw * rd.RandomScale, RiverFix.Simplex1D(d * 0.005f) * 0.5f + 1f);
                    float hl = heightAt(p.X - s.X * hw, p.Z - s.Z * hw), hr = heightAt(p.X + s.X * hw, p.Z + s.Z * hw);
                    for (float o = -hw + Inset; o <= hw - Inset; o += 1f)
                    {
                        float g = heightAt(p.X + s.X * o, p.Z + s.Z * o) - (hl + (hr - hl) * ((o + hw) / (2f * hw)));
                        n++;
                        if (g > over) { buried++; if (g > worst) { worst = g; at = p; } }
                    }
                }
            }
            return (buried, n, worst, at);
        }

        public static Dictionary<int, float> Run(IList<Road> roads, int res, float size, Func<int, float> height, Func<float, float, float> heightAt, Func<int, bool> keep, out float most)
        {
            most = 0f;
            var news = new Dictionary<int, float>();
            if (roads == null || roads.Count == 0 || res < 2 || size <= 0f) return news;
            float mps = size / (res - 1), half = size * 0.5f;
            foreach (var rd in roads)
            {
                if (rd?.Nodes == null || rd.Nodes.Length < 2 || rd.Width <= 0f) continue;
                var path = new RiverFix.Curve(rd.Nodes);
                if (path.Length < 1f) continue;
                for (float d = 0f; d <= path.Length; d += Step)
                {
                    SN.Vector3 p = path.Hermite(d), t = path.Tangent(d), s = new SN.Vector3(t.Z, 0f, -t.X);
                    float bw = rd.Width * 0.5f, hw = RiverFix.Lerp(bw, bw * rd.RandomScale, RiverFix.Simplex1D(d * 0.005f) * 0.5f + 1f), inner = hw - Inset;   // PathList.GetRadius(scaleWidthWithLength: false)
                    if (inner <= 0f) continue;
                    float hl = heightAt(p.X - s.X * hw, p.Z - s.Z * hw), hr = heightAt(p.X + s.X * hw, p.Z + s.Z * hw);
                    int x0 = Math.Max(0, (int)MathF.Floor((p.X - hw + half) / mps)), x1 = Math.Min(res - 1, (int)MathF.Ceiling((p.X + hw + half) / mps));
                    int z0 = Math.Max(0, (int)MathF.Floor((p.Z - hw + half) / mps)), z1 = Math.Min(res - 1, (int)MathF.Ceiling((p.Z + hw + half) / mps));
                    for (int z = z0; z <= z1; z++)
                        for (int x = x0; x <= x1; x++)
                        {
                            float wx = -half + x * mps - p.X, wz = -half + z * mps - p.Z;
                            float along = wx * t.X + wz * t.Z, o = wx * s.X + wz * s.Z;
                            if (MathF.Abs(along) > Step * 0.5f + 1e-3f || MathF.Abs(o) > inner) continue;
                            int c = z * res + x;
                            float target = hl + (hr - hl) * ((o + hw) / (2f * hw));
                            float cur = news.TryGetValue(c, out var prev) ? prev : height(c);
                            if (cur <= target + Tolerance || keep(c)) continue;
                            most = MathF.Max(most, height(c) - target);
                            news[c] = target;
                        }
                }
            }
            return news;
        }
    }
}
