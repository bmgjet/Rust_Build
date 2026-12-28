using Godot;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Memory diagnostics for map load / New Map cycles: process + Godot + GC numbers and every collection field of Main
// whose element count changed since the first snapshot (finds per-map state that is never cleared).
public partial class Main
{
    Dictionary<string, int> _memBase;

    static string MB(long b) => (b / 1048576.0).ToString("F0");

    public string DebugMemStats(bool collect = true)
    {
        if (collect) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        var p = System.Diagnostics.Process.GetCurrentProcess(); p.Refresh();
        long gc = GC.GetTotalMemory(false);
        var rs = RenderingServer.Singleton;
        return $"priv={MB(p.PrivateMemorySize64)} ws={MB(p.WorkingSet64)} godotStatic={MB((long)OS.GetStaticMemoryUsage())} gc={MB(gc)} " +
            $"vram={MB((long)rs.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed))} tex={MB((long)rs.GetRenderingInfo(RenderingServer.RenderingInfo.TextureMemUsed))} " +
            $"buf={MB((long)rs.GetRenderingInfo(RenderingServer.RenderingInfo.BufferMemUsed))} objs={Performance.GetMonitor(Performance.Monitor.ObjectCount)} " +
            $"res={Performance.GetMonitor(Performance.Monitor.ObjectResourceCount)} nodes={Performance.GetMonitor(Performance.Monitor.ObjectNodeCount)} " +
            $"orphans={Performance.GetMonitor(Performance.Monitor.ObjectOrphanNodeCount)} mesh={meshCache.Count} mat={matCache.Count} gtex={godotTexCache.Count} verts={_meshVertsIn / 1000}k→{_meshVertsOut / 1000}k drv={RenderingServer.GetCurrentRenderingDriverName()}";
    }

    Dictionary<string, int> MemFieldCounts()
    {
        var d = new Dictionary<string, int>();
        for (var t = GetType(); t != null && t != typeof(Node3D); t = t.BaseType)
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                object v; try { v = f.GetValue(f.IsStatic ? null : this); } catch { continue; }
                int n = v switch { ICollection c => c.Count, _ => -1 };
                if (n < 0 && v != null && f.FieldType.IsGenericType && v.GetType().GetProperty("Count") is PropertyInfo cp) try { n = Convert.ToInt32(cp.GetValue(v)); } catch { }
                if (n >= 0) d[f.Name] = n;
            }
        return d;
    }

    // First call records the baseline; later calls return the stats and the fields that grew (name base→now).
    public string DebugMemSnap(bool reset = false)
    {
        var now = MemFieldCounts();
        if (_memBase == null || reset) { _memBase = now; return "base " + DebugMemStats(); }
        var grew = now.Where(kv => kv.Value > (_memBase.TryGetValue(kv.Key, out var b) ? b : 0) + 2)
            .OrderByDescending(kv => kv.Value - (_memBase.TryGetValue(kv.Key, out var b2) ? b2 : 0))
            .Take(25).Select(kv => $"{kv.Key} {(_memBase.TryGetValue(kv.Key, out var b3) ? b3 : 0)}→{kv.Value}");
        return DebugMemStats() + " | grew: " + string.Join(", ", grew);
    }

    // Called at the end of TeardownMap: drops every per-asset cache (Godot meshes/materials/textures/collision shapes,
    // AssetStudio Mesh/MonoBehaviour objects) so the next map only holds what it uses. Without this New Map / Open kept
    // all of the previous maps' GPU and managed memory alive (1000 monument map → New Map: +6.5 GB RAM, +2.4 GB VRAM).
    // Graphics ▸ "Keep asset caches between maps" skips it (faster re-open of the same map, memory grows).
    void PurgeMapAssetCaches()
    {
        if (_gfx.KeepCaches || _tdDefer) return;   // LoadAsync.cs: TeardownMapAsync purges after the old nodes are freed
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int n = PurgeClearCaches();
        int ev = PurgeEvictAssets();
        if (n + ev == 0) return;
        PurgeCollect();
        GD.Print($"[mem] purged {n} cached resources, {ev} asset objects ({sw.ElapsedMilliseconds} ms)");
    }

    int PurgeClearCaches()
    {
        int n = meshCache.Count + matCache.Count + godotTexCache.Count + normalTexCache.Count + _skinnedCache.Count;
        if (!_rkKeeping)   // MapReuse.cs: a map switch keeps the asset caches (trimmed to what the next map uses)
        {
            meshCache.Clear(); matCache.Clear(); godotTexCache.Clear(); texColorSpace.Clear(); normalTexCache.Clear();
            _skinnedCache.Clear(); _biomeMatCache.Clear(); _matSrc.Clear(); _glowMats.Clear(); _terrainLayerMats.Clear();
            _ferriteMeshes.Clear(); _ferriteTextures.Clear(); _ferriteMaterials.Clear(); _fWeakMesh.Clear(); _fWeakTex.Clear();   // FerriteMem.cs
            _terrainOverrideMats.Clear();   // TerrainOverride.cs
            ReuseForget();
        }
        _trimeshCache.Clear(); _pickTri.Clear(); _pickNoTri.Clear(); _colTemplates.Clear(); _biomeVisCache.Clear();
        _texMean.Clear(); _texBorder.Clear(); _wireProtos.Clear(); _vvPrefabShapes.Clear();
        _foliageMeshCache.Clear(); _foliageBackMats.Clear(); _bodyMatByUnity.Clear(); _npcWear.Clear();   // MaterialsFoliageWater.cs
        SelCacheClear();   // SelCache.cs
        PlaceTplClear();   // PlaceTpl.cs: prefab templates hold meshes / materials
        VramNearReset();   // VramNear.cs: upgraded textures / per-instance texture lists of the old map
        _memLastUse.Clear(); _lodHlodOf.Clear(); _lodHlodRenderer.Clear();
        _lodGoCache.Clear(); _lodProxyCache.Clear(); _goTagCache.Clear(); _envGoCache.Clear(); _ioGoCache.Clear(); _fxMbKind.Clear();   // fix8: per-GameObject caches (~300k entries after a 6000 m map)   // MemCap.cs / MonumentHlod.cs: they kept the old map's meshes (GPU memory) alive
        return n;
    }

    int PurgeEvictAssets()
    {
        int ev = 0;
        foreach (var sf in bundles.Manager.assetsFileList)
            ev += sf.EvictObjects(o => o is AssetStudio.Mesh || o is AssetStudio.MonoBehaviour || o.GetType() == typeof(AssetStudio.Object));
        return ev;
    }

    static void PurgeCollect()
    {
        GC.Collect(); GC.WaitForPendingFinalizers();
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);   // compacts and returns freed segments to the OS
    }

    // TeardownMapAsync (LoadAsync.cs): the same purge with the asset eviction and the GC on a worker, frames keep drawing.
    async Task PurgeMapAssetCachesAsync()
    {
        if (_gfx.KeepCaches) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool keep = ReuseBegin();   // MapReuse.cs
        int n = PurgeClearCaches();
        ReuseKept();
        long clearMs = sw.ElapsedMilliseconds;
        int ev = keep ? ReuseParsedKeep() : await BusyExclusive(null, PurgeEvictAssets);   // MapReuse.cs: evicted after the next build instead
        long evMs = sw.ElapsedMilliseconds;
        if (keep) ReuseGcStart(); else await Task.Run(PurgeCollectFull);   // MapReuse.cs: the collection runs while the next map is read
        GD.Print($"[mem] purged {n} cached resources, {ev} asset objects ({sw.ElapsedMilliseconds} ms: clear {clearMs}, evict {evMs - clearMs}, gc {sw.ElapsedMilliseconds - evMs}){(keep ? " — " + _rkLast : "")}");
    }

    // perfload: the background collection (GC.Collect(blocking: false)) left the old map's textures to later collections
    // (C# wrappers keep Godot resources until finalized; measured: 2.1 GB of textures still there after the purge), so the
    // next map started with the old one's RAM: its read-ahead stopped at once and the main thread built everything. A full
    // collection on this worker, the finalizers that release the Godot resources, then the wrappers they freed (~1 s, on the
    // loading screen).
    static void PurgeCollectFull()
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    }

    // One surface per Unity submesh. Each surface used to carry the WHOLE vertex array (k submeshes = k copies on the
    // GPU); multi-submesh meshes now upload only the vertices their indices use. Low presets also pack attributes
    // (16-bit positions/UVs, octahedral normal+tangent; Godot needs tangents for that).
    long _meshVertsIn, _meshVertsOut;
    void AddMeshSurface(ArrayMesh am, Vector3[] verts, Vector3[] normals, float[] tangents, Vector2[] uvs, int[] idx, bool multi, Color[] cols = null, Vector2[] uv2 = null)
    {
        int n = verts.Length;
        _meshVertsIn += n;
        if (multi && n > 64)
        {
            var remap = new int[n];
            Array.Fill(remap, -1);
            int c = 0;
            foreach (int v in idx) if (remap[v] < 0) remap[v] = c++;
            if (c < n * 0.9f)
            {
                var v2 = new Vector3[c]; var n2 = new Vector3[c]; var u2 = new Vector2[c]; var t2 = tangents != null ? new float[c * 4] : null;
                for (int i = 0; i < n; i++)
                {
                    int r = remap[i];
                    if (r < 0) continue;
                    v2[r] = verts[i]; n2[r] = normals[i]; u2[r] = uvs[i];
                    if (t2 != null) Array.Copy(tangents, i * 4, t2, r * 4, 4);
                }
                for (int i = 0; i < idx.Length; i++) idx[i] = remap[idx[i]];
                verts = v2; normals = n2; uvs = u2; tangents = t2; n = c;
                cols = RemapArr(cols, remap, c); uv2 = RemapArr(uv2, remap, c);   // LayerBlend.cs
            }
        }
        _meshVertsOut += n;
        var arrays = MeshSurfaceArrays(verts, normals, tangents, uvs, idx, cols, uv2);
        var flags = MeshCompressOn && tangents != null ? Mesh.ArrayFormat.FlagCompressAttributes : 0;
        am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays, null, null, flags);
        MeshCpuNote(am, arrays);   // PlaceWarm.cs: foliage normals without a GPU read-back
    }

    // The arrays a surface is uploaded from. Any thread.
    Godot.Collections.Array MeshSurfaceArrays(Vector3[] verts, Vector3[] normals, float[] tangents, Vector2[] uvs, int[] idx, Color[] cols, Vector2[] uv2)
    {
        MeshDeindex(ref verts, ref normals, ref tangents, ref uvs, ref cols, ref uv2, ref idx);   // LoadMem.cs: small surfaces without an index buffer
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        if (tangents != null) arrays[(int)Mesh.ArrayType.Tangent] = tangents;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        if (cols != null) arrays[(int)Mesh.ArrayType.Color] = cols;
        if (uv2 != null) arrays[(int)Mesh.ArrayType.TexUV2] = uv2;
        if (idx != null) arrays[(int)Mesh.ArrayType.Index] = idx;
        return arrays;
    }


    // AssetStudio objects demand-loaded so far (they stay in SerializedFile.ObjectsDic), per class, with mesh array bytes.
    public string DebugMemAssets()
    {
        var byType = new Dictionary<string, int>();
        long meshBytes = 0;
        static long A(Array a) => a == null ? 0 : (long)a.Length * System.Runtime.InteropServices.Marshal.SizeOf(a.GetType().GetElementType());
        foreach (var sf in bundles.Manager.assetsFileList)
            foreach (var o in sf.ObjectsDic.Values)
            {
                string n = o.GetType().Name;
                byType[n] = byType.TryGetValue(n, out var c) ? c + 1 : 1;
                if (o is AssetStudio.Mesh m && !m.GeometryReleased)   // a released mesh would be re-read just to be counted
                    meshBytes += A(m.m_Vertices) + A(m.m_Normals) + A(m.m_Colors) + A(m.m_UV0) + A(m.m_UV1) + A(m.m_UV2) + A(m.m_UV3) + A(m.m_Tangents)
                        + m.m_Indices.Count * 4L + (m.m_Skin?.Length ?? 0) * 32L;
            }
        return $"meshArrays={MB(meshBytes)}MB " + string.Join(" ", byType.OrderByDescending(kv => kv.Value).Take(14).Select(kv => $"{kv.Key}={kv.Value}"));
    }


    void FmStage(string s) { if (s == _fmStage) return; _fmStage = s; if (_fmTrail.Length < 200) _fmTrail += " > " + s; }

    string _fmStage = "idle", _fmTrail = "idle";
}
