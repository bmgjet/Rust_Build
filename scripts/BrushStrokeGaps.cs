using Godot;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Brushes that skipped cells (brush25). "Some pixels I can't paint, the brush jumps over that position":
//  • The terrain pick (RayTerrain) marched the ray against the nearest height sample, a staircase of 4-texel steps, and
//    took the first sample under the ground as the hit: the point landed on a step riser and ground just behind each step
//    (looking downhill) or a band of up to ~t/50 m along the ray could never be under the cursor. It now marches the
//    drawn surface (chunk triangles / full-res patch) and bisects to it.
//  • The painters put texel k's centre on the grid line (Round) while the terrain, the overlays and the game read texel k
//    as the cell [k, k+1) (Floor): the cell under the cursor was the neighbour half the time. Sculpt truncated to the
//    vertex below instead of the nearest one.
//  • Height brushes had no stroke interpolation at all (one dab per frame): fast strokes were a row of separate dabs.
//    They now lay dabs along the cursor path like the painter, every op except Bridge / Hydraulic / MeshStamp.
//  • Painter strokes (PainterStrokes.cs): dabs at most half a texel apart for small brushes, every tool, no 64-dab cap.
public partial class Main
{
    Vector2 _skLast; object _skStroke;
    bool _skDefer; int _skI0, _skI1, _skJ0, _skJ1;

    // RayTerrain hook: the ray is above the surface at t0 and under it at t1.
    Vector3 RayRefine(Vector3 o, Vector3 d, float t0, float t1)
    {
        for (int k = 0; k < 24 && t1 - t0 > 1e-4f; k++)
        {
            float tm = (t0 + t1) * 0.5f; var q = o + d * tm;
            if (q.Y <= DrawnTerrainY(q.X, q.Z)) t1 = tm; else t0 = tm;
        }
        var p = o + d * t1;
        return new Vector3(p.X, DrawnTerrainY(p.X, p.Z), p.Z);
    }

    // SculptAt hook while _skDefer: grow the dirty height rect instead of rebuilding chunks per dab.
    void SkDeferMark(int ci, int cj, int r)
    {
        _skI0 = System.Math.Min(_skI0, ci - r); _skI1 = System.Math.Max(_skI1, ci + r);
        _skJ0 = System.Math.Min(_skJ0, cj - r); _skJ1 = System.Math.Max(_skJ1, cj + r);
    }

    // SculptAtScreen hook: dabs along the cursor path (each with the frame's rate, like the painter), one rebuild.
    void SculptStrokeTo(float wx, float wz, float delta)
    {
        object id = _sculptTouched;
        bool fresh = id == null || !ReferenceEquals(id, _skStroke);
        _skStroke = id;
        var p = new Vector2(wx, wz);
        int n = 0;
        if (!fresh && _sculptOp != 11 && _sculptOp != 12 && _sculptOp != 15 && _heightRaw != null)
        {
            float tex = HeightTexel, sp = Mathf.Max(_sculptRadius * 0.25f, tex * 0.5f);
            n = (int)(p.DistanceTo(_skLast) / sp);
            int rc = (int)System.Math.Ceiling(_sculptRadius / tex) * 2 + 1;
            n = System.Math.Min(n, System.Math.Clamp(16_000_000 / (rc * rc), 256, 20000));
        }
        if (n < 1) { _skLast = p; SculptAt(wx, wz, delta); return; }
        var a = _skLast; var smudge = _smudgeDelta; bool outer = _skDefer;   // outer: the verifier batches the rebuild
        _smudgeDelta = smudge / (n + 1);
        _skDefer = true; if (!outer) { _skI0 = _skJ0 = int.MaxValue; _skI1 = _skJ1 = int.MinValue; }
        try
        {
            for (int k = 1; k <= n; k++) { var q = a.Lerp(p, k / (float)(n + 1)); SculptAt(q.X, q.Y, delta); }
            SculptAt(wx, wz, delta);
        }
        finally { _skDefer = outer; _smudgeDelta = smudge; }
        _skLast = p;
        if (outer || _skI0 > _skI1) return;
        RecomputeDecimated();
        int sc = Step * Chunk, m = 3 * Step;
        int jmin = System.Math.Max(0, (_skJ0 - m) / sc), jmax = System.Math.Min(_chunksX - 1, System.Math.Max(0, _skJ1 + m) / sc);
        int imin = System.Math.Max(0, (_skI0 - m) / sc), imax = System.Math.Min(_chunksX - 1, System.Math.Max(0, _skI1 + m) / sc);
        for (int cz = imin; cz <= imax; cz++)
            for (int cx = jmin; cx <= jmax; cx++)
                RebuildChunk(cx, cz);
    }


    // Screenshot set-up: a hill, the camera looking down its side, and size-1 Road topology zig-zags painted through the
    // screen pick at 3 speeds (overlay on). on = false undoes it and leaves the painter.
    int _brushStrokeGapsShotUndo = -1;

    // Strokes (start, end, frames) on a grid around `o`: 16 directions × the speeds (texels per frame), jittered off the grid.
    static List<(Vector2 a, Vector2 b, int frames)> BrushStrokeGapsStrokes(Vector2 o, float tex, float[] speeds, System.Random rng, int dirs, int cols)
    {
        var l = new List<(Vector2, Vector2, int)>();
        float len = 30f * tex, cell = 40f * tex; int rows = (speeds.Length * dirs + cols - 1) / cols, i = 0;
        for (int s = 0; s < speeds.Length; s++)
            for (int d = 0; d < dirs; d++, i++)
            {
                float ang = d * Mathf.Pi / dirs + 0.05f + (float)rng.NextDouble() * 0.1f;
                var c = o + new Vector2((i % cols - cols / 2 + 0.5f) * cell, (i / cols - rows / 2 + 0.5f) * cell) + new Vector2((float)rng.NextDouble(), (float)rng.NextDouble()) * tex;
                var dv = new Vector2(Mathf.Cos(ang), Mathf.Sin(ang)) * len * 0.5f;
                int frames = System.Math.Max(2, (int)System.Math.Ceiling(len / (speeds[s] * tex)) + 1);
                l.Add((c - dv, c + dv, frames));
            }
        return l;
    }

    // Cells (texel centres; height vertices when vertexGrid) within 0.4 texel of segment a-b, one texel in from both ends.
    static void BrushStrokeGapsCells(Vector2 a, Vector2 b, int res, float size, bool vertexGrid, System.Action<int, int> f)
    {
        float tex = vertexGrid ? size / (res - 1) : size / res, half = size * 0.5f, off = vertexGrid ? 0f : 0.5f;
        var ab = b - a; float L = ab.Length(); if (L < 3f * tex) return;
        var dir = ab / L;
        int c0 = (int)((Mathf.Min(a.X, b.X) + half) / tex) - 2, c1 = (int)((Mathf.Max(a.X, b.X) + half) / tex) + 2;
        int r0 = (int)((Mathf.Min(a.Y, b.Y) + half) / tex) - 2, r1 = (int)((Mathf.Max(a.Y, b.Y) + half) / tex) + 2;
        for (int row = System.Math.Max(0, r0); row <= System.Math.Min(res - 1, r1); row++)
            for (int col = System.Math.Max(0, c0); col <= System.Math.Min(res - 1, c1); col++)
            {
                var p = new Vector2((col + off) * tex - half, (row + off) * tex - half) - a;
                float t = p.Dot(dir); if (t < tex || t > L - tex) continue;
                if (System.Math.Abs(p.X * dir.Y - p.Y * dir.X) <= 0.4f * tex) f(col, row);
            }
    }
}
