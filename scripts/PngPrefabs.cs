using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// misc23: Create Prefabs from PNG makes far fewer cubes.
//  • Merge: every pixel of a colour is covered by maximal same-colour rectangles grown from each pixel (three growth orders),
//    then a lazy greedy set cover picks the rectangle covering the most still-uncovered pixels (rectangles may overlap,
//    which an exact row-by-row split can't do).
//  • Angled cubes: the same search on grids turned by 5°…85° (plus the pixel-art slopes 1:2, 1:3) with half-pixel cells and
//    an edge tolerance (share of the cube allowed over other colours), so a slanted edge or a diagonal line becomes a few
//    turned cubes instead of a staircase. Only used when X and Z scale are equal (a turned cube can't shear).
//  • Overlapping cubes get their own 2 mm height step (no z-fighting); straight cubes sit above turned ones, so a turned
//    cube's overhang onto another colour is hidden under that colour.
//  • The result with the fewest cubes is kept (old row merge, straight cover, angled cover). The preview draws the cubes
//    themselves; the status shows the count before → after and how much the result differs from the colour-snapped image.
public partial class Main
{
    sealed class PngRect { public int slot; public double cx, cy, a, b, deg; public bool angled; public int bx0, by0, bx1, by1; public int level; }

    static readonly double[] PngAngles = Enumerable.Range(1, 17).Select(i => i * 5.0)
        .Concat(new[] { 26.5650512, 63.4349488, 18.4349488, 71.5650512 }).ToArray();
    const int PngAngledMaxPixels = 300 * 300, PngAngledMinGain = 4;

    // res.cubes holds the classic row-merge cubes (no background yet). Replaces them with the best cover.
    static void PngOptimise(PngResult res, int[] map, int W, int H, int bg, int[] palRgb, int[] pal, PngOpts o)
    {
        res.before = res.cubes.Count;
        if (!o.Optimise || res.cubes.Count == 0) return;
        bool square = Mathf.Abs(o.Scale.X - o.Scale.Z) <= 0.01f * Mathf.Max(o.Scale.X, o.Scale.Z);
        bool angled = o.Angled;
        if (angled && !square) { angled = false; res.warn = "Turned cubes are off: Scale X and Z must be the same to turn cubes."; }
        if (angled && W * H > PngAngledMaxPixels) { angled = false; res.warn = $"Turned cubes are off for images over {PngAngledMaxPixels:N0} pixels ({W}×{H}): lower Width / Height."; }
        var straight = PngCover(map, W, H, bg, palRgb, o.Likeness, false, 0);
        var best = straight;
        if (angled)
        {
            var ang = PngCover(map, W, H, bg, palRgb, o.Likeness, true, o.AngleTol / 100.0);
            if (ang.Count < best.Count) best = ang;
        }
        if (best.Count >= res.cubes.Count) return;   // the row merge was already as good
        PngLevels(best);
        var sc = o.Scale;
        res.cubes = best.Select(r => new PngCube
        {
            pal = pal[r.slot], ux = (float)Math.Round(r.cy * sc.X, 4), uy = 1f + 0.002f * r.level, uz = (float)Math.Round(r.cx * sc.Z, 4),
            sx = (float)(2 * r.b * sc.X), sy = sc.Y, sz = (float)(2 * r.a * sc.Z), ry = (float)r.deg,
            pxCx = r.cx, pxCy = r.cy, pxA = r.a, pxB = r.b,
        }).ToList();
        res.angled = best.Count(r => r.angled);
    }

    // Cover every non-background pixel with rectangles of its own colour.
    static List<PngRect> PngCover(int[] map, int W, int H, int bg, int[] palRgb, int likeness, bool angled, double tol)
    {
        var covered = new bool[W * H];
        var outRects = new List<PngRect>();
        int nSlots = palRgb.Length;
        bool Same(int a, int b) => a == b || ColorsMatch(palRgb[a], palRgb[b], likeness);
        for (int s = 0; s < nSlots; s++)
        {
            if (s == bg) continue;
            // pixels of this colour still to cover
            int x0 = W, y0 = H, x1 = -1, y1 = -1, n = 0;
            var good = new bool[W * H];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int i = y * W + x, m = map[i];
                    if (m < 0 || m == bg || covered[i] || !Same(m, s)) continue;
                    good[i] = true; n++;
                    if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y;
                }
            if (n == 0) continue;
            var cands = new List<PngRect>();
            PngStraightCands(good, W, x0, y0, x1, y1, s, cands);
            if (angled)
                foreach (var deg in PngAngles) PngAngledCands(good, W, H, x0, y0, x1, y1, s, deg, tol, cands);
            // lazy greedy set cover
            var pq = new PriorityQueue<int, long>();
            for (int c = 0; c < cands.Count; c++) { int f = PngFresh(cands[c], good, covered, W, H, false); if (f > 0) pq.Enqueue(c, -PngPrio(cands[c], f)); }
            while (pq.TryDequeue(out int c, out long negPrio))
            {
                var r = cands[c];
                int f = PngFresh(r, good, covered, W, H, false);
                if (f == 0 || (r.angled && f < PngAngledMinGain)) continue;
                long p = PngPrio(r, f);
                if (pq.TryPeek(out _, out long nextNeg) && p < -nextNeg) { pq.Enqueue(c, -p); continue; }
                PngFresh(r, good, covered, W, H, true);
                outRects.Add(r);
            }
        }
        return outRects;
    }
    static long PngPrio(PngRect r, int fresh) => fresh * 2L + (r.angled ? 0 : 1);   // ties: straight cubes (exact) first

    // pixels of the colour inside r (pixel centre inside) that are not covered yet; mark = cover them
    static int PngFresh(PngRect r, bool[] good, bool[] covered, int W, int H, bool mark)
    {
        int n = 0;
        double rad = r.deg * Math.PI / 180.0, cu = Math.Cos(rad), su = Math.Sin(rad);
        for (int y = Math.Max(0, r.by0); y <= Math.Min(H - 1, r.by1); y++)
            for (int x = Math.Max(0, r.bx0); x <= Math.Min(W - 1, r.bx1); x++)
            {
                int i = y * W + x;
                if (!good[i] || covered[i]) continue;
                if (r.angled)
                {
                    double dx = x + 0.5 - r.cx, dy = y + 0.5 - r.cy;
                    double du = dx * cu + dy * su, dv = -dx * su + dy * cu;
                    if (Math.Abs(du) > r.a || Math.Abs(dv) > r.b) continue;
                }
                n++;
                if (mark) covered[i] = true;
            }
        return n;
    }

    // straight rectangles (whole pixels, no tolerance) grown from every pixel not inside an earlier one
    static void PngStraightCands(bool[] good, int W, int x0, int y0, int x1, int y1, int slot, List<PngRect> cands)
    {
        int bw = x1 - x0 + 1, bh = y1 - y0 + 1;
        var ps = new int[(bw + 1) * (bh + 1)];
        for (int y = 0; y < bh; y++)
        {
            int row = 0;
            for (int x = 0; x < bw; x++) { if (good[(y + y0) * W + x + x0]) row++; ps[(y + 1) * (bw + 1) + x + 1] = ps[y * (bw + 1) + x + 1] + row; }
        }
        int Sum(int i0, int j0, int i1, int j1) => ps[(j1 + 1) * (bw + 1) + i1 + 1] - ps[j0 * (bw + 1) + i1 + 1] - ps[(j1 + 1) * (bw + 1) + i0] + ps[j0 * (bw + 1) + i0];
        bool Full(int i0, int j0, int i1, int j1) => i0 >= 0 && j0 >= 0 && i1 < bw && j1 < bh && Sum(i0, j0, i1, j1) == (i1 - i0 + 1) * (j1 - j0 + 1);
        var claimed = new bool[bw * bh];
        var seen = new HashSet<long>();
        for (int j = 0; j < bh; j++)
            for (int i = 0; i < bw; i++)
            {
                if (claimed[j * bw + i] || !good[(j + y0) * W + i + x0]) continue;
                for (int order = 0; order < 3; order++)
                {
                    int a0 = i, a1 = i, b0 = j, b1 = j;
                    PngGrow(ref a0, ref b0, ref a1, ref b1, order, (p, q, r, t) => Full(p, q, r, t));
                    if (order == 0) for (int q = b0; q <= b1; q++) for (int p = a0; p <= a1; p++) claimed[q * bw + p] = true;
                    long key = ((long)a0 << 48) | ((long)b0 << 32) | ((long)a1 << 16) | (uint)b1;
                    if (!seen.Add(key)) continue;
                    cands.Add(new PngRect { slot = slot, cx = x0 + (a0 + a1 + 1) / 2.0, cy = y0 + (b0 + b1 + 1) / 2.0, a = (a1 - a0 + 1) / 2.0, b = (b1 - b0 + 1) / 2.0, bx0 = x0 + a0, by0 = y0 + b0, bx1 = x0 + a1, by1 = y0 + b1 });
                }
            }
    }

    // grow [a0,a1]×[b0,b1] one row / column at a time while ok(new rect, added strip) holds.
    // order 0: the side adding most cells first; 1: across (x) to the end, then down (y); 2: y first, then x.
    static void PngGrow(ref int a0, ref int b0, ref int a1, ref int b1, int order, Func<int, int, int, int, bool> ok)
    {
        for (int guard = 0; guard < 100000; guard++)
        {
            int best = -1, bestAdd = 0;
            for (int d = 0; d < 4; d++)
            {
                if (order == 1 && d >= 2 && (ok(a0 - 1, b0, a1, b1) || ok(a0, b0, a1 + 1, b1))) continue;
                if (order == 2 && d < 2 && (ok(a0, b0 - 1, a1, b1) || ok(a0, b0, a1, b1 + 1))) continue;
                int na0 = a0, nb0 = b0, na1 = a1, nb1 = b1;
                if (d == 0) na0--; else if (d == 1) na1++; else if (d == 2) nb0--; else nb1++;
                if (!ok(na0, nb0, na1, nb1)) continue;
                int add = d < 2 ? b1 - b0 + 1 : a1 - a0 + 1;
                if (add > bestAdd) { bestAdd = add; best = d; }
            }
            if (best < 0) return;
            if (best == 0) a0--; else if (best == 1) a1++; else if (best == 2) b0--; else b1++;
        }
    }

    // rectangles on a grid turned by deg (half-pixel cells), allowed tol share of cells over other colours
    static void PngAngledCands(bool[] good, int W, int H, int x0, int y0, int x1, int y1, int slot, double deg, double tol, List<PngRect> cands)
    {
        const double h = 0.5;
        double rad = deg * Math.PI / 180.0, cu = Math.Cos(rad), su = Math.Sin(rad);
        double ox = (x0 + x1 + 1) / 2.0, oy = (y0 + y1 + 1) / 2.0;
        double umin = double.MaxValue, umax = double.MinValue, vmin = double.MaxValue, vmax = double.MinValue;
        foreach (var (px, py) in new[] { (x0, y0), (x1 + 1, y0), (x0, y1 + 1), (x1 + 1, y1 + 1) })
        {
            double dx = px - ox, dy = py - oy, u = dx * cu + dy * su, v = -dx * su + dy * cu;
            umin = Math.Min(umin, u); umax = Math.Max(umax, u); vmin = Math.Min(vmin, v); vmax = Math.Max(vmax, v);
        }
        int NI = (int)Math.Ceiling((umax - umin) / h) + 1, NJ = (int)Math.Ceiling((vmax - vmin) / h) + 1;
        if ((long)NI * NJ > 6_000_000) return;
        var ps = new int[(NI + 1) * (NJ + 1)];
        var pf = new int[(NI + 1) * (NJ + 1)];   // cells farther than PngEdgeReach from every pixel of the colour: never covered
        for (int j = 0; j < NJ; j++)
        {
            int row = 0, frow = 0; double v = vmin + (j + 0.5) * h;
            for (int i = 0; i < NI; i++)
            {
                double u = umin + (i + 0.5) * h;
                double px = ox + u * cu - v * su, py = oy + u * su + v * cu;
                int ix = (int)Math.Floor(px), iy = (int)Math.Floor(py);
                if (ix >= 0 && iy >= 0 && ix < W && iy < H && good[iy * W + ix]) row++;
                else if (!PngNearGood(good, W, H, px, py, ix, iy)) frow++;
                ps[(j + 1) * (NI + 1) + i + 1] = ps[j * (NI + 1) + i + 1] + row;
                pf[(j + 1) * (NI + 1) + i + 1] = pf[j * (NI + 1) + i + 1] + frow;
            }
        }
        int Sum(int i0, int j0, int i1, int j1) => ps[(j1 + 1) * (NI + 1) + i1 + 1] - ps[j0 * (NI + 1) + i1 + 1] - ps[(j1 + 1) * (NI + 1) + i0] + ps[j0 * (NI + 1) + i0];
        int ra0 = 0, rb0 = 0, ra1 = 0, rb1 = 0;
        bool Ok(int i0, int j0, int i1, int j1)
        {
            if (i0 < 0 || j0 < 0 || i1 >= NI || j1 >= NJ) return false;
            int area = (i1 - i0 + 1) * (j1 - j0 + 1), g = Sum(i0, j0, i1, j1);
            if (area - g > tol * area) return false;
            if (pf[(j1 + 1) * (NI + 1) + i1 + 1] - pf[j0 * (NI + 1) + i1 + 1] - pf[(j1 + 1) * (NI + 1) + i0] + pf[j0 * (NI + 1) + i0] > 0) return false;
            // the added strip must be mostly this colour (no creeping along an edge)
            int si0 = i0, sj0 = j0, si1 = i1, sj1 = j1;
            if (i0 < ra0) si1 = i0; else if (i1 > ra1) si0 = i1; else if (j0 < rb0) sj1 = j0; else if (j1 > rb1) sj0 = j1;
            int sa = (si1 - si0 + 1) * (sj1 - sj0 + 1), sg = Sum(si0, sj0, si1, sj1);
            return sg * 2 >= sa + (tol <= 0 ? sa : 0);
        }
        var claimed = new bool[W * H];
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                int idx = y * W + x;
                if (!good[idx] || claimed[idx]) continue;
                double dx = x + 0.5 - ox, dy = y + 0.5 - oy;
                int si = (int)Math.Floor((dx * cu + dy * su - umin) / h), sj = (int)Math.Floor((-dx * su + dy * cu - vmin) / h);
                if (si < 0 || sj < 0 || si >= NI || sj >= NJ || Sum(si, sj, si, sj) == 0) continue;
                ra0 = si; ra1 = si; rb0 = sj; rb1 = sj;
                // grow; Ok() reads the current rect from ra/rb to find the added strip
                for (int guard = 0; guard < 100000; guard++)
                {
                    int best = -1, bestAdd = 0;
                    for (int d = 0; d < 4; d++)
                    {
                        int na0 = ra0, nb0 = rb0, na1 = ra1, nb1 = rb1;
                        if (d == 0) na0--; else if (d == 1) na1++; else if (d == 2) nb0--; else nb1++;
                        if (!Ok(na0, nb0, na1, nb1)) continue;
                        int add = d < 2 ? rb1 - rb0 + 1 : ra1 - ra0 + 1;
                        if (add > bestAdd) { bestAdd = add; best = d; }
                    }
                    if (best < 0) break;
                    if (best == 0) ra0--; else if (best == 1) ra1++; else if (best == 2) rb0--; else rb1++;
                }
                double uc = umin + (ra0 + ra1 + 1) * h / 2, vc = vmin + (rb0 + rb1 + 1) * h / 2;
                var r = new PngRect { slot = slot, angled = true, deg = deg, a = (ra1 - ra0 + 1) * h / 2, b = (rb1 - rb0 + 1) * h / 2, cx = ox + uc * cu - vc * su, cy = oy + uc * su + vc * cu };
                double ex = Math.Abs(r.a * cu) + Math.Abs(r.b * su), ey = Math.Abs(r.a * su) + Math.Abs(r.b * cu);
                r.bx0 = (int)Math.Floor(r.cx - ex); r.bx1 = (int)Math.Ceiling(r.cx + ex); r.by0 = (int)Math.Floor(r.cy - ey); r.by1 = (int)Math.Ceiling(r.cy + ey);
                // claim the pixels inside so they don't seed the same rectangle again
                int inside = 0;
                for (int yy = Math.Max(0, r.by0); yy <= Math.Min(H - 1, r.by1); yy++)
                    for (int xx = Math.Max(0, r.bx0); xx <= Math.Min(W - 1, r.bx1); xx++)
                    {
                        double ddx = xx + 0.5 - r.cx, ddy = yy + 0.5 - r.cy;
                        if (Math.Abs(ddx * cu + ddy * su) > r.a || Math.Abs(-ddx * su + ddy * cu) > r.b) continue;
                        if (good[yy * W + xx]) { claimed[yy * W + xx] = true; inside++; }
                    }
                claimed[idx] = true;
                if (inside >= PngAngledMinGain) cands.Add(r);
            }
    }

    // a turned cube may only stick out over another colour where it smooths a step: within PngEdgeReach of this colour
    const double PngEdgeReach = 0.5;
    static bool PngNearGood(bool[] good, int W, int H, double px, double py, int ix, int iy)
    {
        for (int y = iy - 1; y <= iy + 1; y++)
            for (int x = ix - 1; x <= ix + 1; x++)
            {
                if (x < 0 || y < 0 || x >= W || y >= H || !good[y * W + x]) continue;
                double dx = Math.Max(0, Math.Max(x - px, px - (x + 1))), dy = Math.Max(0, Math.Max(y - py, py - (y + 1)));
                if (dx * dx + dy * dy <= PngEdgeReach * PngEdgeReach) return true;
            }
        return false;
    }

    // height steps: a cube sits one 2 mm step above every earlier overlapping cube of its band; turned cubes below straight ones
    static void PngLevels(List<PngRect> rects)
    {
        const int B = 8;
        int Assign(IEnumerable<PngRect> band)
        {
            var grid = new Dictionary<long, List<PngRect>>();
            int maxL = -1;
            foreach (var r in band)
            {
                var used = new HashSet<int>();
                for (int gy = Math.Max(0, r.by0) / B; gy <= Math.Max(0, r.by1) / B; gy++)
                    for (int gx = Math.Max(0, r.bx0) / B; gx <= Math.Max(0, r.bx1) / B; gx++)
                        if (grid.TryGetValue(((long)gx << 32) | (uint)gy, out var l))
                            foreach (var q in l)
                                if (q.bx0 <= r.bx1 && r.bx0 <= q.bx1 && q.by0 <= r.by1 && r.by0 <= q.by1) used.Add(q.level);
                int lv = 0; while (used.Contains(lv) && lv < 15) lv++;
                r.level = lv; maxL = Math.Max(maxL, lv);
                for (int gy = Math.Max(0, r.by0) / B; gy <= Math.Max(0, r.by1) / B; gy++)
                    for (int gx = Math.Max(0, r.bx0) / B; gx <= Math.Max(0, r.bx1) / B; gx++)
                    {
                        long k = ((long)gx << 32) | (uint)gy;
                        if (!grid.TryGetValue(k, out var l)) grid[k] = l = new();
                        l.Add(r);
                    }
            }
            return maxL;
        }
        int la = Assign(rects.Where(r => r.angled));
        Assign(rects.Where(r => !r.angled));
        foreach (var r in rects) if (!r.angled) r.level += la + 1;
    }
    // Draw the cubes (pixel space, f samples per pixel) in height order; returns the image (unrotated back) and the share
    // of samples whose colour differs from the colour-snapped image.
    static Image PngRender(PngResult res, int[] map, int W, int H, int bg, int[] pal, int f, out double differs)
    {
        int RW = W * f, RH = H * f;
        var buf = new int[RW * RH];   // palette index + 1, 0 = nothing
        foreach (var c in res.cubes.OrderBy(c => c.bg ? -1f : c.uy))
        {
            double cx = c.pxCx, cy = c.pxCy, a = c.pxA, b = c.pxB, rad = c.ry * Math.PI / 180.0, cu = Math.Cos(rad), su = Math.Sin(rad);
            double ex = Math.Abs(a * cu) + Math.Abs(b * su), ey = Math.Abs(a * su) + Math.Abs(b * cu);
            int sx0 = Math.Max(0, (int)Math.Floor((cx - ex) * f)), sx1 = Math.Min(RW - 1, (int)Math.Ceiling((cx + ex) * f));
            int sy0 = Math.Max(0, (int)Math.Floor((cy - ey) * f)), sy1 = Math.Min(RH - 1, (int)Math.Ceiling((cy + ey) * f));
            for (int sy = sy0; sy <= sy1; sy++)
                for (int sx = sx0; sx <= sx1; sx++)
                {
                    double dx = (sx + 0.5) / f - cx, dy = (sy + 0.5) / f - cy;
                    if (Math.Abs(dx * cu + dy * su) > a || Math.Abs(-dx * su + dy * cu) > b) continue;
                    buf[sy * RW + sx] = c.pal + 1;
                }
        }
        long diff = 0;
        var px = new byte[RW * RH * 4];
        for (int sy = 0; sy < RH; sy++)
            for (int sx = 0; sx < RW; sx++)
            {
                int k = sy * RW + sx, m = map[(sy / f) * W + sx / f];
                int want = m < 0 ? 0 : pal[m] + 1;
                if (buf[k] != want) diff++;
                if (buf[k] == 0) continue;
                var cc = PngPalette[buf[k] - 1].c;
                px[k * 4] = (byte)cc.R8; px[k * 4 + 1] = (byte)cc.G8; px[k * 4 + 2] = (byte)cc.B8; px[k * 4 + 3] = 255;
            }
        differs = diff / (double)(RW * RH);
        var img = Image.CreateFromData(RW, RH, false, Image.Format.Rgba8, px);
        img.Rotate90(ClockDirection.Counterclockwise);
        return img;
    }
}
