using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// Memory on a Ferrite client. Meshes, textures and materials built from the packs live in caches of their own
// (_ferriteMeshes / _ferriteTextures / _ferriteMaterials), which the RAM cap (MemCap.cs), the video memory limit (Vram.cs)
// and the map switch (MapReuse.cs) did not know: nothing in them was ever released. Here:
//   1. entries no node uses any more leave the caches (weakly remembered: whatever still holds one keeps it, and asking
//      for it again returns that same object instead of a second copy);
//   2. the decoded textures waiting at the end of a map load are fitted to what is left of the video memory limit;
//   3. once they are on the graphics card, the memory the load left committed is given back;
//   4. parsed component data of the shim (FerriteShim.cs) is dropped with the other parsed bundle data (made again on demand).
public partial class Main
{
    readonly Dictionary<string, WeakReference> _fWeakMesh = new(StringComparer.OrdinalIgnoreCase), _fWeakTex = new(StringComparer.OrdinalIgnoreCase);

    static T FWeakTake<T>(Dictionary<string, WeakReference> d, string key) where T : GodotObject
    {
        if (!d.Remove(key, out var w)) return null;
        return w.Target is T t && GodotObject.IsInstanceValid(t) ? t : null;
    }

    /// <summary>Ferrite cache entries only the cache itself holds: dropped. Textures of dropped materials follow in the next
    /// round, after a collection released the materials.</summary>
    int FerriteFreeUnused()
    {
        if (!FerriteReady || MapLoading) return 0;
        static bool Unused(GodotObject o) => o is RefCounted rc && GodotObject.IsInstanceValid(rc) && rc.GetReferenceCount() <= 1;
        int n = 0;
        // materials first (their biome copies before them): they hold the textures
        foreach (var kv in _biomeMatCache.ToList()) if (Unused(kv.Value)) { _biomeMatCache.Remove(kv.Key); n++; }
        var based = new HashSet<StandardMaterial3D>(_biomeMatCache.Keys.Select(b => b.Item1));
        var gone = new HashSet<StandardMaterial3D>();
        foreach (var kv in _ferriteMaterials.ToList())
        {
            var m = kv.Value;
            if (m == null || !Unused(m) || based.Contains(m) || NeUses(m)) continue;
            _ferriteMaterials.Remove(kv.Key); gone.Add(m); n++;
        }
        if (gone.Count > 0)
        {
            foreach (var kv in matCache.ToList()) if (kv.Value is { } m && gone.Contains(m)) matCache.Remove(kv.Key);
            foreach (var m in gone) { _matSrc.Remove(m); _memLastUse.Remove(m); }
            ReuseDropPasses(gone);   // MapReuse.cs: terrain passes / glow entries made for them
        }
        foreach (var kv in _ferriteMeshes.ToList())
        {
            var m = kv.Value;
            if (m == null || !Unused(m) || m.GetSurfaceCount() == 0) continue;   // an empty mesh = "could not be read", kept so it is not tried again
            _ferriteMeshes.Remove(kv.Key); _fWeakMesh[kv.Key] = new WeakReference(m); MemDropMesh(m); n++;
        }
        foreach (var kv in _ferriteTextures.ToList())
        {
            var t = kv.Value;
            if (t == null || !Unused(t) || _ferriteTexRaw.ContainsKey(kv.Key)) continue;
            _ferriteTextures.Remove(kv.Key); _fWeakTex[kv.Key] = new WeakReference(t); _memLastUse.Remove(t); n++;
        }
        foreach (var d in new[] { _fWeakMesh, _fWeakTex })
            foreach (var k in d.Where(kv => !kv.Value.IsAlive).Select(kv => kv.Key).ToList()) d.Remove(k);
        return n;
    }

    // Parsed shim components: like the Unity bundles' MonoBehaviours, read again when something asks for them.
    int FShimEvict()
    {
        var f = _fShimFile;
        if (f == null) return 0;
        lock (f.Sync)
        {
            var drop = f.ObjectsDic.Where(kv => kv.Value is AssetStudio.MonoBehaviour or AssetStudio.VirtualComponent).Select(kv => kv.Key).ToList();
            foreach (var k in drop) f.ObjectsDic.Remove(k);
            return drop.Count;
        }
    }

    // ---- textures against the video memory limit ----
    // The largest size at which the textures still waiting fit into the limit (90 %, the monitor acts at 97 %). Never under
    // 256 px: below that they save next to nothing, and it is the models that are too big.
    void FerriteTexPlan()
    {
        if (_vramOff || _ferriteTexDoneQ.IsEmpty) return;
        long avail = VramLimit * 90 / 100 - VramUsed();
        int user = Math.Clamp(GfxMaxTex, 64, 8192), pick = user;
        var list = _ferriteTexDoneQ.ToArray();
        long at = 0;
        for (int cap = user; ; cap /= 2)
        {
            at = 0;
            foreach (var (_, _, r) in list)
            {
                if (r?.Data == null) continue;
                long b = r.Mips ? r.Data.Length : r.Data.Length * 4L / 3;
                for (int m = Math.Max(r.W, r.H); m > cap; m /= 2) b /= 4;
                at += b;
            }
            pick = cap;
            if (at <= avail || cap / 2 < 256) break;
        }
        if (pick >= user) return;
        _vramTexCap = pick;
        _gfxNormalCap = Math.Min(1024, GfxMaxTex);
        _vramPlan = $"limit {VramMB(VramLimit)} MB, in use {VramMB(VramUsed())} MB, {list.Length} textures ~{VramMB(at)} MB at {pick} px";
        GD.Print("[vram] plan: " + _vramPlan);
    }

    // VramNear.cs: a texture the limit made smaller, read again at the full size (null: it has no larger one).
    readonly HashSet<string> _fTexFull = new(StringComparer.OrdinalIgnoreCase);
    Image FerriteTexAt(string key, int cap, int cur)
    {
        if (!FerriteReady || _fTexFull.Contains(key)) return null;
        int bar = key.IndexOf('|');
        if (!AssetGuid.TryParse(bar < 0 ? key : key[..bar], out var guid)) return null;
        int usage = bar < 0 ? FTexColor : key[bar + 1] == 'n' ? FTexNormal : FTexData;
        if (!_ferrite.TryFindById(new AssetId(guid, 0L), out var pack, out int entry) && !_ferrite.TryFindByGuidOnly(guid, out pack, out entry)) return null;
        var blob = _ferrite.ReadBlob(pack, entry);
        if (blob == null) return null;
        using var pin = _ferrite.Pin(blob);
        var raw = ConvertFerriteTexture(pin, usage, cap);
        if (raw == null || Math.Max(raw.W, raw.H) <= cur) { _fTexFull.Add(key); return null; }
        return BuildFerriteImage(raw);
    }

    // ---- after a map load ----
    // The textures' decoded bytes (1-3 GB on a big map) were garbage only after LoadMemAfterBuild's collection, and stayed
    // committed. Unused entries go first, so that the same collection releases them.
    int _fSettleRun;
    void FerriteLoadSettled() => _ = FerriteLoadSettledAsync();
    async Task FerriteLoadSettledAsync()
    {
        try
        {
            // the end of the load: textures all swapped in and the load's own steps over (seconds on a slow PC)
            int run = ++_fSettleRun;
            double t0 = NowS;
            do
            {
                await ToSignal(GetTree().CreateTimer(1.5), SceneTreeTimer.SignalName.Timeout);
                if (run != _fSettleRun || !FerriteReady || NowS - t0 > 300) return;   // another load started
            }
            while (MapLoading || !_ferriteTexDoneQ.IsEmpty);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long before = MemPrivateBytes();
            int n = _gfx.KeepCaches ? 0 : FerriteFreeUnused(), ev = FShimEvict();
            await Task.Run(() => { GC.Collect(); GC.WaitForPendingFinalizers(); });
            if (MapLoading) return;
            if (!_gfx.KeepCaches) n += FerriteFreeUnused();
            await Task.Run(PurgeCollect);
            GD.Print($"[mem] ferrite load settled: {n} unused models/materials/textures and {ev} parsed components dropped, {before >> 20} -> {MemPrivateBytes() >> 20} MB ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception e) { GD.PrintErr("[mem] ferrite settle: " + e.Message); }
    }

    // One line saying what holds the memory (the RAM cap's log line).
    string MemBreakdown()
    {
        var gi = GC.GetGCMemoryInfo();
        long Mon(Performance.Monitor m) => (long)Performance.GetMonitor(m);
        return $"managed {GC.GetTotalMemory(false) >> 20} MB (reserved {gi.TotalCommittedBytes >> 20}), video {VramUsed() >> 20} MB (textures {Mon(Performance.Monitor.RenderTextureMemUsed) >> 20}, buffers {Mon(Performance.Monitor.RenderBufferMemUsed) >> 20}), "
            + $"{Mon(Performance.Monitor.ObjectNodeCount)} nodes, {Mon(Performance.Monitor.ObjectCount)} objects, {Mon(Performance.Monitor.ObjectOrphanNodeCount)} orphans, plants {_neLive} in use + {_nePooled} spare, "
            + $"shapes {_trimeshCache.Count}, driver {RenderingServer.GetCurrentRenderingDriverName()}";
    }

    // Triangles of a mesh for a collider. Mesh.GetFaces also builds a search tree and keeps it inside the mesh for good
    // (several times the triangles' own size); this reads the surfaces and keeps nothing.
    static Vector3[] MeshFacesOf(Mesh m)
    {
        if (m is not ArrayMesh) return m.GetFaces();
        var o = new List<Vector3>();
        for (int s = 0; s < m.GetSurfaceCount(); s++)
        {
            if (m is ArrayMesh am && am.SurfaceGetPrimitiveType(s) != Mesh.PrimitiveType.Triangles) continue;
            using var a = MeshArrays(m, s);
            if (a.Count < (int)Mesh.ArrayType.Max) continue;
            var v = a[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            var ix = a[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.Nil ? null : a[(int)Mesh.ArrayType.Index].AsInt32Array();
            if (ix == null || ix.Length == 0) { for (int i = 0; i + 2 < v.Length; i += 3) { o.Add(v[i]); o.Add(v[i + 1]); o.Add(v[i + 2]); } }
            else for (int i = 0; i + 2 < ix.Length; i += 3) { o.Add(v[ix[i]]); o.Add(v[ix[i + 1]]); o.Add(v[ix[i + 2]]); }
        }
        return o.ToArray();
    }

    // Leaving play mode: collider shapes no body near the player uses go (a long flight left every monument's behind).
    void PlayTrimShapes()
    {
        foreach (var kv in _trimeshCache.ToList())
            if (kv.Value == null || !GodotObject.IsInstanceValid(kv.Value) || kv.Value.GetReferenceCount() <= 1) _trimeshCache.Remove(kv.Key);
    }
}
