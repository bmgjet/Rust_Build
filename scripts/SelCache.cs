using Godot;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using ASM = AssetStudio.Mesh;
using Mesh = Godot.Mesh;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Selection cache (with PickCache.cs / SelectionPerf.cs, which already cache instance bounds and component summaries; IO defs are
// cached per path in GetIODef):
//  - picking triangle meshes are built from the bundle mesh arrays on the CPU (TriangleMesh.CreateFromFaces) instead of
//    reading the uploaded mesh back from the GPU (Mesh.GenerateTriangleMesh: 2–70 ms per mesh);
//  - while the mouse rests over prefabs, and right after a selection, their triangle meshes are built on a worker thread,
//    so the click that follows only intersects;
//  - meshes of the 16 most recently selected prefabs are never evicted from the picking cache (reselecting stays instant);
//  - the RAM cap (MemCap.cs) may drop the rest, oldest first.
public partial class Main
{
    readonly Dictionary<Mesh, (SerializedFile, long)> _selRev = new();
    int _selRevN = -1;
    readonly ConcurrentDictionary<Mesh, TriangleMesh> _selTriReady = new();
    readonly HashSet<Mesh> _selTriQueued = new();
    readonly ConcurrentQueue<(Mesh mesh, ASM src, string fkey)> _selTriQ = new();
    int _selTriWorking;
    int _selCpuTris, _selGpuTris, _selWarmHits, _selWarmBuilt;
    readonly List<(string path, Mesh[] meshes)> _selRecent = new();   // most recent first
    readonly HashSet<Mesh> _selPinned = new();
    Inst _selLastSeen;
    double _selHoverT;
    const int SelRecentMax = 16, SelReadyMax = 6000;
    Vector2 _selRestMouse; Transform3D _selRestCam;

    void SelCacheClear()
    {
        _selRev.Clear(); _selRevN = -1; _selTriReady.Clear(); _selTriQueued.Clear();
        while (_selTriQ.TryDequeue(out _)) { }
        _selPinned.Clear(); _selRecent.Clear(); _selLastSeen = null;
    }

    // PickTriMesh hook (cache miss, main thread): worker result, else CPU faces, else the GPU read-back.
    bool _selCacheOff;   // DebugSelCacheOff: the perf2 behaviour, for A/B timing

    TriangleMesh SelTriBuild(Mesh m)
    {
        if (_selCacheOff) { _selGpuTris++; return m.GenerateTriangleMesh(); }
        if (_selTriReady.TryRemove(m, out var tm)) { _selWarmHits++; _selTriQueued.Remove(m); return tm; }
        var src = SelTriSource(m);
        if (src != null && (tm = SelTriFromAsm(src)) != null) { _selCpuTris++; return tm; }
        if (SelTriFerrite(m) is { } fk && (tm = SelTriFromFerrite(fk)) != null) { _selCpuTris++; return tm; }
        if (m is ArrayMesh am && (tm = SelTriFromMesh(am)) != null) { _selCpuTris++; return tm; }
        _selGpuTris++;
        return m.GenerateTriangleMesh();
    }

    // A click on something the mouse did not rest on first: the meshes it crosses are read side by side, not one by one
    // (a monument's 60 took 300 ms). Ferrite only: the bundle reader works on one thread at a time.
    void SelTriPrepare(List<Mesh> ms)
    {
        if (_selCacheOff || !FerriteReady) return;
        var todo = new List<(Mesh m, string key)>(); var seen = new HashSet<Mesh>();
        foreach (var m in ms)
            if (!_pickTri.ContainsKey(m) && !_pickNoTri.Contains(m) && !_selTriReady.ContainsKey(m) && seen.Add(m) && SelTriFerrite(m) is { } k) todo.Add((m, k));
        if (todo.Count < 2) return;
        Parallel.ForEach(todo, j => { try { if (SelTriFromFerrite(j.key) is { } tm) _selTriReady[j.m] = tm; } catch { } });
    }

    bool SelPinned(Mesh m) => !_selCacheOff && _selPinned.Contains(m);

    // Bundle mesh behind a cached ArrayMesh (already parsed objects only; null for skinned poses, built-ins, generated meshes).
    ASM SelTriSource(Mesh m)
    {
        if (m is not ArrayMesh) return null;
        SelRevSync();
        if (!_selRev.TryGetValue(m, out var key) || key.Item1 == null) return null;
        return key.Item1.ObjectsDic.TryGetValue(key.Item2, out var o) ? o as ASM : null;
    }

    // Ferrite client: the mesh's key in the content packs. Its geometry is read from there again, on any thread: reading the
    // uploaded mesh back stops the editor until the graphics card has finished its frames (100 to 400 ms for each mesh on a
    // big map), and a click on a monument crosses a dozen meshes.
    readonly Dictionary<Mesh, string> _selRevF = new();
    string SelTriFerrite(Mesh m)
    {
        if (m is not ArrayMesh || !FerriteReady) return null;
        SelRevSync();
        return _selRevF.GetValueOrDefault(m);
    }

    TriangleMesh SelTriFromFerrite(string key)
    {
        if (SelFerriteRaw(key) is not { } raw) return null;
        var faces = new List<Vector3>();
        foreach (var ix in raw.Subs) foreach (int i in ix) { if ((uint)i >= (uint)raw.Pos.Length) return null; faces.Add(raw.Pos[i]); }
        if (faces.Count < 3) return null;
        var tm = new TriangleMesh();
        return tm.CreateFromFaces(faces.ToArray()) ? tm : null;
    }
    FerriteMeshRaw SelFerriteRaw(string key)
    {
        int c = key.LastIndexOf(':');
        return c > 0 && Ferrite.Content.AssetGuid.TryParse(key[..c], out var g) && long.TryParse(key.AsSpan(c + 1), out long id) ? DecodeFerriteMeshFor(g, id) : null;
    }

    void SelRevSync()
    {
        int count = meshCache.Count + _ferriteMeshes.Count;
        if (count != _selRevN)
        {
            _selRev.Clear(); _selRevF.Clear();
            foreach (var kv in _ferriteMeshes) if (kv.Value != null) _selRevF[kv.Value] = kv.Key;
            foreach (var kv in meshCache) if (kv.Value != null) _selRev[kv.Value] = kv.Key;
            _selRevN = count;
        }
    }

    // Same triangles GetArrayMesh / PerfWarmMesh upload (z negated, submesh base vertex, bad submeshes skipped).
    static TriangleMesh SelTriFromAsm(ASM m)
    {
        int n = m.m_VertexCount;
        var srcV = m.m_Vertices;
        if (srcV == null || n == 0 || srcV.Length < n * 3 || m.m_SubMeshes == null || m.m_Indices == null) return null;
        var faces = new List<Vector3>();
        int cursor = 0;
        foreach (var sm in m.m_SubMeshes)
        {
            int count = (int)sm.indexCount;
            bool handled = sm.topology == GfxPrimitiveType.Triangles || sm.topology == GfxPrimitiveType.TriangleStrip || sm.topology == GfxPrimitiveType.Quads;
            if (!handled || count < 3 || cursor + count > m.m_Indices.Count) { cursor += count; continue; }
            int tri = count - count % 3, bv = (int)sm.baseVertex, start = faces.Count;
            bool bad = false;
            for (int i = 0; i < tri; i++)
            {
                int v = (int)m.m_Indices[cursor + i] + bv;
                if ((uint)v >= (uint)n) { bad = true; break; }
                faces.Add(new Vector3(srcV[v * 3], srcV[v * 3 + 1], -srcV[v * 3 + 2]));
            }
            if (bad) faces.RemoveRange(start, faces.Count - start);
            cursor += count;
        }
        if (faces.Count < 3) return null;
        var tm = new TriangleMesh();
        return tm.CreateFromFaces(faces.ToArray()) ? tm : null;
    }

    static TriangleMesh SelTriFromMesh(ArrayMesh am)
    {
        var faces = new List<Vector3>();
        for (int s = 0; s < am.GetSurfaceCount(); s++)
        {
            if (am.SurfaceGetPrimitiveType(s) != Mesh.PrimitiveType.Triangles) continue;
            var arr = am.SurfaceGetArrays(s);
            if (arr == null || arr.Count <= (int)Mesh.ArrayType.Vertex) continue;
            var va = arr[(int)Mesh.ArrayType.Vertex];
            if (va.VariantType != Variant.Type.PackedVector3Array) continue;
            var verts = va.AsVector3Array();
            if (verts.Length < 3) continue;
            int start = faces.Count;
            var ia = arr[(int)Mesh.ArrayType.Index];
            var idx = ia.VariantType == Variant.Type.PackedInt32Array ? ia.AsInt32Array() : null;
            if (idx != null && idx.Length >= 3)
            {
                int tri = idx.Length - idx.Length % 3;
                bool bad = false;
                for (int i = 0; i < tri; i++)
                {
                    int v = idx[i];
                    if ((uint)v >= (uint)verts.Length) { bad = true; break; }
                    faces.Add(verts[v]);
                }
                if (bad) faces.RemoveRange(start, faces.Count - start);
            }
            else
            {
                int tri = verts.Length - verts.Length % 3;
                for (int i = 0; i < tri; i++) faces.Add(verts[i]);
            }
        }
        if (faces.Count < 3) return null;
        var tm = new TriangleMesh();
        return tm.CreateFromFaces(faces.ToArray()) ? tm : null;
    }

    void SelTriEnqueue(Mesh m)
    {
        if (m == null || _selTriReady.Count >= SelReadyMax || _pickTri.ContainsKey(m) || _pickNoTri.Contains(m) || _selTriQueued.Contains(m)) return;
        var src = SelTriSource(m);
        var fkey = src == null ? SelTriFerrite(m) : null;
        if (src == null && fkey == null) return;
        _selTriQueued.Add(m);
        _selTriQ.Enqueue((m, src, fkey));
        if (Interlocked.CompareExchange(ref _selTriWorking, 1, 0) != 0) return;
        Task.Run(() =>
        {
            try
            {
                while (_selTriQ.TryDequeue(out var job))
                {
                    TriangleMesh tm = null;
                    bool released = job.src?.GeometryReleased ?? false;
                    try { tm = job.src != null ? SelTriFromAsm(job.src) : SelTriFromFerrite(job.fkey); } catch { }
                    if (released) job.src.ReleaseGeometry();   // perfload: arrays re-read only for this; the triangle mesh has them now
                    if (tm != null) { _selTriReady[job.mesh] = tm; Interlocked.Increment(ref _selWarmBuilt); }
                }
            }
            finally { Interlocked.Exchange(ref _selTriWorking, 0); }
        });
    }

    // Meshes of an instance (only those the ray crosses when a ray is given).
    void SelTriEnqueueInst(Inst ins, Vector3? o = null, Vector3? d = null)
    {
        if (!InstAlive(ins) || !_instGeo.TryGetValue(ins, out var g) || g.Node != ins.Node) return;
        for (int i = 0; i < g.Meshes.Length; i++)
        {
            if (g.NoPick[i] || (o != null && !(g.Box[i].HasVolume() && RayAabb(o.Value, d.Value, g.Box[i], out _)))) continue;
            var mi = g.Meshes[i];
            if (GodotObject.IsInstanceValid(mi)) SelTriEnqueue(mi.Mesh);
        }
    }

    // Perf2 idle hook: remember + warm the selection, warm what the mouse rests on (10× per second).
    void SelCacheTick()
    {
        if (!_memMonOn) { _memMonOn = true; _ = MemMonitorLoop(); }   // MemCap.cs (also started by the prefs)
        if (_selCacheOff || BusyActive || MapLoading || _cam == null || instances.Count == 0) return;
        if (_selected != _selLastSeen)
        {
            _selLastSeen = _selected;
            if (InstAlive(_selected)) SelRemember(_selected);
        }
        _selHoverT += GetProcessDeltaTime();
        if (_selHoverT < 0.1 || _captured) return;
        _selHoverT = 0;
        var mp = GetViewport().GetMousePosition();
        // perfload: only while the mouse really rests (mouse and camera still since the last tick). A flying camera swept the
        // ray over hundreds of prefabs: the benchmark tour built ~1300 unused triangle meshes and re-read their bundle
        // geometry (+2.5 GB that stayed).
        var camXf = _cam.GlobalTransform;
        bool still = mp == _selRestMouse && camXf.IsEqualApprox(_selRestCam);
        _selRestMouse = mp; _selRestCam = camXf;
        if (!still) return;
        var o = _cam.ProjectRayOrigin(mp); var d = _cam.ProjectRayNormal(mp);
        if (SelHoverSame(o, d)) return;   // PerfEdit.cs: mouse and camera still: same two prefabs as last time
        Inst a = null, b = null; float ta = float.MaxValue, tb = float.MaxValue;
        foreach (var kv in _instGeo)
        {
            var g = kv.Value;
            if (!g.Any || kv.Key.Deleted || !RayAabb(o, d, g.All, out float t)) continue;
            if (t < ta) { b = a; tb = ta; a = kv.Key; ta = t; } else if (t < tb) { b = kv.Key; tb = t; }
        }
        if (a != null) SelTriEnqueueInst(a, o, d);
        if (b != null) SelTriEnqueueInst(b, o, d);
    }

    // A selected prefab: its triangle meshes are built in the background and pinned (16 most recent prefab paths).
    void SelRemember(Inst ins)
    {
        string path = PathOf(ins);
        if (string.IsNullOrEmpty(path) || !_instGeo.TryGetValue(ins, out var g)) return;
        if (g.Meshes.Length <= 4000) SelTriEnqueueInst(ins);
        var ms = new List<Mesh>(g.Meshes.Length);
        for (int i = 0; i < g.Meshes.Length; i++)
            if (!g.NoPick[i] && GodotObject.IsInstanceValid(g.Meshes[i]) && g.Meshes[i].Mesh != null) ms.Add(g.Meshes[i].Mesh);
        _selRecent.RemoveAll(r => r.path == path);
        _selRecent.Insert(0, (path, ms.ToArray()));
        if (_selRecent.Count > SelRecentMax) _selRecent.RemoveRange(SelRecentMax, _selRecent.Count - SelRecentMax);
        _selPinned.Clear();
        foreach (var r in _selRecent) foreach (var m in r.meshes) _selPinned.Add(m);
    }

}
