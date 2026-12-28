using Godot;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Vector2 = Godot.Vector2;
using PD = RustBuild.MapIO.PathData;

namespace RustBuild;

// Road / rail meshes are kept on top of the terrain (PathMesh.cs), so they are rebuilt when the terrain under them
// changes. Once edits pause (600 ms, like the terrain LODs) the height grid is compared with the one the meshes were fitted to,
// and the roads and rails that run over changed ground are rebuilt, a few ms per frame. Paint strokes rebuild terrain chunks
// too but leave the heights alone: nothing is rebuilt for them.
public partial class Main
{
    readonly HashSet<PathViz> _ptfQueue = new();
    readonly ConditionalWeakTable<PD, StrongBox<int>> _ptfBuilt = new();   // path → height revision its mesh was made at
    float[] _ptfH, _ptfOf;   // heights the meshes fit, and the grid they were copied from (a new grid = a new map or size)
    int _ptfRev = -1, _ptfRebuilt; ulong _ptfEditMs;

    void PathMeshBuilt(PD pd) => _ptfBuilt.AddOrUpdate(pd, new StrongBox<int>(_terrHRev));

    // Hook in TerrLodQueue (end of every RebuildChunk).
    void PathTerrainDirty(int cx, int cz) => _ptfEditMs = Time.GetTicksMsec();

    // Hook in TerrLodTick.
    void PathTerrainTick()
    {
        if (_terrH != null && (_ptfRev != _terrHRev || !ReferenceEquals(_ptfOf, _terrH)) && Time.GetTicksMsec() - _ptfEditMs >= 600 && !_sculpting) PathTerrainCompare();
        if (_ptfQueue.Count == 0) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (_ptfQueue.Count > 0 && sw.Elapsed.TotalMilliseconds < 6)
        {
            PathViz pv = null; foreach (var q in _ptfQueue) { pv = q; break; }
            _ptfQueue.Remove(pv);
            if (pv.Mesh == null || !GodotObject.IsInstanceValid(pv.Mesh) || !pv.Mesh.IsInsideTree()) continue;
            RebuildPathViz(pv); _ptfRebuilt++;
        }
        if (_ptfQueue.Count == 0) { GD.Print($"[paths] {_ptfRebuilt} road / rail mesh(es) refit to the edited terrain"); _ptfRebuilt = 0; }
    }

    void PathTerrainCompare()
    {
        int n = _terrSamples, since = _ptfRev; bool fresh = _ptfH == null || !ReferenceEquals(_ptfOf, _terrH) || _ptfH.Length != _terrH.Length;
        _ptfRev = _terrHRev;
        if (fresh) { _ptfQueue.Clear(); _ptfOf = _terrH; _ptfH = (float[])_terrH.Clone(); }
        if (_pathVizes.Count == 0 || _terrScale <= 0f || n < 2) { if (!fresh) System.Array.Copy(_terrH, _ptfH, _ptfH.Length); return; }
        const int B = 8;   // blocks of 8×8 samples
        int bn = (n + B - 1) / B; bool any = fresh;
        var hot = new bool[bn * bn];
        if (fresh) System.Array.Fill(hot, true);
        else
        {
            System.Threading.Tasks.Parallel.For(0, bn, bi =>
            {
                for (int i = bi * B; i < System.Math.Min(n, bi * B + B); i++)
                {
                    if (new System.ReadOnlySpan<float>(_terrH, i * n, n).SequenceEqual(new System.ReadOnlySpan<float>(_ptfH, i * n, n))) continue;
                    for (int j = 0; j < n; j++) if (_terrH[i * n + j] != _ptfH[i * n + j]) hot[bi * bn + j / B] = true;
                    System.Array.Copy(_terrH, i * n, _ptfH, i * n, n);
                    any = true;
                }
            });
        }
        if (!any) return;
        foreach (var pv in _pathVizes)
        {
            if (pv.BlobKind != 0 || pv.Data?.nodes == null || pv.Mesh == null || !GodotObject.IsInstanceValid(pv.Mesh)) continue;
            int kind = PathMeshKind(pv.Data);
            if (kind != 1 && kind != 2 || IsTrailPath(pv.Data)) continue;
            // made since these heights (map load, generators, an edit of the path itself)
            if (_ptfBuilt.TryGetValue(pv.Data, out var b) && b.Value == _terrHRev) continue;
            if (PathOverHot(pv, hot, bn, B * _terrScale)) _ptfQueue.Add(pv);
        }
    }

    // Does the path, with its width and the ground beside it, run over a changed block?
    bool PathOverHot(PathViz pv, bool[] hot, int bn, float cell)
    {
        var nodes = pv.Data.nodes; float r = pv.Data.width * 0.5f + _terrScale * 2f + 4f;
        for (int k = 0; k < nodes.Length; k++)
        {
            var a = nodes[k]; var c = nodes[System.Math.Min(k + 1, nodes.Length - 1)];
            // the spline bulges out of the straight line between two nodes by less than a quarter of its length
            float g = r + 0.25f * new Vector2(c.x - a.x, c.z - a.z).Length();
            int j0 = (int)((System.Math.Min(a.x, c.x) - g + _terrHalf) / cell), j1 = (int)((System.Math.Max(a.x, c.x) + g + _terrHalf) / cell);
            int i0 = (int)((System.Math.Min(-a.z, -c.z) - g + _terrHalf) / cell), i1 = (int)((System.Math.Max(-a.z, -c.z) + g + _terrHalf) / cell);
            for (int i = System.Math.Max(0, i0); i <= System.Math.Min(bn - 1, i1); i++)
                for (int j = System.Math.Max(0, j0); j <= System.Math.Min(bn - 1, j1); j++)
                    if (hot[i * bn + j]) return true;
        }
        return false;
    }

    // The mesh a node drew until now is released at once. Left to the garbage collector it kept its video memory for minutes:
    // the full-resolution ground around the camera alone is 14 MB for every rebuild (moving about, strokes).
    static void MeshSwap(MeshInstance3D mi, ArrayMesh am)
    {
        var old = mi.Mesh;
        mi.Mesh = am;
        if (old is ArrayMesh && old != am) old.Dispose();
    }
}
