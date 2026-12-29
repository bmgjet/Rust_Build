using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// Terrain chunk LODs (batch 9 perfrender): each 256×256-cell chunk was drawn at full resolution at any distance — 2.1 M
// triangles on a 3500 map, mostly sub-pixel from a flying camera, and the largest GPU cost on a 512 MB iGPU (top view
// 57 → 43 ms). Rebuilt chunks get Godot/meshoptimizer LOD index buffers (PerfMeshLod.cs MeshLods) on a worker thread
// once edits pause; Godot picks a level per chunk below Viewport.MeshLodThreshold (1 px; Low 2, Very Low 4), borders
// stay locked so neighbouring chunks never crack. Render-only: picking / height sampling use the height grid.
public partial class Main
{
    readonly HashSet<(int, int)> _tlodDirty = new();
    ulong _tlodEditMs;
    Task<List<(int cx, int cz, ArrayMesh am, Godot.Collections.Array arr, Godot.Collections.Dictionary lods)>> _tlodTask;
    bool _tlodOff;   // A/B (DebugPerfTerrainLod)
    int _tlodApplied;

    // Counts chunk mesh rebuilds. The height grid _terrH is written only by RecomputeDecimated (and replaced on a map load /
    // resize), and every caller rebuilds chunk meshes right after it, so "no rebuild since the last look" means "the same
    // heights": PerfTick (PerfModes.cs) hashes the grid only when this moved.
    int _ikTerrGen;

    // Hook at the end of RebuildChunk.
    // The chunk's arrays are kept until its levels are made: read back from the graphics card, every chunk under a stroke
    // stopped the editor until the card had finished its frames.
    readonly Dictionary<(int, int), (ArrayMesh am, Godot.Collections.Array arr)> _tlodArr = new();
    void TerrLodQueue(int cx, int cz, ArrayMesh made = null, Godot.Collections.Array arrays = null)
    {
        if (!_tlodOff && arrays != null) _tlodArr[(cx, cz)] = (made, arrays);
        _chunkPatched.Remove((cx, cz));   // TerrainStrokeMesh.cs: a whole mesh again
        TerrLodTouched(cx, cz);
        if (!_tlodOff) _tlodDirty.Add((cx, cz));
    }
    void TerrLodTouched(int cx, int cz)
    {
        _ikTerrGen++;
        TerrainLayerHeightDirty();   // TerrainLayerMat.cs
        PathTerrainDirty(cx, cz);   // PathTerrainFollow.cs
        TerrainDetailDirty();   // TerrainDetail.cs
        _tlodEditMs = Time.GetTicksMsec();
    }

    // PerfTick: 600 ms after the last chunk rebuild (sculpt / paint strokes rebuild chunks every frame) the LOD levels are
    // made off the main thread, then swapped into the same ArrayMesh if the chunk was not rebuilt meanwhile.
    void TerrLodTick()
    {
        TerrainLayerHeightTick(); PtkSub("perf.TerrainLayerHeight");   // TerrainLayerMat.cs
        PathTerrainTick(); PtkSub("perf.PathTerrain");   // PathTerrainFollow.cs
        TerrainDetailTick(); PtkSub("perf.TerrainDetail");   // TerrainDetail.cs
        ChunkPatchSettle();   // TerrainStrokeMesh.cs
        if (_tlodTask != null)
        {
            if (!_tlodTask.IsCompleted) return;
            var t = _tlodTask; _tlodTask = null;
            if (t.IsCompletedSuccessfully)
                foreach (var (cx, cz, am, arr, lods) in t.Result)
                {
                    if (lods == null || _chunks == null || cx >= _chunks.GetLength(0) || cz >= _chunks.GetLength(1)) continue;
                    var mi = _chunks[cx, cz];
                    if (mi == null || !GodotObject.IsInstanceValid(mi) || mi.Mesh != am || am.GetSurfaceCount() != 1 || _chunkPatched.ContainsKey((cx, cz))) continue;   // rebuilt meanwhile: queued again
                    am.ClearSurfaces();
                    am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr, null, lods);
                    _tlodApplied++;
                }
        }
        if (_tlodDirty.Count == 0 || Time.GetTicksMsec() - _tlodEditMs < 600 || _chunks == null) return;
        var work = new List<(int, int, ArrayMesh, Godot.Collections.Array)>();
        foreach (var (cx, cz) in _tlodDirty)
            if (cx < _chunks.GetLength(0) && cz < _chunks.GetLength(1) && _chunks[cx, cz]?.Mesh is ArrayMesh am && am.GetSurfaceCount() == 1)
                work.Add((cx, cz, am, _tlodArr.TryGetValue((cx, cz), out var kept) && kept.am == am ? kept.arr : am.SurfaceGetArrays(0)));
        _tlodDirty.Clear(); _tlodArr.Clear();
        if (work.Count == 0) return;
        _tlodTask = Task.Run(() =>
        {
            var res = new (int, int, ArrayMesh, Godot.Collections.Array, Godot.Collections.Dictionary)[work.Count];
            Parallel.For(0, work.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, System.Environment.ProcessorCount / 2) }, i =>
            {
                var (cx, cz, am, arr) = work[i];
                res[i] = (cx, cz, am, arr, MeshLods(arr));
            });
            return res.ToList();
        });
    }

    // Verifier / A/B: terrain chunks with LOD levels, waits for pending work; on=false strips them (until the next rebuild).
    public string DebugPerfTerrainLod(bool on)
    {
        _tlodOff = !on;
        if (_chunks == null) return "no terrain";
        _tlodTask?.Wait();
        _tlodEditMs = 0;
        int n = 0, withLod = 0, levels = 0;
        for (int cz = 0; cz < _chunks.GetLength(1); cz++)
            for (int cx = 0; cx < _chunks.GetLength(0); cx++)
            {
                if (_chunks[cx, cz]?.Mesh is not ArrayMesh am || am.GetSurfaceCount() != 1) continue;
                n++;
                if (on) _tlodDirty.Add((cx, cz));
                else if (TerrLodLevels(am) > 0) { var arr = am.SurfaceGetArrays(0); am.ClearSurfaces(); am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr); }
            }
        if (on) { TerrLodTick(); _tlodTask?.Wait(); TerrLodTick(); }
        for (int cz = 0; cz < _chunks.GetLength(1); cz++)
            for (int cx = 0; cx < _chunks.GetLength(0); cx++)
                if (_chunks[cx, cz]?.Mesh is ArrayMesh am && am.GetSurfaceCount() == 1) { int l = TerrLodLevels(am); levels += l; if (l > 0) withLod++; }
        bool ok = on ? withLod == n && n > 0 : withLod == 0;
        // seams: every border vertex of a chunk must survive in every LOD level (else neighbours at other levels crack)
        string seam = "";
        if (_chunks[0, 0]?.Mesh is ArrayMesh m0 && m0.GetSurfaceCount() == 1)
        {
            var arr = m0.SurfaceGetArrays(0);
            var v = arr[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            float x0 = v.Min(p => p.X), x1 = v.Max(p => p.X), z0 = v.Min(p => p.Z), z1 = v.Max(p => p.Z);
            var border = Enumerable.Range(0, v.Length).Where(i => v[i].X <= x0 || v[i].X >= x1 || v[i].Z <= z0 || v[i].Z >= z1).ToHashSet();
            var lods = MeshLods(arr);
            int lost = 0, lv = 0;
            if (lods != null)
                foreach (var kv in lods)
                {
                    lv++;
                    var used = kv.Value.AsInt32Array().ToHashSet();
                    lost += border.Count(b => !used.Contains(b));
                }
            if (lods == null || lost > 0) ok = false;
            seam = $" border={border.Count} lost={lost} over {lv} levels";
        }
        return $"{(ok ? "ok" : "FAIL")} lod={on} chunks={n} withLod={withLod} levels={levels} applied={_tlodApplied}{seam}";
    }

    static int TerrLodLevels(ArrayMesh am) => RenderingServer.MeshGetSurface(am.GetRid(), 0).TryGetValue("lods", out var lv) ? lv.AsGodotArray().Count : 0;
}
