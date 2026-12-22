extern alias wg;
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Color = Godot.Color;
using Vector2 = Godot.Vector2;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// RAM cap (Preferences ▸ General ▸ Memory ▸ "Max RAM (GB)", default = physical RAM − 4 GB): a monitor reads the
// process's private bytes every 2 s on a worker; above the cap it frees cached data, least recently used first, until the
// process is under 90 % of the cap, and shows a small notice. Never what is on screen:
//   1. data only: picking triangle meshes (not the 16 most recently selected prefabs), worker-built triangles, component
//      summaries, collision-shape caches outside play mode, the procedural generator's server prefab source (no job
//      running), Server Spawns models while the layer is hidden (rebuilt from the last run when shown again);
//   2. meshes / materials / textures in the asset caches that no node uses any more (Godot reference count = the cache's
//      own wrapper), oldest last use first — what placed prefabs draw is always referenced, so it stays;
//   3. parsed bundle objects (meshes, MonoBehaviours), re-read from the bundles on demand.
// DebugMemCap(gb) runs one check with a given cap and returns the before / after numbers.
public partial class Main
{
    double _memCapGb = -1;   // < 0 = default
    bool _memMonOn;
    bool _memEvicting;
    long _memScanClock;
    readonly Dictionary<GodotObject, long> _memLastUse = new();
    WGen.SpawnRunResult _memSpParked;
    Label _memNote; double _memNoteT;
    string _memLast = "";
    Label _memUsageLbl;

    static double MemTotalGb() { try { return Win32Native.PhysicalMemory().total / 1073741824.0; } catch { return 16; } }
    static double MemDefaultCapGb() { double t = MemTotalGb(); return Math.Floor(Math.Max(t - 4, Math.Min(4, t * 0.75)) * 2) / 2; }   // half-GB steps like the setting
    double MemCapGb => _memCapGb > 0 ? _memCapGb : MemDefaultCapGb();

    void MemCapLoadPrefs(ConfigFile cf)
    {
        _memCapGb = (double)cf.GetValue("general", "maxRamGb", -1.0);
        if (!_memMonOn) { _memMonOn = true; Callable.From(() => { _ = MemMonitorLoop(); }).CallDeferred(); }
    }
    void MemCapSavePrefs(ConfigFile cf) => cf.SetValue("general", "maxRamGb", _memCapGb);

    // General tab rows (Settings.cs).
    void MemCapSettingsRows(VBoxContainer g)
    {
        SHead(g, "Memory");
        SSpin(g, "Max RAM (GB)", 2, Math.Max(4, Math.Ceiling(MemTotalGb())), 0.5, " GB", () => MemCapGb, v => _memCapGb = Math.Abs(v - MemDefaultCapGb()) < 0.05 ? -1 : v,
            $"When RustBuild uses more than this, cached models, textures and picking data that are not on screen are unloaded (least recently used first). Default: physical RAM − 4 GB = {MemDefaultCapGb():0.#} GB.");
        _memUsageLbl = SNote(g, "");
        _setRefresh.Add(() => _memUsageLbl.Text = MemUsageText());
        SButton(g, "Free cached memory now", () => _ = MemEvictAsync(true), "Unload every cache that is not on screen, now.");
    }

    string MemUsageText()
    {
        long priv = 0; try { var p = System.Diagnostics.Process.GetCurrentProcess(); priv = p.PrivateMemorySize64; } catch { }
        return $"In use now: {priv / 1073741824.0:0.0} GB of {MemTotalGb():0.#} GB physical; cap {MemCapGb:0.#} GB.{(_memLast.Length > 0 ? " Last unload: " + _memLast : "")}";
    }

    static long MemPrivateBytes() { try { using var p = System.Diagnostics.Process.GetCurrentProcess(); return p.PrivateMemorySize64; } catch { return 0; } }

    async Task MemMonitorLoop()
    {
        while (IsInsideTree())
        {
            await ToSignal(GetTree().CreateTimer(2.0), SceneTreeTimer.SignalName.Timeout);
            try
            {
                if (_memSpParked != null && _spShow && _spInst == null && !_spBusy) { var r = _memSpParked; _memSpParked = null; SpAccept(r); }
                MemNoteTick();
                if (MapLoading) { LoadMemMonitor(await Task.Run(MemPrivateBytes), (long)(MemCapGb * 1073741824.0)); continue; }   // LoadMem.cs
                if (_memEvicting || BusyActive) continue;
                long priv = await Task.Run(MemPrivateBytes);
                long cap = (long)(MemCapGb * 1073741824.0);
                if (priv > cap * 0.75) MemScanUse();
                if (priv > cap && MemCapRetryOk(priv, cap)) await MemEvictAsync(false);   // PerfEdit.cs: no retry loop when nothing was freed
            }
            catch (Exception e) { GD.PrintErr("[memcap] " + e.Message); }
        }
    }

    // Last time each cached resource was seen in use (referenced by more than the cache's own wrapper).
    void MemScanUse()
    {
        long now = ++_memScanClock;
        void Scan<T>(IEnumerable<T> vals) where T : GodotObject
        {
            foreach (var v in vals)
            {
                if (v is not RefCounted rc || !GodotObject.IsInstanceValid(rc)) continue;
                if (rc.GetReferenceCount() > 1 || !_memLastUse.ContainsKey(rc)) _memLastUse[rc] = now;
            }
        }
        Scan(_ferriteMeshes.Values); Scan(_ferriteTextures.Values);   // FerriteMem.cs
        Scan(meshCache.Values); Scan(matCache.Values); Scan(godotTexCache.Values); Scan(normalTexCache.Values); Scan(_skinnedCache.Values); Scan(_biomeMatCache.Values);
        if (_memLastUse.Count > 200000) _memLastUse.Clear();
    }

    async Task<string> MemEvictAsync(bool all)
    {
        if (_memEvicting) return "busy";
        _memEvicting = true;
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long cap = (long)(MemCapGb * 1073741824.0), target = all ? 0 : (long)(cap * 0.9);
            long before = await Task.Run(MemPrivateBytes), now = before;
            var done = new List<string>();
            // 1. data only
            int n1 = MemEvictData();
            if (n1 > 0) { now = await MemCollect(false); done.Add($"{n1} picking/summary/generator entries"); }
            // 2. unused meshes / materials / textures, oldest last use first, in rounds (a freed material frees its textures)
            for (int round = 0; round < 6 && now > target; round++)
            {
                MemScanUse();
                int n2 = MemEvictUnused(all ? int.MaxValue : 0) + FerriteFreeUnused();
                if (n2 == 0) break;
                done.Add($"{n2} unused models/materials/textures");
                now = await MemCollect(false);
            }
            // 2b. oldest undo steps (UndoDepth.cs) when the history holds a lot
            if (now > target && !all) { int nu = UndoEvictForMemory(); if (nu > 0) { done.Add($"{nu} oldest undo step(s)"); now = await MemCollect(false); } }
            // 3. parsed bundle objects
            if (now > target)
            {
                int n3 = FShimEvict();   // FerriteMem.cs
                foreach (var sf in bundles.Manager.assetsFileList)
                    n3 += sf.EvictObjects(o => o is AssetStudio.Mesh || o is AssetStudio.MonoBehaviour || o.GetType() == typeof(AssetStudio.Object));
                _selRev.Clear(); _selRevN = -1;
                if (n3 > 0) done.Add($"{n3} bundle objects");
                now = await MemCollect(true);
            }
            else if (done.Count > 0) now = await MemCollect(true);
            double freed = (before - now) / 1073741824.0;
            if (!all) MemCapPassDone(before, now, cap);
            _memLast = $"{DateTime.Now:HH:mm} freed {freed:0.0} GB ({before / 1073741824.0:0.0} → {now / 1073741824.0:0.0} GB)";
            string msg = $"[memcap] {(all ? "manual" : $"over the {MemCapGb:0.#} GB cap")}: {string.Join(", ", done)}; {before / 1048576} → {now / 1048576} MB in {sw.ElapsedMilliseconds} ms";
            GD.Print(msg + " | " + MemBreakdown());
            MemNotice(all ? $"Freed {Math.Max(0, freed):0.0} GB of cached data (now {now / 1073741824.0:0.0} GB)."
                          : $"RAM over the {MemCapGb:0.#} GB cap: unloaded cached data not on screen, {Math.Max(0, freed):0.0} GB freed (now {now / 1073741824.0:0.0} GB).");
            if (_memUsageLbl != null && GodotObject.IsInstanceValid(_memUsageLbl)) _memUsageLbl.Text = MemUsageText();
            return msg;
        }
        finally { _memEvicting = false; }
    }

    async Task<long> MemCollect(bool compact)
    {
        return await Task.Run(() =>
        {
            GC.Collect(); GC.WaitForPendingFinalizers();
            if (compact) System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, compact ? GCCollectionMode.Aggressive : GCCollectionMode.Forced, true, compact);
            GC.WaitForPendingFinalizers();
            return MemPrivateBytes();
        });
    }

    int MemEvictData()
    {
        int n = PlaceTplClear();   // PlaceTpl.cs: prefab templates keep meshes / materials in use
        var keep = new HashSet<Mesh>(_selPinned);
        foreach (var ins in _selection) MemMeshesOf(ins, keep);
        MemMeshesOf(_selected, keep);
        foreach (var m in _pickTri.Keys.ToList()) if (!keep.Contains(m)) { _pickTri.Remove(m); _pickTriUse.Remove(m); n++; }
        n += _pickNoTri.Count + _selTriReady.Count + _compCache.Count;
        n += MemReleaseGeometry();   // LoadMem.cs: decoded mesh arrays of meshes already on the GPU
        _pickNoTri.Clear(); _selTriReady.Clear(); _selTriQueued.Clear(); _compCache.Clear(); _selRev.Clear(); _selRevN = -1;
        if (!_playMode) { n += _trimeshCache.Count; _trimeshCache.Clear(); }
        if (_genSource != null && !_genRunning && !_pmBusy && !_pftBusy && !_spBusy) { lock (_genSourceLock) _genSource = null; _spOwnsGenSource = false; n++; }
        if (!_spShow && _spInst != null && !_spBusy && _spLastRun != null)
        {
            _memSpParked = _spLastRun; n += _spTpls.Count;
            SpFreeAll(keepUi: true);
        }
        return n;
    }

    void MemMeshesOf(Inst ins, HashSet<Mesh> into)
    {
        if (!InstAlive(ins) || !_instGeo.TryGetValue(ins, out var g)) return;
        foreach (var mi in g.Meshes) if (GodotObject.IsInstanceValid(mi) && mi.Mesh != null) into.Add(mi.Mesh);
    }

    // Unused = only the cache's own wrapper holds it. all: every unused entry; else the oldest half (at least 64).
    int MemEvictUnused(int max)
    {
        var cands = new List<(long use, Action drop)>();
        static bool Unused(GodotObject o) => o is RefCounted rc && GodotObject.IsInstanceValid(rc) && rc.GetReferenceCount() <= 1;
        long Use(GodotObject o) => _memLastUse.TryGetValue(o, out var t) ? t : 0;
        foreach (var kv in meshCache) if (Unused(kv.Value)) { var k = kv.Key; var v = kv.Value; cands.Add((Use(v), () => { meshCache.Remove(k); MemDropMesh(v); })); }
        foreach (var kv in _skinnedCache) if (Unused(kv.Value)) { var k = kv.Key; var v = kv.Value; cands.Add((Use(v), () => { _skinnedCache.Remove(k); MemDropMesh(v); })); }
        foreach (var kv in _biomeMatCache) if (Unused(kv.Value)) { var k = kv.Key; cands.Add((Use(kv.Value), () => _biomeMatCache.Remove(k))); }
        var biomeBase = new HashSet<StandardMaterial3D>(_biomeMatCache.Keys.Select(b => b.Item1));
        foreach (var kv in matCache)
            if (Unused(kv.Value))
            {
                var k = kv.Key; var v = kv.Value;
                if (biomeBase.Contains(v)) continue;   // its biome copy may still be drawn; the copy goes first
                cands.Add((Use(v), () => { matCache.Remove(k); _matSrc.Remove(v); }));
            }
        foreach (var kv in godotTexCache) if (Unused(kv.Value)) { var k = kv.Key; cands.Add((Use(kv.Value), () => { godotTexCache.Remove(k); texColorSpace.Remove(k); })); }
        foreach (var kv in normalTexCache) if (Unused(kv.Value)) { var k = kv.Key; cands.Add((Use(kv.Value), () => normalTexCache.Remove(k))); }
        if (cands.Count == 0) return 0;
        cands.Sort((a, b) => a.use.CompareTo(b.use));
        int take = max > 0 ? Math.Min(max, cands.Count) : Math.Min(cands.Count, Math.Max(64, cands.Count / 2));
        for (int i = 0; i < take; i++) cands[i].drop();
        return take;
    }

    void MemDropMesh(ArrayMesh m)
    {
        _pickTri.Remove(m); _pickTriUse.Remove(m); _pickNoTri.Remove(m); _selTriReady.TryRemove(m, out _); _selTriQueued.Remove(m); _selRev.Remove(m);
        _memLastUse.Remove(m);
    }

    // ---- notice ----
    void MemNotice(string text) => Notify(text + VramNoteLine(), LogWarn);   // Console.cs notice stack; Vram.cs

    void MemNoteTick()
    {
        if (_memNote != null && GodotObject.IsInstanceValid(_memNote) && _memNote.Visible && Time.GetTicksMsec() / 1000.0 > _memNoteT) _memNote.Visible = false;
    }

    async Task DbgMemCap(double gb)
    {
        double save = _memCapGb;
        try
        {
            if (gb > 0) _memCapGb = gb;
            string a = DebugMemStats(false);
            long priv = await Task.Run(MemPrivateBytes);
            string r = priv > MemCapGb * 1073741824.0 ? await MemEvictAsync(false) : "under the cap, nothing unloaded";
            await LvFrames(3);
            _dbgAsync = $"ok cap={MemCapGb:0.0}GB default={MemDefaultCapGb():0.0}GB\nbefore: {a}\n{r}\nafter:  {DebugMemStats(false)}\nnotice visible={_memNote?.Visible} '{_memNote?.Text}'";
        }
        catch (Exception e) { _dbgAsync = "fail: " + e; }
        finally { _memCapGb = save; }
    }
}
