using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Import 3D Model ▸ "Rust (the game)": the game and its servers can only show prefabs the game already has, so the model is
// rebuilt from one of the game's cube prefabs (assets/bundled/prefabs/modding/cubes/…), each cube stretched and turned to lie
// on a piece of the model's surface. The result is a custom prefab made of ordinary prefabs (Prefab Library ▸ Custom ▸
// models/…): it is placed, saved and loaded like any other and works on a vanilla server.
//
// How the cubes are fitted (CubeFit, worker thread, plain arrays):
//   1. The surface is sampled evenly by area (position + normal), and the model is voxelised: surface cells, then a flood
//      fill from outside, so "solid" = everything the fill did not reach.
//   2. The samples are grouped into as many patches as there are cubes (k-means on position and normal together, so a
//      patch is a near-flat piece of the surface; seeded farthest-point first, so small features get their own patches).
//   3. Each patch gets one box: its top face through the patch's rim (so neighbouring plates meet along their edges), turned
//      in the patch's plane to the angle with the smallest
//      footprint, stretched to the patch's extent, and as deep as the model is thick there (so plates overlap at edges and
//      never poke out of the far side of a thin part). Sides that hang out over empty space are pulled back.
// The user chooses the number of cubes (20 to 20,000): more cubes = smaller patches = closer to the shape, and more prefabs
// on the map. The patch search uses a grid of the patch centres, so 20,000 cubes take seconds, not minutes.
//
// Rocks: with the setting on, the model is first cut into far fewer, larger patches (a 30th, an 8th, then a 3rd
// of the number asked for). A large patch that is a dome (its middle stands above its rim along both of its sides by more than
// CubeRockSag of its half width, and its samples lie on the ellipsoid through its top and rim) gets one of the game's small
// rock prefabs: stretched over the patch and a little past it, its top at the patch's top and as tall as an ellipsoid has
// to be to come down to the rim at the patch's edge. The surface the rocks cover is then left out, and the cubes that
// remain are fitted to the rest as before, so one rock stands where many cubes would have, and the flat parts, hollows,
// ridges and thin parts get all the cubes.
//
// Flat parts: before anything else the surface is cut into patches
// once; each flat patch (within the tolerance of its plane), largest first, names a plane, the face is every sample on
// that plane, and each such face gets one cube: as wide as the face, as deep as the model is solid under it (up to
// its own width, so a slab or a block is one cube). The cube is the largest rectangle that is all face (or hidden inside
// the model just above it), so an L or a face with a hole gets a cube for its biggest part and then more for what is
// left, down to 0.4 % of the model's surface (2 % for a face that is only just flat enough: a gently curved flank is better left to the ordinary cubes). Faces a cube already covers (the sides and the underside
// of that slab) get none. The surface those cubes cover is left out, so the cubes asked for go to the rest of the model.
//
// Cube length: the game picks a prefab's detail level, and hides it, by its longest edge. With a length
// set, a cube whose longest edge is shorter is pushed deeper into the model (never out of it: it stops where the model is
// no longer solid under its middle and its four quarter points) until it is that long.
public partial class Main
{
    sealed class CubeFitOpts { public bool Rocks; public float Flat, MinLen; }   // Flat: tolerance as a share of the longest side (0 = off); MinLen: metres (0 = off)
    sealed class CubeBox { public Vector3 C, Size; public Basis B; public bool Rock; public float Fill = 1f; }
    sealed class CubeFitResult { public readonly List<CubeBox> Boxes = new(); public float Deviation; public Aabb Box; public long Tris; public int Asked, Rocks, Flats, Lengthened; public float MinEdge, MedEdge; }
    const float CubeRockSag = 0.09f, CubeRockGrow = 1.3f;   // dome: middle above the rim by this share of the half width; a rock reaches this far past its patch

    public const int CubeMax = 20000;   // cubes of one model: about what one area of a map takes
    // body(from, to) over 0..n in parallel slices (one delegate call per slice, not per item)
    static void CubeSlices(int n, CmJob job, Action<int, int, int> body)
    {
        int parts = Math.Clamp(n / 2048, 1, 256), per = (n + parts - 1) / parts;
        Parallel.For(0, parts, CmPar(job), c => body(c, c * per, Math.Min(n, (c + 1) * per)));
    }
    static float CubePct(float[] sorted, int n, float p) => n <= 0 ? 0f : sorted[Math.Clamp((int)MathF.Round(p * (n - 1)), 0, n - 1)];

    // Smallest-eigenvalue axis of a symmetric 3×3 matrix (cyclic Jacobi): the normal of a point cloud.
    static Vector3 CubeSmallestAxis(double xx, double xy, double xz, double yy, double yz, double zz)
    {
        double[,] a = { { xx, xy, xz }, { xy, yy, yz }, { xz, yz, zz } }, v = { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
        for (int sweep = 0; sweep < 12; sweep++)
            for (int p = 0; p < 2; p++)
                for (int q = p + 1; q < 3; q++)
                {
                    if (Math.Abs(a[p, q]) < 1e-18) continue;
                    double th = (a[q, q] - a[p, p]) / (2 * a[p, q]), t = Math.Sign(th) / (Math.Abs(th) + Math.Sqrt(th * th + 1));
                    if (th == 0) t = 1;
                    double c = 1 / Math.Sqrt(t * t + 1), s = t * c;
                    for (int k = 0; k < 3; k++) { double akp = a[k, p], akq = a[k, q]; a[k, p] = c * akp - s * akq; a[k, q] = s * akp + c * akq; }
                    for (int k = 0; k < 3; k++) { double apk = a[p, k], aqk = a[q, k]; a[p, k] = c * apk - s * aqk; a[q, k] = s * apk + c * aqk; }
                    for (int k = 0; k < 3; k++) { double vkp = v[k, p], vkq = v[k, q]; v[k, p] = c * vkp - s * vkq; v[k, q] = s * vkp + c * vkq; }
                }
        int m = a[0, 0] <= a[1, 1] && a[0, 0] <= a[2, 2] ? 0 : a[1, 1] <= a[2, 2] ? 1 : 2;
        var r = new Vector3((float)v[0, m], (float)v[1, m], (float)v[2, m]);
        return r.LengthSquared() > 1e-12f ? r.Normalized() : Vector3.Up;
    }

    // A point against a rock's ellipsoid: 1 = on it, less = inside.
    static float CubeRockR(CubeBox bx, Vector3 p)
    {
        var d = p - bx.C; var hs = bx.Size * 0.5f;
        float ex = d.Dot(bx.B.X) / hs.X, ey = d.Dot(bx.B.Y) / hs.Y, ez = d.Dot(bx.B.Z) / hs.Z;
        return MathF.Sqrt(ex * ex + ey * ey + ez * ez);
    }

    // Is this point of the surface hidden by (or on) a cube or rock already placed?
    static bool CubeCovers(CubeBox bx, Vector3 p, float eps)
    {
        if (bx.Rock) return CubeRockR(bx, p) <= 1.06f;
        var d = p - bx.C; var hs = bx.Size * 0.5f;
        return MathF.Abs(d.Dot(bx.B.X)) <= hs.X + eps && MathF.Abs(d.Dot(bx.B.Y)) <= hs.Y + eps && MathF.Abs(d.Dot(bx.B.Z)) <= hs.Z + eps;
    }

    static readonly int[] CubeDbg = new int[6];
    static CubeFitResult CubeFit(CmRaw raw, int count, CmJob job, CubeFitOpts o = null)
    {
        o ??= new CubeFitOpts();
        count = Math.Clamp(count, 4, CubeMax);
        var cover = new List<CubeBox>();
        if (o.Flat > 0f)
        {
            cover.AddRange(CubeFitPass(raw, Math.Clamp(count, 400, 3000), job, 2, cover, o).Boxes);
            GD.Print($"[cubes] flat faces: {cover.Count} cube(s)");
        }
        int flats = cover.Count;
        if (o.Rocks)
            foreach (int lv in new[] { count / 30, count / 8, count / 3 }.Select(v => Math.Max(v, 6)).Distinct())
            {
                if (cover.Count - flats >= count / 2) break;
                Array.Clear(CubeDbg);
                cover.AddRange(CubeFitPass(raw, lv, job, 1, cover, o).Boxes);
                GD.Print($"[cubes] rocks level {lv}: patches {CubeDbg[0]}, domes {CubeDbg[1]}, not too tall {CubeDbg[2]}, solid {CubeDbg[3]}, on the ellipsoid {CubeDbg[4]}, rocks so far {cover.Count - flats}");
            }
        Array.Clear(CubeDbg);
        var res = CubeFitPass(raw, Math.Max(4, count - cover.Count), job, 0, cover, o);
        res.Lengthened = CubeDbg[5];
        res.Boxes.AddRange(cover); res.Rocks = cover.Count(b => b.Rock); res.Flats = flats; res.Asked = count;
        var edges = res.Boxes.Where(b => !b.Rock).Select(b => Math.Max(b.Size.X, Math.Max(b.Size.Y, b.Size.Z))).OrderBy(v => v).ToArray();
        if (edges.Length > 0) { res.MinEdge = edges[edges.Length / 10]; res.MedEdge = edges[edges.Length / 2]; }
        return res;
    }

    // mode 0: a cube per patch. 1: only the patches that are domes, as rocks. 2: only the flat faces, one cube each.
    // cover: cubes and rocks already placed, whose part of the surface is left out.
    static CubeFitResult CubeFitPass(CmRaw raw, int count, CmJob job, int mode, List<CubeBox> cover, CubeFitOpts fo)
    {
        bool domes = mode == 1;
        var res = new CubeFitResult { Asked = count, Box = raw.Box };
        count = Math.Clamp(count, 4, CubeMax);
        // ---- triangles: cumulative area
        var surfs = raw.Surfs.Where(s => s.Pos != null && s.Idx != null && s.Idx.Length >= 3).ToList();
        long nt = surfs.Sum(s => (long)s.Idx.Length / 3);
        if (nt == 0 || nt > int.MaxValue / 2) throw new Exception("the model has no triangles");
        res.Tris = nt;
        var cum = new double[nt]; var first = new int[surfs.Count + 1];
        double total = 0; int ti = 0;
        for (int si = 0; si < surfs.Count; si++)
        {
            var s = surfs[si]; first[si] = ti;
            for (int t = 0; t + 2 < s.Idx.Length; t += 3)
            {
                Vector3 a = s.Pos[s.Idx[t]], b = s.Pos[s.Idx[t + 1]], c = s.Pos[s.Idx[t + 2]];
                total += (b - a).Cross(c - a).Length() * 0.5;
                cum[ti++] = total;
            }
        }
        first[surfs.Count] = ti;
        if (total < 1e-12) throw new Exception("the model has no surface");
        var size = raw.Box.Size; float longest = Math.Max(size.X, Math.Max(size.Y, size.Z));
        if (longest < 1e-6f) throw new Exception("the model has no size");
        job?.Report(0.60f, "Measuring the model");

        // ---- voxels: 1 = surface, 2 = outside (flood fill), 0 = inside
        int R = Math.Clamp((int)(MathF.Sqrt(count) * 6f), 48, 320);
        float vox = longest / R; var g0 = raw.Box.Position - Vector3.One * vox * 2.5f;
        int gx = (int)MathF.Ceiling(size.X / vox) + 5, gy = (int)MathF.Ceiling(size.Y / vox) + 5, gz = (int)MathF.Ceiling(size.Z / vox) + 5;
        var grid = new byte[gx * gy * gz];
        int Cell(Vector3 p)
        {
            int x = (int)((p.X - g0.X) / vox), y = (int)((p.Y - g0.Y) / vox), z = (int)((p.Z - g0.Z) / vox);
            return x < 0 || y < 0 || z < 0 || x >= gx || y >= gy || z >= gz ? -1 : (z * gy + y) * gx + x;
        }
        Parallel.ForEach(surfs, CmPar(job), s =>
        {
            for (int t = 0; t + 2 < s.Idx.Length; t += 3)
            {
                Vector3 a = s.Pos[s.Idx[t]], b = s.Pos[s.Idx[t + 1]], c = s.Pos[s.Idx[t + 2]];
                float edge = Math.Max((b - a).Length(), Math.Max((c - a).Length(), (c - b).Length()));
                int n = Math.Clamp((int)MathF.Ceiling(edge / (vox * 0.5f)), 1, 600);
                for (int i = 0; i <= n; i++)
                    for (int j = 0; j <= n - i; j++)
                    {
                        float u = i / (float)n, v = j / (float)n;
                        int ci = Cell(a + (b - a) * u + (c - a) * v);
                        if (ci >= 0) grid[ci] = 1;
                    }
            }
        });
        job?.Check();
        {
            var stack = new int[1 << 18]; int sp = 0;
            void Push(int ci) { if (grid[ci] != 0) return; grid[ci] = 2; if (sp == stack.Length) Array.Resize(ref stack, sp * 2); stack[sp++] = ci; }
            for (int z = 0; z < gz; z++) for (int y = 0; y < gy; y++) for (int x = 0; x < gx; x++)
                if (x == 0 || y == 0 || z == 0 || x == gx - 1 || y == gy - 1 || z == gz - 1) Push((z * gy + y) * gx + x);
            while (sp > 0)
            {
                int ci = stack[--sp], x = ci % gx, y = ci / gx % gy, z = ci / (gx * gy);
                if (x > 0) Push(ci - 1); if (x < gx - 1) Push(ci + 1);
                if (y > 0) Push(ci - gx); if (y < gy - 1) Push(ci + gx);
                if (z > 0) Push(ci - gx * gy); if (z < gz - 1) Push(ci + gx * gy);
            }
        }
        bool Solid(Vector3 p) { int ci = Cell(p); return ci >= 0 && grid[ci] != 2; }
        // near the surface: the cell or a neighbour (a leaky model has only its one-cell shell as "solid")
        bool SolidNear(Vector3 p)
        {
            if (Solid(p)) return true;
            return Solid(p + new Vector3(vox, 0, 0)) || Solid(p - new Vector3(vox, 0, 0)) || Solid(p + new Vector3(0, vox, 0)) || Solid(p - new Vector3(0, vox, 0)) || Solid(p + new Vector3(0, 0, vox)) || Solid(p - new Vector3(0, 0, vox));
        }

        // ---- samples: even by area, each with the surface normal there
        int M = Math.Clamp(Math.Max(count * 30, Math.Min(count * 60, 80000)), 20000, 600000);
        Vector3[] P = null, Nn = null;
        float coverEps = Math.Max(fo.Flat * longest, vox);
        void Sample()
        {
        P = new Vector3[M]; Nn = new Vector3[M];
        var rng = new Random(12345);
        var rnd = new float[M * 3]; for (int i = 0; i < rnd.Length; i++) rnd[i] = (float)rng.NextDouble();
        Parallel.For(0, M, CmPar(job), k =>
        {
            double target = (k + rnd[k * 3]) / M * total;
            int t = Array.BinarySearch(cum, target); if (t < 0) t = ~t; t = Math.Clamp(t, 0, (int)nt - 1);
            int si = Array.BinarySearch(first, t); if (si < 0) si = ~si - 1; si = Math.Clamp(si, 0, surfs.Count - 1);
            while (si > 0 && first[si] > t) si--;
            while (si < surfs.Count - 1 && first[si + 1] <= t) si++;
            var s = surfs[si]; int o = (t - first[si]) * 3;
            int ia = s.Idx[o], ib = s.Idx[o + 1], ic = s.Idx[o + 2];
            Vector3 a = s.Pos[ia], b = s.Pos[ib], c = s.Pos[ic];
            float u = rnd[k * 3 + 1], v = rnd[k * 3 + 2]; if (u + v > 1f) { u = 1f - u; v = 1f - v; }
            P[k] = a + (b - a) * u + (c - a) * v;
            var fn = (b - a).Cross(c - a);
            if (s.Nrm != null) { var vn = s.Nrm[ia] + s.Nrm[ib] + s.Nrm[ic]; if (vn.LengthSquared() > 1e-12f && fn.Dot(vn) < 0f) fn = -fn; if (fn.LengthSquared() < 1e-20f) fn = vn; }
            Nn[k] = fn.LengthSquared() > 1e-20f ? fn.Normalized() : Vector3.Up;
        });
        }
        if (cover != null && cover.Count > 0)
        {
            // part of the surface is already covered and its samples are dropped below: a first, small set of samples says
            // how much, and that many more are taken, so each patch of the rest still gets its share
            int want = M, kept = 0; M = 20000; Sample();
            for (int i = 0; i < M; i++) { bool c = false; foreach (var rb in cover) if (CubeCovers(rb, P[i], coverEps)) { c = true; break; } if (!c) kept++; }
            if (kept == 0) return res;
            M = (int)Math.Min(want / Math.Max(kept / (double)M, 0.02), 1500000);
        }
        Sample();
        if (cover != null && cover.Count > 0)
        {
            // the surface the cubes and rocks already placed cover is not fitted again
            var keep = new bool[M];
            CubeSlices(M, job, (_, from, to) =>
            {
                for (int i = from; i < to; i++) { bool c = false; foreach (var rb in cover) if (CubeCovers(rb, P[i], coverEps)) { c = true; break; } keep[i] = !c; }
            });
            int m2 = 0;
            for (int i = 0; i < M; i++) if (keep[i]) { P[m2] = P[i]; Nn[m2] = Nn[i]; m2++; }
            total *= m2 / (double)M; M = m2;
            if (M < 200) return res;
        }
        job?.Report(0.64f, domes ? "Looking for rounded parts" : mode == 2 ? "Looking for flat faces" : "Finding the flat pieces of the surface");

        // ---- patches: k-means on (position, normal × lam); farthest-point seeds
        int K = Math.Min(count, M / 6);
        // lam: how much a change of direction counts against distance. Four patch radii: patches stay round (even tiles look
        // tidier than long slivers lying along a curve), and a flat face still takes fewer, larger plates than a curved one
        float r0 = MathF.Sqrt((float)(total / (K * Math.PI))), lam = Math.Max(r0 * 4f, longest * 0.05f), spacing = MathF.Sqrt((float)(total / M));
        var cP = new Vector3[K]; var cN = new Vector3[K];
        float lam2 = lam * lam;
        // seeds: farthest point first, on an even share of the samples (the samples are in order along the surface's area)
        {
            int stride = Math.Max(1, M / Math.Max(K * 8, 60000)), Ms = (M + stride - 1) / stride;
            var minD = new float[Ms]; Array.Fill(minD, float.MaxValue);
            var partD = new float[256]; var partI = new int[256];
            int seed = 0;
            for (int k = 0; k < K; k++)
            {
                cP[k] = P[seed * stride]; cN[k] = Nn[seed * stride];
                var sp = cP[k]; var sn = cN[k];
                Array.Fill(partD, -1f);
                CubeSlices(Ms, job, (c, from, to) =>
                {
                    float best = -1f; int bi = from;
                    for (int i = from; i < to; i++)
                    {
                        int q = i * stride;
                        float d = P[q].DistanceSquaredTo(sp) + lam2 * Nn[q].DistanceSquaredTo(sn);
                        if (d < minD[i]) minD[i] = d; else d = minD[i];
                        if (d > best) { best = d; bi = i; }
                    }
                    partD[c] = best; partI[c] = bi;
                });
                float far = -1f; for (int c = 0; c < partD.Length; c++) if (partD[c] > far) { far = partD[c]; seed = partI[c]; }
                if ((k & 127) == 0) job?.Report(0.64f + 0.08f * k / K, $"Finding the flat pieces of the surface: {k:N0} of {K:N0}");
            }
        }
        // Lloyd passes. The nearest patch of a sample is looked up in a grid of the patch centres, in growing shells of cells
        // round the sample until no nearer centre can exist (the normal term only adds to the distance), so a pass costs about
        // the same for 300 and for 20,000 patches.
        var assign = new int[M]; Array.Fill(assign, -1);
        float hc = Math.Max(r0 * 2f, longest / 48f);
        int cx = Math.Max(1, (int)MathF.Ceiling(size.X / hc)), cy = Math.Max(1, (int)MathF.Ceiling(size.Y / hc)), cz = Math.Max(1, (int)MathF.Ceiling(size.Z / hc));
        var cStart = new int[cx * cy * cz + 1]; var cItems = new int[K]; var cCell = new int[K];
        var bmin = raw.Box.Position;
        const int Passes = 8;
        for (int it = 0; it < Passes; it++)
        {
            Array.Clear(cStart);
            for (int k = 0; k < K; k++)
            {
                var q = cP[k] - bmin;
                int ix = Math.Clamp((int)(q.X / hc), 0, cx - 1), iy = Math.Clamp((int)(q.Y / hc), 0, cy - 1), iz = Math.Clamp((int)(q.Z / hc), 0, cz - 1);
                cCell[k] = (iz * cy + iy) * cx + ix; cStart[cCell[k] + 1]++;
            }
            for (int c = 0; c < cx * cy * cz; c++) cStart[c + 1] += cStart[c];
            { var fill = new int[cx * cy * cz]; for (int k = 0; k < K; k++) cItems[cStart[cCell[k]] + fill[cCell[k]]++] = k; }
            CubeSlices(M, job, (_, from, to) =>
            {
                for (int i = from; i < to; i++)
                {
                    var pp = P[i]; var nn = Nn[i]; float bd = float.MaxValue; int bk = assign[i];
                    if (bk >= 0) bd = pp.DistanceSquaredTo(cP[bk]) + lam2 * nn.DistanceSquaredTo(cN[bk]);
                    var q = pp - bmin;
                    int ix = Math.Clamp((int)(q.X / hc), 0, cx - 1), iy = Math.Clamp((int)(q.Y / hc), 0, cy - 1), iz = Math.Clamp((int)(q.Z / hc), 0, cz - 1);
                    int maxShell = Math.Max(cx, Math.Max(cy, cz));
                    for (int sh = 0; sh <= maxShell; sh++)
                    {
                        // every cell of shell sh is at least (sh - 1) cells away
                        if (sh > 1 && bk >= 0) { float reach = (sh - 1) * hc; if (reach * reach >= bd) break; }
                        int z0 = Math.Max(0, iz - sh), z1 = Math.Min(cz - 1, iz + sh), y0 = Math.Max(0, iy - sh), y1 = Math.Min(cy - 1, iy + sh);
                        for (int z = z0; z <= z1; z++)
                            for (int y = y0; y <= y1; y++)
                            {
                                bool face = Math.Abs(z - iz) == sh || Math.Abs(y - iy) == sh;
                                for (int x = face ? Math.Max(0, ix - sh) : ix - sh; x <= ix + sh; x += face ? 1 : Math.Max(1, sh * 2))
                                {
                                    if (x >= cx) break; if (x < 0) continue;
                                    int cell = (z * cy + y) * cx + x;
                                    for (int j = cStart[cell]; j < cStart[cell + 1]; j++)
                                    {
                                        int k = cItems[j];
                                        float d = pp.DistanceSquaredTo(cP[k]); if (d >= bd) continue;
                                        d += lam2 * nn.DistanceSquaredTo(cN[k]);
                                        if (d < bd) { bd = d; bk = k; }
                                    }
                                }
                            }
                    }
                    assign[i] = Math.Max(bk, 0);
                }
            });
            job?.Report(0.72f + 0.16f * (it + 1) / Passes, $"Shaping the pieces: pass {it + 1} of {Passes}");
            if (it == Passes - 1) break;
            var sumP = new Vector3[K]; var sumN = new Vector3[K]; var cnt = new int[K];
            for (int i = 0; i < M; i++) { int a = assign[i]; sumP[a] += P[i]; sumN[a] += Nn[i]; cnt[a]++; }
            for (int k = 0; k < K; k++) if (cnt[k] > 0) { cP[k] = sumP[k] / cnt[k]; cN[k] = sumN[k].LengthSquared() > 1e-12f ? sumN[k].Normalized() : cN[k]; }
        }

        // ---- one box per patch
        var members = new List<int>[K];
        for (int i = 0; i < M; i++) (members[assign[i]] ??= new List<int>()).Add(i);
        var boxes = new CubeBox[K];
        float minThick = Math.Max(vox * 0.75f, longest * 0.004f);
        // One cube (or, in the domes pass, rock) for a set of samples; null when none fits. flat: a whole flat face.
        CubeBox Fit(List<int> m, int k, bool flat, int refit = 0)
        {
            if (m == null || m.Count < 4) return null;
            int n = m.Count;
            Vector3 c = Vector3.Zero, ns = Vector3.Zero;
            foreach (int i in m) { c += P[i]; ns += Nn[i]; }
            c /= n;
            Vector3 nrm;
            if (ns.Length() / n < 0.35f)
            {
                double xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
                foreach (int i in m) { var d = P[i] - c; xx += d.X * d.X; xy += d.X * d.Y; xz += d.X * d.Z; yy += d.Y * d.Y; yz += d.Y * d.Z; zz += d.Z * d.Z; }
                nrm = CubeSmallestAxis(xx, xy, xz, yy, yz, zz);
                if (nrm.Dot(ns) < 0f) nrm = -nrm;
            }
            else nrm = ns.Normalized();
            var u0 = nrm.Cross(MathF.Abs(nrm.Y) < 0.9f ? Vector3.Up : Vector3.Right).Normalized(); var v0 = u0.Cross(nrm);
            var a = new float[n]; var b = new float[n]; var h = new float[n]; var ta = new float[n]; var tb = new float[n];
            for (int j = 0; j < n; j++) { var d = P[m[j]] - c; a[j] = d.Dot(u0); b[j] = d.Dot(v0); h[j] = d.Dot(nrm); }
            // turned in its plane to the angle where the patch's footprint is smallest
            float bestTh = 0f, coarseTh = 0f;
            float pl = flat ? 0.001f : n >= 40 ? 0.02f : 0f, bestArea = float.MaxValue, bcs = 1f, bsn = 0f, loA = 0, hiA = 0, loB = 0, hiB = 0;
            // (a flat face: then half a degree at a time round the best, a big face shows a small turn)
            for (int step = 0; step < (flat ? 39 : 18); step++)
            {
                if (step == 18) coarseTh = bestTh;
                float th = step < 18 ? step * (MathF.PI / 36f) : coarseTh + (step - 28) * (MathF.PI / 360f), cs = MathF.Cos(th), sn = MathF.Sin(th);
                for (int j = 0; j < n; j++) { ta[j] = a[j] * cs + b[j] * sn; tb[j] = -a[j] * sn + b[j] * cs; }
                Array.Sort(ta); Array.Sort(tb);
                float la = CubePct(ta, n, pl), ha = CubePct(ta, n, 1f - pl), lb = CubePct(tb, n, pl), hb = CubePct(tb, n, 1f - pl), area = (ha - la) * (hb - lb);
                if (area < bestArea) { bestArea = area; bestTh = th; bcs = cs; bsn = sn; loA = la; hiA = ha; loB = lb; hiB = hb; }
            }
            var u = u0 * bcs + v0 * bsn; var v = -u0 * bsn + v0 * bcs;
            // The top face goes through the patch's rim (the middle height of the samples in the outer part of its footprint):
            // neighbouring plates then meet along their shared edges, like the faces of a mesh, instead of each sitting at its
            // own middle height with its corners standing out over the next one.
            int ne = 0;
            {
                float ma = (loA + hiA) * 0.5f, mb = (loB + hiB) * 0.5f, ha2 = Math.Max((hiA - loA) * 0.5f, 1e-6f), hb2 = Math.Max((hiB - loB) * 0.5f, 1e-6f);
                for (int j = 0; j < n; j++)
                {
                    float aa = a[j] * bcs + b[j] * bsn, bb = -a[j] * bsn + b[j] * bcs;
                    if (Math.Max(MathF.Abs(aa - ma) / ha2, MathF.Abs(bb - mb) / hb2) > 0.6f) ta[ne++] = h[j];
                }
                Array.Sort(ta, 0, ne);
            }
            float hRim = ne >= 6 ? ta[ne / 2] : float.NaN;
            // a dome? the middle of the patch against the two ends of each of its sides
            float sagA = 0f, sagB = 0f, hMid = 0f; bool dome = false;
            if (domes && n >= 30)
            {
                float ma = (loA + hiA) * 0.5f, mb = (loB + hiB) * 0.5f, ha2 = Math.Max((hiA - loA) * 0.5f, 1e-6f), hb2 = Math.Max((hiB - loB) * 0.5f, 1e-6f);
                int nA = 0, nB = 0, nC = 0;
                for (int j = 0; j < n; j++)
                {
                    float qa = MathF.Abs(a[j] * bcs + b[j] * bsn - ma) / ha2, qb = MathF.Abs(-a[j] * bsn + b[j] * bcs - mb) / hb2;
                    if (qa > 0.65f && qb < 0.5f) ta[nA++] = h[j];
                    else if (qb > 0.65f && qa < 0.5f) tb[nB++] = h[j];
                }
                if (nA >= 4 && nB >= 4)
                {
                    Array.Sort(ta, 0, nA); Array.Sort(tb, 0, nB);
                    float eA = ta[nA / 2], eB = tb[nB / 2];
                    for (int j = 0; j < n; j++)
                    {
                        float qa = MathF.Abs(a[j] * bcs + b[j] * bsn - ma) / ha2, qb = MathF.Abs(-a[j] * bsn + b[j] * bcs - mb) / hb2;
                        if (qa < 0.35f && qb < 0.35f) ta[nC++] = h[j];
                    }
                    if (nC >= 3)
                    {
                        Array.Sort(ta, 0, nC); hMid = ta[nC / 2];
                        sagA = (hMid - eA) / ha2; sagB = (hMid - eB) / hb2;
                        dome = sagA > CubeRockSag && sagB > CubeRockSag;
                    }
                }
            }
            if (domes) { System.Threading.Interlocked.Increment(ref CubeDbg[0]); if (dome) System.Threading.Interlocked.Increment(ref CubeDbg[1]); }
            if (domes && !dome) return null;
            float margin = spacing * (n >= 24 ? 0.5f : 0.7f);
            loA -= margin; hiA += margin; loB -= margin; hiB += margin;
            Array.Sort(h);
            float hOut = float.IsNaN(hRim) ? CubePct(h, n, 0.5f) : hRim, hLow = CubePct(h, n, n >= 20 ? 0.03f : 0f);
            // sides that hang over empty space are pulled back, a step at a time
            Vector3 At(float aa, float bb, float hh) => c + u * aa + v * bb + nrm * hh;
            if (flat)
            {
                // The face is rarely exactly its bounding rectangle (a paw standing next to the slab is in the same plane): the
                // cube is the largest rectangle of a grid over it whose cells all have surface, or are hidden inside the model
                // just above the face. The rest of the face is fitted again by the caller.
                float A0 = loA + margin, A1 = hiA - margin, B0 = loB + margin, B1 = hiB - margin, cell = spacing * 2.83f;   // ~8 samples a cell
                int Ga = Math.Clamp((int)MathF.Ceiling((A1 - A0) / cell), 1, 256), Gb = Math.Clamp((int)MathF.Ceiling((B1 - B0) / cell), 1, 256);
                float ca = Math.Max((A1 - A0) / Ga, 1e-6f), cb = Math.Max((B1 - B0) / Gb, 1e-6f);
                var cnt = new int[Ga * Gb]; var ok = new bool[Ga * Gb];
                for (int j = 0; j < n; j++)
                {
                    float aa = a[j] * bcs + b[j] * bsn, bb = -a[j] * bsn + b[j] * bcs;
                    cnt[Math.Clamp((int)((bb - B0) / cb), 0, Gb - 1) * Ga + Math.Clamp((int)((aa - A0) / ca), 0, Ga - 1)]++;
                }
                for (int ib = 0; ib < Gb; ib++)
                    for (int ia = 0; ia < Ga; ia++)
                    {
                        bool has = cnt[ib * Ga + ia] > 0 || Solid(At(A0 + ca * (ia + 0.5f), B0 + cb * (ib + 0.5f), hOut + vox * 1.5f));
                        if (!has && ia > 0 && ib > 0 && ia < Ga - 1 && ib < Gb - 1)
                        {
                            // one empty cell in the middle of the face is chance, not a hole
                            int near = 0;
                            for (int db = -1; db <= 1; db++) for (int da = -1; da <= 1; da++) if (cnt[(ib + db) * Ga + ia + da] > 0) near++;
                            has = near >= 7;
                        }
                        ok[ib * Ga + ia] = has;
                    }
                var hgt = new int[Ga]; var stack = new int[Ga + 1];
                int bestCells = 0, ra0 = 0, ra1 = 0, rb0 = 0, rb1 = 0;
                for (int ib = 0; ib < Gb; ib++)
                {
                    for (int ia = 0; ia < Ga; ia++) hgt[ia] = ok[ib * Ga + ia] ? hgt[ia] + 1 : 0;
                    int sp = 0;
                    for (int ia = 0; ia <= Ga; ia++)
                    {
                        int hcur = ia < Ga ? hgt[ia] : 0;
                        while (sp > 0 && hgt[stack[sp - 1]] >= hcur)
                        {
                            int hh = hgt[stack[--sp]], left = sp > 0 ? stack[sp - 1] + 1 : 0, cells = hh * (ia - left);
                            if (cells > bestCells) { bestCells = cells; ra0 = left; ra1 = ia; rb1 = ib + 1; rb0 = rb1 - hh; }
                        }
                        stack[sp++] = ia;
                    }
                }
                int occ = 0;
                for (int ib = rb0; ib < rb1; ib++) for (int ia = ra0; ia < ra1; ia++) if (cnt[ib * Ga + ia] > 0) occ++;
                if (bestCells == 0 || occ * 10 < bestCells * 6) return null;   // mostly hidden cells: a cut through the model, not a face
                // each side: out to the samples of the line of cells beyond it when most of that line has samples, and in to
                // the samples of its own last line (the face's edge runs through the middle of a cell)
                bool Line(bool alongA, int line, int from, int to)
                {
                    if (line < 0 || line >= (alongA ? Ga : Gb)) return false;
                    int have = 0; for (int q = from; q < to; q++) if (cnt[alongA ? q * Ga + line : line * Ga + q] > 0) have++;
                    return have * 10 >= (to - from) * 7;
                }
                int la0 = Line(true, ra0 - 1, rb0, rb1) ? ra0 - 1 : ra0, la1 = Line(true, ra1, rb0, rb1) ? ra1 : ra1 - 1;
                int lb0 = Line(false, rb0 - 1, ra0, ra1) ? rb0 - 1 : rb0, lb1 = Line(false, rb1, ra0, ra1) ? rb1 : rb1 - 1;
                float nA0 = float.MaxValue, nA1 = float.MinValue, nB0 = float.MaxValue, nB1 = float.MinValue;
                for (int j = 0; j < n; j++)
                {
                    float aa = a[j] * bcs + b[j] * bsn, bb = -a[j] * bsn + b[j] * bcs;
                    int ia = Math.Clamp((int)((aa - A0) / ca), 0, Ga - 1), ib = Math.Clamp((int)((bb - B0) / cb), 0, Gb - 1);
                    if (ib >= rb0 && ib < rb1 && ia >= la0 && ia <= la1) { if (aa < nA0) nA0 = aa; if (aa > nA1) nA1 = aa; }
                    if (ia >= ra0 && ia < ra1 && ib >= lb0 && ib <= lb1) { if (bb < nB0) nB0 = bb; if (bb > nB1) nB1 = bb; }
                }
                if (nA1 <= nA0 || nB1 <= nB0) return null;
                {
                    // A truly flat face (a slab, a wall: far inside the tolerance) is worth a cube from 0.4 % of the model's
                    // surface. One that only just stays inside the tolerance is a gently curved part of the model (a flank, a
                    // wing): a plate there stands out at its corners, so it has to be 2 % of the surface to be taken.
                    double sq = 0; int ns2 = 0;
                    for (int j = 0; j < n; j++)
                    {
                        float aa = a[j] * bcs + b[j] * bsn, bb = -a[j] * bsn + b[j] * bcs;
                        if (aa < nA0 || aa > nA1 || bb < nB0 || bb > nB1) continue;
                        float dh = (P[m[j]] - c).Dot(nrm) - hOut; sq += dh * dh; ns2++;
                    }
                    float rms = ns2 > 0 ? MathF.Sqrt((float)(sq / ns2)) : 0f, tolF = fo.Flat * longest;
                    if (occ * ca * cb < (float)total * (rms <= tolF / 8f ? 0.004f : 0.02f)) return null;
                }
                if (refit < 2 && bestCells < Ga * Gb * 0.97f)
                {
                    // the rectangle is only part of what lies in this plane: turned again to fit just its own samples (the
                    // rest pulled the first turn off the face's own edges)
                    var own = new List<int>();
                    for (int j = 0; j < n; j++)
                    {
                        float aa = a[j] * bcs + b[j] * bsn, bb = -a[j] * bsn + b[j] * bcs;
                        if (aa >= nA0 && aa <= nA1 && bb >= nB0 && bb <= nB1) own.Add(m[j]);
                    }
                    if (own.Count >= 8 && own.Count < n) return Fit(own, k, true, refit + 1);
                }
                loA = nA0 - margin; hiA = nA1 + margin; loB = nB0 - margin; hiB = nB1 + margin;
            }
            float probe = hOut - vox * 0.5f;
            for (int side = 0; side < 4; side++)
                for (int tries = 0; tries < 6; tries++)
                {
                    float wa = hiA - loA, wb = hiB - loB;
                    if ((side < 2 ? wa : wb) < vox * 3f) break;
                    int solid = 0; const int Q = 7;
                    for (int q = 0; q < Q; q++)
                    {
                        float f = (q + 0.5f) / Q;
                        var pt = side switch
                        {
                            0 => At(hiA - vox * 0.4f, loB + wb * f, probe), 1 => At(loA + vox * 0.4f, loB + wb * f, probe),
                            2 => At(loA + wa * f, hiB - vox * 0.4f, probe), _ => At(loA + wa * f, loB + vox * 0.4f, probe),
                        };
                        if (SolidNear(pt)) solid++;
                    }
                    if (solid >= 3) break;
                    switch (side) { case 0: hiA -= vox * 0.75f; break; case 1: loA += vox * 0.75f; break; case 2: hiB -= vox * 0.75f; break; default: loB += vox * 0.75f; break; }
                }
            // corners that hang in the air (a patch is rarely a rectangle) are pulled in the same way
            for (int tries = 0; tries < 8; tries++)
            {
                if (hiA - loA < vox * 2.5f || hiB - loB < vox * 2.5f) break;
                bool any = false; float inset = vox * 0.3f;
                if (!SolidNear(At(hiA - inset, hiB - inset, probe))) { hiA -= vox * 0.4f; hiB -= vox * 0.4f; any = true; }
                if (!SolidNear(At(loA + inset, hiB - inset, probe))) { loA += vox * 0.4f; hiB -= vox * 0.4f; any = true; }
                if (!SolidNear(At(hiA - inset, loB + inset, probe))) { hiA -= vox * 0.4f; loB += vox * 0.4f; any = true; }
                if (!SolidNear(At(loA + inset, loB + inset, probe))) { loA += vox * 0.4f; loB += vox * 0.4f; any = true; }
                if (!any) break;
            }
            float wu = hiA - loA, wv = hiB - loB;
            if (wu < 1e-5f || wv < 1e-5f) return null;
            // a plate that still hangs mostly in the air (a patch across a gap, or round a thin spike) is left out: a small hole
            // looks better than a fin standing off the model
            {
                int solid = 0;
                for (int qa = 0; qa < 5; qa++) for (int qb = 0; qb < 5; qb++) if (SolidNear(At(loA + wu * (qa + 0.5f) / 5f, loB + wv * (qb + 0.5f) / 5f, probe))) solid++;
                if (solid < 10) return null;
            }
            // as deep as the model is thick here, up to a third of the plate's width
            // (a whole flat face: up to its own width, so one cube is the slab or the block)
            float want = Math.Max((flat ? 1f : 0.3f) * Math.Min(wu, wv), vox * 1.5f), thick = want;
            var top = At((loA + hiA) * 0.5f, (loB + hiB) * 0.5f, hOut);
            // solid this deep under the middle and under the four quarter points of the plate
            bool Deep(float t)
            {
                if (!Solid(top - nrm * t)) return false;
                for (int q = 0; q < 4; q++) if (!Solid(At(loA + wu * (q < 2 ? 0.25f : 0.75f), loB + wv * (q % 2 == 0 ? 0.25f : 0.75f), hOut - t))) return false;
                return true;
            }
            for (float t = vox; t <= want; t += vox * 0.5f) if (flat ? !Deep(t) : !Solid(top - nrm * t)) { thick = t - vox * 0.5f; break; }
            float depth = Math.Max(Math.Max(Math.Min(want, thick), minThick), hOut - hLow);
            // Cube length: pushed deeper into the model until its longest edge is long enough
            if (fo.MinLen > 0f && !domes && Math.Max(depth, Math.Max(wu, wv)) < fo.MinLen)
            {
                // ... as far as the whole cube stays inside: its corners and the middles of its sides too (they start outside
                // on a rounded part, where the plate's corners stand off the surface, and must not come out again further down)
                bool Rim(float t)
                {
                    for (int q = 0; q < 9; q++)
                    {
                        if (q == 4) continue;
                        if (!Solid(At(loA + wu * (q % 3 == 0 ? 0.08f : q % 3 == 1 ? 0.5f : 0.92f), loB + wv * (q / 3 == 0 ? 0.08f : q / 3 == 1 ? 0.5f : 0.92f), hOut - t))) return false;
                    }
                    return true;
                }
                float t = depth, tEnd = depth; bool inside = false;
                while (t < fo.MinLen)
                {
                    t += vox;
                    if (!Deep(t)) break;
                    if (Rim(t)) { inside = true; tEnd = t; } else if (inside) break;
                }
                tEnd = Math.Min(tEnd, fo.MinLen);
                if (inside && tEnd > depth) { depth = tEnd; System.Threading.Interlocked.Increment(ref CubeDbg[5]); }
            }
            // plates on one flat face would flicker where they overlap exactly: each sits a little deeper than the next. Small
            // plates get small steps (a step shows as a bright or dark line along the plate's edge)
            float lift = Math.Clamp(Math.Min(wu, wv) * 0.004f, 0.0003f, 0.0015f) * (k % 4);
            if (dome)
            {
                // an ellipsoid CubeRockGrow times the patch wide comes down by (1 - sqrt(1 - 1/grow²)) of its half height at the
                // patch's edge: that drop is the dome's own (middle to rim), so the rock meets the plates round it there
                float drop = 1f - MathF.Sqrt(1f - 1f / (CubeRockGrow * CubeRockGrow));
                float bulge = Math.Max(hMid - hOut, Math.Min(sagA * wu, sagB * wv) * 0.5f);
                float tall = Math.Max(2f * bulge / drop, minThick * 2f);
                var peak = At((loA + hiA) * 0.5f, (loB + hiB) * 0.5f, hMid);
                // only where the model is solid that deep (a rock through a thin wall would stand out of its far side)
                if (tall <= Math.Max(wu, wv) * 2f) System.Threading.Interlocked.Increment(ref CubeDbg[2]);
                if (tall <= Math.Max(wu, wv) * 2f && Solid(peak - nrm * (tall * 0.6f)) && Solid(peak - nrm * (tall * 0.3f)))
                {
                    var rb = new CubeBox { Rock = true, B = new Basis(u, nrm, v), Size = new Vector3(wu * CubeRockGrow, tall, wv * CubeRockGrow), C = peak - nrm * (tall * 0.5f) };
                    // and only when the patch really lies on that ellipsoid
                    System.Threading.Interlocked.Increment(ref CubeDbg[3]);
                    int good = 0; foreach (int i in m) { float r = CubeRockR(rb, P[i]); if (r > 0.8f && r < 1.18f) good++; }
                    if (good >= n * 0.6f) { System.Threading.Interlocked.Increment(ref CubeDbg[4]); return rb; }
                }
            }
            if (domes) return null;
            return new CubeBox { B = new Basis(u, nrm, v), Size = new Vector3(wu, depth, wv), C = At((loA + hiA) * 0.5f, (loB + hiB) * 0.5f, hOut - depth * 0.5f - lift) };
        }
        if (mode == 2)
        {
            // ---- the flat faces: each flat patch, largest first, names a plane; the face is every sample on that plane
            float tol = fo.Flat * longest, sampleArea = (float)(total / M);
            var fc = new Vector3[K]; var fn = new Vector3[K]; var fr = new float[K]; var isFlat = new bool[K];
            Parallel.For(0, K, CmPar(job), q =>
            {
                var m = members[q]; if (m == null || m.Count < 8) return;
                Vector3 c = Vector3.Zero, ns = Vector3.Zero; foreach (int i in m) { c += P[i]; ns += Nn[i]; }
                c /= m.Count; if (ns.Length() / m.Count < 0.99f) return;
                var nr = ns.Normalized(); int bad = 0;
                foreach (int i in m) if (MathF.Abs((P[i] - c).Dot(nr)) > tol) bad++;
                if (bad > m.Count / 10) return;
                fc[q] = c; fn[q] = nr; fr[q] = MathF.Sqrt(m.Count * sampleArea / MathF.PI); isFlat[q] = true;
            });
            // only faces worth a cube of their own: at least three patches and 0.4 % of the model's surface (smaller ones are left to the ordinary cubes, which follow them more closely)
            float minArea = Math.Max(MathF.PI * r0 * r0 * 3f, (float)total * 0.004f), eps = Math.Max(tol, vox);
            GD.Print($"[cubes] flat faces: surface {total:F1} m2, tolerance {tol * 100f:F1} cm, smallest face {minArea:F2} m2");
            var done = new List<CubeBox>();
            void Face(List<int> m, int depth)
            {
                if (m.Count * sampleArea < minArea) return;
                int cov = 0;
                foreach (int i in m) foreach (var bx in done) if (CubeCovers(bx, P[i], eps)) { cov++; break; }
                if (cov > m.Count * 0.9f) return;   // a cube already stands here (the sides and underside of a slab)
                var fb = Fit(m, done.Count, true);
                if (fb == null) return;
                done.Add(fb);
                GD.Print($"[cubes] flat face: {fb.Size.X:F2} x {fb.Size.Z:F2} m, {fb.Size.Y:F2} m deep (of {m.Count * sampleArea:F1} m2 in its plane)");
                if (depth >= 8) return;
                var rest = new List<int>();
                foreach (int i in m) if (!CubeCovers(fb, P[i], eps)) rest.Add(i);
                if (rest.Count < m.Count) Face(rest, depth + 1);
            }
            var used = new bool[M]; var onPlane = new bool[M];
            int planes = 0;
            foreach (int seed in Enumerable.Range(0, K).Where(q => isFlat[q]).OrderByDescending(q => members[q].Count))
            {
                if (planes >= 400) break;
                job?.Check();
                if (members[seed].Count(i => used[i]) * 2 > members[seed].Count) continue;
                Vector3 pc = fc[seed], pn = fn[seed]; List<int> face = null;
                for (int pass = 0; pass < 3; pass++)
                {
                    // the samples on this plane that face its way (the rounded edge of a slab does not)
                    Vector3 c0 = pc, n0 = pn;
                    CubeSlices(M, job, (_, from, to) => { for (int i = from; i < to; i++) onPlane[i] = !used[i] && MathF.Abs((P[i] - c0).Dot(n0)) <= tol && Nn[i].Dot(n0) >= 0.94f; });
                    face = new List<int>();
                    Vector3 sc = Vector3.Zero, sn = Vector3.Zero;
                    for (int i = 0; i < M; i++) if (onPlane[i]) { face.Add(i); sc += P[i]; sn += Nn[i]; }
                    if (face.Count < 8 || sn.LengthSquared() < 1e-12f) break;
                    pc = sc / face.Count; pn = sn.Normalized();
                }
                if (face == null || face.Count * sampleArea < minArea) continue;
                planes++;
                Face(face, 0);
                foreach (int i in face) used[i] = true;
            }
            res.Boxes.AddRange(done); res.Flats = done.Count;
            return res;
        }
        Parallel.For(0, K, CmPar(job), k => boxes[k] = Fit(members[k], k, false));
        job?.Report(0.92f, "Checking the result");

        // ---- how closely the cubes follow the surface: each sample's distance to the nearest cube face, averaged
        var list = boxes.Where(x => x != null).ToArray();
        float Dist(CubeBox bx, Vector3 p)
        {
            var d = p - bx.C; var hs = bx.Size * 0.5f;
            if (bx.Rock) return MathF.Abs(CubeRockR(bx, p) - 1f) * Math.Min(hs.X, Math.Min(hs.Y, hs.Z));   // about an ellipsoid in its box
            float x = MathF.Abs(d.Dot(bx.B.X)) - hs.X, y = MathF.Abs(d.Dot(bx.B.Y)) - hs.Y, z = MathF.Abs(d.Dot(bx.B.Z)) - hs.Z;
            if (x <= 0f && y <= 0f && z <= 0f) return -Math.Max(x, Math.Max(y, z));   // inside: to the nearest face
            return new Vector3(Math.Max(x, 0f), Math.Max(y, 0f), Math.Max(z, 0f)).Length();
        }
        // a sample's own cube, and the cubes of the patches around it (the grid of the last pass)
        double sumDev = 0; object gate = new();
        CubeSlices(M, job, (_, from, to) =>
        {
            double acc = 0;
            for (int i = from; i < to; i++)
            {
                var own = boxes[assign[i]]; var pp = P[i];
                float best = own != null ? Dist(own, pp) : float.MaxValue;
                if (best > vox * 0.5f)
                {
                    var q = pp - bmin;
                    int ix = Math.Clamp((int)(q.X / hc), 0, cx - 1), iy = Math.Clamp((int)(q.Y / hc), 0, cy - 1), iz = Math.Clamp((int)(q.Z / hc), 0, cz - 1);
                    for (int z = Math.Max(0, iz - 1); z <= Math.Min(cz - 1, iz + 1); z++)
                        for (int y = Math.Max(0, iy - 1); y <= Math.Min(cy - 1, iy + 1); y++)
                            for (int x = Math.Max(0, ix - 1); x <= Math.Min(cx - 1, ix + 1); x++)
                            {
                                int cell = (z * cy + y) * cx + x;
                                for (int j = cStart[cell]; j < cStart[cell + 1]; j++) { var bx = boxes[cItems[j]]; if (bx == null) continue; float d = Dist(bx, pp); if (d < best) best = d; }
                            }
                }
                if (best < float.MaxValue) acc += best;
            }
            lock (gate) sumDev += acc;
        });
        res.Deviation = (float)(sumDev / M);
        res.Boxes.AddRange(list);
        res.Rocks = list.Count(x => x.Rock);
        return res;
    }

    // ------------------------------------------------------------------ the model as plain arrays, any format
    async Task<CmRaw> CubeLoadRaw(string file, string ext, CmOpts o, CmJob job)
    {
        if (CmRawFormats.Contains(ext))
            return await Task.Run(() =>
            {
                var r = ext switch { ".obj" => CmObjToRaw(file, job), ".stl" => CmStlToRaw(file, job), _ => CmPlyToRaw(file, job) } ?? throw new Exception("the file could not be read");
                CmRawBake(r, o, job, 0.56f, 0.6f);
                return r;
            });
        string load = file, tmp = null; bool fbx = ext == ".fbx"; string name = Path.GetFileNameWithoutExtension(file);
        try
        {
            job.Indeterminate = true;
            if (!CmNative.Contains(ext))
            {
                var blender = CmFindBlender() ?? throw new Exception($"{ext} files are converted with Blender, which was not found. Install Blender (blender.org), or export the model as glTF / GLB, FBX, OBJ or STL.");
                tmp = Path.Combine(Path.GetTempPath(), "rustbuild_import_" + Guid.NewGuid().ToString("N") + ".glb");
                job.Stage = "Converting with Blender";
                string src = file, dst = tmp; var ct = job.Cts.Token;
                var err = await Task.Run(() => CmBlenderToGlb(blender, src, dst, ct));
                if (err != null) throw new Exception(err);
                load = tmp;
            }
            job.Stage = "Reading the file";
            string path = load;
            return await CmLeavable(Task.Run(() =>
            {
                GltfDocument d = fbx ? new FbxDocument() : new GltfDocument();
                GltfState s = fbx ? new FbxState() : new GltfState();
                var e = d.AppendFromFile(path, s);
                if (e != Error.Ok) throw new Exception($"{(fbx ? "FBX" : "glTF")} reader: {e}");
                job.Check();
                job.Indeterminate = false;
                var raw = CmGltfToRaw(s, name, job) ?? throw new Exception("this model has a skeleton or is too large to turn into cubes; export it as OBJ or STL first");
                CmRawBake(raw, o, job, 0.56f, 0.6f);
                return raw;
            }), job);
        }
        finally { if (tmp != null) CmDeleteLater(tmp); }
    }

    // ------------------------------------------------------------------ the cube prefabs the game has
    List<string> CubePrefabs()
    {
        var l = new List<string>();
        if (pool != null) foreach (var p in pool.Paths) if (p.Contains("/prefabs/modding/cubes/", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) l.Add(p);
        l.Sort((a, b) => string.Compare(CubeName(a), CubeName(b), StringComparison.OrdinalIgnoreCase));
        return l;
    }
    static string CubeName(string path)
    {
        string f = Path.GetFileNameWithoutExtension(path), n = f.Replace("cube_tiled_", "").Replace("_cube", "").Replace("cube_", "").Replace('_', ' ').Trim();
        if (n.Length == 0) n = f;
        n = char.ToUpperInvariant(n[0]) + n.Substring(1);
        return f.StartsWith("cube_tiled_", StringComparison.OrdinalIgnoreCase) ? n + " (tiled)" : n;
    }

    // The small rock prefabs (ground clutter of each biome): rounded shapes for the domes of a model.
    List<string> CubeRockPrefabs()
    {
        var l = new List<string>();
        if (pool != null) foreach (var p in pool.Paths) if (p.Contains("/prefabs/autospawn/clutter/", StringComparison.OrdinalIgnoreCase) && p.Contains("rocks_small", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) l.Add(p);
        l.Sort((a, b) => string.Compare(CubeRockName(a), CubeRockName(b), StringComparison.OrdinalIgnoreCase));
        return l;
    }
    static string CubeRockName(string path)
    {
        var parts = path.Split('/');
        string dir = (parts.Length >= 2 ? parts[^2] : "").Replace("v3_", "").Replace("rocks_small", "").Replace('_', ' ').Trim();
        string f = Path.GetFileNameWithoutExtension(path).Replace("clutter_", "").Replace('_', ' ').Trim();
        if (dir.Length == 0) dir = "temperate";
        return char.ToUpperInvariant(dir[0]) + dir.Substring(1) + " rock " + f;
    }

    // How far a prefab's mesh reaches sideways, as a share of its bounding box's half size (1 = an ellipsoid or more, less =
    // its corners are cut): the mean over 16 directions round its up axis.
    static float CubeRockFill(Node3D root, Aabb bb)
    {
        var reach = new float[16]; var c = bb.GetCenter(); var hs = bb.Size * 0.5f;
        void Walk(Node n, Transform3D xf)
        {
            var x = n is Node3D n3 && n != root ? xf * n3.Transform : xf;
            if (n is MeshInstance3D mi && mi.Mesh != null)
                for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
                {
                    var arr = MeshArrays(mi.Mesh, s);
                    if (arr.Count == 0 || arr[0].VariantType != Variant.Type.PackedVector3Array) continue;
                    foreach (var v in arr[0].AsVector3Array())
                    {
                        var q = (x * v - c) / hs;
                        int sec = (int)((MathF.Atan2(q.Z, q.X) + MathF.PI) / (MathF.PI * 2f) * 16f) & 15;
                        float r = MathF.Sqrt(q.X * q.X + q.Z * q.Z); if (r > reach[sec]) reach[sec] = r;
                    }
                }
            foreach (var ch in n.GetChildren()) Walk(ch, x);
        }
        Walk(root, Transform3D.Identity);
        return Math.Clamp(reach.Average(), 0.6f, 1.2f);
    }

    // The boxes as a custom prefab of `cubePath` prefabs: positions relative to the model's pivot, Unity space (the .map contract).
    string CubeSavePrefab(CubeFitResult fit, string name, string cubePath, out string error, string rockPath = null)
    {
        error = null;
        uint id = pool?.TryGetId(cubePath) ?? 0u;
        if (id == 0u) { error = "that cube prefab is not in the game's prefab list"; return null; }
        var node = PiBuildModel(cubePath, Transform3D.Identity);
        if (node == null) { error = "the cube prefab was not found in the game files"; return null; }
        var bb = CmBounds(node, out int tris);
        node.Free();
        if (tris == 0 || bb.Size.X < 1e-4f || bb.Size.Y < 1e-4f || bb.Size.Z < 1e-4f) { error = "the cube prefab has no mesh"; return null; }
        uint rockId = 0u; Aabb rbb = default; float rockWide = 1f;
        if (fit.Rocks > 0)
        {
            rockId = rockPath != null ? pool?.TryGetId(rockPath) ?? 0u : 0u;
            var rn = rockId != 0u ? PiBuildModel(rockPath, Transform3D.Identity) : null;
            if (rn == null) { error = "the rock prefab was not found in the game files"; return null; }
            rbb = CmBounds(rn, out int rtris);
            if (rtris == 0 || rbb.Size.X < 1e-4f || rbb.Size.Y < 1e-4f || rbb.Size.Z < 1e-4f) { rn.Free(); error = "the rock prefab has no mesh"; return null; }
            rockWide = 1f / CubeRockFill(rn, rbb);   // a rock that does not fill its box sideways is made that much wider
            GD.Print($"[cubes] rock {rockPath}: box {rbb.Size}, centre {rbb.GetCenter()}, {rtris} triangles, widened x{rockWide:F2}");
            rn.Free();
        }
        var file = new PrefabBrushFile();
        foreach (var bx in fit.Boxes)
        {
            var use = bx.Rock ? rbb : bb;
            var s = (bx.Rock ? new Vector3(bx.Size.X * rockWide, bx.Size.Y, bx.Size.Z * rockWide) : bx.Size) / use.Size;
            var basis = new Basis(bx.B.X * s.X, bx.B.Y * s.Y, bx.B.Z * s.Z);
            var origin = bx.C - basis * use.GetCenter();
            UnityRotScale(basis, out var e, out var sc);
            file.prefabs.Add(new PrefabData
            {
                category = "Decor", id = bx.Rock ? rockId : id,
                position = new VectorData(origin.X, origin.Y, -origin.Z), rotation = new VectorData(e.X, e.Y, e.Z), scale = new VectorData(sc.X, sc.Y, sc.Z),
            });
        }
        string dir = Path.Combine(CustomPrefabDir, "models");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"{CmSafe(name)}_{fit.Boxes.Count}{(fit.Rocks > 0 ? "rocks" : "cubes")}.prefab");
        PrefabFile.Save(path, file);
        return path;
    }

    // ------------------------------------------------------------------ the whole conversion, with the progress window
    string _cubeLast = "";
    async void CubeImport(string file, CmOpts o, int count, string cubePath, string rockPath = null, float flat = 0f, float minLen = 0f)
    {
        if (_cmjJob != null) { Notify("Another model is still being processed. Wait for it or cancel it first.", LogWarn); return; }
        string ext = Path.GetExtension(file).ToLowerInvariant(), shortName = Path.GetFileName(file), name = Path.GetFileNameWithoutExtension(file);
        var job = CmJobBegin($"Rebuilding {shortName} from cubes");
        _cubeLast = "running";
        CubeFitResult fit = null; string error = null, saved = null; bool cancelled = false;
        try
        {
            var raw = await CubeLoadRaw(file, ext, o, job);
            fit = await Task.Run(() => CubeFit(raw, count, job, new CubeFitOpts { Rocks = rockPath != null, Flat = flat, MinLen = minLen }));
            if (fit.Boxes.Count == 0) throw new Exception("no cubes could be fitted to it");
            job.Report(0.96f, "Saving the custom prefab");
            saved = CubeSavePrefab(fit, name, cubePath, out error, rockPath);
        }
        catch (Exception ex)
        {
            cancelled = job.Cts.IsCancellationRequested;
            if (!cancelled) { error = ex is OutOfMemoryException ? "there is not enough memory for a model this big" : (ex as AggregateException)?.InnerException?.Message ?? ex.Message; GD.Print($"[cubes] {file}: {ex}"); }
        }
        CmJobEnd(job, false);
        if (cancelled) { _cubeLast = "cancelled"; Notify($"Cancelled the conversion of {shortName}.", LogInfo); return; }
        if (saved == null) { _cubeLast = "FAIL " + error; Notify($"Could not rebuild {shortName} from cubes: {error}", LogWarn); return; }
        var sz = fit.Box.Size;
        string msg = $"{name} rebuilt from {(fit.Rocks > 0 ? $"{fit.Boxes.Count - fit.Rocks:N0} {CubeName(cubePath).ToLowerInvariant()} cubes and {fit.Rocks:N0} rock{(fit.Rocks == 1 ? "" : "s")}" : $"{fit.Boxes.Count:N0} {CubeName(cubePath).ToLowerInvariant()} cubes")}{(rockPath != null && fit.Rocks == 0 ? " (no part of it is round enough for a rock at this number of cubes)" : "")} ({sz.X:0.##} × {sz.Y:0.##} × {sz.Z:0.##} m; the cubes follow its surface within {fit.Deviation * 100f:0.#} cm on average).{(fit.Flats > 0 ? $" {fit.Flats:N0} flat face{(fit.Flats == 1 ? " is" : "s are")} one cube each." : "")}{(fit.Lengthened > 0 ? $" {fit.Lengthened:N0} cubes were made longer, into the model." : "")} It is in the Prefab Library under Custom ▸ models. Click on the map to place it.";
        _cubeLast = $"ok {saved} boxes={fit.Boxes.Count} rocks={fit.Rocks} flats={fit.Flats} longer={fit.Lengthened} edgeP10={fit.MinEdge:F2} edgeP50={fit.MedEdge:F2} asked={fit.Asked} deviation={fit.Deviation:F4} tris={fit.Tris} box={sz}";
        GD.Print("[cubes] " + _cubeLast);
        Notify(msg, LogNotice, null, true);
        RebuildPrefabTree(_search?.Text ?? "");
        if (LoadCustomGroup(saved)) { _customMode = true; if (_status != null) _status.Text = "Custom group armed: LMB places, Insert off, Esc cancels"; }
    }

}
