using Godot;
using AssetStudio;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GameObject = AssetStudio.GameObject;
using ASM = AssetStudio.Mesh;
using ASM2D = AssetStudio.Texture2D;
using ASMMat = AssetStudio.Material;

namespace RustBuild;

// First placement of a prefab (batch 15 place15). Building a prefab the editor has not drawn yet parsed every mesh,
// material and texture of it on the main thread (gas station 0.2 s, trainyard 2.9 s). Before such a build the prefab's
// GameObject tree is walked level by level on all cores (BundleIO concurrent mode, as the map-load warm-up): components
// parsed, meshes converted to Godot arrays, textures decoded (kept mips only) — Recurse then only uploads and makes nodes.
// Batches (paste, custom prefabs, CopyPaste, MCP) warm all their distinct prefabs together first.
public partial class Main
{
    readonly HashSet<(SerializedFile, long)> _pwDone = new();
    readonly List<(SerializedFile, long)> _pwMeshKeys = new();
    readonly List<(SerializedFile, long, bool)> _pwTexKeys = new();
    bool _pwOff;
    int _pwRuns, _pwTexMiss; double _pwMs;


    bool PwUsable => !_pwOff && bundles != null && System.Environment.CurrentManagedThreadId == PtMainThread && !_mapBuilding && !MapLoading && PerfThreads() > 1;

    // Builder hook (after the template check): warm this prefab's assets on all cores the first time it is built.
    void PlaceWarmRoot(GameObject root)
    {
        if (root == null || !PwUsable || _pwDone.Contains((root.assetsFile, root.m_PathID))) return;
        PlaceWarmBatch(new[] { root });
    }

    // Batch callers: every distinct prefab of the batch in one parallel pass.
    void PlaceWarmPaths(IEnumerable<string> paths)
    {
        if (!PwUsable || paths == null) return;
        var roots = new List<GameObject>();
        foreach (var p in paths.Distinct())
        {
            var go = string.IsNullOrEmpty(p) ? null : bundles.ResolveGameObject(p);
            if (go != null && !_pwDone.Contains((go.assetsFile, go.m_PathID))) roots.Add(go);
        }
        if (roots.Count > 0) PlaceWarmBatch(roots);
    }

    void PlaceWarmBatch(IList<GameObject> roots)
    {
        long q = PlacementProfile.Now();
        PlaceWarmDrop();
        foreach (var r in roots) _pwDone.Add((r.assetsFile, r.m_PathID));
        bool lod = PerfLodBuild, nrmOn = _gfx.NormalMaps;
        var seenGo = new ConcurrentDictionary<(SerializedFile, long), byte>();
        var seenAsset = new ConcurrentDictionary<(SerializedFile, long), byte>();
        var meshKeys = new ConcurrentBag<(SerializedFile, long)>();
        var texKeys = new ConcurrentBag<(SerializedFile, long, bool)>();
        // main-thread caches are only read while the workers run (the main thread waits in Parallel.ForEach)
        void Mesh(ASM m)
        {
            if (m == null || meshCache.ContainsKey((m.assetsFile, m.m_PathID)) || _perfPreMesh.ContainsKey((m.assetsFile, m.m_PathID))) return;
            if (!seenAsset.TryAdd((m.assetsFile, m.m_PathID), 0)) return;
            PerfWarmMesh(m);
            if (_perfPreMesh.ContainsKey((m.assetsFile, m.m_PathID))) meshKeys.Add((m.assetsFile, m.m_PathID));
        }
        void Mat(ASMMat mat)
        {
            if (mat == null || matCache.ContainsKey((mat.assetsFile, mat.m_PathID)) || !seenAsset.TryAdd((mat.assetsFile, mat.m_PathID), 0)) return;
            var te = mat.m_SavedProperties?.m_TexEnvs;
            if (te == null) return;
            foreach (var kv in te)
            {
                if (kv.Value.m_Texture.m_PathID == 0) continue;
                string k = kv.Key.ToLowerInvariant();
                bool nrm = Array.IndexOf(PerfNormalSlots, k) >= 0;
                if (!nrm && Array.IndexOf(PerfAlbedoSlots, k) < 0) continue;
                if (nrm && !nrmOn) continue;
                if (!kv.Value.m_Texture.TryGet(out var tex) || tex is not ASM2D t2) continue;
                var key = (t2.assetsFile, t2.m_PathID);
                if (nrm ? normalTexCache.ContainsKey(key) || _perfPreNrm.ContainsKey(key) : godotTexCache.ContainsKey(key) || _perfPreTex.ContainsKey(key)) continue;
                if (!seenAsset.TryAdd((t2.assetsFile, t2.m_PathID ^ (nrm ? 0x5A5A5A5A5A5AL : 0)), 0)) continue;
                VramWarmDecode(key, t2, nrm);
                if ((nrm ? _perfPreNrm : _perfPreTex).ContainsKey(key)) texKeys.Add((key.Item1, key.Item2, nrm));
            }
        }
        var rootSet = new HashSet<GameObject>(roots);
        var lodR = new ConcurrentDictionary<long, byte>();
        void One(GameObject g, ConcurrentBag<GameObject> next)
        {
            g.EnsureLinks();
            var t = g.m_Transform;
            if (t == null || !seenGo.TryAdd((t.assetsFile, t.m_PathID), 0)) return;
            Renderer mr = (Renderer)g.m_MeshRenderer ?? g.m_SkinnedMeshRenderer;
            bool lodState = lod && mr != null && lodR.ContainsKey(mr.m_PathID);   // RendererLOD states: built although switched off in the prefab
            if (!g.m_IsActive && !lodState && !rootSet.Contains(g)) return;   // as the map-load warm-up: inactive objects (other biome variants, states) are not drawn
            if (g.m_Components != null) foreach (var cp in g.m_Components) cp.TryGet(out _);   // components parsed once (colliders, LOD, fx, tags read them)
            if (lod) foreach (var d in LodDescsFor(g)) if (d.Renderers != null) foreach (long r in d.Renderers) if (r != 0) lodR.TryAdd(r, 0);
            if (mr != null && (mr.m_Enabled || lodState))
            {
                if (g.m_MeshFilter != null && g.m_MeshFilter.m_Mesh.TryGet(out ASM m)) Mesh(m);
                else if (g.m_SkinnedMeshRenderer != null) g.m_SkinnedMeshRenderer.m_Mesh.TryGet(out ASM _);
                if (mr.m_Materials != null) foreach (var mp in mr.m_Materials) if (mp.TryGet(out ASMMat mat)) Mat(mat);
            }
            if (lod) foreach (var d in LodDescsFor(g)) if (d.Meshes != null) foreach (var lm in d.Meshes) if (lm != null && lm.TryGet(out ASM lmesh)) Mesh(lmesh);
            foreach (var cr in t.m_Children)
                if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg) && (lod || !_skipLowerLODs || !IsLowerLOD(cg.m_Name))) next.Add(cg);
        }
        var opts = new ParallelOptions { MaxDegreeOfParallelism = PerfThreads() };
        int gos = 0, errs = 0;
        bundles.Manager.BeginConcurrent();
        try
        {
            var level = roots.ToList();
            while (level.Count > 0)
            {
                gos += level.Count;
                var next = new ConcurrentBag<GameObject>();
                Parallel.ForEach(Partitioner.Create(level, EnumerablePartitionerOptions.NoBuffering), opts, g => { try { One(g, next); } catch { Interlocked.Increment(ref errs); } });
                level = next.ToList();
            }
        }
        finally { bundles.Manager.EndConcurrent(); }
        _perfWarmed.Clear();   // PerfWarmMesh's map-load dedupe: a mesh evicted later is warmed again
        _pwMeshKeys.AddRange(meshKeys); _pwTexKeys.AddRange(texKeys);
        if (meshKeys.Count + texKeys.Count > 0) Callable.From(PlaceWarmDrop).CallDeferred();   // after the placement that asked for it
        _pwRuns++;
        double ms = (PlacementProfile.Now() - q) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; _pwMs += ms;
        PlacementProfile.Add(3, ref q);
        if (ms > 30) GD.Print($"[placewarm] {roots.Count} prefab(s), {gos} objects: {meshKeys.Count} meshes, {texKeys.Count} textures on {opts.MaxDegreeOfParallelism} threads in {ms:0} ms{(errs > 0 ? $" ({errs} errors)" : "")}");
    }

    // Builder hook at the end: converted meshes / decoded textures the build did not take (inactive variants, unused LOD
    // states) are dropped.
    void PlaceWarmDrop()
    {
        if (_pwMeshKeys.Count == 0 && _pwTexKeys.Count == 0) return;
        foreach (var k in _pwMeshKeys) _perfPreMesh.TryRemove(k, out _);
        foreach (var (f, id, nrm) in _pwTexKeys) if ((nrm ? _perfPreNrm : _perfPreTex).TryRemove((f, id), out var img)) img?.Dispose();
        _pwMeshKeys.Clear(); _pwTexKeys.Clear();
    }

    // Upload arrays of the most recently made meshes. FoliageNormals (MaterialsFoliageWater.cs) runs right after a new mesh got its
    // materials and used to read the mesh back from the GPU (each read waits for the GPU: 0.4–7 s for a monument with
    // vegetation on the shared iGPU); it now takes these. Bounded ring, taken once (it edits them).
    static readonly Dictionary<ulong, List<Godot.Collections.Array>> _meshCpu = new();
    static readonly Queue<ulong> _meshCpuQ = new();
    static readonly object _meshCpuLock = new();
    const int MeshCpuKeep = 96;

    static void MeshCpuNote(ArrayMesh am, Godot.Collections.Array arrays)
    {
        ulong id = am.GetInstanceId();
        lock (_meshCpuLock)
        {
            if (!_meshCpu.TryGetValue(id, out var l)) { _meshCpu[id] = l = new List<Godot.Collections.Array>(); _meshCpuQ.Enqueue(id); }
            l.Add(arrays);
            while (_meshCpuQ.Count > MeshCpuKeep) _meshCpu.Remove(_meshCpuQ.Dequeue());
        }
    }

    static List<Godot.Collections.Array> MeshCpuTake(ArrayMesh am)
    {
        List<Godot.Collections.Array> l;
        lock (_meshCpuLock)
        {
            if (!_meshCpu.Remove(am.GetInstanceId(), out l)) { _meshCpuMiss++; return null; }
            if (l.Count != am.GetSurfaceCount()) { _meshCpuMiss++; return null; }
        }
        _meshCpuHit++;
        if (_meshCpuCheck) MeshCpuCompare(am, l);
        return l;
    }

    // DebugPlace "foliage" check: the kept arrays against the GPU read-back they replace.
    static bool _meshCpuCheck; static int _meshCpuHit, _meshCpuMiss, _meshCpuBad; static float _meshCpuMaxErr;
    static void MeshCpuCompare(ArrayMesh am, List<Godot.Collections.Array> l)
    {
        for (int s = 0; s < l.Count; s++)
        {
            var g = am.SurfaceGetArrays(s);
            if (g.Count < (int)Godot.Mesh.ArrayType.Max) continue;
            var cv = l[s][(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array(); var gv = g[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array();
            var cn = l[s][(int)Godot.Mesh.ArrayType.Normal].AsVector3Array(); var gn = g[(int)Godot.Mesh.ArrayType.Normal].AsVector3Array();
            var cu = l[s][(int)Godot.Mesh.ArrayType.TexUV].AsVector2Array(); var gu = g[(int)Godot.Mesh.ArrayType.TexUV].AsVector2Array();
            var ci = l[s][(int)Godot.Mesh.ArrayType.Index].VariantType == Variant.Type.PackedInt32Array ? l[s][(int)Godot.Mesh.ArrayType.Index].AsInt32Array() : null;
            var gi = g[(int)Godot.Mesh.ArrayType.Index].VariantType == Variant.Type.PackedInt32Array ? g[(int)Godot.Mesh.ArrayType.Index].AsInt32Array() : null;
            bool bad = cv.Length != gv.Length || cn.Length != gn.Length || cu.Length != gu.Length || (ci == null) != (gi == null) || (ci != null && !ci.AsSpan().SequenceEqual(gi));
            if (!bad)
            {
                var ab = am.GetAabb(); float scale = Math.Max(1e-3f, ab.Size.Length());
                for (int i = 0; i < cv.Length; i++) _meshCpuMaxErr = Math.Max(_meshCpuMaxErr, Math.Max(cv[i].DistanceTo(gv[i]) / scale, Math.Max(cn[i].DistanceTo(gn[i]), cu[i].DistanceTo(gu[i]))));
            }
            if (bad) _meshCpuBad++;
        }
    }
}
