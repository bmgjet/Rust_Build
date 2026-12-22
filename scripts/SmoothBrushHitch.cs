using Godot;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// misc24: smooth brush hitch.
// Cause: while a stroke runs the full-resolution terrain patch around the camera (TerrainDetail.cs, 513² vertices) is rebuilt
// every 150 ms on a worker, and each rebuild allocated ~14 MB of new arrays (vertices, normals, heights, indices). They all land
// on the large object heap, so after ~1.5 s of stroke the runtime ran a full (gen 2) collection over the editor's whole managed
// heap: the frame froze for it. The patch buffers are now kept and reused (one build at a time), the index list is cached per
// patch size — a stroke no longer produces large garbage. While a sculpt or paint stroke runs the collector also stays in
// SustainedLowLatency (background collections only, like map loading does), so what little garbage is left can't stop a frame.
public partial class Main
{
    Vector3[] _tdVerts, _tdNorms; float[] _tdHs; int[] _tdIdx; int _tdIdxNx = -1, _tdIdxNz = -1;
    bool _tdNoReuse;   // verifier: the old allocate-every-time behaviour, for before/after timings

    void TdBufs(int vs, out Vector3[] verts, out Vector3[] norms, out float[] hs)
    {
        if (_tdNoReuse) { verts = new Vector3[vs]; norms = new Vector3[vs]; hs = new float[vs]; return; }
        if (_tdVerts == null || _tdVerts.Length != vs) { _tdVerts = new Vector3[vs]; _tdNorms = new Vector3[vs]; _tdHs = new float[vs]; }
        verts = _tdVerts; norms = _tdNorms; hs = _tdHs;
    }

    int[] TdIdx(int nx, int nz)
    {
        if (!_tdNoReuse && _tdIdx != null && _tdIdxNx == nx && _tdIdxNz == nz) return _tdIdx;
        var idx = new int[nx * nz * 6];
        int o = 0;
        for (int i = 0; i < nz; i++)
            for (int j = 0; j < nx; j++)
            {
                int a = i * (nx + 1) + j, b = a + 1, c = a + nx + 1, d = c + 1;   // clockwise from above, as the chunks
                idx[o++] = a; idx[o++] = d; idx[o++] = c;
                idx[o++] = a; idx[o++] = b; idx[o++] = d;
            }
        if (!_tdNoReuse) { _tdIdx = idx; _tdIdxNx = nx; _tdIdxNz = nz; }
        return idx;
    }

    bool _smoothBrushHitchGc; System.Runtime.GCLatencyMode _smoothBrushHitchGcPrev;
    void SmoothBrushHitchGcTick()
    {
        bool on = (_sculpting || _painting || _brushing) && !_tdNoReuse;
        if (on == _smoothBrushHitchGc) return;
        try
        {
            if (on) { _smoothBrushHitchGcPrev = System.Runtime.GCSettings.LatencyMode; System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency; }
            else System.Runtime.GCSettings.LatencyMode = _smoothBrushHitchGcPrev;
        }
        catch { }
        _smoothBrushHitchGc = on;
    }
}
