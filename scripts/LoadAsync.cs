using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime;
using System.Threading.Tasks;
using AssetStudio;
using GameObject = AssetStudio.GameObject;
using ASM = AssetStudio.Mesh;
using ASMMat = AssetStudio.Material;
using Node = Godot.Node;

namespace RustBuild;

// Map loading that never freezes the camera (open / reload / procgen / co-op join / benchmark go through ReloadMapAsync):
//  - teardown: the old world is hidden and freed a slice per frame (leaves first, so a monument with 10k meshes is not one
//    frame), the asset caches are purged afterwards with the eviction + GC on a worker (the old synchronous Free + purge
//    was one 2–7 s frame on a 1500 map);
//  - once the terrain is built the full-screen loading screen gives way to the small progress window at the bottom and the
//    camera is framed on the map: RMB look / WASD / wheel work while prefabs stream in (editing stays blocked);
//  - prefab placement yields by time (LoadSliceMs per frame) instead of every 500 prefabs, and each new prefab gets its
//    draw distances right away (the whole-map GfxApplyDetail pass at the end was ~1 s);
//  - the steps after placement (water, IO, occluder) each get their own frame;
//  - GC latency SustainedLowLatency while loading: the warm-up workers allocate GBs, blocking gen-2 collections stalled
//    the main thread for seconds.
// DebugLoadLegacy(true) restores the old path for A/B timing (DebugFrameMon).
public partial class Main
{
    bool _loadSoftWanted, _mapBuilding, _loadFramed, _loadLegacy;
    Busy _loadBusy;
    const double LoadSliceMs = 22.0;
    readonly System.Diagnostics.Stopwatch _loadSliceSw = new();
    int _loadDetailFrom;
    string _loadSoftPath;
    GCLatencyMode _loadGcMode;
    (DisplayServer.VSyncMode vs, int fps) _loadFpsSave;
    readonly List<(double ms, string path)> _loadSlow = new();
    double _loadLastMs;


    // Map data is being torn down or rebuilt (co-op diffing, zip lines, autosave wait).
    bool MapLoading => (_loadLayer != null && _loadLayer.Visible && !_generatorMemoryOverlay) || _mapBuilding || _tdOld != null;   // FastGeneration.cs: the procedural run's own loading screen is not a load

    // ReloadMapAsync, around LoadAndBuildMapAsync.
    void LoadSoftBegin(string path)
    {
        if (_loadLegacy) return;
        _loadSoftWanted = true; _loadFramed = false; _loadSoftPath = path; _loadSlow.Clear(); _loadPrepped.Clear(); _loadPrepGos.Clear(); _loadMainMs.Clear(); _loadPrepFrames = 0; _loadThreaded = 0; _loadThreadMs = 0; _loadThreadList.Clear();
        _loadGcMode = GCSettings.LatencyMode;
        // frames as fast as they come while loading: worker-built nodes reach the renderer at each frame's flush
        _loadFpsSave = (DisplayServer.WindowGetVsyncMode(), Engine.MaxFps);
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled); Engine.MaxFps = 0;
        try { GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency; } catch { }
        LoadArm();   // MapLoadingView.cs: the old map is gone, Cancel now restores it
    }

    void LoadSoftEnd()
    {
        if (_loadSoftWanted)
        {
            try { GCSettings.LatencyMode = _loadGcMode; } catch { }
            DisplayServer.WindowSetVsyncMode(_loadFpsSave.vs); Engine.MaxFps = _loadFpsSave.fps;
        }
        if (_mapBuilding)
            GD.Print($"[loadasync] {_loadPrepped.Count} prefabs prepared ({_loadPrepFrames} extra frames); {_loadThreaded} big prefabs built on a worker ({_loadThreadMs:0} ms: {string.Join(", ", _loadThreadList.OrderByDescending(t => t.ms).Take(5).Select(t => $"{t.name}[{t.gos}] {t.ms:0}"))}); slowest on the main thread: " + string.Join(", ", _loadSlow.ConvertAll(s => $"{System.IO.Path.GetFileNameWithoutExtension(s.path)} {s.ms:0} ms")));
        if (_mapBuilding) GetTree().ProcessFrame -= LoadFrameStart;
        _loadSoftWanted = false; _mapBuilding = false;
        if (_loadBusy != null) { var b = _loadBusy; _loadBusy = null; BusyEnd(b); }
        FmStage("after load");
    }

    // BuildWorldAsync hook after the terrain / paths / entity data: the map can be looked at from here on.
    void LoadGoSoft()
    {
        if (!_loadSoftWanted || _mapBuilding) return;
        _mapBuilding = true;
        _loadDetailFrom = instances.Count;
        FrameCameraOnMap(); _loadFramed = true;
        if (!LoadKeepsOverlay)   // MapLoadingView.cs: the Fast view keeps the full-screen map picture up until the end
        {
            Load3DOff(false);
            HideLoading();
            _loadBusy = BusyBegin("Loading map", false, true);
            LoadBusyShare(_loadBusy);   // MapLoadingView.cs: Cancel / Esc
            BusyReport(_loadBusy, -1f, System.IO.Path.GetFileName(_loadSoftPath ?? ""));
        }
        LoadFrameStart();
        GetTree().ProcessFrame += LoadFrameStart;   // connected before the loop's awaits: runs first in each frame
    }

    void LoadFrameStart() { _loadSliceSw.Restart(); _loadLastMs = 0; }

    // SetLoading hook: the loading screen's text goes to the progress window while the map is visible.
    void LoadForward(float frac, string t, string sub)
    {
        if (t != null) FmStage(t);
        if (_loadBusy == null) return;
        if (frac >= 0f) _loadBusy.Frac = Mathf.Clamp((frac - 0.36f) / 0.6f, 0f, 1f);
        _loadBusy.Text = sub != null ? $"{t}  {sub}" : t;
    }

    // Placement loop (BuildWorldAsync): true when this frame's time is used up. Old behaviour (every 500) without a soft load.
    bool LoadSliceDue(int pk)
    {
        LoadMemTick();   // LoadMem.cs: RAM cap while loading
        LoadSliceHook();   // MapLoadingView.cs: Cancel, map picture dots
        if (!_mapBuilding) return pk % 500 == 0;
        if (instances.Count > _loadDetailFrom)   // draw distances of the prefab just placed (same as the end-of-load pass)
        {
            float det = _gfx.Detail, veg = Math.Clamp(_gfx.Vegetation, 0f, 1f); int ranged = 0;
            for (int k = _loadDetailFrom; k < instances.Count; k++) GfxApplyDetailInst(instances[k], det, veg, ref ranged);
            _loadDetailFrom = instances.Count; _perfInstApplied = instances.Count;
            double now = _loadSliceSw.Elapsed.TotalMilliseconds, one = now - _loadLastMs;
            if (one > 50 && instances.Count > 0) { _loadSlow.Add((one, PathOf(instances[^1]))); _loadSlow.Sort((a, b) => b.ms.CompareTo(a.ms)); if (_loadSlow.Count > 6) _loadSlow.RemoveAt(6); }
            _loadLastMs = now;
        }
        return _loadSliceSw.Elapsed.TotalMilliseconds >= LoadSliceBudget;
    }

    // GfxAfterMapBuilt: only the prefabs a soft load has not done yet.
    int LoadDetailFrom() => _mapBuilding ? Math.Min(_loadDetailFrom, instances.Count) : 0;

    // ReloadMapAsync: FrameCameraOnMap unless the load already framed it (the user may have flown since).
    void LoadFrameCameraEnd() { if (!_loadFramed) FrameCameraOnMap(); _loadFramed = false; }

    // ---- prefab preparation ----
    // Before the first copy of a prefab is built, its meshes and materials (textures) are created a few at a time with a
    // frame in between when the slice is used up, so BuildInstance of a harbor only creates nodes (8 s → node time).
    readonly HashSet<(SerializedFile, long)> _loadPrepped = new();
    readonly Dictionary<(SerializedFile, long), int> _loadPrepGos = new();
    int _loadPrepFrames, _loadThreaded; double _loadThreadMs;
    const int LoadThreadGos = 1000;
    readonly Dictionary<(SerializedFile, long), double> _loadMainMs = new();   // main-thread build time of the first copy
    readonly List<(double ms, int gos, string name)> _loadThreadList = new();

    // Prefabs with many GameObjects (harbors, oil rigs, big monuments: 0.3–1 s of node building each even with the meshes
    // ready) are built on a worker while the main thread only draws frames and flies the camera (BusyExclusive: the editor's
    // own per-frame work pauses). The node tree is outside the scene until the placement loop adds it on the main thread.
    async Task<Node3D> LoadBuildAsync(GameObject go, MapIO.PrefabData p, string path)
    {
        var key = (go.assetsFile, go.m_PathID);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _loadPrepGos.TryGetValue(key, out int n);
        if (n < LoadThreadGos && !(_loadMainMs.TryGetValue(key, out double ms0) && ms0 > 250))   // small, or its first copy was quick
        {
            Node3D built;
            try { built = BuildInstance(go, p, path); }
            catch (System.Exception e) { GD.PrintErr($"[load] {System.IO.Path.GetFileName(path)} skipped: {e.GetType().Name}: {e.Message}"); return null; }
            _loadMainMs.TryAdd(key, sw.Elapsed.TotalMilliseconds);
            return built;
        }
        Node3D node;
        try { node = await BusyExclusive(null, () => BuildInstance(go, p, path)); }
        catch (System.Exception e)
        {
            // one prefab failing on the worker must not end the map load: log it and try it once more on the main thread
            GD.Print($"[load] {System.IO.Path.GetFileName(path)}: worker build failed ({e.GetType().Name}: {e.Message}); retrying on the main thread");
            try { node = BuildInstance(go, p, path); }
            catch (System.Exception e2) { GD.PrintErr($"[load] {System.IO.Path.GetFileName(path)} skipped: {e2.GetType().Name}: {e2.Message}"); return null; }
        }
        _loadThreaded++; _loadThreadMs += sw.Elapsed.TotalMilliseconds;
        _loadThreadList.Add((sw.Elapsed.TotalMilliseconds, n, System.IO.Path.GetFileNameWithoutExtension(path)));
        _loadLastMs = _loadSliceSw.Elapsed.TotalMilliseconds;
        return node;
    }

    async Task LoadPrepAsync(GameObject root)
    {
        if (!_mapBuilding || root == null || !_loadPrepped.Add((root.assetsFile, root.m_PathID))) return;
        var stack = new Stack<(GameObject g, bool root)>();
        stack.Push((root, true));
        var visited = new HashSet<long>();
        bool lod = PerfLodBuild;
        while (stack.Count > 0)
        {
            var (g, isRoot) = stack.Pop();
            g.EnsureLinks();
            var t = g.m_Transform;
            if (t == null || !visited.Add(t.m_PathID)) continue;
            if (!isRoot && !g.m_IsActive) continue;
            Renderer mr = g.m_MeshRenderer;
            if (mr != null && mr.m_Enabled && g.m_MeshFilter != null)
            {
                if (g.m_MeshFilter.m_Mesh.TryGet(out ASM m) && m != null) GetArrayMesh(m);
                if (mr.m_Materials != null) foreach (var mp in mr.m_Materials) if (mp.m_PathID != 0) GetMaterial(mp);
            }
            else if (g.m_SkinnedMeshRenderer is AssetStudio.SkinnedMeshRenderer smr && smr.m_Enabled)   // baked pose, same key as Recurse
            {
                if (smr.m_Mesh.TryGet(out ASM sm) && sm != null) GetSkinnedPose(sm, smr, t);
                if (smr.m_Materials != null) foreach (var mp in smr.m_Materials) if (mp.m_PathID != 0) GetMaterial(mp);
            }
            if (lod) foreach (var d in LodDescsFor(g)) if (d.Meshes != null) foreach (var lm in d.Meshes) if (lm != null && lm.TryGet(out ASM lmesh) && lmesh != null) GetArrayMesh(lmesh);
            foreach (var cr in t.m_Children)
            {
                if (!cr.TryGet(out AssetStudio.Transform ct) || !ct.m_GameObject.TryGet<GameObject>(out var cg)) continue;
                if (!lod && _skipLowerLODs && IsLowerLOD(cg.m_Name)) continue;
                stack.Push((cg, false));
            }
            if (_loadSliceSw.Elapsed.TotalMilliseconds >= LoadSliceBudget)
            {
                SetLoading(-1f, "Placing prefabs…", $"preparing {g.m_Name}…");
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                LoadCheckCancel();   // MapLoadingView.cs
                _loadPrepFrames++;
            }
        }
        _loadPrepGos[(root.assetsFile, root.m_PathID)] = visited.Count;
        _loadLastMs = _loadSliceSw.Elapsed.TotalMilliseconds;
    }

    // ---- teardown in slices ----
    bool _tdDefer; Node3D _tdOld;

    // TeardownMap hook (before the synchronous world.Free): keep the old world, hidden, for TeardownMapAsync to free.
    void TeardownDetach()
    {
        if (!_tdDefer || world == null) return;
        if (_tdOld != null && GodotObject.IsInstanceValid(_tdOld)) { RemoveChild(_tdOld); _tdOld.Free(); }
        _tdOld = world; world = null;
        _tdOld.Name = "WorldOld"; _tdOld.Visible = false; _tdOld.ProcessMode = ProcessModeEnum.Disabled;
    }

    async Task TeardownMapAsync()
    {
        FmStage("teardown");
        if (_loadLegacy) { TeardownMap(); return; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _tdDefer = true;
        try { TeardownMap(); } finally { _tdDefer = false; }
        _mapSwitchCheckSyncMs = sw.Elapsed.TotalMilliseconds;   // MapSwitchCheck.cs
        var old = _tdOld;
        int freed = 0, frames = 0; double sliceMs = 0;
        if (old != null)
        {
            var fs = new System.Diagnostics.Stopwatch();
            // unload18: whole top-level subtrees (prefabs, terrain, paths) from one child list fetched once. Walking down with
            // GetChild / RemoveChild per piece cost ~70 µs a piece (3000 m map: ~50k pieces, 3.5–4.5 s); whole subtrees free
            // the same ~350k nodes in ~1.4 s.
            var kids = old.GetChildren();
            int ki = kids.Count;
            while (ki > 0)
            {
                fs.Restart();
                while (ki > 0 && fs.Elapsed.TotalMilliseconds < 40.0)
                {
                    var n = kids[--ki];
                    if (GodotObject.IsInstanceValid(n)) { n.Free(); freed++; }
                }
                sliceMs += fs.Elapsed.TotalMilliseconds;
                SetLoading(0.2f + 0.1f * frames / (frames + 30f), _ld?.Restoring == true ? "Unloading the cancelled map…" : "Unloading previous map…", $"{freed} objects freed");   // MapLoadingView.cs
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); frames++;
            }
            if (GodotObject.IsInstanceValid(old)) { RemoveChild(old); old.Free(); }
            _tdOld = null;
        }
        long freeMs = sw.ElapsedMilliseconds;
        _mapSwitchCheckFreeMs = freeMs - _mapSwitchCheckSyncMs; _mapSwitchCheckFreed = freed; _mapSwitchCheckFrames = frames;   // MapSwitchCheck.cs
        SetLoading(0.31f, "Freeing memory…", "");
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await PurgeMapAssetCachesAsync();
        _mapSwitchCheckPurgeMs = sw.ElapsedMilliseconds - freeMs;
        GD.Print($"[loadasync] teardown: {freed} nodes freed over {frames} frames ({freeMs} ms, {sliceMs:0} ms of it freeing), purge {sw.ElapsedMilliseconds - freeMs} ms");
    }
}
