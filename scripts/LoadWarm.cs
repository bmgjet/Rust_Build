using Godot;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using GameObject = AssetStudio.GameObject;
using ASM = AssetStudio.Mesh;
using ASM2D = AssetStudio.Texture2D;
using ASMMat = AssetStudio.Material;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Mesh = Godot.Mesh;

namespace RustBuild;

// Threaded map loading. Before the (main-thread) placement loop, worker threads walk every distinct prefab of the
// map and do the heavy, scene-free work: AssetStudio object parsing (meshes, renderers, transforms, materials —
// BundleIO's concurrent mode gives each object a private copy of its bytes and locks the shared tables), texture
// reads (only the mips that survive the texture-size cap) + DDS decode into Godot Images, normal-map unpacking,
// mesh conversion to Godot arrays and LOD component parsing. The placement loop then only builds nodes, materials
// and uploads (RenderingServer / scene tree stay on the main thread). Thread count follows the CPU
// (Graphics ▸ System ▸ Loading threads, Auto = cores − 1, max 12).
public partial class Main
{
    readonly ConcurrentDictionary<(SerializedFile, long), Image> _perfPreTex = new();
    readonly ConcurrentDictionary<(SerializedFile, long), Image> _perfPreNrm = new();
    readonly ConcurrentDictionary<(SerializedFile, long), PerfPreMesh> _perfPreMesh = new();
    readonly ConcurrentDictionary<(SerializedFile, long), byte> _perfWarmed = new();
    int _perfLoadThreads;   // 0 = auto
    long _pwMeshT, _pwTexT, _pwNrmT;   // perfload: warm-up CPU ticks per kind
    public string PerfLastWarm = "";

    sealed class PerfPreMesh
    {
        public string Name;
        public int VertsIn, VertsOut;
        public List<(Vector3[] v, Vector3[] n, float[] t, Vector2[] uv, int[] idx, Godot.Color[] col, Vector2[] uv2)> Surfaces = new();
    }

    int PerfThreads()
    {
        if (_perfLoadThreads > 0) return Math.Clamp(_perfLoadThreads, 1, 64);
        int cores = System.Environment.ProcessorCount;
        int n = Math.Clamp(cores - 1, 1, 12);
        try { if (Win32Native.PhysicalMemory().avail < 3L << 30) n = Math.Min(n, 4); } catch { }   // little free RAM: fewer buffers in flight
        return n;
    }

    // Hook in BuildWorldAsync before the placement loop.
    async Task PerfWarmAsync(MapIO.WorldData w, bool pump, float f0, float f1)
    {
        await ReuseGcWait();   // MapReuse.cs: the teardown's collection is done before the read-ahead starts
        LoadMemBeforeWarm();   // LoadMem.cs
        VramLoadBegin();   // Vram.cs
        int threads = PerfThreads();
        if (threads <= 1 || w?.prefabs == null || w.prefabs.Count == 0) { PerfLastWarm = "off"; return; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var roots = new List<GameObject>();
        var seen = new HashSet<uint>();
        foreach (var p in w.prefabs)
        {
            if (!seen.Add(p.id)) continue;
            string path = pool.TryGet(p.id);
            if (path == null || path.Contains("autospawn/mountain")) continue;
            var go = bundles.ResolveGameObject(path);
            if (go != null) roots.Add(go);
        }
        // Heaviest prefabs first so the last worker does not finish long after the others (monuments are huge).
        long resolveMs = sw.ElapsedMilliseconds;
        int done = 0;
        var errors = new ConcurrentQueue<string>();
        bool lod = PerfLodBuild;
        var opts = new ParallelOptions { MaxDegreeOfParallelism = threads };
        _pwMeshT = _pwTexT = _pwNrmT = 0;
        long busyTicks = 0; var slow = new ConcurrentBag<(double ms, string name)>();   // perfload: thread use, slowest prefabs
        void Run() => Parallel.ForEach(Partitioner.Create(roots, EnumerablePartitionerOptions.NoBuffering), opts, root =>
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { if (!LoadWarmSkip) PerfWarmPrefab(root, lod); }   // LoadMem.cs: over the RAM cap the main thread builds the rest
            catch (Exception e) { errors.Enqueue(e.GetType().Name + ": " + e.Message); }
            long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            Interlocked.Add(ref busyTicks, dt);
            slow.Add((dt * 1000.0 / System.Diagnostics.Stopwatch.Frequency, root.m_Name));
            Interlocked.Increment(ref done);
        });
        bundles.Manager.BeginConcurrent();
        try
        {
            if (!pump) Run();
            else
            {
                var task = Task.Run(Run);
                while (!task.IsCompleted)
                {
                    SetLoading(Mathf.Lerp(f0, f1, 0.15f * done / Math.Max(1, roots.Count)), "Reading prefabs…", $"{done}/{roots.Count} prefabs on {threads} threads");
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
                task.Wait();
            }
            await VramWarmTexturesAsync(opts, pump, f0, f1);   // Vram.cs: texture size plan, then the texture decode
        }
        finally { bundles.Manager.EndConcurrent(); }
        double busyMs = busyTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency, wallMs = Math.Max(1, sw.ElapsedMilliseconds - resolveMs);
        PerfLastWarm = $"{roots.Count} prefabs on {threads} threads in {sw.ElapsedMilliseconds} ms (resolve {resolveMs} ms): tex={_perfPreTex.Count} nrm={_perfPreNrm.Count} mesh={_perfPreMesh.Count} errors={errors.Count} " +
            $"use={busyMs / (threads * wallMs) * 100:0}% cpu={busyMs / 1000:0}s (mesh {_pwMeshT * 1000.0 / System.Diagnostics.Stopwatch.Frequency / 1000:0}s tex {_pwTexT * 1000.0 / System.Diagnostics.Stopwatch.Frequency / 1000:0}s nrm {_pwNrmT * 1000.0 / System.Diagnostics.Stopwatch.Frequency / 1000:0}s) slowest={string.Join(",", slow.OrderByDescending(x => x.ms).Take(4).Select(x => $"{System.IO.Path.GetFileNameWithoutExtension(x.name)} {x.ms:0}"))}";
        GD.Print("[warm] " + PerfLastWarm + (errors.TryPeek(out var e0) ? " first: " + e0 : ""));
    }

    // Hook at the end of BuildWorldAsync: anything the build did not use is dropped.
    void PerfWarmDone()
    {
        int left = _perfPreTex.Count + _perfPreNrm.Count + _perfPreMesh.Count;
        foreach (var img in _perfPreTex.Values.Concat(_perfPreNrm.Values)) img?.Dispose();
        _perfPreTex.Clear(); _perfPreNrm.Clear(); _perfPreMesh.Clear(); _perfWarmed.Clear();
        ReuseAfterBuild();   // MapReuse.cs: kept assets the new map does not use
        LoadMemAfterBuild();   // LoadMem.cs
        if (left > 0) GD.Print($"[warm] {left} pre-built resources unused");
    }

    static readonly string[] PerfAlbedoSlots = { "_maintex", "_rockalbedo", "_diffusemap", "_albedomap", "_basecolormap", "_diffuse", "_albedo", "_metallicglossmap", "_occlusionmap", "_emissionmap" };
    static readonly string[] PerfNormalSlots = { "_bumpmap", "_normalmap", "_bump", "_rocknormal", "_globalnormal" };

    void PerfWarmPrefab(GameObject root, bool lod)
    {
        var stack = new Stack<(GameObject g, bool root)>();
        stack.Push((root, true));
        var visited = new HashSet<long>();
        var lodRenderers = new HashSet<long>();   // RendererLOD states: built although inactive / switched off in the prefab
        while (stack.Count > 0)
        {
            var (g, isRoot) = stack.Pop();
            g.EnsureLinks();
            var t = g.m_Transform;
            if (t == null || !visited.Add(t.m_PathID)) continue;
            Renderer mr = (Renderer)g.m_MeshRenderer ?? g.m_SkinnedMeshRenderer;
            bool lodState = lod && mr != null && lodRenderers.Contains(mr.m_PathID);
            if (!isRoot && !g.m_IsActive && !lodState) continue;
            if (lod) foreach (var d in LodDescsFor(g)) if (d.Renderers != null) foreach (long r in d.Renderers) if (r != 0) lodRenderers.Add(r);
            if (mr != null && (mr.m_Enabled || lodState))
            {
                if (g.m_MeshFilter != null && g.m_MeshFilter.m_Mesh.TryGet(out ASM m)) { long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); PerfWarmMesh(m); Interlocked.Add(ref _pwMeshT, System.Diagnostics.Stopwatch.GetTimestamp() - t0); }
                else if (g.m_SkinnedMeshRenderer != null) g.m_SkinnedMeshRenderer.m_Mesh.TryGet(out ASM _);
                if (mr.m_Materials != null)
                    foreach (var mp in mr.m_Materials) if (mp.TryGet(out ASMMat mat)) PerfWarmMaterial(mat);
            }
            if (lod) foreach (var d in LodDescsFor(g)) if (d.Meshes != null) foreach (var lm in d.Meshes) if (lm != null && lm.TryGet(out ASM lmesh)) PerfWarmMesh(lmesh);
            foreach (var cr in t.m_Children)
            {
                if (!cr.TryGet(out AssetStudio.Transform ct) || !ct.m_GameObject.TryGet<GameObject>(out var cg)) continue;
                if (!lod && _skipLowerLODs && IsLowerLOD(cg.m_Name)) continue;
                stack.Push((cg, false));
            }
        }
    }

    void PerfWarmMaterial(ASMMat mat)
    {
        if (!_perfWarmed.TryAdd((mat.assetsFile, mat.m_PathID), 0)) return;
        var te = mat.m_SavedProperties?.m_TexEnvs;
        if (te == null) return;
        foreach (var kv in te)
        {
            if (kv.Value.m_Texture.m_PathID == 0) continue;
            string k = kv.Key.ToLowerInvariant();
            bool nrm = Array.IndexOf(PerfNormalSlots, k) >= 0;
            if (!nrm && Array.IndexOf(PerfAlbedoSlots, k) < 0) continue;
            if (nrm && !_gfx.NormalMaps) continue;
            if (!kv.Value.m_Texture.TryGet(out var tex) || tex is not ASM2D t2) continue;
            var key = (t2.assetsFile, t2.m_PathID);
            if (!_perfWarmed.TryAdd((t2.assetsFile, t2.m_PathID ^ (nrm ? 0x5A5A5A5A5A5AL : 0)), 0)) continue;
            bool cached = nrm ? normalTexCache.ContainsKey(key) : godotTexCache.ContainsKey(key);
            VramWarmQueue(key, t2, nrm, cached);   // Vram.cs: in the video memory plan; decoded after it unless cached
        }
    }

    // Texture bytes of the mips at or below `cap` only (a 2048² BC7 at a 256 cap reads 1.5 % of the file).
    static byte[] PerfReadMips(ASM2D t2, int cap, ref int w, ref int h, ref int mips, int fmt)
    {
        var rr = t2.image_data;
        if (rr == null || rr.Size <= 0) return null;
        long skip = DdsBuilder.MipSkipBytes(cap, fmt, w, h, mips, out int w2, out int h2, out int m2);
        if (skip > 0 && skip < rr.Size) { w = w2; h = h2; mips = m2; return rr.GetData(skip, (int)(rr.Size - skip)); }
        return rr.GetData();
    }

    // Same result as BuildTexture (minus the upload), safe on worker threads.
    Image PerfDecodeTexture(ASM2D t2)
    {
        int w = t2.m_Width, h = t2.m_Height, fmt = (int)t2.m_TextureFormat;
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null;
        int mipCount = Math.Max(1, t2.m_MipCount);
        Image img;
        switch (DdsBuilder.Classify(fmt))
        {
            case DdsBuilder.Kind.Compressed:
            {
                img = SbLoadCompressed(t2, GfxMaxTex, 0, ref w, ref h, ref mipCount, fmt);   // TexturePool.cs: one rented buffer (was the bytes + a DDS copy)
                if (img == null) return null;
                if (t2.m_Swizzle == 1 && fmt == 12) { img.Decompress(); UnpackDxt5nm(img); }
                break;
            }
            case DdsBuilder.Kind.Rgba:
            {
                var data = t2.image_data?.GetData();
                if (data == null || data.Length == 0) return null;
                if (fmt == 5) DdsBuilder.SwizzleBgraToRgba(data);
                img = CreateUncompressed(w, h, 4, Image.Format.Rgba8, data, mipCount);
                break;
            }
            case DdsBuilder.Kind.Rgb:
            {
                var data = t2.image_data?.GetData();
                if (data == null || data.Length == 0) return null;
                img = CreateUncompressed(w, h, 3, Image.Format.Rgb8, data, mipCount);
                break;
            }
            default: return null;
        }
        return img == null ? null : GfxCapImage(img);
    }

    static Image PerfDecodeNormal(ASM2D t2)
    {
        int w = t2.m_Width, h = t2.m_Height, fmt = (int)t2.m_TextureFormat;
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null;
        return SbDecodeNormal(t2);   // TexturePool.cs: rented buffers
    }

    // Godot-array conversion of GetArrayMesh (+ AddMeshSurface's per-submesh vertex subset); the main thread only uploads.
    void PerfWarmMesh(ASM m)
    {
        var key = (m.assetsFile, m.m_PathID);
        if (!_perfWarmed.TryAdd(key, 0) || meshCache.ContainsKey(key) || PerfMeshConvert(m) is not { } pm) return;
        _perfPreMesh[key] = pm;
        m.ReleaseGeometry();   // LoadMem.cs: the converted copy is what the build uses
    }

    // Bundle mesh -> Godot arrays, one entry per surface. Any thread.
    PerfPreMesh PerfMeshConvert(ASM m)
    {
        int n = m.m_VertexCount;
        if (m.m_Vertices == null || n == 0 || m.m_Vertices.Length < n * 3 || m.m_SubMeshes == null) return null;
        var pm = new PerfPreMesh { Name = m.m_Name ?? "" };
        var srcV = m.m_Vertices;
        var verts = new Vector3[n];
        for (int i = 0; i < n; i++) verts[i] = new Vector3(srcV[i * 3], srcV[i * 3 + 1], -srcV[i * 3 + 2]);
        Vector3[] normals = null;
        var srcN = m.m_Normals;
        if (srcN != null && srcN.Length >= n)
        {
            int stride = srcN.Length / n;
            normals = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                var v = new Vector3(srcN[i * stride], srcN[i * stride + 1], -srcN[i * stride + 2]);
                normals[i] = v.LengthSquared() > 1e-6f ? v.Normalized() : Vector3.Up;
            }
        }
        Vector2[] uvs = null;
        if (m.m_UV0 != null && m.m_UV0.Length >= n * 2)
        {
            uvs = new Vector2[n];
            for (int i = 0; i < n; i++) uvs[i] = new Vector2(m.m_UV0[i * 2], m.m_UV0[i * 2 + 1]);
        }
        float[] tangents = null;
        if (m.m_Tangents != null && m.m_Tangents.Length >= n * 4)
        {
            tangents = new float[n * 4];
            for (int i = 0; i < n; i++)
            {
                tangents[i * 4] = m.m_Tangents[i * 4];
                tangents[i * 4 + 1] = m.m_Tangents[i * 4 + 1];
                tangents[i * 4 + 2] = -m.m_Tangents[i * 4 + 2];
                tangents[i * 4 + 3] = m.m_Tangents[i * 4 + 3] < 0f ? 1f : -1f;
            }
        }
        bool multi = m.m_SubMeshes.Length > 1;
        int cursor = 0;
        foreach (var sm in m.m_SubMeshes)
        {
            bool handled = sm.topology == GfxPrimitiveType.Triangles || sm.topology == GfxPrimitiveType.TriangleStrip || sm.topology == GfxPrimitiveType.Quads;
            if (!handled) continue;
            int count = (int)sm.indexCount;
            if (count < 3 || cursor + count > m.m_Indices.Count) { cursor += count; continue; }
            count -= count % 3;
            int bv = (int)sm.baseVertex;
            var idx = new int[count];
            bool bad = false;
            for (int i = 0; i < count; i++)
            {
                int v = (int)m.m_Indices[cursor + i] + bv;
                if ((uint)v >= (uint)n) { bad = true; break; }
                idx[i] = v;
            }
            cursor += (int)sm.indexCount;
            if (bad) continue;
            normals ??= FlatNormals(n); uvs ??= new Vector2[n];
            Vector3[] sv = verts, sn = normals; Vector2[] su = uvs; float[] st = tangents;
            Godot.Color[] sc = MeshColors(m, n); Vector2[] uv2s = MeshUv2(m, n);   // LayerBlend.cs
            pm.VertsIn += n;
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
                    sv = v2; sn = n2; su = u2; st = t2;
                    sc = RemapArr(sc, remap, c); uv2s = RemapArr(uv2s, remap, c);
                }
            }
            pm.VertsOut += sv.Length;
            pm.Surfaces.Add((sv, sn, st, su, idx, sc, uv2s));
        }
        return pm;
    }

    // Hook in GetArrayMesh (shared meshes): upload a mesh converted on a load thread.
    bool PerfTakePreMesh((SerializedFile, long) key, out ArrayMesh am)
    {
        am = null;
        if (_perfPreMesh.IsEmpty || !_perfPreMesh.TryRemove(key, out var pm)) return false;
        am = new ArrayMesh { ResourceName = pm.Name };
        foreach (var s0 in pm.Surfaces)
        {
            var s = s0;
            MeshDeindex(ref s.v, ref s.n, ref s.t, ref s.uv, ref s.col, ref s.uv2, ref s.idx);   // LoadMem.cs
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = s.v;
            arrays[(int)Mesh.ArrayType.Normal] = s.n;
            if (s.t != null) arrays[(int)Mesh.ArrayType.Tangent] = s.t;
            arrays[(int)Mesh.ArrayType.TexUV] = s.uv;
            if (s.col != null) arrays[(int)Mesh.ArrayType.Color] = s.col;
            if (s.uv2 != null) arrays[(int)Mesh.ArrayType.TexUV2] = s.uv2;
            if (s.idx != null) arrays[(int)Mesh.ArrayType.Index] = s.idx;
            var flags = MeshCompressOn && s.t != null ? Mesh.ArrayFormat.FlagCompressAttributes : 0;
            am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays, null, null, flags);
            MeshCpuNote(am, arrays);   // PlaceWarm.cs: foliage normals without a GPU read-back
        }
        _meshVertsIn += pm.VertsIn; _meshVertsOut += pm.VertsOut;
        return true;
    }

    // Hooks in BuildTexture / BuildNormalTexture.
    bool PerfTakePreTex(ASM2D t2, bool normal, out Godot.Texture2D tex)
    {
        tex = null;
        var d = normal ? _perfPreNrm : _perfPreTex;
        if (d.IsEmpty || !d.TryRemove((t2.assetsFile, t2.m_PathID), out var img)) { _pwTexMiss++; return false; }   // PlaceWarm.cs: profiler count
        var fit = VramFitImage(img, normal ? MaxNormalTexSize : GfxMaxTex);   // Vram.cs: cap lowered while loading
        tex = ImageTexture.CreateFromImage(fit);
        if (fit != img) fit.Dispose();
        img.Dispose();   // perfload: the pixels are on the GPU now; the wrapper sat in gen 2 (held through the warm-up) and kept them until a full GC
        return true;
    }
}
