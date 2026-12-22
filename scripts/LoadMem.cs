using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace RustBuild;

// Memory trace while loading: a worker samples the private bytes / managed heap / Godot static memory every few ms
// and keeps the peak per loading stage (the progress text). DebugMemTrace(file, ms) starts, DebugMemTraceStop() returns
// the summary (and writes every sample to the file).
public partial class Main
{
    volatile bool _mtRun;
    readonly object _mtLock = new();
    readonly Dictionary<string, (long priv, long gc, long gd, int n)> _mtStages = new();
    readonly List<string> _mtStageOrder = new();
    long _mtPeak; string _mtPeakStage = "", _mtFile;
    volatile string _mtStage = "";

    void MemTraceStage(string s) { if (s != null) _mtStage = s; }



    // ---- empty transform nodes (Recurse hook) ----
    // A GameObject without a drawn mesh became a Node3D even when nothing hung below it and nothing referenced it
    // (sockets, spawn points, collider-less markers): a 6000 m map with 81 monuments built ~750k such leaves (~1.3 KB of
    // engine memory each). A leaf is dropped when no build hook took a reference to it (registry sizes unchanged).
    bool _leafPruneOff;
    int _leafPruned;
    long LeafStamp() => _volSpecs.Count + _fxMarkers.Count + _fxSounds.Count + _animHosts.Count + _ioEmb.Count + _envVols.Count + _envHosts.Count
        + _safeZoneHosts.Count + _volumeNodes.Count + _noMeshCols.Count + _waterBodies.Count + _fxExtras.Count;   // FxShot.cs: an effect's light-only node stays
    void PruneLeaf(Node3D n, long stamp)
    {
        if (_leafPruneOff || n.GetChildCount() > 0 || LeafStamp() != stamp || n.GetMetaList().Count > 0) return;
        n.GetParent()?.RemoveChild(n);
        n.Free();
        _leafPruned++;
    }

    // ---- small surfaces without an index buffer ----
    // D3D12 places every GPU buffer on a 64 KB boundary, so each surface costs at least 3 × 64 KB (vertices, attributes,
    // indices) however small it is — 4 GB of a 6000 m map's 6.3 GB of video memory (20k surfaces, 90 % of them tiny, most
    // of them LOD levels). A surface of at most DeindexMax indices is uploaded with its vertices expanded per triangle
    // corner: its vertex and attribute buffers still fit in 64 KB each and the index buffer is gone.
    const int DeindexMax = 2730;   // 2730 corners × 24 B (largest attribute stride) ≤ 64 KB
    const int DeindexMaxD3d = 5461;   // Direct3D 12: up to here when both streams of this surface still fit (12 B with 16-bit data)
    bool _deindexOff;
    static readonly bool _deindexD3d = VramD3d12;
    int _deindexed;

    void MeshDeindex(ref Vector3[] v, ref Vector3[] n, ref float[] t, ref Vector2[] uv, ref Color[] col, ref Vector2[] uv2, ref int[] idx)
    {
        if (_deindexOff || idx == null || idx.Length < 3 || idx.Length > DeindexMaxD3d || v == null) return;
        int k = idx.Length, mx = -1;
        if (k > DeindexMax)
        {
            bool c = MeshCompressOn && t != null;
            int vs = c ? 12 : t != null ? 20 : 16, at = (c ? 4 : 8) + (col != null ? 4 : 0) + (uv2 != null ? (c ? 4 : 8) : 0);
            if (!_deindexD3d || VramAlign((long)k * vs) > VramAlign((long)v.Length * vs) || VramAlign((long)k * at) > VramAlign((long)v.Length * at)) return;
        }
        foreach (int i in idx) { if (i < 0) return; if (i > mx) mx = i; }
        if (mx >= v.Length || (n != null && mx >= n.Length) || (uv != null && mx >= uv.Length) || (col != null && mx >= col.Length) || (uv2 != null && mx >= uv2.Length) || (t != null && mx * 4 + 3 >= t.Length)) return;
        static T[] X<T>(T[] a, int[] ix) { if (a == null) return null; var r = new T[ix.Length]; for (int i = 0; i < ix.Length; i++) r[i] = a[ix[i]]; return r; }
        v = X(v, idx); n = X(n, idx); uv = X(uv, idx); col = X(col, idx); uv2 = X(uv2, idx);
        if (t != null)
        {
            var t2 = new float[k * 4];
            for (int i = 0; i < k; i++) Array.Copy(t, idx[i] * 4, t2, i * 4, 4);
            t = t2;
        }
        idx = null;
        System.Threading.Interlocked.Increment(ref _deindexed);
    }

    // ---- memory while loading ----
    // Converted meshes drop their decoded arrays (BundleIO Mesh.ReleaseGeometry: re-read from the bundle on the next
    // access — picking triangles, colliders); the load threads release theirs right after conversion. The RAM cap
    // monitor (MemCap.cs) also runs while a map loads: over the cap it stops the read-ahead threads and the placement loop
    // frees parsed bundle data between prefabs (no GPU caches are touched while prefabs are being built).
    volatile bool _loadMemOver, _loadWarmStop;
    int _loadMemActs; string _loadMemLast = "";
    readonly System.Diagnostics.Stopwatch _loadCompactSw = new();

    int MemReleaseGeometry()
    {
        int n = 0;
        foreach (var sf in bundles.Manager.assetsFileList)
            lock (sf.Sync)
                foreach (var o in sf.Objects)
                    if (o is AssetStudio.Mesh m && !m.GeometryReleased && meshCache.ContainsKey((sf, m.m_PathID))) { m.ReleaseGeometry(); n++; }
        return n;
    }

    // While a map loads, parsed bundle data is dropped above this budget (re-read on demand): 45 % of the physical RAM,
    // never more than the cap (32 GB PC: 14 GB). The GPU caches are left alone while prefabs are being built.
    static long LoadBudget(long cap) => Math.Min(cap, (long)(MemTotalGb() * 0.45 * 1073741824.0));

    // MemCap monitor while MapLoading (every 2 s).
    void LoadMemMonitor(long priv, long cap)
    {
        long b = LoadBudget(cap);
        _loadWarmStop = priv > b * 0.9;   // read-ahead threads stop; the placement loop builds the rest itself
        if (priv > Math.Max(b, _loadMemFloor)) _loadMemOver = true;
    }

    // perfload: when a round freed little the budget is out of reach for this map (what the GPU holds, textures on an
    // integrated GPU, counts as private bytes too): the next round waits for real growth above what is left. Rounds every
    // 2 s that freed nothing (evicted bundle objects were re-read at once; full compactions of 1–28 s) slowed a 4000 m map
    // under a 12 GB cap to ~1 prefab per second.
    long _loadMemFloor;
    void LoadMemBackoff(long before, long after)
    {
        _loadMemFloor = before - after < Math.Max(512L << 20, before / 10) ? after + Math.Max(1L << 30, after / 8) : 0;
    }

    // The procedural generator's server prefab source (server bundles, several GB) stays loaded after a generation so the
    // next one starts fast; while a map loads above the budget it goes (re-created on demand, as the RAM cap does).
    bool LoadDropGenSource()
    {
        if (_genSource == null || _genRunning || _pmBusy || _pftBusy || _spBusy) return false;
        lock (_genSourceLock) _genSource = null;
        _spOwnsGenSource = false;
        return true;
    }

    int LoadEvictData()
    {
        int e = LoadDropGenSource() ? 1 : 0;
        foreach (var sf in bundles.Manager.assetsFileList)
            lock (sf.Sync) e += sf.EvictObjects(o => o is AssetStudio.MonoBehaviour || o.GetType() == typeof(AssetStudio.Object));
        _selRev.Clear(); _selRevN = -1;
        return e;
    }

    // PerfWarmAsync hook: garbage left by what ran before (procedural generator, the previous map) is compacted away
    // first, so the read-ahead threads do not start right under the budget and stop at once.
    void LoadMemBeforeWarm()
    {
        _loadMemFloor = 0;
        long priv = MemPrivateBytes(), b = LoadBudget((long)(MemCapGb * 1073741824.0));
        if (priv < b * 0.5) return;
        bool gen = LoadDropGenSource();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();   // perfload: Godot resources of dead C# wrappers are released by their finalizers
        long after = MemPrivateBytes();
        _loadWarmStop = after > b * 0.9;   // the monitor's flag predates the compaction
        GD.Print($"[mem] before read-ahead: {(gen ? "generator source dropped, " : "")}compacted {priv >> 20} -> {after >> 20} MB ({sw.ElapsedMilliseconds} ms)");
    }

    // Placement loop hook (LoadSliceDue): main thread, between prefabs, no load worker running.
    void LoadMemTick()
    {
        if (!_loadMemOver) return;
        _loadMemOver = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long before = MemPrivateBytes();
        int g = MemReleaseGeometry(), e = LoadEvictData();
        // the read-ahead garbage (converted arrays, decoded images: large-object heap, never compacted on its own) leaves GBs
        // committed but unused: a compacting collection returns it (~2 s pause, at most every 25 s); otherwise a background one
        bool compact = _loadCompactSw.Elapsed.TotalSeconds > 25 || !_loadCompactSw.IsRunning;
        if (compact)
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            _loadCompactSw.Restart();
        }
        else GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, false);
        _loadMemActs++;
        long after = MemPrivateBytes();
        LoadMemBackoff(before, after);
        _loadMemLast = $"{g} mesh arrays released, {e} bundle objects evicted{(compact ? ", heap compacted" : "")}: {before >> 20} -> {after >> 20} MB ({sw.ElapsedMilliseconds} ms){(_loadMemFloor > 0 ? $"; next round above {_loadMemFloor >> 20} MB" : "")}";
        GD.Print($"[memcap] loading above the {LoadBudget((long)(MemCapGb * 1073741824.0)) / 1073741824.0:0.#} GB load budget: {_loadMemLast}");
    }

    // PerfWarmDone hook (end of a map build): release what the build converted; above the budget drop parsed bundle data;
    // a big process gets one compacting collection (the load's garbage left GBs of committed, unused heap).
    void LoadMemAfterBuild()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int g = MemReleaseGeometry(), e = 0;
        long priv = MemPrivateBytes(), b = LoadBudget((long)(MemCapGb * 1073741824.0));
        if (priv > b) e = LoadEvictData();
        _loadWarmStop = false; _loadMemOver = false; _loadMemFloor = 0;
        bool compact = priv > b * 0.6;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            if (!compact) { GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, false); return; }
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            var t = System.Diagnostics.Stopwatch.StartNew();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            GD.Print($"[mem] compacting collection {t.ElapsedMilliseconds} ms: {priv >> 20} -> {MemPrivateBytes() >> 20} MB");
        });
        GD.Print($"[mem] after build: {g} mesh arrays released{(e > 0 ? $", {e} bundle objects evicted" : "")} ({sw.ElapsedMilliseconds} ms), {_leafPruned} empty nodes dropped{(_loadMemActs > 0 ? $", load budget acted {_loadMemActs}x: {_loadMemLast}" : "")}");
        _loadMemActs = 0; _leafPruned = 0; _loadCompactSw.Reset();
    }

    // ReloadMapAsync hook (before anything is torn down): a map file that is gone (moved, deleted, recent entry of a removed
    // file) used to tear the open map down and then report it as "corrupt or from an unsupported version".
    bool LoadMissingFile(string path)
    {
        if (string.IsNullOrEmpty(path) || System.IO.File.Exists(path)) return false;
        string name = System.IO.Path.GetFileName(path), why = "The file does not exist (it may have been moved, renamed or deleted).";
        GD.PrintErr($"[reload] missing file '{path}'");
        if (StartMenuVisible || world == null || string.IsNullOrEmpty(MapFile)) ShowStartMenu($"Could not open {name}:\n{why}");
        else Notify($"Could not open {name}: {why}", LogWarn);
        return true;
    }



    async System.Threading.Tasks.Task DbgGenTwice(int size, int seed)
    {
        try
        {
            if (_genValues.Count == 0) LoadGenSettings();
            string s0 = _genValues.TryGetValue("map.size", out var a) ? a : null, d0 = _genValues.TryGetValue("map.seed", out var b) ? b : null;
            _genValues["map.size"] = size.ToString(); _genValues["map.seed"] = seed.ToString();
            var counts = new List<string>();
            for (int i = 0; i < 2; i++)
            {
                await RunProcGen();
                for (int k = 0; k < 5; k++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                for (int k = 0; k < 6000 && MapLoading; k++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                LoadDropGenSource();   // the second run builds the server source again as after a load over the budget
                counts.Add($"{instances.Count} prefabs ({_genLastStatus.Split('.')[0]})");
            }
            if (s0 != null) _genValues["map.size"] = s0; if (d0 != null) _genValues["map.seed"] = d0;
            _dbgAsync = (counts[0].Split(' ')[0] == counts[1].Split(' ')[0] && !counts[0].StartsWith("0 ") ? "ok " : "FAIL ") + string.Join(" | ", counts);
        }
        catch (Exception e) { _dbgAsync = "fail: " + e.Message; }
    }


}
