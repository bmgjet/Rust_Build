using Godot;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Continuous painter strokes. The brush used to be applied once per frame at the cursor only, so a moving stroke was a
// chain of separate dabs as far apart as the cursor moved in a frame: topology / alpha (hard 50 % coverage threshold)
// came out as a row of circles with holes between them, biome / splat as blotches of different strength. Paint Brush and
// Erase now lay dabs along the cursor path at most a quarter of the brush radius apart (each with the frame's stroke rate,
// so the coat no longer depends on how fast the cursor moves); standing still keeps building up as before.
public partial class Main
{
    Vector2 _psLast; object _psStroke;
    bool _psDefer;   // brush25: PaintAt skips its chunk rebuild while a stroke lays its in-between dabs

    // Hook in PaintAtScreen (mouse strokes only; scripted PaintAt callers are unchanged). brush25: every tool (Blend,
    // Replace, Cond. Paint / Erase too), dabs at most half a texel apart for small brushes (a 1-texel brush stepped a whole
    // texel and cut the corners of cells on diagonals), and no 64-dab cap (fast flicks with small brushes left gaps).
    void PaintStrokeTo(float wx, float wz)
    {
        object id = _paintLayerType == 3 ? _topoTouched : _paintLayerType == 4 ? _customTopoTouched : _paintTouched;
        bool fresh = id == null || !ReferenceEquals(id, _psStroke);
        _psStroke = id;
        var p = new Vector2(wx, wz);
        if (!fresh)
        {
            float tex = PaintTexel(_paintLayerType), d = p.DistanceTo(_psLast), sp = Mathf.Max(_paintRadius * 0.25f, tex * 0.5f);
            int n = (int)(d / sp);
            if (n >= 1)
            {
                int rc = (int)System.Math.Ceiling(_paintRadius / tex) * 2 + 1;
                n = System.Math.Min(n, System.Math.Clamp(16_000_000 / (rc * rc), 256, 20000));
                bool outer = _psDefer;   // outer: the verifier batches the rebuild
                _psDefer = true;
                try { for (int k = 1; k <= n; k++) { var q = _psLast.Lerp(p, k / (float)(n + 1)); PaintAt(q.X, q.Y); } }
                finally { _psDefer = outer; }
                if (!outer && _paintLayerType != WaterLayer) PsRebuildChunks(_psLast, p);
            }
        }
        _psLast = p;
        PaintAt(wx, wz);
    }

    // Chunks under the segment a→b grown by the brush radius (RebuildChunksAround for a whole segment, each chunk once).
    void PsRebuildChunks(Vector2 a, Vector2 b)
    {
        if (_chunks == null || _heightRes < 2 || !ChunkColours) return;
        float mpsH = _heightSize / (float)(_heightRes - 1), half = _heightSize * 0.5f;
        int rH = (int)System.Math.Ceiling(_paintRadius / mpsH) + 3 * Step, sc = Step * Chunk;
        int j0 = (int)System.Math.Round((Mathf.Min(a.X, b.X) + half) / mpsH) - rH, j1 = (int)System.Math.Round((Mathf.Max(a.X, b.X) + half) / mpsH) + rH;
        int i0 = (int)System.Math.Round((Mathf.Min(a.Y, b.Y) + half) / mpsH) - rH, i1 = (int)System.Math.Round((Mathf.Max(a.Y, b.Y) + half) / mpsH) + rH;
        int jmin = System.Math.Max(0, j0 / sc), jmax = System.Math.Min(_chunksX - 1, j1 / sc), imin = System.Math.Max(0, i0 / sc), imax = System.Math.Min(_chunksX - 1, i1 / sc);
        for (int cz = imin; cz <= imax; cz++)
            for (int cx = jmin; cx <= jmax; cx++)
                RebuildChunk(cx, cz);
    }
}
