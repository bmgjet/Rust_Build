using AssetStudio;
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using ASM2D = AssetStudio.Texture2D;
using ASMMat = AssetStudio.Material;

namespace RustBuild;

// Map switch (open / reload / procgen through TeardownMapAsync): the Godot meshes, materials and textures built for the old map
// stay in their caches, so the prefabs both maps use are not converted / decoded / built again. Only these asset caches are
// kept (per-map caches, prefab templates, collider templates, pick data are cleared as before) and they are trimmed to what the
// new map uses:
//   1. video memory plan (after the load threads walked the new map's prefabs): kept entries the walk did not touch are dropped,
//      kept textures whose size differs from what the new plan picks are decoded again (with every kept material that uses
//      them), and the plan does not count the kept entries as memory in use;
//   2. end of the build, and once more ~10 s later (after the collections that release dropped materials): kept entries no
//      node uses (Godot reference count = the cache's own wrapper) are dropped.
// So memory after a switch is what the new map needs, never the sum of maps opened before. Graphics ▸ "Keep asset caches"
// still keeps everything; a sync teardown (New Map, errors, Server Save / co-op paths) purges everything as before.
public partial class Main
{
    bool _rkKeeping, _rkOff;
    HashSet<(SerializedFile, long)> _rkMesh, _rkMat, _rkTex, _rkNrm; HashSet<(object, long)> _rkSkin;
    bool _rkMeshPacked;   // kept meshes were built with 16-bit attributes
    int _rkGen;
    string _rkLast = "";
    System.Threading.Tasks.Task _rkGc;
    HashSet<AssetStudio.Object> _rkParsedOld;


    // The teardown's full collection (C# wrappers of the freed nodes and dropped caches) runs while the next map's file and
    // terrain are read; PerfWarmAsync waits for it before the read-ahead.
    void ReuseGcStart() { var prev = _rkGc; _rkGc = System.Threading.Tasks.Task.Run(() => { prev?.Wait(); PurgeCollectFull(); }); }
    async System.Threading.Tasks.Task ReuseGcWait()
    {
        var t = _rkGc;
        if (t == null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!t.IsCompleted) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (_rkGc == t) _rkGc = null;
        if (sw.ElapsedMilliseconds > 50) GD.Print($"[reuse] waited {sw.ElapsedMilliseconds} ms for the teardown's collection");
    }

    // PurgeMapAssetCachesAsync: PurgeClearCaches leaves the asset caches alone while this is set.
    bool ReuseBegin() { _rkKeeping = !_rkOff && !_gfx.KeepCaches; return _rkKeeping; }

    void ReuseKept()
    {
        if (!_rkKeeping) return;
        _rkKeeping = false;
        _rkMesh = new(meshCache.Keys); _rkMat = new(matCache.Keys); _rkTex = new(godotTexCache.Keys); _rkNrm = new(normalTexCache.Keys); _rkSkin = new(_skinnedCache.Keys);
        _rkMeshPacked = MeshCompressOn;
        _rkGen++;
        _rkLast = $"kept {_rkMesh.Count} meshes, {_rkMat.Count} materials, {_rkTex.Count + _rkNrm.Count} textures";
    }

    bool ReusePending => _rkMesh != null;
    void ReuseForget() { _rkMesh = _rkMat = _rkTex = _rkNrm = null; _rkSkin = null; _rkParsedOld = null; }

    // Parsed bundle objects (prefab components, mesh headers) the old map left are kept through the next load (its read-ahead
    // re-parses less: faster, lower peak) and evicted at the settle pass, so they do not pile up over many switches.
    int ReuseParsedKeep()
    {
        var set = _rkParsedOld ?? new HashSet<AssetStudio.Object>();
        foreach (var sf in bundles.Manager.assetsFileList)
            foreach (var o in sf.Objects) if (o is AssetStudio.Mesh || o is AssetStudio.MonoBehaviour || o?.GetType() == typeof(AssetStudio.Object)) set.Add(o);
        _rkParsedOld = set;
        return 0;
    }

    int ReuseParsedEvict()
    {
        var set = _rkParsedOld;
        _rkParsedOld = null;
        if (set == null || set.Count == 0) return 0;
        int n = 0;
        foreach (var sf in bundles.Manager.assetsFileList) lock (sf.Sync) n += sf.EvictObjects(o => set.Contains(o));
        _selRev.Clear(); _selRevN = -1;
        return n;
    }

    // ---- 1. video memory plan ----
    // VramWarmTexturesAsync start: drops kept entries the new map's walk did not touch; returns the video memory the kept
    // entries take (the plan counts the ones still needed itself).
    long ReusePlanBegin()
    {
        if (!ReusePending) return 0;
        long bytes = 0;
        bool d3d = VramD3d12;
        foreach (var k in _rkMesh) if (meshCache.TryGetValue(k, out var am) && GodotObject.IsInstanceValid(am)) { var (raw, _, al) = VramMeshBuffers(am); bytes += d3d ? al : raw; }
        foreach (var k in _rkTex) if (godotTexCache.TryGetValue(k, out var t) && t != null && GodotObject.IsInstanceValid(t)) bytes += VramTexBytes(t);
        foreach (var k in _rkNrm) if (normalTexCache.TryGetValue(k, out var t) && t != null && GodotObject.IsInstanceValid(t)) bytes += VramTexBytes(t);
        int n = ReuseDrop(k => !_perfWarmed.ContainsKey(k), k => !_perfWarmed.ContainsKey(k), k => !_perfWarmed.ContainsKey(k),
            k => !_perfWarmed.ContainsKey((k.Item1, k.Item2 ^ 0x5A5A5A5A5A5AL)), _ => false, false);
        GD.Print($"[reuse] plan: {_rkLast}; {n} not used by this map dropped, {bytes >> 20} MB kept in video memory before");
        if (n > 0) GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, false);   // background: their finalizers release them during the decode
        return bytes;
    }

    // After the plan picked the texture size: kept textures of another size are read again (and the kept materials using them
    // rebuilt), so a map opened after a big one does not keep the big one's smaller textures (or the other way round).
    void ReusePlanPicked(List<((SerializedFile, long) key, ASM2D tex, bool nrm, bool cached)> list)
    {
        if (!ReusePending) return;
        if (_rkMeshPacked && !MeshCompressOn)   // 16-bit meshes of a big map: built again at full precision
        {
            int nm = ReuseDrop(_ => true, _ => false, _ => false, _ => false, _ => true, false);
            GD.Print($"[reuse] {nm} kept 16-bit meshes built again at full precision");
        }
        var stale = new HashSet<(SerializedFile, long)>();
        for (int i = 0; i < list.Count; i++)
        {
            var e = list[i];
            if (!e.cached || e.tex == null) continue;
            var cache = e.nrm ? normalTexCache : godotTexCache;
            if (!(e.nrm ? _rkNrm : _rkTex).Contains(e.key) || !cache.TryGetValue(e.key, out var t) || t == null || !GodotObject.IsInstanceValid(t)) continue;
            int have = Math.Max(t.GetWidth(), t.GetHeight()), orig = Math.Max(e.tex.m_Width, e.tex.m_Height);
            int want = Math.Min(orig, e.nrm ? _gfxNormalCap : GfxMaxTex);
            if (have * 2 > want && have < want * 2) continue;
            cache.Remove(e.key);
            if (!e.nrm) texColorSpace.Remove(e.key);
            stale.Add(e.key);
            list[i] = (e.key, e.tex, e.nrm, false);
        }
        if (stale.Count == 0) return;
        int mats = ReuseDrop(_ => false, k => ReuseMatUses(k, stale), _ => false, _ => false, _ => false, false);
        GD.Print($"[reuse] {stale.Count} kept textures at another size read again, {mats} materials using them rebuilt");
    }

    bool ReuseMatUses((SerializedFile, long) key, HashSet<(SerializedFile, long)> tex)
    {
        if (bundles.Manager.LoadObjectByPathID(key.Item1, key.Item2) is not ASMMat um || um.m_SavedProperties?.m_TexEnvs == null) return true;
        foreach (var kv in um.m_SavedProperties.m_TexEnvs)
        {
            var p = kv.Value.m_Texture;
            if (p.m_PathID != 0 && p.TryGet(out var t) && tex.Contains((t.assetsFile, t.m_PathID))) return true;
        }
        return false;
    }

    // ---- 2. after the build ----
    // PerfWarmDone hook (before LoadMemAfterBuild's collection): kept entries nothing uses go; a second pass after the
    // collections catches textures that only the dropped materials held.
    void ReuseAfterBuild()
    {
        if (!ReusePending) return;
        int n = ReuseDropUnused();
        GD.Print($"[reuse] after build: {_rkLast}; {n} unused dropped");
        _rkSettleGen = _rkGen; _rkSettleSw.Restart();
        if (!_rkSettleOn) { _rkSettleOn = true; GetTree().ProcessFrame += ReuseSettleTick; }
    }

    int _rkSettleGen; bool _rkSettleOn;
    readonly System.Diagnostics.Stopwatch _rkSettleSw = new();
    // ~10 s after the build (the load tail and LoadMemAfterBuild's collection are done; wall clock, not game time)
    void ReuseSettleTick()
    {
        if (_rkSettleSw.Elapsed.TotalSeconds < 10 || (MapLoading || BusyActive) && _rkSettleGen == _rkGen && _rkSettleSw.Elapsed.TotalSeconds < 120) return;
        GetTree().ProcessFrame -= ReuseSettleTick; _rkSettleOn = false;
        if (_rkSettleGen != _rkGen || !ReusePending || MapLoading || BusyActive) return;
        int n2 = ReuseDropUnused(), ev = ReuseParsedEvict();
        GD.Print($"[reuse] settled: {n2} more unused dropped, {ev} parsed bundle objects of the previous map evicted; caches now {meshCache.Count} meshes, {matCache.Count} materials, {godotTexCache.Count + normalTexCache.Count} textures");
        ReuseForget();
        if (n2 + ev > 0) _ = System.Threading.Tasks.Task.Run(() => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); });
    }

    static bool ReuseUnused(GodotObject o) => o is RefCounted rc && GodotObject.IsInstanceValid(rc) && rc.GetReferenceCount() <= 1;

    int ReuseDropUnused() =>
        ReuseDrop(k => meshCache.TryGetValue(k, out var m) && ReuseUnused(m), k => matCache.TryGetValue(k, out var m) && ReuseUnused(m),
            k => godotTexCache.TryGetValue(k, out var t) && ReuseUnused(t), k => normalTexCache.TryGetValue(k, out var t) && ReuseUnused(t),
            k => _skinnedCache.TryGetValue(k, out var m) && ReuseUnused(m), true);

    // Drops kept entries the predicates pick. A dropped material takes its biome copies, glow entry and terrain passes with it
    // (they would keep it, and its textures, alive); with onlyUnusedCopies a material whose biome copy is still drawn stays.
    int ReuseDrop(Func<(SerializedFile, long), bool> mesh, Func<(SerializedFile, long), bool> mat, Func<(SerializedFile, long), bool> tex,
        Func<(SerializedFile, long), bool> nrm, Func<(object, long), bool> skin, bool onlyUnusedCopies)
    {
        int n = 0;
        foreach (var k in _rkMesh.ToList()) { if (!meshCache.TryGetValue(k, out var am)) { _rkMesh.Remove(k); continue; } if (!mesh(k)) continue; meshCache.Remove(k); MemDropMesh(am); _rkMesh.Remove(k); n++; }
        foreach (var k in _rkSkin.ToList()) { if (!_skinnedCache.TryGetValue(k, out var am)) { _rkSkin.Remove(k); continue; } if (!skin(k)) continue; _skinnedCache.Remove(k); MemDropMesh(am); _rkSkin.Remove(k); n++; }
        var dropped = new HashSet<StandardMaterial3D>();
        var copies = _biomeMatCache.GroupBy(kv => kv.Key.Item1).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var k in _rkMat.ToList())
        {
            if (!matCache.TryGetValue(k, out var m)) { _rkMat.Remove(k); continue; }
            if (!mat(k)) continue;
            if (copies.TryGetValue(m, out var cl))
            {
                if (onlyUnusedCopies && cl.Any(kv => !ReuseUnused(kv.Value))) continue;
                foreach (var kv in cl) { _biomeMatCache.Remove(kv.Key); dropped.Add(kv.Value); }
            }
            matCache.Remove(k); _matSrc.Remove(m); _memLastUse.Remove(m); dropped.Add(m); _rkMat.Remove(k); n++;
        }
        if (dropped.Count > 0) ReuseDropPasses(dropped);
        foreach (var k in _rkTex.ToList()) { if (!godotTexCache.TryGetValue(k, out var t)) { _rkTex.Remove(k); continue; } if (!tex(k)) continue; godotTexCache.Remove(k); texColorSpace.Remove(k); if (t != null) _memLastUse.Remove(t); _rkTex.Remove(k); n++; }
        foreach (var k in _rkNrm.ToList()) { if (!normalTexCache.TryGetValue(k, out var t)) { _rkNrm.Remove(k); continue; } if (!nrm(k)) continue; normalTexCache.Remove(k); if (t != null) _memLastUse.Remove(t); _rkNrm.Remove(k); n++; }
        return n;
    }

    // Terrain-layer / terrain-override passes and glow entries of dropped materials, unless a material still cached shares them.
    void ReuseDropPasses(HashSet<StandardMaterial3D> dropped)
    {
        static void Chain(Godot.Material m, HashSet<Godot.Material> into) { for (var p = m?.NextPass; p != null && into.Add(p); p = p.NextPass) { } }
        var gone = new HashSet<Godot.Material>(); var live = new HashSet<Godot.Material>();
        foreach (var m in dropped) if (GodotObject.IsInstanceValid(m)) Chain(m, gone);
        foreach (var m in matCache.Values) if (GodotObject.IsInstanceValid(m)) Chain(m, live);
        foreach (var m in _biomeMatCache.Values) if (GodotObject.IsInstanceValid(m)) Chain(m, live);
        gone.ExceptWith(live);
        if (gone.Count > 0)
        {
            _terrainLayerMats.RemoveAll(p => gone.Contains(p));
            _terrainOverrideMats.RemoveAll(p => gone.Contains(p));
        }
        _glowMats.RemoveAll(g => dropped.Contains(g.m));
    }
}
