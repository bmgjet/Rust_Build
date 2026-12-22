extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// proc43 fast creation (x43.fast, default on): a full New Procedural Map (and Rerun Generation Steps with 3 or more steps)
// runs behind the loading screen with the map picture; the 3-D view is not drawn. The generator steps that run after the
// early road tunnels are applied to the map data only (no prefab is built), then the map is saved and opened once like a
// saved map: the loader reads every prefab on worker threads and fits the textures into the video memory limit (placing
// 7,000+ generator prefabs live loaded every texture at full size: 6 GB of textures on a 2500 m map, 20 GB peak). The
// editor's own generators (caves, dungeons, bridges, cargo path, ...) then run on the opened map, still behind the loading
// screen. Step by Step keeps the live scene. Off: the old live run. Undo: the run is one step from the opened map on (a new
// map starts there anyway; after a fast Rerun the undo history starts fresh and the map is marked as changed).
public partial class Main
{
    bool _fastGenerationFast, _generatorMemoryDataCommit, _generatorMemoryOverlay;
    public string FastGenerationTunnelsMatched = "";
    int _fastGenerationDone;
    bool FastGenerationFastOn => GenS("x43.fast") != "false";
    bool FastGenerationCanFast => FastGenerationFastOn && (!CoopActive || _coopBigChangesOp != null) && string.IsNullOrEmpty(_mapPassword) && !Cli.Active;

    void FastGenerationRow(HBoxContainer row)   // Hook (PmExtrasRow)
    {
        var c = new CheckBox { Text = "Fast", ButtonPressed = FastGenerationFastOn, Name = "P43Fast",
            TooltipText = _genRerun ? "With 3 or more steps: the loading screen with the map picture is shown while the steps run and the 3-D view is built once at the end (quicker, much less memory). The undo history starts fresh; the map is marked as changed. Off: the map updates live (one undo step)."
                                    : "The loading screen with the map picture is shown while the map is made and the 3-D view is built once at the end, like opening a saved map (quicker, much less memory). Off: the map is built live while the steps run." };
        c.Toggled += on => { _genValues["x43.fast"] = on ? "true" : "false"; SaveGenSettings(); };
        row.AddChild(c);
    }

    // ---------------------------------------------------------------- loading screen over the run
    void FastGenerationOverlayOn(string title, string mapForPicture)
    {
        if (!_fastGenerationFast) return;
        var s = new LoadSess { Path = mapForPicture ?? "", Fast = true, Cancellable = false };
        LoadSessBegin(s);   // MapLoadingView.cs: 3-D view off, picture tick
        ShowLoading(title, "");
        _generatorMemoryOverlay = true;
        if (_loadBar != null) _loadBar.Value = Mathf.Clamp(25 + _fastGenerationDone * 5, 0, 95);
        if (!string.IsNullOrEmpty(mapForPicture) && System.IO.File.Exists(mapForPicture))
        {
            string path = mapForPicture;
            var read = Task.Run(() => RustBuild.MapIO.WorldFile.Load(path, out uint _, out long _));
            async void Pic() { try { var w = await read; if (_ld == s && s.Pic == null && s.PicTask == null) LoadPicStart(s, w, path); } catch (System.Exception e) { GD.Print("[fastgen] map picture: " + e.Message); } }
            Pic();
        }
    }

    void FastGenerationOverlayStep(string label)   // LogGeneratorMemory: the finished step on the loading screen
    {
        if (!_fastGenerationFast || _loadLayer == null || !_loadLayer.Visible) return;
        _fastGenerationDone++;
        if (_loadBar != null) _loadBar.Value = Mathf.Clamp(25 + _fastGenerationDone * 5, 0, 95);
        if (_loadSub != null) _loadSub.Text = "done: " + label;
    }

    void FastGenerationOverlayOff()
    {
        _generatorMemoryOverlay = false;
        bool differs = _ldMapDiffers;   // LoadSessDone clears it (a fresh map); a fast Rerun's result is not on disk
        if (_ld != null && !_ld.Cancellable) LoadSessDone();
        _ldMapDiffers = differs;
        HideLoading();
        Load3DOff(false);
    }

    // ---------------------------------------------------------------- data-only commit + one rebuild
    // PmCommit hook: terrain into the layers, prefabs and paths into the map data; nothing is built.
    string FastGenerationCommitData(PftJob job, WGen.StepRunResult r, List<int> order, double secs)
    {
        var lib = job.Lib;
        WGen.StampRect Full(int res) => res >= 2 ? new WGen.StampRect { X0 = 0, Z0 = 0, X1 = res - 1, Z1 = res - 1 } : WGen.StampRect.Empty;
        var tr = new WGen.TerrainStampResult { Applied = true, Height = Full(lib.HeightRes), Splat = Full(lib.SplatRes), Biome = Full(lib.BiomeRes), Alpha = Full(lib.AlphaRes), Topology = Full(lib.TopologyRes), Water = Full(lib.WaterRes) };
        var (_, texels) = PftCommit(job, tr, null);
        _world.prefabs.AddRange(r.AddedPrefabs);
        foreach (var pd in r.AddedPaths) _world.paths.Add(pd);
        foreach (var (index, now) in r.ChangedPaths) if (index >= 0 && index < _world.paths.Count) PmCopyPath(PmClonePath(now), _world.paths[index]);
        GD.Print($"[fastgen] data commit: {r.AddedPrefabs.Count} prefabs, {r.AddedPaths.Count} new / {r.ChangedPaths.Count} changed paths, {texels} texels");
        return $"{order.Count} step(s) in {secs:F0} s: {r.AddedPrefabs.Count} prefab(s), {r.AddedPaths.Count} new / {r.ChangedPaths.Count} changed path(s)" + GenIslandSummary(r.Report?.Islands);
    }

    // Saves the map to `path` and opens it again (the scene is built once, by the map loader). keepName != null: the open
    // map keeps that file name (Rerun) and is marked as changed.
    async Task<bool> FastGenerationRebuildOnce(string path, string keepName)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var tunnels = FastGenerationKeys(_generatorStepsTunnelInsts); var built = FastGenerationKeys(_rtlLastBuilt);
        if (!SaveTo(path)) { GD.PrintErr("[fastgen] save for the rebuild failed: " + path); return false; }
        _undoStack.Clear(); _undoTop = 0; _ldMapDiffers = false;   // the reload starts a fresh history: no copy of the open map is needed
        MapFile = path;
        _generatorMemoryOverlay = false;   // from here the map loader's own loading screen
        LogGeneratorMemory("saved for the rebuild");
        // the generator steps' garbage (several GB of managed heap) is collected and compacted before the load reads the map:
        // the load's read-ahead otherwise grows on top of it (14.5 GB peaks on a 2500 m map)
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        await Task.Run(() => { System.GC.Collect(System.GC.MaxGeneration, System.GCCollectionMode.Aggressive, true, true); System.GC.WaitForPendingFinalizers(); });
        LogGeneratorMemory("heap compacted before the rebuild");
        await ReloadMapAsync(path);
        if (LoadCancelled || _world == null) return false;
        for (int i = 0; i < 600 && (_mapBuilding || _tdOld != null); i++) await BusyFrames(5);   // gen41: no step may start while any part of the load still runs
        if (keepName != null)
        {
            string full = System.IO.Path.GetFullPath(path);
            _recentMaps.RemoveAll(p => string.Equals(p, full, System.StringComparison.OrdinalIgnoreCase));
            MapFile = keepName; LoadMapDiffers();
            if (!string.IsNullOrEmpty(keepName)) RecordRecent(keepName); else { SavePrefs(); RebuildRecentMenu(); }
        }
        _generatorStepsTunnelInsts = FastGenerationFind(tunnels); _rtlLastBuilt = FastGenerationFind(built);   // the tunnels' pieces in the opened map
        FastGenerationTunnelsMatched = $"{_generatorStepsTunnelInsts.Count}/{tunnels.Count}";
        LogGeneratorMemory("scene built once");
        GD.Print($"[fastgen] scene built once in {sw.ElapsedMilliseconds} ms ({instances.Count} prefabs, {GeneratorMemoryLoadGcs} collections while placing)");
        return true;
    }

    List<(string path, Vector3 at)> FastGenerationKeys(List<Inst> l) => (l ?? new()).Where(i => i != null && !i.Deleted && i.Node != null && IsInstanceValid(i.Node)).Select(i => (InstPath(i), i.Node.GlobalPosition)).ToList();
    List<Inst> FastGenerationFind(List<(string path, Vector3 at)> keys)
    {
        var res = new List<Inst>();
        if (keys.Count == 0) return res;
        var byPath = instances.Where(InstAlive).GroupBy(i => InstPath(i) ?? "").ToDictionary(g => g.Key, g => g.ToList());
        foreach (var (p, at) in keys)
            if (byPath.TryGetValue(p ?? "", out var l)) { var m = l.FirstOrDefault(i => i.Node.GlobalPosition.DistanceSquaredTo(at) < 0.01f); if (m != null) res.Add(m); }
        return res;
    }

    /// <summary>New Procedural Map, fast: the generator steps after the tunnels as data, then one rebuild.</summary>
    async Task<string> FastGenerationRestSteps(List<int> rest, uint seed)   // Hook (GeneratorStepsNewMapAfterLoad)
    {
        string msg;
        _pmNoExtras = true; _generatorMemoryDataCommit = true;
        try { msg = await RunProcManagerAsync(rest, seed); }
        finally { _pmNoExtras = false; _generatorMemoryDataCommit = false; }
        if (_pmStop != "") return msg;   // cancelled / failed: the old map comes back (ProcGen.cs)
        LogGeneratorMemory("generator steps after the tunnels (data)");
        string path = MapFile;
        if (!await FastGenerationRebuildOnce(path, null)) return msg + " | the map could not be opened again";
        FastGenerationOverlayOn("Applying procedural steps…", path);
        return msg;
    }

    bool FastGenerationRerunFast(List<int> steps) => FastGenerationCanFast && steps != null && steps.Count >= 3 && _world != null && _heightRaw != null && !_pmBusy && !_genRunning && !_pftBusy;

    /// <summary>Rerun Generation Steps, fast: tunnels, the steps as data, one rebuild, then the generators and extras (one undo step from the rebuild on).</summary>
    async Task<string> FastGenerationRerunAsync(List<int> steps, uint seed)   // Hook (GeneratorStepsRerunAsync)
    {
        string keep = MapFile ?? "";
        _fastGenerationFast = true; _fastGenerationDone = 0;
        GeneratorMemoryRunBegin($"rerun {steps.Count} steps (fast)");
        var msgs = new List<string>();
        try
        {
            if (_genPanel != null) _genPanel.Visible = false;
            FastGenerationOverlayOn("Running generation steps…", keep);
            GeneratorStepsRunStart();
            _pmBusy = true;
            try { if (GeneratorStepsBool("x26.tunnels")) { msgs.Add(await GeneratorStepsTunnelsAsync()); LogGeneratorMemory("road tunnels"); } }
            finally { _pmBusy = false; }
            _pmNoExtras = true; _generatorMemoryDataCommit = true;
            try { msgs.Add(await RunProcManagerAsync(steps, seed)); }
            finally { _pmNoExtras = false; _generatorMemoryDataCommit = false; }
            string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "RustBuild"); System.IO.Directory.CreateDirectory(tmp);
            tmp = System.IO.Path.Combine(tmp, $"rerun_{System.Environment.ProcessId}.map");
            if (!await FastGenerationRebuildOnce(tmp, keep)) { msgs.Add("the map could not be opened again"); return FastGenerationRerunMsg(msgs); }
            try { System.IO.File.Delete(tmp); } catch { }
            FastGenerationOverlayOn("Applying procedural steps…", null);
            _pmBusy = true;
            try { msgs.Add(await GenRunExtras(true, true, true, "procedural extras")); }
            finally { _pmBusy = false; }
            UndoFold(0, "procedural steps + generators");
            msgs.Add(GeneratorStepsEveryNote());
        }
        finally { await FastGenerationTrim(); FastGenerationOverlayOff(); _fastGenerationFast = false; GeneratorMemoryRunEnd(); RefreshGenPanel(); }
        return FastGenerationRerunMsg(msgs);
    }
    // End of a fast run, still behind the loading screen: caches nothing draws (picking meshes, collider faces, the generator's
    // prefab source, unused models / textures) are freed, like Preferences ▸ General ▸ Memory ▸ Free now without the bundle objects
    // (re-reading those would slow the next placements down).
    async Task FastGenerationTrim()
    {
        if (_loadSub != null && _loadLayer != null && _loadLayer.Visible) _loadSub.Text = "freeing memory…";
        lock (_cargoFaces) _cargoFaces.Clear();
        if (_memEvicting) return;
        _memEvicting = true;
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long before = MemPrivateBytes();
            int n1 = MemEvictData(), n2 = 0;   // picking meshes, templates, component summaries, the generator's prefab source
            for (int round = 0; round < 3; round++) { MemScanUse(); int n = MemEvictUnused(int.MaxValue); n2 += n; if (n == 0) break; }   // models / textures nothing draws (a freed material frees its textures)
            long now = await MemCollect(true);   // compacting: the generator prefab source the double check loaded is several GB
            GD.Print($"[fastgen] freed {n1} cached entries and {n2} unused models / textures: {before >> 20} → {now >> 20} MB in {sw.ElapsedMilliseconds} ms");
        }
        catch (System.Exception e) { GD.PrintErr("[fastgen] free memory: " + e.Message); }
        finally { _memEvicting = false; }
        LogGeneratorMemory("memory freed");
    }

    string FastGenerationRerunMsg(List<string> msgs) { PmMsg(string.Join(" | ", msgs.Where(m => !string.IsNullOrEmpty(m)))); return _pmLast; }
}
