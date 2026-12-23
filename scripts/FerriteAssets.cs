using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using RustBuild.Core;
using System.Globalization;
using System.Text;
using ASMGo = AssetStudio.GameObject;
using ASMMat = AssetStudio.Material;

// Ferrite client bridge — Rust switched from Unity to the Ferrite engine; a Ferrite install keeps its
// content in data\content\*.fpack + store\*.fblk instead of Bundles\*.bundle. The packs are read through
// libs/FerriteContent (readers ported from the engine's managed Ferrite.Content assembly), and cooked
// prefabs are converted to Godot nodes with the SAME conventions as the Unity bundle path:
//   • CookedAsset objects are Unity-serialization shaped (classId 1/4/23/33/137/…, fields m_Name,
//     m_LocalPosition/Rotation/Scale, m_Mesh, m_Materials), nested prefabs are pre-expanded in the
//     object list, so the graph walks like an AssetStudio graph.
//   • Coordinate basis: Unity (x, y, z) left-handed -> Godot (x, y, -z) right-handed: positions and
//     normals negate z, quaternions negate x/y, tangent z negates and its sign w flips (GetArrayMesh).
//   • Meshes: FMSH streams (Position/Normal/Tangent/TexCoord0, float32/16 + normalized formats),
//     absolute u16/u32 indices, one surface per Triangles submesh through AddMeshSurface.
//   • Materials: .mat assets are Unity Material objects (m_SavedProperties m_TexEnvs/m_Floats/m_Colors),
//     so GetMaterial's Rust rules apply unchanged (metallic/gloss multipliers over _MetallicGlossMap,
//     _MainTex/_RockAlbedo albedo ranks, _BumpMap family normals unpacked x=R*A y=G into RG8, AO).
//   • Textures: FGTX gpu-textures decode to RGBA8 (GpuTexturePixels: BC1/BC3/BC4/BC5/BC7/Rgba8).
//   • String pool: the ferrite StringPool uses the SAME id space as the Unity GameManifest pool
//     (verified: 1725010188 = pistol viewmodel in both), so map prefab ids resolve unchanged.
// Not covered yet (Unity-path features that need their own ferrite work): colliders, lights/audio
// sources from prefabs, biome visuals, LODGroup/LodChain semantics, skinned-pose baking (skinned
// meshes draw in bind pose like the Unity path does), async warm/soft-load prefetch, nested-prefab
// attribute overlays, FTEX source textures (gpu-textures only), shader-keyword-driven effects.

namespace RustBuild;

partial class Main
{
    // ---- ferrite state ----
    FerriteStore _ferrite;
    PinnedBlob _ferriteSp, _ferriteSi;
    // Caches touched by worker threads (warm pass, texture decodes) are concurrent; the Godot-resource
    // caches (_ferriteMeshes/_ferriteTextures/_ferriteMaterials) are main-thread only.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, PinnedBlob> _ferriteAssets = new(StringComparer.OrdinalIgnoreCase);   // asset path or guid -> pinned blob
    readonly Dictionary<string, ArrayMesh> _ferriteMeshes = new(StringComparer.OrdinalIgnoreCase);    // mesh key -> converted ArrayMesh
    readonly Dictionary<string, Godot.Texture2D> _ferriteTextures = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, StandardMaterial3D> _ferriteMaterials = new(StringComparer.OrdinalIgnoreCase);
    // Raw decoded asset data (worker-safe, no Godot objects): the placement loop assembles the Godot
    // resources from these, and each raw entry is dropped once consumed so decoded data is not held twice.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, FerriteMeshRaw> _ferriteMeshRaw = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, FerriteTexRaw> _ferriteTexRaw = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, ASMMat> _ferriteMatRaw = new();
    int _ferritePrefabCount;

    /// <summary>Decoded FMSH mesh data in Godot-ready arrays (z-negated basis, normals normalized, tangent sign flipped).</summary>
    sealed class FerriteMeshRaw
    {
        public Vector3[] Pos, Nrm;
        public float[] Tan;
        public Vector2[] Uv, Uv2;   // Uv2: second UV set (layer blend masks), null when the mesh has none
        public Color[] Col;         // vertex colours (layer blend masks / 4-way blend weights), null when none
        public List<int[]> Subs = new();
        public string Name = "";
    }

    /// <summary>Decoded FGTX texture bytes (RGBA8, or RG8 already unpacked for normal maps).</summary>
    sealed class FerriteTexRaw
    {
        public int W, H;
        public byte[] Data;
        public Image.Format Fmt;
        public bool Mips;   // Data holds a full Godot mip chain (cooked BC levels)
    }

    /// <summary>True when a ferrite client's content packs are open and usable.</summary>
    public bool FerriteReady => _ferrite != null;

    /// <summary>One-line summary for logs / the About panel.</summary>
    public string FerriteInfo => _ferrite == null ? "" :
        $"{_ferrite.Packs.Count} packs · {_ferrite.EntryCount:N0} assets · {_ferritePrefabCount:N0} prefabs · pool {pool?.Count ?? 0:N0}";

    // ---- open + string pool ----

    // Open the client's content packs (data\content\*.fpack) and pin the meta tables (StringPool, ScriptIndex).
    bool FerriteOpenStore()
    {
        try
        {
            _ferrite = FerriteStore.Open(ClientLayout.ContentDir(ClientRoot));
        }
        catch (System.Exception ex)
        {
            GD.PrintErr($"[ferrite] content open failed: {ex.Message}");
            return false;
        }
        byte[] sp = _ferrite.ReadTable(AssetId.StringPool);
        if (sp == null)
        {
            GD.PrintErr("[ferrite] client packs have no StringPool table");
            _ferrite.Dispose(); _ferrite = null;
            return false;
        }
        _ferriteSp = _ferrite.Pin(sp);
        _fMain = this;   // static bridge helpers (FerriteSynthT2d / FerriteSmallImage)
        byte[] si = FerriteScriptIndex();
        if (si != null) _ferriteSi = _ferrite.Pin(si);   // script names for MonoBehaviour meta and every class check
        try { _ferritePrefabCount = _ferrite.ListPaths(CookedKind.Prefab).Count; } catch { _ferritePrefabCount = 0; }
        GD.Print($"[ferrite] store open: {FerriteInfo}");
        return true;
    }

    // Some Ferrite builds ship without the script index table; without it no MonoBehaviour's class is known (no LODs, water
    // bodies, spawners, doors, building grades …). Script guids stay the same from build to build, so a copy kept in the data
    // folder from a client that had the table stands in.
    unsafe byte[] FerriteScriptIndex()
    {
        static bool Valid(byte[] b) { if (b == null || b.Length == 0) return false; fixed (byte* p = b) return ScriptIndexView.TryOpen(p, b.Length, out var v) && v.Count > 0; }
        string spare = System.IO.Path.Combine(UserDataDir, "ferrite_scriptindex.bin");
        try
        {
            byte[] own = _ferrite.ReadTable(AssetId.ScriptIndex);
            if (Valid(own))
            {
                var fi = new System.IO.FileInfo(spare);
                if (!fi.Exists || fi.Length != own.Length) System.IO.File.WriteAllBytes(spare, own);
                return own;
            }
            byte[] copy = System.IO.File.Exists(spare) ? System.IO.File.ReadAllBytes(spare) : null;
            if (Valid(copy)) { GD.Print("[ferrite] this client has no script index: using the copy saved from an earlier client"); return copy; }
            GD.PrintErr("[ferrite] this client has no script index: scripts are not recognised (LODs, water bodies, spawners …). Opening a Ferrite client that has one once saves a copy for this one.");
        }
        catch (System.Exception ex) { GD.PrintErr($"[ferrite] script index: {ex.Message}"); try { return _ferrite.ReadTable(AssetId.ScriptIndex); } catch { } }
        return null;
    }

    unsafe StringPoolView FerriteSpView() =>
        _ferriteSp != null && StringPoolView.TryOpen(_ferriteSp.Pointer, _ferriteSp.Length, out var v) ? v : default;

    unsafe ScriptIndexView FerriteSiView() =>
        _ferriteSi != null && ScriptIndexView.TryOpen(_ferriteSi.Pointer, _ferriteSi.Length, out var v) ? v : default;

    // Build RustBuild's id<->path pool (+ guid->path for reference fields) from the ferrite StringPool.
    StringPool FerriteLoadPool()
    {
        try
        {
            var v = FerriteSpView();
            if (!v.IsValid) return null;
            var p = new StringPool();
            for (int i = 0; i < v.Count; i++)
                p.Add(v.IdAt(i), Encoding.UTF8.GetString(v.StringAt(i).ToArray()));
            // guid -> path for GameObjectRef/ResourceRef-style fields: only source content types carry paths.
            var guids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var sourceKinds = new HashSet<CookedKind>
            {
                CookedKind.Data, CookedKind.Prefab, CookedKind.Model, CookedKind.AudioClip, CookedKind.Texture,
                CookedKind.Scene, CookedKind.Text, CookedKind.VideoClip, CookedKind.TerrainData, CookedKind.StringPool,
            };
            foreach (var pack in _ferrite.Packs)
            {
                var entries = pack.Entries;
                for (int i = 0; i < entries.Length; i++)
                {
                    var e = entries[i];
                    if (e.IsTombstone || !sourceKinds.Contains(e.Kind)) continue;
                    string path = _ferrite.PathOf(pack, i);
                    if (string.IsNullOrEmpty(path)) continue;
                    guids[e.Id.Guid.ToString()] = path;
                }
            }
            bundles.GuidToPath = guids;
            FShimHook();   // FerriteShim.cs: .assets resolve through the bundle index from the start
            GD.Print($"[ferrite] string pool: {p.Count} ids, {guids.Count} guid paths");
            return p;
        }
        catch (System.Exception ex)
        {
            GD.PrintErr($"[ferrite] string pool failed: {ex.Message}");
            return null;
        }
    }

    // Dev smoke test (env RUSTBUILD_FERRITE_SMOKE="path1;path2", run after boot): builds the listed prefabs
    // through the bridge and logs node/mesh/material counts, then frees them. Never runs unless the env var is set.
    void FerriteSmokeTest(string csv)
    {
        foreach (var raw in csv.Split(';'))
        {
            string path = raw.Trim();
            if (path == "") continue;
            var node = BuildInstanceFerrite(path, new MapIO.PrefabData());
            if (node == null) { GD.PrintErr($"[smoke] '{path}': build returned null"); continue; }
            var meshes = node.FindChildren("*", "MeshInstance3D", true, false);
            int surfaces = 0, mats = 0, texs = 0;
            foreach (var mn in meshes)
            {
                var mi = (MeshInstance3D)mn;
                var am = mi.Mesh as ArrayMesh;
                int sc = am?.GetSurfaceCount() ?? 0;
                surfaces += sc;
                for (int i = 0; i < sc; i++)
                {
                    var mat = mi.GetSurfaceOverrideMaterial(i) ?? mi.MaterialOverride;
                    if (mat == null) continue;
                    mats++;
                    if ((mat as StandardMaterial3D)?.AlbedoTexture != null) texs++;
                }
            }
            GD.Print($"[smoke] '{path}': nodes={node.FindChildren("*", "", true, false).Count + 1} meshInstances={meshes.Count} surfaces={surfaces} materials={mats} withAlbedo={texs} meshes={_ferriteMeshes.Count} mats={_ferriteMaterials.Count} texs={_ferriteTextures.Count}");
            node.Free();
        }
        // chokepoint verification: stand-in go -> PlacePrefabXf/PlacePrefab must build the cooked graph
        // (the BundleIndex.Virtual hook itself is installed in BuildBrowser, after this smoke runs)
        foreach (var path in CsvPaths(csv).Take(1))
        {
            var sgo = FerriteSentinelGo(path);
            if (sgo == null) { GD.PrintErr($"[smoke] chokepoint: no stand-in for '{path}'"); continue; }
            var n2 = PlacePrefabXf(sgo, path, Transform3D.Identity);
            var n3 = PlacePrefab(sgo, path, Vector3.Zero, 0f);
            GD.Print($"[smoke] chokepoint '{path}': standin={(sgo.m_Transform == null)} xfNode={(n2 != null)}/{(n2 != null ? CountMeshes(n2) : -1)} yawNode={(n3 != null)}/{(n3 != null ? CountMeshes(n3) : -1)}");
            n2?.Free(); n3?.Free();
        }
    }

    static System.Collections.Generic.IEnumerable<string> CsvPaths(string csv)
    {
        foreach (var raw in csv.Split(';')) { var p = raw.Trim(); if (p != "") yield return p; }
    }

    // Dev block smoke (env RUSTBUILD_BLOCK_SMOKE="path1;path2"): BlockInfoFor grades + the PlacePrefab
    // skin/conditional draw (AddBlockSkin). Never runs unless the env var is set.
    void FerriteBlockSmoke(string csv)
    {
        var cats = BsSkins();   // BuildingSkins.cs: ferrite catalogue (grades + container colours)
        GD.Print($"[smoke-block] catalog: {cats.Count} skins, {_bsColours?.Count ?? 0} container colours");
        foreach (var path in CsvPaths(csv))
        {
            var bi = BlockInfoFor(null, path);
            if (bi == null) { GD.Print($"[smoke-block] '{path}': not a block (no BuildingBlock MB)"); continue; }
            var gdesc = new StringBuilder();
            foreach (var g in bi.Grades)
            {
                if (gdesc.Length > 0) gdesc.Append(", ");
                gdesc.Append($"{g.type}/{g.skin}/{(g.path == null ? "?" : System.IO.Path.GetFileName(g.path))}");
                if (gdesc.Length > 90) { gdesc.Append(" …"); break; }
            }
            var sgo = FerriteSentinelGo(path);
            if (sgo == null) { GD.Print($"[smoke-block] '{path}': no stand-in"); continue; }
            var node = PlacePrefab(sgo, path, Vector3.Zero, 0f);
            int skins = 0, conds = 0;
            if (node != null)
            {
                skins = node.FindChildren("BlockSkin", "", true, false).Count;
                conds = node.FindChildren("BlockCond_*", "", true, false).Count;
            }
            GD.Print($"[smoke-block] '{path}': grades={bi.Grades.Count} [{gdesc}] skinNodes={skins} condNodes={conds} meshes={(node != null ? CountMeshes(node) : -1)}");
            node?.Free();
        }
    }

    // Dev map smoke (env RUSTBUILD_OPEN_MAP=<path>): loads a .map through the normal synchronous build path
    // (the same BuildWorldAsync prefab loop) and reports placement counts. Never runs unless the env var is set.
    void FerriteOpenMapSmoke(string path)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            TeardownMap();
            world = new Node3D { Name = "World" };
            AddChild(world);
            LoadAndBuildMap(path);
            MapFile = path;
            DrainFerriteTexDecodes(200, 4096);   // headless: swap in whatever decoded so far (the editor drains per frame; full drain-all is for the prefab smoke)
            GD.Print($"[smoke-map] '{path}': placed={placed} missing={missing} instances={instances.Count} ({sw.ElapsedMilliseconds}ms)");
            // audit: which placed prefabs ended up gizmo-only (no real mesh) — logic-only, or missed renderers?
            // (gizmo markers ARE MeshInstance3D, so detect them by their node names, not by mesh count)
            var giz = new System.Collections.Generic.HashSet<string>();
            foreach (var ins in instances)
            {
                if (ins.Node == null || !GodotObject.IsInstanceValid(ins.Node)) continue;
                if (ins.Node.FindChild("Gizmo", true, false) == null && ins.Node.FindChild("VolumeGizmo", true, false) == null) continue;
                string gp = !string.IsNullOrEmpty(ins.NewPath) ? ins.NewPath : pool.TryGet(ins.Id);
                if (!string.IsNullOrEmpty(gp)) giz.Add(gp);
            }
            GD.Print($"[smoke-map] gizmo-only prefabs: {giz.Count} unique — {string.Join(", ", giz.Take(15))}");
        }
        catch (System.Exception ex) { GD.PrintErr($"[smoke-map] FAILED '{path}': {ex}"); }
    }

    // Dev grid smoke (env RUSTBUILD_GRID_SMOKE="filter,max"): runs the prefab test grid synchronously over
    // the opened map (needs RUSTBUILD_OPEN_MAP) and logs its placed/empty/failed stats — verifies the
    // library enumeration + ferrite prefab builds end to end. Never runs unless the env var is set.
    void FerriteGridSmoke(string spec)
    {
        var parts = spec.Split(',', 2);
        string filter = parts[0].Trim();
        int max = parts.Length > 1 && int.TryParse(parts[1].Trim(), out int m) ? m : 200;
        try
        {
            if ((_allPaths == null || _allPaths.Count == 0) && FerriteReady)
            {
                // headless: the UI flow (BuildBrowser) has not run yet — enumerate the ferrite library directly
                var prefabSet = new System.Collections.Generic.HashSet<string>(_ferrite.ListPaths(CookedKind.Prefab), System.StringComparer.OrdinalIgnoreCase);
                _allPaths = pool.Paths
                    .Where(p => p.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase) && prefabSet.Contains(p))
                    .OrderBy(s => s)
                    .ToList();
                GD.Print($"[grid-smoke] library enumerated directly: {_allPaths.Count} prefabs");
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string res = PrefabGridRun(filter, max, false).GetAwaiter().GetResult();
            GD.Print($"[grid-smoke] '{filter}' max={max}: {res} ({sw.ElapsedMilliseconds}ms)");
        }
        catch (System.Exception ex) { GD.PrintErr($"[grid-smoke] FAILED: {ex}"); }
    }

    // ---- warm pass (LoadWarm.cs PerfWarmAsync counterpart for ferrite) ----
    // Before the placement loop, warm the unique prefab assets on worker threads: blob loads, graph walks
    // (reference collection), mesh decodes and material parses move off the main thread; textures stay on
    // the async placeholder pipeline (their decodes overlap the placement loop and stay memory-bounded).
    // The placement loop then only walks the graph + builds Godot nodes from the warm raw caches.
    async Task FerriteWarmAsync(MapIO.WorldData w, bool pump, float f0, float f1)
    {
        if (!FerriteReady || w?.prefabs == null || w.prefabs.Count == 0) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int threads = System.Math.Max(2, System.Environment.ProcessorCount);
        var paths = new List<string>();
        var seenIds = new HashSet<uint>();
        foreach (var p in w.prefabs)
        {
            if (p == null || !seenIds.Add(p.id)) continue;
            string path = pool.TryGet(p.id);
            if (path == null || path.Contains("autospawn/mountain")) continue;
            if (FerriteHasPrefab(path)) paths.Add(path);
        }
        if (paths.Count == 0) return;

        var meshKeys = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        var matKeys = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        int done = 0;
        var opts = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = threads };
        void RunWalk() => System.Threading.Tasks.Parallel.ForEach(paths, opts, path =>
        {
            try
            {
                var blob = FerriteBlobByPath(path);
                if (blob == null) return;
                int visits = 0;
                FerriteWalkRefs(blob, meshKeys, matKeys, ref visits);
                // trees / bushes draw their entity's model prefab (visual proxy): warm that graph too
                if (FerriteEntityModelPath(path) is string modelPath && FerriteBlobByPath(modelPath) is PinnedBlob mblob)
                    FerriteWalkRefs(mblob, meshKeys, matKeys, ref visits);
            }
            catch (System.Exception e) { errors.Enqueue(e.GetType().Name + ": " + e.Message); }
            System.Threading.Interlocked.Increment(ref done);
        });
        if (!pump) RunWalk();
        else
        {
            var task = System.Threading.Tasks.Task.Run(RunWalk);
            while (!task.IsCompleted)
            {
                SetLoading(Mathf.Lerp(f0, f1, 0.15f * done / System.Math.Max(1, paths.Count)), "Reading ferrite prefabs…", $"{done}/{paths.Count} prefabs on {threads} threads");
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            task.Wait();
        }

        // phase 2: mesh raw decodes + material parses in parallel (mesh keys are "guid:fileId", material keys plain guids)
        var work = new List<string>(meshKeys.Count + matKeys.Count);
        // meshes already built into ArrayMeshes (an earlier map) are skipped: a raw decoded for them would never be consumed
        foreach (var mk in meshKeys.Keys) if (!_ferriteMeshes.ContainsKey(mk)) work.Add(mk);
        work.AddRange(matKeys.Keys);
        done = 0;
        void RunDecode() => System.Threading.Tasks.Parallel.ForEach(work, opts, key =>
        {
            try { if (key.Contains(':')) WarmDecodeMesh(key); else WarmParseMat(key); }
            catch (System.Exception e) { errors.Enqueue(e.GetType().Name + ": " + e.Message); }
            System.Threading.Interlocked.Increment(ref done);
        });
        if (!pump) RunDecode();
        else
        {
            var task = System.Threading.Tasks.Task.Run(RunDecode);
            while (!task.IsCompleted)
            {
                SetLoading(Mathf.Lerp(f0, f1, 0.15f + 0.85f * done / System.Math.Max(1, work.Count)), "Decoding ferrite assets…", $"{done}/{work.Count} assets on {threads} threads");
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            task.Wait();
        }
        GD.Print($"[warm-ferrite] {paths.Count} prefabs, {meshKeys.Count} meshes, {matKeys.Count} materials on {threads} threads in {sw.ElapsedMilliseconds} ms, errors={errors.Count}"
            + (errors.TryPeek(out var e0) ? $" first: {e0}" : ""));
    }

    unsafe void WarmDecodeMesh(string key)
    {
        int ci = key.LastIndexOf(':');
        if (ci <= 0 || !AssetGuid.TryParse(key[..ci], out var guid) || !long.TryParse(key[(ci + 1)..], out long fileId)) return;
        if (_ferriteMeshRaw.ContainsKey(key)) return;
        var raw = DecodeFerriteMeshFor(guid, fileId);
        if (raw != null) _ferriteMeshRaw.TryAdd(key, raw);
    }

    unsafe void WarmParseMat(string key)
    {
        if (AssetGuid.TryParse(key, out var guid)) GetFerriteMatRaw(guid);
    }

    // Godot-free graph walk collecting the mesh/material references the prefab builds from — the same skips
    // as FerriteBuildGo (inactive + lower-LOD children, first root only for prefabs), with a visit cap.
    unsafe void FerriteWalkRefs(PinnedBlob blob, System.Collections.Concurrent.ConcurrentDictionary<string, byte> meshKeys, System.Collections.Concurrent.ConcurrentDictionary<string, byte> matKeys, ref int visits)
    {
        if (!CookedAsset.TryOpen(blob.Pointer, blob.Length, out CookedAsset ca)) return;
        var roots = ca.Roots;
        bool allRoots = ca.Kind == CookedKind.Scene;
        for (int r = 0; r < roots.Length; r++)
        {
            if (!allRoots && r > 0) break;
            int go = roots[r];
            if ((ca.Object(go).Flags & CookedObjectFlags.GameObject) == 0) continue;
            FerriteWalkGoRefs(ca, go, true, meshKeys, matKeys, ref visits);
        }
    }

    unsafe void FerriteWalkGoRefs(CookedAsset ca, int goIndex, bool isRoot, System.Collections.Concurrent.ConcurrentDictionary<string, byte> meshKeys, System.Collections.Concurrent.ConcurrentDictionary<string, byte> matKeys, ref int visits)
    {
        if (++visits > 1000000) return;
        var goFields = ca.FieldsOf(goIndex);
        if (!isRoot && !FerriteFieldBool(ca, goFields, "m_IsActive"u8, true)) return;
        if (!isRoot && IsLowerLOD(FerriteText(ca, goFields, "m_Name"u8))) return;
        var comps = ca.ComponentsOf(goIndex);
        for (int c = 0; c < comps.Length; c++)
        {
            int co = comps[c];
            var ob = ca.Object(co);
            if (ob.ClassId == ClMeshFilter)
            {
                if (ca.FieldsOf(co).TryGet("m_Mesh"u8, out var mv) && FerriteTryRef(mv, out var mguid, out long mfile))
                    meshKeys.TryAdd(mguid + ":" + mfile, 0);
            }
            else if (ob.ClassId is ClMeshRenderer or ClSkinnedMeshRenderer)
            {
                var rf = ca.FieldsOf(co);
                if (rf.TryGet("m_Materials"u8, out var mv2) && mv2.TryGetBlock(out var list))
                    for (int i = 0; i < list.Count; i++)
                        if (FerriteTryRef(list[i], out var guid2, out _)) matKeys.TryAdd(guid2.ToString(), 0);
            }
            else if (ob.ClassId == ClMonoBehaviour && _perf.LodOn && ca.FieldsOf(co).TryGet("States"u8, out var stv) && stv.Kind == CookedValueKind.List && stv.TryGetBlock(out var sts))
                for (int i = 0; i < sts.Count; i++)   // FerriteLod.cs: the lower LOD states' meshes and materials
                {
                    if (!sts[i].TryGetBlock(out var st)) continue;
                    if ((st.TryGet("stateMesh"u8, out var smv) || st.TryGet("mesh"u8, out smv)) && FerriteTryRef(smv, out var sg, out long sf) && !sg.IsEmpty && !FerriteLodCardAsset(sg)) meshKeys.TryAdd(sg + ":" + sf, 0);
                    if (st.TryGet("stateMaterials"u8, out var smm) && smm.TryGetBlock(out var sml))
                        for (int m = 0; m < sml.Count; m++) if (FerriteTryRef(sml[m], out var mg, out _) && !mg.IsEmpty) matKeys.TryAdd(mg.ToString(), 0);
                }
        }
        var kids = ca.ChildrenOf(goIndex);
        for (int k = 0; k < kids.Length; k++)
            FerriteWalkGoRefs(ca, kids[k], false, meshKeys, matKeys, ref visits);
    }

    // ---- asset blobs (pinned, cached by path or guid) ----

    unsafe PinnedBlob FerriteBlobByPath(string path)
    {
        if (!FerriteReady || string.IsNullOrEmpty(path)) return null;
        if (_ferriteAssets.TryGetValue(path, out var cached)) return cached;
        long t0 = System.Environment.TickCount64;
        PinnedBlob pin = null;
        if (_ferrite.TryFindPath(path, out var pack, out int entry))
        {
            byte[] blob = _ferrite.ReadBlob(pack, entry);
            if (blob != null) pin = _ferrite.Pin(blob);
        }
        _fMsBlob += System.Environment.TickCount64 - t0;
        _fMissBlob++;
        if (pin != null) _ferriteAssets[path] = pin;
        return pin;
    }

    unsafe PinnedBlob FerriteBlobByGuid(AssetGuid guid)
    {
        if (!FerriteReady || guid.IsEmpty) return null;
        string key = guid.ToString();
        if (_ferriteAssets.TryGetValue(key, out var cached)) return cached;
        long t0 = System.Environment.TickCount64;
        // exact (guid, 0) first, then any entry carrying that guid: textures and sub-assets use hashed
        // objectIds, so guid-only matching is what content references effectively do.
        PinnedBlob pin = null;
        if (_ferrite.TryFindById(new AssetId(guid, 0L), out var pack, out int entry)
            || _ferrite.TryFindByGuidOnly(guid, out pack, out entry))
        {
            byte[] blob = _ferrite.ReadBlob(pack, entry);
            if (blob != null) pin = _ferrite.Pin(blob);
        }
        _fMsBlob += System.Environment.TickCount64 - t0;
        _fMissBlob++;
        if (pin != null) _ferriteAssets[key] = pin;
        return pin;
    }

    // Reference resolution mirrors the engine's LoadObjectAsNamed/TryLoadSubAsset: a (guid, fileId) pair
    // addresses a SUB-ASSET entry of its own (AssetId(guid, fileId) — meshes/clips baked inside a Model or
    // Data asset); fileId 0, or a miss, falls back to the asset's main entry (AssetId(guid, 0)).
    unsafe PinnedBlob FerriteBlobForRef(AssetGuid guid, long fileId)
    {
        if (guid.IsEmpty) return null;
        if (fileId != 0)
        {
            string subKey = guid + ":" + fileId;
            if (_ferriteAssets.TryGetValue(subKey, out var cached)) return cached;
            long t0 = System.Environment.TickCount64;
            if (_ferrite.TryFindById(new AssetId(guid, fileId), out var pack, out int entry))
            {
                var kind = _ferrite.KindOf(pack, entry);
                if (kind == CookedKind.Mesh || kind == CookedKind.Clip || kind == CookedKind.GpuTexture
                    || kind == CookedKind.RenderMaterial || kind == CookedKind.AudioClip || kind == CookedKind.Text)
                {
                    byte[] blob = _ferrite.ReadBlob(pack, entry);
                    if (blob != null)
                    {
                        var pin = _ferrite.Pin(blob);
                        _ferriteAssets[subKey] = pin;
                        _fMsBlob += System.Environment.TickCount64 - t0;
                        _fMissBlob++;
                        return pin;
                    }
                }
            }
            _fMsBlob += System.Environment.TickCount64 - t0;
            _fMissBlob++;
        }
        return FerriteBlobByGuid(guid);
    }

    // After a map load the prefab / data blobs pinned for the graph walks are released (hundreds of MB on a big map);
    // placing more prefabs reads them again on demand. Main thread, after the warm workers joined: no CookedAsset view
    // into them is alive here (views are ref structs scoped to one call, nothing keeps a pointer between frames).
    void FerriteReleaseBlobs()
    {
        long bytes = 0; int n = 0;
        foreach (var key in _ferriteAssets.Keys)
            if (_ferriteAssets.TryRemove(key, out var pin) && pin != null) { bytes += pin.Length; n++; pin.Dispose(); }
        if (n > 0) GD.Print($"[ferrite] released {n} pinned blobs ({bytes / 1048576.0:F0} MB)");
    }

    /// <summary>Like FerriteBlobForRef but never cached: the caller disposes the pin (mesh/texture-sized blobs).</summary>
    internal PinnedBlob FerriteReadRefUncached(AssetGuid guid, long fileId)
    {
        if (!FerriteReady || guid.IsEmpty) return null;
        if ((fileId != 0 && _ferrite.TryFindById(new AssetId(guid, fileId), out var pack, out int entry))
            || _ferrite.TryFindById(new AssetId(guid, 0L), out pack, out entry)
            || _ferrite.TryFindByGuidOnly(guid, out pack, out entry))
        {
            byte[] blob = _ferrite.ReadBlob(pack, entry);
            return blob != null ? _ferrite.Pin(blob) : null;
        }
        return null;
    }

    // ---- prefab -> Godot ----

    // ---- placement chokepoints (sentinel + ferrite-first) ----
    // ~70 call sites do `bundles.ResolveGameObject(path)` → null-check → PlacePrefab/PlacePrefabXf. Under
    // ferrite the bundle index is empty, so ResolveGameObject would return null everywhere. BundleIndex.Virtual
    // (the CustomModels stand-in hook) therefore answers ferrite prefab paths with a cached stand-in
    // GameObject (empty component graph — every consumer null-guards m_Transform, so Recurse and the
    // post-steps degrade to a no-op instead of crashing), and the two placement chokepoints build the real
    // cooked graph first whenever the path is a ferrite prefab.

    readonly Dictionary<string, ASMGo> _ferriteSentinels = new(StringComparer.OrdinalIgnoreCase);
    bool _ferriteVirtualHooked;
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ASMGo, string> _ferriteSentinelPath = new();

    /// <summary>The GameObject with its components: the shim of the prefab for a stand-in (FerriteShim.cs), else go itself.</summary>
    static ASMGo GoData(ASMGo go) => go != null && _fMain != null && _ferriteSentinelPath.TryGetValue(go, out var p) ? _fMain.ResolveDataGo(p) ?? go : go;

    /// <summary>Every root GameObject of a prefab path, with components, on either client.</summary>
    IEnumerable<ASMGo> DataGos(string path)
    {
        if (FerriteReady && FerriteHasPrefab(path)) { if (ResolveDataGo(path) is { } g) yield return g; yield break; }
        foreach (var g in bundles.ResolveAllGameObjects(path)) yield return g;
    }

    /// <summary>True when the ferrite store has an asset at this path (placement chokepoints gate on it).</summary>
    public bool FerriteHasPrefab(string path) => FerriteReady && !string.IsNullOrEmpty(path) && _ferrite.TryFindPath(path, out _, out _);

    /// <summary>The stand-in GameObject for a ferrite prefab path (null for anything else); cached per path.</summary>
    public ASMGo FerriteSentinelGo(string path)
    {
        if (!FerriteHasPrefab(path)) return null;
        if (!_ferriteSentinels.TryGetValue(path, out var go))
        {
            go = new ASMGo(System.IO.Path.GetFileNameWithoutExtension(path), 0);   // BundleIO stand-in: no components, no file
            _ferriteSentinels[path] = go; _ferriteSentinelPath.AddOrUpdate(go, path);
        }
        return go;
    }

    /// <summary>Chain the ferrite stand-in into BundleIndex.Virtual below whatever is already hooked (CustomModels).</summary>
    void FerriteHookVirtual()
    {
        if (_ferriteVirtualHooked || !FerriteReady || bundles == null) return;
        _ferriteVirtualHooked = true;
        var prev = bundles.Virtual;
        bundles.Virtual = p => FerriteSentinelGo(p) ?? prev?.Invoke(p);
        FShimHook();   // FerriteShim.cs: ScriptableObject .assets resolve through the bundle index
    }

    /// <summary>ResolveGameObject that also works under ferrite before BuildBrowser installs the Virtual hook.</summary>
    ASMGo FerriteResolveGo(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (FerriteReady && FerriteHasPrefab(path)) return FerriteSentinelGo(path);
        return bundles?.ResolveGameObject(path);
    }

    /// <summary>Build a ferrite cooked prefab into an existing root node (placement chokepoints).</summary>
    void FerriteRecurseAt(string path, Node root, bool isRoot, ref int budget)
    {
        var blob = FerriteBlobByPath(path);
        if (blob == null) return;
        FerriteRecursePrepared(path, blob, root, isRoot, ref budget);
    }

    // Per-build hook state: the fx scan + LOD descriptors (both cached per prefab), the range maps and
    // the PerfLodBuild gate (Lod.cs parity: LodScanGo's root sets _lodBuildActive).
    void FerriteRecursePrepared(string path, PinnedBlob blob, Node root, bool isRoot, ref int budget)
    {
        var fx = FerriteFxFor(path, blob);   // FerriteFx.cs: sound / biome-visuals / play-tag scan, cached per prefab
        _ferriteLodDescs = FerriteLodScan(path, blob);   // FerriteLod.cs
        _lodBuildActive = PerfLodBuild;
        _ferriteBuildDepth++;
        try { FerriteRecurse(blob, fx, root, isRoot, ref budget); }
        catch (System.Exception ex) { GD.PrintErr($"[ferrite] build '{path}' failed: {ex.Message}"); }
        finally { _ferriteLodDescs = null; _lodByRendererF.Clear(); _lodCullRendererF.Clear(); _lodTreeF.Clear(); _lodStatesF.Clear(); _lodHlodF.Clear(); _ferriteBuildDepth--; }
        if (_ferriteBuildDepth == 0 && _ferriteNestedQ.Count > 0) FerriteNestedProxiesBuild();
    }

    // NestedEntityProxy parity (Visuals.cs): a tree, bush or ore placed inside a monument keeps its model in its entity's
    // GameObjectRef, and a human NPC (safe-zone shopkeepers) is a runtime-dressed player. They are noted while the prefab
    // builds and built after it, as builds of their own (the builder's state is per build).
    readonly List<(Node3D node, string path, bool npc)> _ferriteNestedQ = new();
    int _ferriteBuildDepth;

    void FerriteNestedProxiesBuild()
    {
        var q = _ferriteNestedQ.ToArray();
        _ferriteNestedQ.Clear();
        _nestedProxyDepth++;
        try
        {
            foreach (var (node, path, npc) in q)
            {
                if (!GodotObject.IsInstanceValid(node)) continue;
                var holder = new Node3D { Name = "Proxy" };
                node.AddChild(holder);
                int budget = MaxPrefabGameObjects;
                FerriteRecurseAt(path, holder, true, ref budget);
                if (CountMeshes(holder) == 0) { node.RemoveChild(holder); holder.QueueFree(); }
                else { _nestedProxies++; if (npc) { holder.AddToGroup("npc_standin", true); holder.Visible = !SavShowsNpcs; } }   // SaveEdit.cs
            }
        }
        finally { _nestedProxyDepth--; }
    }

    unsafe string FerriteNestedEntityPath(CookedAsset ca, ReadOnlySpan<int> comps, string name)
    {
        if (_ferriteSi == null) return null;
        var si = FerriteSiView();
        for (int c = 0; c < comps.Length; c++)
        {
            string cls = FerriteClassAt(ca, comps[c], si, si.IsValid);
            if (cls == null || !NestedEntityClasses.Contains(cls)) continue;
            if (cls == "PlayerMetabolism") return HumanNpcSuit(name) is string suit && FerriteHasPrefab(suit) ? suit : null;
            if (ca.FieldsOf(comps[c]).TryGet("prefab"u8, out var pv) && FerriteRefPathValue(ca, pv) is string p && FerriteHasPrefab(p)) return p;
        }
        return null;
    }

    // Build a placed map instance (prefab transform comes from the map's PrefabData, like BuildInstance).
    Node3D BuildInstanceFerrite(string path, MapIO.PrefabData pd)
    {
        long t0 = System.Environment.TickCount64;
        var node = BuildInstanceFerriteCore(path, pd);
        _fMsTotal += System.Environment.TickCount64 - t0;
        return node;
    }

    // Build a prefab instance at an explicit transform (tool placement: prefab test grid, library, custom tools).
    Node3D BuildInstanceFerriteXf(string path, Transform3D xf)
    {
        var blob = FerriteBlobByPath(path);
        if (blob == null) return null;
        var root = new Node3D { Name = System.IO.Path.GetFileNameWithoutExtension(path) };
        root.Transform = xf;
        int budget = MaxPrefabGameObjects;
        try { FerriteRecursePrepared(path, blob, root, true, ref budget); }
        catch (System.Exception ex) { GD.PrintErr($"[ferrite] place '{path}' failed: {ex.Message}"); }
        return budget > 0 ? root : null;
    }

    // Terrain splat layer textures by Unity name ("soil_bc", "grass_nrm", "soil_metal_hm_ao_gloss", …):
    // ferrite keeps them as GpuTexture assets under Assets/Content/Nature/Terrain/TextureSource/… — decode
    // mip0 to RGBA8, the same byte layout DecodeLayerSet produces from Unity Texture2D data (the bake and
    // the splat shader consume it unchanged). Square, ≤4096, like the Unity path.
    // Decoded in parallel: one after another the eight 2048² layers (albedo, heights, normals) took seconds of every load.
    int FerriteDecodeLayerSet(string[] names, byte[][] dst, int[] dstSize)
    {
        int n = Math.Min(names.Length, 8), ok = 0;
        var raw = FerriteDecodeLayersParallel(names, n, 0);
        for (int j = 0; j < n; j++)
        {
            dst[j] = null; dstSize[j] = 0;
            var (px, w, h) = raw[j];
            if (px == null || w != h) continue;
            var img = Image.CreateFromData(w, h, false, Image.Format.Rgba8, px);
            if (img == null) continue;
            GfxCapLayer(img);   // GraphicsSettings.cs terrain texture cap
            dst[j] = img.GetData(); dstSize[j] = img.GetWidth(); ok++;
        }
        return ok;
    }

    // Terrain textures by name: RGBA8 pixels of the top level (lvlCap 0) or of the largest level no bigger than lvlCap. The
    // lookups run here, only the pack reads and the pixel decode on workers.
    (byte[] px, int w, int h)[] FerriteDecodeLayersParallel(string[] names, int n, int lvlCap)
    {
        var res = new (byte[], int, int)[n];
        var ent = new (ContentPack pack, int entry)?[n];
        for (int j = 0; j < n; j++) if (_ferrite.TryFindTextureByName(names[j], out var pk, out int e)) ent[j] = (pk, e);
        var errs = new string[n];
        System.Threading.Tasks.Parallel.For(0, n, j =>
        {
            if (ent[j] is not { } pe) return;
            try { res[j] = FerriteDecodeTop(pe.pack, pe.entry, lvlCap); }
            catch (System.Exception ex) { res[j] = (null, 0, 0); errs[j] = ex.Message; }
        });
        for (int j = 0; j < n; j++) if (errs[j] != null) GD.PrintErr($"[ferrite] terrain texture {names[j]}: {errs[j]}");
        return res;
    }

    unsafe (byte[] px, int w, int h) FerriteDecodeTop(ContentPack pack, int entry, int lvlCap)
    {
        byte[] blob = _ferrite.ReadBlob(pack, entry);
        if (blob == null) return (null, 0, 0);
        using var pin = _ferrite.Pin(blob);
        if (!CookedGpuTexture.TryOpen(pin.Pointer, pin.Length, out CookedGpuTexture t) || t.MipCount <= 0) return (null, 0, 0);
        int lvl = 0;
        if (lvlCap > 0) for (int i = 0; i < t.MipCount; i++) if (t.Mips[i].Width <= lvlCap && t.Mips[i].Height <= lvlCap) { lvl = i; break; }
        int w = t.Mips[lvl].Width, h = t.Mips[lvl].Height;
        if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return (null, 0, 0);
        ReadOnlySpan<byte> src = (t.IsArray || t.IsCube || t.IsVolume) ? t.Layer(lvl, 0) : t.Level(lvl);
        return (GpuTexturePixels.Decode(src, w, h, t.Header.Format), w, h);
    }

    Node3D BuildInstanceFerriteCore(string path, MapIO.PrefabData pd)
    {
        var blob = FerriteBlobByPath(path);
        if (blob == null) return null;
        var root = new Node3D { Name = System.IO.Path.GetFileNameWithoutExtension(path) };
        root.Transform = MapTransform(pd);
        int budget = MaxPrefabGameObjects;
        try { FerriteRecursePrepared(path, blob, root, true, ref budget); }
        catch (System.Exception ex) { GD.PrintErr($"[ferrite] build '{path}' failed: {ex.Message}"); }
        if (budget <= 0)
        {
            GD.PrintErr($"[ferrite] '{path}' exceeded {MaxPrefabGameObjects} nodes");
            root.QueueFree();
            return null;
        }
        return root;
    }

    // Dev diagnostics: ms in each ferrite phase (blob loads, mesh/texture/material decodes, total build).
    // walk ≈ total − blob − mesh − tex − mat is the graph walk + Godot node creation.
    long _fMsBlob, _fMsMesh, _fMsTex, _fMsMat, _fMsTotal;
    int _fMissBlob, _fMissMesh, _fMissTex, _fMissMat;

    void FerriteResetTimers() { _fMsBlob = _fMsMesh = _fMsTex = _fMsMat = _fMsTotal = 0; _fMissBlob = _fMissMesh = _fMissTex = _fMissMat = 0; }

    void FerritePrintTimers(string tag)
    {
        GD.Print($"[prof-ferrite{tag}] total={_fMsTotal}ms blob={_fMsBlob}({_fMissBlob}) mesh={_fMsMesh}({_fMissMesh}) tex={_fMsTex}({_fMissTex}) mat={_fMsMat}({_fMissMat}) walk≈{_fMsTotal - _fMsBlob - _fMsMesh - _fMsTex - _fMsMat}ms");
        GD.Print(FerriteMemReport());
    }

    /// <summary>Where a ferrite map's memory sits: process, managed heap, Godot GPU resources, and the bridge caches.</summary>
    string FerriteMemReport()
    {
        long pinned = 0;
        foreach (var kv in _ferriteAssets) pinned += kv.Value?.Length ?? 0;
        long rawMesh = 0;
        foreach (var kv in _ferriteMeshRaw) { var r = kv.Value; if (r?.Pos != null) rawMesh += r.Pos.Length * (12L + 12 + 8 + 16); }
        long rawTex = 0;
        foreach (var kv in _ferriteTexRaw) rawTex += kv.Value?.Data?.Length ?? 0;
        double mb = 1048576.0;
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        return $"[mem-ferrite] process={proc.PrivateMemorySize64 / mb:F0}MB managed={System.GC.GetTotalMemory(false) / mb:F0}MB godot={OS.GetStaticMemoryUsage() / mb:F0}MB "
            + $"gpuTex={Performance.GetMonitor(Performance.Monitor.RenderTextureMemUsed) / mb:F0}MB gpuBuf={Performance.GetMonitor(Performance.Monitor.RenderBufferMemUsed) / mb:F0}MB "
            + $"pinnedBlobs={_ferriteAssets.Count}/{pinned / mb:F0}MB meshRaw={_ferriteMeshRaw.Count}/{rawMesh / mb:F0}MB texRaw={_ferriteTexRaw.Count}/{rawTex / mb:F0}MB "
            + $"meshes={_ferriteMeshes.Count} textures={_ferriteTextures.Count} materials={_ferriteMaterials.Count} texQueue={_ferriteTexDoneQ.Count}";
    }

    // Ferrite twin of PlacePrefab(GameObject, …) for tools that place by path: the stand-in resolver makes
    // the main PlacePrefab chokepoint ferrite-aware (sentinel → cooked build), so this just resolves and delegates.
    Node3D PlacePrefab(string path, Vector3 godotPos, float yawDeg)
    {
        var go = bundles?.ResolveGameObject(path);
        return go == null ? null : PlacePrefab(go, path, godotPos, yawDeg);
    }

    // Walk the cooked prefab graph like Recurse does the AssetStudio graph: prefabs build from their first
    // root (the engine's BuildPlan does the same), scenes from all roots; children hang off the mesh node
    // when one was created, else off a plain Node3D; inactive and lower-LOD nodes are skipped.
    unsafe void FerriteRecurse(PinnedBlob blob, FerriteBuildFx fx, Node parent, bool isRoot, ref int budget)
    {
        if (budget-- <= 0) return;
        if (!CookedAsset.TryOpen(blob.Pointer, blob.Length, out CookedAsset ca)) return;
        _ferriteBiomeSkip.Clear(); _ferriteBiomeKeep.Clear();   // FerriteFx.cs: biome variant choice is per build
        try
        {
            var roots = ca.Roots;
            bool allRoots = ca.Kind == CookedKind.Scene;
            for (int r = 0; r < roots.Length; r++)
            {
                if (!allRoots && r > 0) break;
                int go = roots[r];
                if ((ca.Object(go).Flags & CookedObjectFlags.GameObject) == 0) continue;
                FerriteBuildGo(ca, blob, fx, go, parent, isRoot, ref budget);
            }
        }
        finally { _ferriteBiomeSkip.Clear(); _ferriteBiomeKeep.Clear(); }
    }

    const int ClGameObject = 1, ClTransform = 4, ClRectTransform = 224, ClMeshFilter = 33,
        ClMeshRenderer = 23, ClSkinnedMeshRenderer = 137, ClMonoBehaviour = 114,
        ClMeshCollider = 64, ClBoxCollider = 65, ClSphereCollider = 135, ClCapsuleCollider = 136,
        ClParticleSystem = 198, ClParticleSystemRenderer = 199;

    unsafe void FerriteBuildGo(CookedAsset ca, PinnedBlob blob, FerriteBuildFx fx, int goIndex, Node parent, bool isRoot, ref int budget)
    {
        if (budget-- <= 0) return;
        var goFields = ca.FieldsOf(goIndex);
        string name = FerriteText(ca, goFields, "m_Name"u8);
        if (!isRoot && !FerriteFieldBool(ca, goFields, "m_IsActive"u8, true) && !_ferriteBiomeKeep.Contains(goIndex)) return;   // FerriteFx.cs: the chosen biome variant is built although saved inactive
        int layer = 0;
        if (goFields.TryGet("m_Layer"u8, out var layv) && FerriteInt(layv, out int lay)) layer = lay;

        if (!isRoot && IsBirthdayDecor(name)) return;   // Visuals.cs

        // components of this GameObject
        var comps = ca.ComponentsOf(goIndex);
        int transformObj = -1, filterObj = -1, rendererObj = -1, psObj = -1, psrObj = -1;
        bool skinRenderer = false;
        for (int c = 0; c < comps.Length; c++)
        {
            int co = comps[c];
            var ob = ca.Object(co);
            if ((ob.Flags & CookedObjectFlags.Transform) != 0 && (ob.ClassId is ClTransform or ClRectTransform)) { if (transformObj < 0) transformObj = co; continue; }
            if (ob.ClassId == ClMeshFilter && filterObj < 0) { filterObj = co; continue; }
            if (ob.ClassId == ClMeshRenderer && rendererObj < 0) { rendererObj = co; continue; }
            if (ob.ClassId == ClSkinnedMeshRenderer && rendererObj < 0) { rendererObj = co; skinRenderer = true; continue; }
            if (ob.ClassId == ClParticleSystem && psObj < 0) { psObj = co; continue; }   // FerriteParticles.cs: FxCollect parity
            if (ob.ClassId == ClParticleSystemRenderer && psrObj < 0) { psrObj = co; continue; }
        }
        if (rendererObj >= 0 && FerriteIsImpostor(ca, comps)) { rendererObj = -1; filterObj = -1; }   // FerriteLod.cs: the mesh LOD before the card reaches on
        // FerriteLod.cs: renderer-state ranges of this GameObject's descriptors (LodScanGo parity —
        // runs before the children, whose renderers the states may reference)
        if (_lodBuildActive && _ferriteLodDescs != null && _ferriteLodDescs.TryGetValue(goIndex, out var lodDescs))
            foreach (var d in lodDescs) if (d.Kind == 2) FerriteLodRanges(d);

        // local transform (Unity fields, Godot basis — same mirror as LocalTransform)
        Transform3D lt = Transform3D.Identity;
        if (transformObj >= 0)
        {
            var tf = ca.FieldsOf(transformObj);
            Vector3 pos = Vector3.Zero, scl = Vector3.One;
            Quaternion q = Quaternion.Identity;
            if (tf.TryGet("m_LocalPosition"u8, out var pv)) FerriteVec3(pv, out pos);
            if (tf.TryGet("m_LocalRotation"u8, out var rv)) FerriteQuat(rv, out q);
            if (tf.TryGet("m_LocalScale"u8, out var sv)) FerriteVec3(sv, out scl);
            var basis = new Basis(new Quaternion(-q.X, -q.Y, q.Z, q.W));
            if (scl != Vector3.One) basis = basis.ScaledLocal(scl);
            lt = new Transform3D(basis, new Vector3(pos.X, pos.Y, -pos.Z));
        }

        // mesh + materials -> MeshInstance3D (mirrors Recurse's renderer branch)
        ArrayMesh am = null;
        // (Rust saves a tree's lower LOD renderers disabled, its TreeLOD turns them on: kept, as Recurse does)
        if (rendererObj >= 0 && (FerriteFieldBool(ca, ca.FieldsOf(rendererObj), "m_Enabled"u8, true) || (_lodBuildActive && _lodByRendererF.ContainsKey(goIndex))))
        {
            AssetGuid meshGuid = default;
            long meshFileId = 0;
            bool haveMesh = false;
            var rf = ca.FieldsOf(rendererObj);
            if (filterObj >= 0 && ca.FieldsOf(filterObj).TryGet("m_Mesh"u8, out var mv) && FerriteTryRef(mv, out meshGuid, out meshFileId)) haveMesh = true;
            else if (skinRenderer && rf.TryGet("m_Mesh"u8, out mv) && FerriteTryRef(mv, out meshGuid, out meshFileId)) haveMesh = true;
            if (haveMesh) am = GetFerriteMesh(meshGuid, meshFileId);
            if (am != null && skinRenderer && am.GetSurfaceCount() > 0) am = FerriteSkinnedPoseMesh(ca, goIndex, rendererObj, meshGuid, meshFileId, am);   // FerriteSkinPose.cs
        }

        Node3D node;
        if (am != null && am.GetSurfaceCount() > 0)
        {
            var mi = new MeshInstance3D { Name = string.IsNullOrEmpty(name) ? (am.ResourceName.Length > 0 ? "go_" + am.ResourceName : "go") : name, Mesh = am };
            ApplyFerriteMaterials(mi, ca, rendererObj);
            FixMaterialOrder(mi);   // Recurse parity: a boat's water mask is not drawn (it filled the hull white), glow sprites, material order
            if (rendererObj >= 0 && FerriteFieldInt(ca.FieldsOf(rendererObj), "m_CastShadows"u8, out int cs) && cs == 3)
                mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly;
            if (name != null && name.Replace("_", "").Contains("shadowproxy", StringComparison.OrdinalIgnoreCase))
                mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly;
            mi.Transform = isRoot ? Transform3D.Identity : lt;
            parent.AddChild(mi);
            FerriteLodAttach(ca, goIndex, rendererObj, mi, (Node3D)parent);   // FerriteLod.cs: mesh-state siblings + range metas (LodAttach parity)
            ConvertWaterBodyFerrite(ca, goIndex, name, mi, rendererObj);   // WaterFixes.cs parity: WaterBody renderers become water surfaces
            node = mi;
        }
        else if (!isRoot)
        {
            var n3 = new Node3D { Name = name };
            n3.Transform = lt;
            parent.AddChild(n3);
            node = n3;
        }
        else node = (Node3D)parent;   // root without mesh: children hang off the existing root
        if (!isRoot && node is not MeshInstance3D && _nestedProxyDepth == 0 && FerriteNestedEntityPath(ca, comps, name) is string nestedPath) _ferriteNestedQ.Add((node, nestedPath, nestedPath == HumanNpcSuit(name)));

        // Unity Recurse parity: layer-21 volume nodes + collider volume specs (volumes, triggers, safe zones)
        bool hasBiomeVis = false;
        if (node != null)
        {
            if (layer == 21 && !_blockSkinBuild) _volumeNodes.Add(node);
            int vs0 = _volSpecs.Count;
            if (_volSpecs.Count < MaxVolSpecs) FerriteCollectColliders(ca, fx, goIndex, node as Node3D, am);
            // FerriteFx.cs: sound emitters, biome variant choice, play-mode tags (cached per prefab)
            if (fx != null) { FerriteBuildFxApply(fx, blob, ca, goIndex, node as Node3D, layer, vs0); hasBiomeVis = fx.BiomeGos.Contains(goIndex); }
            // FerriteParticles.cs: a ParticleSystem + renderer on one GameObject -> fx marker (FxCollect parity)
            if (psObj >= 0 && psrObj >= 0)
                _fxMarkers.Add(new FxMarker { Node = node, IsRoot = isRoot, FBlob = blob, FPSIdx = psObj, FPSRIdx = psrObj });
        }

        // script name meta (MonoBehaviour -> ScriptIndex path), best effort
        if (node != null && _ferriteSi != null)
        {
            var si = FerriteSiView();
            if (si.IsValid)
            {
                for (int c = 0; c < comps.Length; c++)
                {
                    int co = comps[c];
                    var ob = ca.Object(co);
                    if (ob.ClassId != ClMonoBehaviour || ob.Script < 0 || !ca.TryGetScript(co, out var scriptGuid)) continue;
                    if (si.TryGetScript(scriptGuid, out var scriptPath, out _))
                    {
                        node.SetMeta("script", Encoding.UTF8.GetString(scriptPath.ToArray()));
                        break;
                    }
                }
            }
        }

        var kids = ca.ChildrenOf(goIndex);
        if (kids.Length == 0) return;
        // Rust stacks foo_LOD0/_LOD1/… at one transform: keep LOD0. An LOD set with no LOD0 sibling (the
        // game swaps its base level in at runtime) keeps its lowest level instead — OrphanLodKeep parity.
        var kidNames = new string[kids.Length];
        var kidLvl = new int[kids.Length];    // -1 = not a lower LOD; else its level number
        var kidBas = new string[kids.Length];
        for (int k = 0; k < kids.Length; k++)
        {
            kidNames[k] = FerriteText(ca, ca.FieldsOf(kids[k]), "m_Name"u8);
            kidLvl[k] = kidNames[k] != null && IsLowerLOD(kidNames[k]) ? LodLevel(kidNames[k]) : -1;
            kidBas[k] = kidLvl[k] >= 0 ? LodBase(kidNames[k]) : null;
        }
        // FerriteFx.cs: suffix-named biome variants (BiomeVariantSkips parity) — skipped when this GO
        // carries its own BiomeVisuals component (then the component's refs decide instead)
        HashSet<int> biomeSfx = kids.Length > 1 && !hasBiomeVis ? FerriteBiomeVariantSkips(ca, kids, kidNames) : null;
        for (int k = 0; k < kids.Length; k++)
        {
            int child = kids[k];
            if ((ca.Object(child).Flags & CookedObjectFlags.GameObject) == 0) continue;
            if (_ferriteBiomeSkip.Contains(child) || (biomeSfx != null && biomeSfx.Contains(child))) continue;   // FerriteFx.cs
            if (IsMotionBlurProxyName(kidNames[k])) continue;   // PrefabGeometry.cs: a parked rotor's blur disc
            bool kidActive = FerriteFieldBool(ca, ca.FieldsOf(child), "m_IsActive"u8, true);
            if (!kidActive && !_ferriteBiomeKeep.Contains(child)) continue;   // FerriteFx.cs: the chosen biome variant is kept although saved inactive
            if (_ferriteSkinSkip.Count > 0 && kidNames[k] != null && _ferriteSkinSkip.Contains(kidNames[k])) continue;   // BuildingBlocks.cs: ScanSkin marked this child as wallpaper
            bool lodKeep = _lodBuildActive && _lodByRendererF.Count > 0 && _lodByRendererF.ContainsKey(child);   // FerriteLod.cs: a RendererLOD state uses this child's renderer (LodKeepChild parity)
            if (kidLvl[k] >= 0 && !lodKeep)
            {
                string bas = kidBas[k];
                bool hasLod0 = false;
                int bestLvl = kidLvl[k];
                for (int j = 0; j < kids.Length; j++)
                {
                    if (j == k) continue;
                    string jn = kidNames[j];
                    if (jn == null) continue;
                    if (kidLvl[j] >= 0)
                    {
                        if (kidBas[j] == bas && kidLvl[j] < bestLvl) bestLvl = kidLvl[j];
                    }
                    else if (bas.Length == 0 ? jn.Contains("lod0", StringComparison.OrdinalIgnoreCase)
                                             : jn.StartsWith(bas, StringComparison.OrdinalIgnoreCase))
                        hasLod0 = true;
                }
                if (hasLod0 || kidLvl[k] != bestLvl) continue;   // LOD0 present → skip; not the lowest orphan → skip
            }
            FerriteBuildGo(ca, blob, fx, child, node, false, ref budget);
        }
    }

    // Index/base/level helpers for the LOD stack rules above (LodTokenAt is MissingPrefabFallbacks.cs's).
    static string LodBase(string n)
    {
        int at = LodTokenAt(n);
        return at < 0 ? n.ToLowerInvariant() : n[..at].TrimEnd('_', ' ', '-', '.').ToLowerInvariant();
    }

    static int LodLevel(string n)
    {
        int at = LodTokenAt(n);
        return at < 0 ? 0 : n[at + 3] - '0';
    }

    // Collider → volume specs (parity with Recurse's CollectColliders): cooked colliders carry the same
    // Unity fields (m_Center/m_Size/m_Radius/m_Height/m_Direction/m_IsTrigger/m_Enabled), so the volume
    // overlay, trigger safe zones and play-mode colliders work off the ferrite graph too. ColMesh is the
    // collider's own m_Mesh through the data shim (FerritePlay.cs ColMeshOf), as on the Unity path.
    unsafe void FerriteCollectColliders(CookedAsset ca, FerriteBuildFx fx, int goIndex, Node3D host, ArrayMesh goMesh)
    {
        if (host == null) return;
        (List<VolSpec> specs, bool safeZone) t0 = default;
        if (fx == null || !fx.Cols.TryGetValue(goIndex, out t0)) { t0 = FerriteReadColliders(ca, goIndex); if (fx != null) fx.Cols[goIndex] = t0; }
        if (t0.safeZone) _safeZoneHosts.Add(host);
        if (t0.specs == null) return;
        foreach (var t in t0.specs)
        {
            var s = t.Clone();
            s.Host = host;
            if (s.Kind == 3)
            {
                // its own mesh (often a *_COL mesh on an object that draws nothing) is read in play mode; the overlay shows the
                // render mesh until then. A mesh collider without a mesh collides with nothing, as in the game.
                if (s.ColMesh == null && goMesh == null) continue;
                s.Mesh = goMesh;
                if (s.ColMesh == null) _noMeshCols.Add(s);
            }
            _volSpecs.Add(s);
        }
    }

    unsafe (List<VolSpec> specs, bool safeZone) FerriteReadColliders(CookedAsset ca, int goIndex)
    {
        var comps = ca.ComponentsOf(goIndex);
        var goFields = ca.FieldsOf(goIndex);
        int layer = 0;
        if (goFields.TryGet("m_Layer"u8, out var layv) && FerriteInt(layv, out int lay)) layer = lay;
        var si = _ferriteSi != null ? FerriteSiView() : default;
        bool safeZone = false;
        var specs = new List<VolSpec>();
        for (int c = 0; c < comps.Length; c++)
        {
            int co = comps[c];
            var ob = ca.Object(co);
            var cf = ca.FieldsOf(co);
            if (ob.ClassId is ClMeshCollider or ClBoxCollider or ClSphereCollider or ClCapsuleCollider)
            {
                bool trigger = FerriteFieldBool(ca, cf, "m_IsTrigger"u8, false);
                bool enabled = FerriteFieldBool(ca, cf, "m_Enabled"u8, true);
                if (ob.ClassId == ClMeshCollider)
                {
                    var col = cf.TryGet("m_Mesh"u8, out var cmv) && FerriteTryRef(cmv, out var cmg, out long cmf) ? new AssetStudio.PPtr<AssetStudio.Mesh>(0, FShimId(cmg, cmf), FShimFile) : null;
                    specs.Add(new VolSpec { ColMesh = col, Center = Vector3.Zero, Size = Vector3.One, Kind = 3, Trigger = trigger, Enabled = enabled, Layer = layer });
                    continue;
                }
                Vector3 ctr = Vector3.Zero;
                if (cf.TryGet("m_Center"u8, out var cv)) FerriteVec3(cv, out ctr);
                ctr.Z = -ctr.Z;   // Unity local -> Godot local (ReadColliderTemplates)
                Vector3 size = Vector3.Zero; int kind; float radius = 0f, height = 0f; int dir = 1;
                if (ob.ClassId == ClBoxCollider)
                {
                    if (cf.TryGet("m_Size"u8, out var sv)) FerriteVec3(sv, out size);
                    kind = 0;
                }
                else if (ob.ClassId == ClSphereCollider)
                {
                    if (cf.TryGet("m_Radius"u8, out var rv) && FerriteSingle(rv, out float r)) radius = r;
                    size = new Vector3(2 * radius, 2 * radius, 2 * radius);
                    kind = 1;
                }
                else
                {
                    if (cf.TryGet("m_Radius"u8, out var rv2) && FerriteSingle(rv2, out float r2)) radius = r2;
                    if (cf.TryGet("m_Height"u8, out var hv) && FerriteSingle(hv, out float h2)) height = h2;
                    if (cf.TryGet("m_Direction"u8, out var dv) && FerriteInt(dv, out int d2)) dir = d2;
                    size = dir == 0 ? new Vector3(height, 2 * radius, 2 * radius)
                         : dir == 2 ? new Vector3(2 * radius, 2 * radius, height)
                         : new Vector3(2 * radius, height, 2 * radius);
                    kind = 2;
                }
                if (size.X <= 0f || size.Y <= 0f || size.Z <= 0f) size = Vector3.One;
                specs.Add(new VolSpec { Center = ctr, Size = size, Kind = kind, Radius = radius, Height = height, Dir = dir, Trigger = trigger, Enabled = enabled, Layer = layer });
            }
            else if (ob.ClassId == ClMonoBehaviour && ob.Script >= 0 && si.IsValid && ca.TryGetScript(co, out var scriptGuid)
                     && si.TryGetScript(scriptGuid, out var scriptPath, out _))
            {
                // TriggerSafeZone MonoBehaviour (IsSafeZoneGo parity, keyed by script class name)
                if (System.IO.Path.GetFileNameWithoutExtension(Encoding.UTF8.GetString(scriptPath.ToArray())) == "TriggerSafeZone")
                    safeZone = true;
            }
        }
        return (specs.Count > 0 ? specs : null, safeZone);
    }

    // Water body parity (ConvertWaterBody): a WaterBody-scripted renderer becomes the water surface; the
    // built-in cylinder/cube meshes are replaced by the disc/top-quad shapes. The script class comes from
    // the ScriptIndex (same Unity class names as the bundles). The renderer's own .mat gives the body its colours
    // (BodyWaterMatFrom, as BodyWaterMatFor on Unity), so native water reads the same game material on both clients.
    unsafe void ConvertWaterBodyFerrite(CookedAsset ca, int goIndex, string name, MeshInstance3D mi, int rendererObj = -1)
    {
        if (mi?.Mesh == null) return;
        string rn = mi.Mesh.ResourceName ?? "", nm = name ?? "";
        if (rn != "Cylinder" && rn != "Cube" && rn != "Plane" && rn != "Quad"
            && nm.IndexOf("water", StringComparison.OrdinalIgnoreCase) < 0
            && nm.IndexOf("lake", StringComparison.OrdinalIgnoreCase) < 0) return;
        if (!FerriteGoHasScriptClass(ca, goIndex, "WaterBody")) return;
        if (rn == "Cylinder") mi.Mesh = WaterDisc(0.5f, 1f);
        else if (rn == "Cube") mi.Mesh = WaterTopQuad(0.5f, 0.5f);
        ShaderMaterial own = null;
        if (rendererObj >= 0 && ca.FieldsOf(rendererObj).TryGet("m_Materials"u8, out var mv) && mv.TryGetBlock(out var list) && list.Count > 0
            && FerriteTryRef(list[0], out var mg, out _) && GetFerriteMatRaw(mg) is ASMMat um)
            own = BodyWaterMatFrom(um);
        mi.MaterialOverride = own ?? BodyWaterMat();
        mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
        mi.SetMeta("water_body", rn);
        _waterBodies.Add(mi);
    }

    // True when one of the GameObject's MonoBehaviour components carries the given Unity script class name.
    unsafe bool FerriteGoHasScriptClass(CookedAsset ca, int goIndex, string className)
    {
        if (_ferriteSi == null) return false;
        var si = FerriteSiView();
        if (!si.IsValid) return false;
        var comps = ca.ComponentsOf(goIndex);
        for (int c = 0; c < comps.Length; c++)
        {
            int co = comps[c];
            var ob = ca.Object(co);
            if (ob.ClassId != ClMonoBehaviour || ob.Script < 0 || !ca.TryGetScript(co, out var sg)) continue;
            if (si.TryGetScript(sg, out var sp, out _)
                && System.IO.Path.GetFileNameWithoutExtension(Encoding.UTF8.GetString(sp.ToArray())) == className)
                return true;
        }
        return false;
    }

    // VisualProxyPath parity (ServerData.cs): tree / bush / resource entities draw the client model their
    // TreeEntity/BushEntity/ResourceEntity.prefab GameObjectRef names (the entity prefab itself has no renderer).
    unsafe string FerriteEntityModelPath(string path)
    {
        var blob = FerriteBlobByPath(path);
        if (blob == null) return null;
        try
        {
            if (!CookedAsset.TryOpen(blob.Pointer, blob.Length, out CookedAsset ca)) return null;
            ScriptIndexView si = default;
            bool siOk = false;
            if (_ferriteSi != null) { si = FerriteSiView(); siOk = si.IsValid; }
            for (int o = 0; o < ca.ObjectCount; o++)
            {
                string cls = FerriteClassAt(ca, o, si, siOk);
                if (cls is not ("TreeEntity" or "BushEntity" or "ResourceEntity")) continue;
                if (!ca.FieldsOf(o).TryGet("prefab"u8, out var pv)) continue;
                string p = FerriteRefPathValue(ca, pv);
                if (p != null && !p.Equals(path, StringComparison.OrdinalIgnoreCase) && FerriteHasPrefab(p)) return p;
            }
        }
        catch (System.Exception ex) { GD.PrintErr($"[ferrite] entity model '{path}': {ex.Message}"); }
        return null;
    }

    // ---- building blocks (BuildingBlocks.cs parity) ----
    // Unity's BlockInfoFor/ScanSkin read MonoBehaviour fields from the bundle graph; the ferrite stand-in
    // carries none, so both are re-implemented on the cooked graph. Class names come from the ScriptIndex
    // path (most MBs have an EMPTY m_EditorClassIdentifier), falling back to the ecid. ConstructionGrade:
    // gradeBase = guid Ref -> BuildingGrade .asset with text type/skin fields; skinObject = Ref or
    // Map { "guid" -> 32-hex } -> skin prefab path.

    readonly HashSet<string> _ferriteSkinSkip = new();   // transient: skin-graph child names ScanSkin marked as wallpaper (cooked data has no PathIDs)

    unsafe string FerriteClassAt(CookedAsset ca, int objIndex, ScriptIndexView si, bool siOk)
    {
        var ob = ca.Object(objIndex);
        if (ob.ClassId != ClMonoBehaviour) return null;
        if (ob.Script >= 0 && ca.TryGetScript(objIndex, out var sg) && siOk
            && si.TryGetScript(sg, out var sp, out _))
        {
            string cls = System.IO.Path.GetFileNameWithoutExtension(Encoding.UTF8.GetString(sp.ToArray()));
            if (!string.IsNullOrEmpty(cls)) return cls;
        }
        var gf = ca.FieldsOf(objIndex);
        if (gf.TryGet("m_EditorClassIdentifier"u8, out var ec) && ec.Kind == CookedValueKind.String)
        {
            string ecid = Encoding.UTF8.GetString(ca.String(ec.StringIndex).ToArray());
            int cc = ecid.IndexOf("::", StringComparison.Ordinal);
            string cls2 = cc >= 0 ? ecid.Substring(cc + 2) : ecid;
            if (!string.IsNullOrEmpty(cls2)) return cls2;
        }
        return null;
    }

    static ulong FerriteULong(CookedValueRef v)
    {
        if (v.Form == CookedValueForm.Int32) return (ulong)v.Record.B;
        if (v.Form == CookedValueForm.UInt32) return (ulong)(uint)v.Record.B;
        if (v.Kind == CookedValueKind.String)
        {
            var t = v.Text;
            if (!t.IsEmpty && ulong.TryParse(Encoding.UTF8.GetString(t.ToArray()), out ulong u)) return u;
        }
        return 0;
    }

    // Local transform of a cooked GameObject (same mirror as FerriteBuildGo / Unity LocalTransform).
    static Transform3D FerriteLocalTransform(CookedAsset ca, int goIndex)
    {
        var comps = ca.ComponentsOf(goIndex);
        for (int c = 0; c < comps.Length; c++)
        {
            int co = comps[c];
            var ob = ca.Object(co);
            if ((ob.Flags & CookedObjectFlags.Transform) != 0 && ob.ClassId is ClTransform or ClRectTransform)
            {
                var tf = ca.FieldsOf(co);
                Vector3 pos = Vector3.Zero, scl = Vector3.One;
                Quaternion q = Quaternion.Identity;
                if (tf.TryGet("m_LocalPosition"u8, out var pv)) FerriteVec3(pv, out pos);
                if (tf.TryGet("m_LocalRotation"u8, out var rv)) FerriteQuat(rv, out q);
                if (tf.TryGet("m_LocalScale"u8, out var sv)) FerriteVec3(sv, out scl);
                var basis = new Basis(new Quaternion(-q.X, -q.Y, q.Z, q.W));
                if (scl != Vector3.One) basis = basis.ScaledLocal(scl);
                return new Transform3D(basis, new Vector3(pos.X, pos.Y, -pos.Z));
            }
        }
        return Transform3D.Identity;
    }

    // guid -> source path (exact (guid, 0) first, then any entry carrying that guid).
    string FerritePathByGuid(AssetGuid guid)
    {
        if (guid.IsEmpty || !_ferrite.TryFindById(new AssetId(guid, 0L), out var pack, out int entry)) return null;
        string p = _ferrite.PathOf(pack, entry);
        return string.IsNullOrEmpty(p) ? null : p;
    }

    // Ref or Map { "guid" -> 32-hex } value -> prefab path (RefPath parity for skinObject / ConditionalModel.prefab).
    unsafe string FerriteRefPathValue(CookedAsset ca, CookedValueRef v)
    {
        if (v.Kind == CookedValueKind.Ref || v.Kind == CookedValueKind.LocalRef)
            return FerriteTryRef(v, out var g, out _) ? FerritePathByGuid(g) : null;
        if (v.Kind == CookedValueKind.Map && v.TryGetBlock(out var mb))
        {
            for (int i = 0; i < mb.Count; i++)
            {
                var ev = mb[i];
                if (ev.Kind != CookedValueKind.String) continue;
                if (AssetGuid.TryParse(ca.String(ev.StringIndex).ToArray(), out var g) && !g.IsEmpty)
                {
                    string p = FerritePathByGuid(g);
                    if (p != null) return p;
                }
            }
        }
        return null;
    }

    // gradeBase target: BuildingGrade .asset (Data) — a MonoBehaviour with text type/skin fields.
    unsafe bool FerriteGradeBase(AssetGuid guid, out int type, out ulong skin)
    {
        type = -1; skin = 0;
        var pin = FerriteBlobByGuid(guid);
        if (pin == null) return false;
        fixed (byte* pd = pin.Data)
        {
            if (!CookedAsset.TryOpen(pd, pin.Length, out CookedAsset ca)) return false;
            for (int o = 0; o < ca.ObjectCount; o++)
            {
                if (ca.Object(o).ClassId != ClMonoBehaviour) continue;
                var gf = ca.FieldsOf(o);
                bool hasType = gf.TryGet("type"u8, out var tv);
                bool hasSkin = gf.TryGet("skin"u8, out var sv);
                if (!hasType && !hasSkin) continue;
                if (hasType)
                {
                    if (FerriteInt(tv, out int t)) type = t;
                    else if (FerriteSingle(tv, out float f)) type = (int)f;
                }
                if (hasSkin) skin = FerriteULong(sv);
                return true;
            }
        }
        return false;
    }

    // BlockInfoFor parity on the cooked graph (BuildingBlocks.cs): isBlock = a BuildingBlock/BoatBuildingBlock
    // MB exists; grades = every ConstructionGrade MB (type/skin from its gradeBase .asset, path from skinObject).
    unsafe BlockInfo BlockInfoForFerrite(string path)
    {
        var blob = FerriteBlobByPath(path);
        if (blob == null) return null;
        try
        {
            if (!CookedAsset.TryOpen(blob.Pointer, blob.Length, out CookedAsset ca)) return null;
            ScriptIndexView si = default;
            bool siOk = false;
            if (_ferriteSi != null) { si = FerriteSiView(); siOk = si.IsValid; }
            bool isBlock = false;
            var grades = new List<(int, ulong, string)>();
            for (int o = 0; o < ca.ObjectCount; o++)
            {
                string cls = FerriteClassAt(ca, o, si, siOk);
                if (cls == null) continue;
                if (cls is "BuildingBlock" or "BoatBuildingBlock") { isBlock = true; continue; }
                if (cls != "ConstructionGrade") continue;
                var gf = ca.FieldsOf(o);
                int type = -1; ulong skin = 0; string skinPath = null;
                if (gf.TryGet("gradeBase"u8, out var gb) && FerriteTryRef(gb, out var bg, out _))
                {
                    if (FerriteGradeBase(bg, out int t2, out ulong s2)) { type = t2; skin = s2; }
                }
                if (gf.TryGet("skinObject"u8, out var so)) skinPath = FerriteRefPathValue(ca, so);
                grades.Add((type, skin, skinPath));
            }
            return isBlock ? new BlockInfo { Grades = grades } : null;
        }
        catch (System.Exception ex) { GD.PrintErr($"[ferrite] BlockInfoFor '{path}' failed: {ex.Message}"); return null; }
    }

    // ScanSkin parity on the cooked graph (BuildingBlocks.cs): active ConditionalModel children with their
    // transform relative to the skin root, wallpaper children to skip (by name), isolated ModelConditionTest answers.
    SkinScan ScanSkinFerrite(string skinPath)
    {
        if (_skinScan.TryGetValue(skinPath, out var s)) return s;
        if (ResolveDataGo(skinPath) is { } dgo)   // the full graph: conditions with their fields (references, angles, wallpaper, neighbours)
            try { return ScanSkin(dgo, skinPath); } catch (System.Exception ex) { GD.PrintErr($"[ferrite] ScanSkin '{skinPath}': {ex.Message}"); }
        s = new SkinScan();
        var blob = FerriteBlobByPath(skinPath);
        if (blob == null) return s;
        try { ScanSkinFerriteWalk(blob, s); }
        catch (System.Exception ex) { GD.PrintErr($"[ferrite] ScanSkin '{skinPath}' failed: {ex.Message}"); }
        return _skinScan[skinPath] = s;
    }

    unsafe void ScanSkinFerriteWalk(PinnedBlob blob, SkinScan s)
    {
        if (!CookedAsset.TryOpen(blob.Pointer, blob.Length, out CookedAsset ca)) return;
        ScriptIndexView si = default;
        bool siOk = false;
        if (_ferriteSi != null) { si = FerriteSiView(); siOk = si.IsValid; }
        var roots = ca.Roots;
        for (int r = 0; r < roots.Length; r++)
        {
            int root = roots[r];
            if ((ca.Object(root).Flags & CookedObjectFlags.GameObject) == 0) continue;
            ScanSkinFerriteChild(ca, si, siOk, root, Transform3D.Identity, 0, s);
        }
    }

    unsafe void ScanSkinFerriteChild(CookedAsset ca, ScriptIndexView si, bool siOk, int goIndex, Transform3D xf, int depth, SkinScan s)
    {
        if (depth > 24) return;
        var kids = ca.ChildrenOf(goIndex);
        for (int k = 0; k < kids.Length; k++)
        {
            int child = kids[k];
            if ((ca.Object(child).Flags & CookedObjectFlags.GameObject) == 0) continue;
            var cxf = xf * FerriteLocalTransform(ca, child);
            string cname = FerriteText(ca, ca.FieldsOf(child), "m_Name"u8);
            bool wallpaper = false, pass = true; string model = null;
            var comps = ca.ComponentsOf(child);
            for (int c = 0; c < comps.Length; c++)
            {
                int co = comps[c];
                string cls = FerriteClassAt(ca, co, si, siOk);
                if (cls == null) continue;
                if (cls == "ConditionalModelWallpaper") wallpaper = true;
                else if (cls == "ConditionalModel")
                {
                    var gf = ca.FieldsOf(co);
                    if (gf.TryGet("prefab"u8, out var pv)) model = FerriteRefPathValue(ca, pv);
                }
                else if (cls.StartsWith("ModelConditionTest_", StringComparison.Ordinal) && !CondTestPasses(cls, null))
                    pass = false;
            }
            if (wallpaper && cname != null && cname.EndsWith("wallpaper", StringComparison.OrdinalIgnoreCase)) { s.SkipNames.Add(cname); continue; }
            if (model != null && pass) s.Conds.Add((model, cxf));
            ScanSkinFerriteChild(ca, si, siOk, child, cxf, depth + 1, s);
        }
    }

    // ---- meshes (FMSH -> ArrayMesh; conventions identical to GetArrayMesh) ----
    // Decode (pure CPU, worker-safe) is split from ArrayMesh assembly (Godot, main thread): the warm pass
    // decodes meshes on worker threads into _ferriteMeshRaw; the placement loop builds from the raw arrays.

    // Unity's built-in extra resources (Cube / Cylinder / Sphere / Capsule / Plane / Quad): not cooked into
    // the packs; modding cubes, glass panes and tiled blocks reference them.
    static readonly AssetGuid FerriteBuiltinExtra = AssetGuid.TryParse("0000000000000000e000000000000000", out var bg) ? bg : default;

    unsafe ArrayMesh GetFerriteMesh(AssetGuid guid, long fileId)
    {
        if (guid.IsEmpty) return null;
        if (guid.Equals(FerriteBuiltinExtra)) return BuiltinMeshById(fileId);   // BuiltinMeshes.cs
        string key = guid + ":" + fileId;
        if (_ferriteMeshes.TryGetValue(key, out var cached)) return cached;
        if (FWeakTake<ArrayMesh>(_fWeakMesh, key) is { } alive) return _ferriteMeshes[key] = alive;   // FerriteMem.cs
        long t0 = System.Environment.TickCount64;
        var raw = GetFerriteMeshRaw(guid, fileId);
        var am = raw != null ? BuildFerriteArrayMesh(raw) : new ArrayMesh();
        _ferriteMeshes[key] = am;   // cached even on failure: never retry a bad mesh
        if (raw != null) _ferriteMeshRaw.TryRemove(key, out _);   // the ArrayMesh holds the data now
        _fMsMesh += System.Environment.TickCount64 - t0;
        _fMissMesh++;
        return am;
    }

    unsafe FerriteMeshRaw GetFerriteMeshRaw(AssetGuid guid, long fileId)
    {
        string key = guid + ":" + fileId;
        if (_ferriteMeshRaw.TryGetValue(key, out var cached)) return cached;
        var raw = DecodeFerriteMeshFor(guid, fileId);
        if (raw != null) _ferriteMeshRaw.TryAdd(key, raw);
        return raw;
    }

    // A renderer's (guid, fileId) mesh reference -> Godot-ready arrays. The CLIENT geometry is the RenderMesh
    // derived from that mesh (RenderMeshFormat.Id: quantized grid positions/UVs, octahedral normals, meshlet
    // indices); the plain FMSH Mesh entry is the server/physics profile — on most models positions only, no
    // normals or UVs (that is what made ferrite prefabs flat-shaded and untextured). FMSH stays the fallback.
    // Blobs are read, decoded and released here: decoded arrays are all that is kept (RAM).
    unsafe FerriteMeshRaw DecodeFerriteMeshFor(AssetGuid guid, long fileId)
    {
        if (!FerriteReady || guid.IsEmpty) return null;
        var id = new AssetId(guid, fileId);
        long t0 = System.Environment.TickCount64;
        try
        {
            if (_ferrite.TryFindById(RenderMeshFormat.Id(id), out var rp, out int re))
            {
                byte[] rb = _ferrite.ReadBlob(rp, re);
                if (rb != null)
                {
                    using var pin = _ferrite.Pin(rb);
                    var raw = DecodeFerriteRenderMeshRaw(pin);
                    if (raw != null) return raw;
                }
            }
            if ((fileId != 0 && _ferrite.TryFindById(id, out var mp, out int me)) || _ferrite.TryFindById(new AssetId(guid, 0L), out mp, out me))
            {
                if (_ferrite.KindOf(mp, me) != CookedKind.Mesh) return null;
                byte[] mb = _ferrite.ReadBlob(mp, me);
                if (mb == null) return null;
                using var pin = _ferrite.Pin(mb);
                var raw = DecodeFerriteMeshRaw(pin);
                if (raw != null && raw.Tan == null && raw.Nrm != null) raw.Tan = FerriteTangents(raw);
                return raw;
            }
            return null;
        }
        finally { System.Threading.Interlocked.Add(ref _fMsBlob, System.Environment.TickCount64 - t0); }
    }

    // FRMS render mesh -> raw arrays (same Unity->Godot conventions as DecodeFerriteMeshRaw: z negated,
    // tangent sign flipped, UVs as-is). Render meshes carry no tangent stream (the engine derives them in
    // the shader), so tangents are generated from the UVs for Godot's normal mapping.
    unsafe FerriteMeshRaw DecodeFerriteRenderMeshRaw(PinnedBlob blob)
    {
        if (!CookedRenderMesh.TryOpen(blob.Pointer, blob.Length, out CookedRenderMesh m)) return null;
        if (m.SharesVertices) return null;   // generated LOD over another mesh's vertex buffer: not the base level
        int n = m.VertexCount;
        if (n <= 0 || m.TriangleCount <= 0) return null;
        if (!m.TryGetStream(MeshAttribute.Position, out var ps)) return null;
        var raw = new FerriteMeshRaw { Name = Encoding.UTF8.GetString(m.Name.ToArray()) };
        var pos = new float[n * 3];
        if (!ReadRenderStream(m, in ps, pos, 3)) return null;
        raw.Pos = new Vector3[n];
        for (int i = 0; i < n; i++) raw.Pos[i] = new Vector3(pos[i * 3], pos[i * 3 + 1], -pos[i * 3 + 2]);
        if (m.TryGetStream(MeshAttribute.Normal, out var ns))
        {
            var nb = new float[n * 3];
            if (ReadRenderStream(m, in ns, nb, 3))
            {
                raw.Nrm = new Vector3[n];
                for (int i = 0; i < n; i++)
                {
                    var v = new Vector3(nb[i * 3], nb[i * 3 + 1], -nb[i * 3 + 2]);
                    raw.Nrm[i] = v.LengthSquared() > 1e-6f ? v.Normalized() : Vector3.Up;
                }
            }
        }
        raw.Uv = new Vector2[n];
        if (m.TryGetStream(MeshAttribute.TexCoord0, out var us))
        {
            var ub = new float[n * 2];
            if (ReadRenderStream(m, in us, ub, 2))
                for (int i = 0; i < n; i++) raw.Uv[i] = new Vector2(ub[i * 2], ub[i * 2 + 1]);
        }
        if (m.TryGetStream(MeshAttribute.TexCoord1, out var u2s))   // LayerBlend.cs masks (Unity m_UV1)
        {
            var ub = new float[n * 2];
            if (ReadRenderStream(m, in u2s, ub, 2))
            {
                raw.Uv2 = new Vector2[n];
                for (int i = 0; i < n; i++) raw.Uv2[i] = new Vector2(ub[i * 2], ub[i * 2 + 1]);
            }
        }
        if (m.TryGetStream(MeshAttribute.Color, out var cs))   // raw values, as Unity passes them to the shader
        {
            var cb = new float[n * 4];
            if (ReadRenderStream(m, in cs, cb, 4))
            {
                raw.Col = new Color[n];
                for (int i = 0; i < n; i++) raw.Col[i] = new Color(cb[i * 4], cb[i * 4 + 1], cb[i * 4 + 2], cb[i * 4 + 3]);
            }
        }

        FerriteMeshletSubs(in m, n, raw.Subs);
        if (raw.Subs.Count == 0) return null;
        raw.Nrm ??= FerriteFlatNormalsFrom(raw);
        raw.Tan = FerriteTangents(raw);
        return raw;
    }

    // Indices: per submesh, its meshlets' local triangles through the meshlet vertex remap (vertex ids < n).
    static void FerriteMeshletSubs(in CookedRenderMesh m, int n, List<int[]> subs)
    {
        var meshlets = m.Meshlets;
        var tris = m.MeshletTriangles;
        foreach (var sm in m.SubMeshes)
        {
            int count = 0;
            for (int k = sm.FirstMeshlet; k < sm.FirstMeshlet + sm.MeshletCount; k++) count += meshlets[k].TriangleCount * 3;
            if (count < 3) continue;
            var idx = new int[count];
            int o = 0;
            bool bad = false;
            for (int k = sm.FirstMeshlet; k < sm.FirstMeshlet + sm.MeshletCount && !bad; k++)
            {
                ref readonly var ml = ref meshlets[k];
                int tc = ml.TriangleCount * 3;
                for (int t = 0; t < tc; t++)
                {
                    uint v = m.MeshletVertex(in ml, tris[(int)(ml.TriangleOffset + t)]);
                    if (v >= (uint)n) { bad = true; break; }
                    idx[o++] = (int)v;
                }
            }
            if (!bad) subs.Add(idx);
        }
    }

    // Generated LOD (SharedVertices): its meshlets index the vertex buffer of the base mesh's render mesh
    // (Header.Mesh -> RenderMeshFormat.Id). Decodes the base vertices and swaps in the LOD's triangles.
    unsafe FerriteMeshRaw DecodeFerriteSharedLodRaw(PinnedBlob blob)
    {
        if (!CookedRenderMesh.TryOpen(blob.Pointer, blob.Length, out CookedRenderMesh m) || !m.SharesVertices) return null;
        if (!_ferrite.TryFindById(RenderMeshFormat.Id(m.Header.Mesh), out var bp, out int be)) return null;
        byte[] bb = _ferrite.ReadBlob(bp, be);
        if (bb == null) return null;
        using var bpin = _ferrite.Pin(bb);
        var raw = DecodeFerriteRenderMeshRaw(bpin);
        if (raw == null) return null;
        var subs = new List<int[]>();
        FerriteMeshletSubs(in m, raw.Pos.Length, subs);
        if (subs.Count == 0) return null;
        raw.Subs = subs;
        raw.Tan = FerriteTangents(raw);
        if (m.Name.Length > 0) raw.Name = Encoding.UTF8.GetString(m.Name);
        return raw;
    }

    // One render stream -> dim floats per vertex: Grid (u16 * scale + offset), Octahedral (2 x s16 -> unit
    // vector) or Plain components in any MeshComponentFormat.
    static unsafe bool ReadRenderStream(CookedRenderMesh m, in RenderStream s, float[] dst, int dim)
    {
        int n = m.VertexCount;
        var bytes = m.StreamBytes(in s);
        if (bytes.Length < (long)s.Stride * n) return false;
        switch (s.Encoding)
        {
            case RenderStreamEncoding.Grid:
            {
                if (s.Format != MeshComponentFormat.UInt16 || s.Dimension < dim) return false;
                float ox = s.DecodeOffset.X, oy = s.DecodeOffset.Y, oz = s.DecodeOffset.Z;
                float sx = s.DecodeScale.X, sy = s.DecodeScale.Y, sz = s.DecodeScale.Z;
                for (int i = 0; i < n; i++)
                {
                    int b = i * s.Stride;
                    dst[i * dim] = ox + (bytes[b] | (bytes[b + 1] << 8)) * sx;
                    if (dim > 1) dst[i * dim + 1] = oy + (bytes[b + 2] | (bytes[b + 3] << 8)) * sy;
                    if (dim > 2) dst[i * dim + 2] = oz + (bytes[b + 4] | (bytes[b + 5] << 8)) * sz;
                }
                return true;
            }
            case RenderStreamEncoding.Octahedral:
            {
                if (dim != 3 || s.Format != MeshComponentFormat.SInt16) return false;
                for (int i = 0; i < n; i++)
                {
                    int b = i * s.Stride;
                    var v = RenderMeshFormat.DecodeOctahedral((short)(bytes[b] | (bytes[b + 1] << 8)), (short)(bytes[b + 2] | (bytes[b + 3] << 8)));
                    dst[i * 3] = v.X; dst[i * 3 + 1] = v.Y; dst[i * 3 + 2] = v.Z;
                }
                return true;
            }
            case RenderStreamEncoding.Plain:
            {
                int es = MeshComponentBytes(s.Format);
                if (es <= 0 || s.Dimension < dim) return false;
                for (int i = 0; i < n; i++)
                    for (int c = 0; c < dim; c++)
                        dst[i * dim + c] = MeshComponentValue(bytes, i * s.Stride + c * es, s.Format);
                return true;
            }
            default: return false;
        }
    }

    // Face normals averaged per vertex (render meshes without a normal stream: a few decals / shadow proxies).
    static Vector3[] FerriteFlatNormalsFrom(FerriteMeshRaw raw)
    {
        var nrm = new Vector3[raw.Pos.Length];
        foreach (var idx in raw.Subs)
            for (int i = 0; i + 2 < idx.Length; i += 3)
            {
                var a = raw.Pos[idx[i]]; var b = raw.Pos[idx[i + 1]]; var c = raw.Pos[idx[i + 2]];
                var f = (b - a).Cross(c - a);   // clockwise front faces (Unity order kept): this points inward, negated below
                nrm[idx[i]] += f; nrm[idx[i + 1]] += f; nrm[idx[i + 2]] += f;
            }
        for (int i = 0; i < nrm.Length; i++) nrm[i] = nrm[i].LengthSquared() > 1e-12f ? -nrm[i].Normalized() : Vector3.Up;
        return nrm;
    }

    // Per-vertex tangents from positions + UVs (Lengyel), in Godot space: xyz = dP/du orthogonalised against
    // the normal, w = handedness so that cross(N, T) * w = dP/dv — the convention the Unity path's converted
    // tangents follow (z-negated tangent, flipped sign), so normal maps light the same way.
    static float[] FerriteTangents(FerriteMeshRaw raw)
    {
        int n = raw.Pos.Length;
        if (raw.Nrm == null || raw.Uv == null || n == 0) return null;
        var tan = new Vector3[n];
        var bit = new Vector3[n];
        foreach (var idx in raw.Subs)
            for (int i = 0; i + 2 < idx.Length; i += 3)
            {
                int i0 = idx[i], i1 = idx[i + 1], i2 = idx[i + 2];
                Vector3 e1 = raw.Pos[i1] - raw.Pos[i0], e2 = raw.Pos[i2] - raw.Pos[i0];
                Vector2 d1 = raw.Uv[i1] - raw.Uv[i0], d2 = raw.Uv[i2] - raw.Uv[i0];
                float det = d1.X * d2.Y - d2.X * d1.Y;
                if (Mathf.Abs(det) < 1e-12f) continue;
                float r = 1f / det;
                var t = (e1 * d2.Y - e2 * d1.Y) * r;
                var b = (e2 * d1.X - e1 * d2.X) * r;
                tan[i0] += t; tan[i1] += t; tan[i2] += t;
                bit[i0] += b; bit[i1] += b; bit[i2] += b;
            }
        var outT = new float[n * 4];
        for (int i = 0; i < n; i++)
        {
            var nn = raw.Nrm[i];
            var t = tan[i] - nn * nn.Dot(tan[i]);
            if (t.LengthSquared() < 1e-12f)
            {
                // no UV gradient: any vector perpendicular to the normal
                t = Mathf.Abs(nn.Y) < 0.99f ? Vector3.Up.Cross(nn) : Vector3.Right.Cross(nn);
            }
            t = t.Normalized();
            float w = nn.Cross(t).Dot(bit[i]) < 0f ? -1f : 1f;
            outT[i * 4] = t.X; outT[i * 4 + 1] = t.Y; outT[i * 4 + 2] = t.Z; outT[i * 4 + 3] = w;
        }
        return outT;
    }

    unsafe FerriteMeshRaw DecodeFerriteMeshRaw(PinnedBlob blob)
    {
        if (!CookedMesh.TryOpen(blob.Pointer, blob.Length, out CookedMesh m)) return null;
        var raw = new FerriteMeshRaw { Name = Encoding.UTF8.GetString(m.Name.ToArray()) };
        int n = m.VertexCount;
        if (n <= 0 || m.IndexCount <= 0) return null;

        raw.Pos = new Vector3[n];
        if (!ReadMeshStream(m, MeshAttribute.Position, raw.Pos, 3, true)) return null;   // (x, y, -z)
        var nrmBuf = new Vector3[n];
        if (ReadMeshStream(m, MeshAttribute.Normal, nrmBuf, 3, true))
        {
            raw.Nrm = nrmBuf;
            for (int i = 0; i < n; i++)
            {
                var v = raw.Nrm[i];
                raw.Nrm[i] = v.LengthSquared() > 1e-6f ? v.Normalized() : Vector3.Up;
            }
        }
        var tanBuf = new float[n * 4];
        if (ReadMeshStreamFlat(m, MeshAttribute.Tangent, tanBuf, 4, true))
        {
            raw.Tan = new float[n * 4];
            for (int i = 0; i < n; i++)
            {
                raw.Tan[i * 4] = tanBuf[i * 4];
                raw.Tan[i * 4 + 1] = tanBuf[i * 4 + 1];
                raw.Tan[i * 4 + 2] = -tanBuf[i * 4 + 2];
                raw.Tan[i * 4 + 3] = tanBuf[i * 4 + 3] < 0f ? 1f : -1f;   // z-negation flips the binormal sign
            }
        }
        var uvBuf = new Vector2[n];
        raw.Uv = ReadMeshStreamVec2(m, MeshAttribute.TexCoord0, uvBuf) ? uvBuf : new Vector2[n];   // UVs are NOT flipped (GetArrayMesh)

        var idx16 = m.Indices16;
        var idx32 = m.Indices32;
        bool i32 = m.Index32;
        int idxLen = i32 ? idx32.Length : idx16.Length;
        foreach (var sm in m.SubMeshes)
        {
            if (sm.Topology != MeshTopology.Triangles) continue;
            int count = sm.IndexCount;
            if (count < 3 || sm.IndexStart < 0 || sm.IndexStart + count > idxLen) continue;
            count -= count % 3;
            var idx = new int[count];
            bool bad = false;
            for (int i = 0; i < count; i++)
            {
                int v = i32 ? (int)idx32[sm.IndexStart + i] : idx16[sm.IndexStart + i];   // absolute vertex indices
                if ((uint)v >= (uint)n) { bad = true; break; }
                idx[i] = v;
            }
            if (bad) continue;
            raw.Subs.Add(idx);
        }
        return raw.Subs.Count > 0 ? raw : null;
    }

    ArrayMesh BuildFerriteArrayMesh(FerriteMeshRaw raw)
    {
        var am = new ArrayMesh { ResourceName = raw.Name };
        bool multi = raw.Subs.Count > 1;
        foreach (var idx in raw.Subs)
            AddMeshSurface(am, raw.Pos, raw.Nrm ?? (raw.Nrm = FlatNormals(raw.Pos.Length)), raw.Tan, raw.Uv, idx, multi, raw.Col, raw.Uv2);
        return am;
    }

    static int MeshComponentBytes(MeshComponentFormat f) => f switch
    {
        MeshComponentFormat.Float32 or MeshComponentFormat.UInt32 or MeshComponentFormat.SInt32 => 4,
        MeshComponentFormat.Float16 or MeshComponentFormat.UNorm16 or MeshComponentFormat.SNorm16
            or MeshComponentFormat.UInt16 or MeshComponentFormat.SInt16 => 2,
        MeshComponentFormat.UNorm8 or MeshComponentFormat.SNorm8 or MeshComponentFormat.UInt8 or MeshComponentFormat.SInt8 => 1,
        _ => 0,
    };

    static float MeshComponentValue(ReadOnlySpan<byte> b, int o, MeshComponentFormat f)
    {
        switch (f)
        {
            case MeshComponentFormat.Float32: return BitConverter.ToSingle(b.Slice(o, 4));
            case MeshComponentFormat.Float16: return HalfToFloat((ushort)(b[o] | (b[o + 1] << 8)));
            case MeshComponentFormat.UNorm8: return b[o] / 255f;
            case MeshComponentFormat.SNorm8: return (sbyte)b[o] / 127f;
            case MeshComponentFormat.UNorm16: return (ushort)(b[o] | (b[o + 1] << 8)) / 65535f;
            case MeshComponentFormat.SNorm16: return (short)(b[o] | (b[o + 1] << 8)) / 32767f;
            case MeshComponentFormat.UInt8: return b[o];
            case MeshComponentFormat.SInt8: return (sbyte)b[o];
            case MeshComponentFormat.UInt16: return b[o] | (b[o + 1] << 8);
            case MeshComponentFormat.SInt16: return (short)(b[o] | (b[o + 1] << 8));
            case MeshComponentFormat.UInt32: return BitConverter.ToUInt32(b.Slice(o, 4));
            case MeshComponentFormat.SInt32: return BitConverter.ToInt32(b.Slice(o, 4));
            default: return 0f;
        }
    }

    static float HalfToFloat(ushort h)
    {
        int sign = (h & 0x8000) << 16;
        int exp = (h >> 10) & 0x1F;
        int man = h & 0x3FF;
        if (exp == 0)
        {
            if (man == 0) return BitConverter.Int32BitsToSingle(sign);
            while ((man & 0x4000) == 0) { man <<= 1; exp--; }
            exp++; man &= 0x3FFF;
        }
        else if (exp == 0x1F) return BitConverter.Int32BitsToSingle(sign | 0x7F800000 | (man << 13));
        return BitConverter.Int32BitsToSingle(sign | ((exp + 112) << 23) | (man << 13));
    }

    // Generic stream reader: dim components per vertex, z of component 2 negated when zFlip.
    static bool ReadMeshStreamFlat(CookedMesh m, MeshAttribute attr, float[] buf, int dim, bool zFlip)
    {
        if (!m.TryGetStream(attr, out var s)) return false;
        int es = MeshComponentBytes(s.Format);
        if (es <= 0 || s.Dimension < dim || s.Stride < es * s.Dimension) return false;
        var bytes = m.StreamBytes(in s);
        int n = m.VertexCount;
        if (n <= 0 || bytes.Length < s.Stride * (long)n) return false;
        for (int i = 0; i < n; i++)
        {
            int o = i * s.Stride;
            for (int c = 0; c < dim; c++)
            {
                float v = MeshComponentValue(bytes, o + c * es, s.Format);
                buf[i * dim + c] = (c == 2 && zFlip) ? -v : v;
            }
        }
        return true;
    }

    static bool ReadMeshStream(CookedMesh m, MeshAttribute attr, Vector3[] outV, int dim, bool zFlip)
    {
        var buf = new float[outV.Length * dim];
        if (!ReadMeshStreamFlat(m, attr, buf, dim, zFlip)) return false;
        for (int i = 0; i < outV.Length; i++)
            outV[i] = new Vector3(buf[i * dim], buf[i * dim + 1], dim >= 3 ? buf[i * dim + 2] : 0f);
        return true;
    }

    static bool ReadMeshStreamVec2(CookedMesh m, MeshAttribute attr, Vector2[] outV)
    {
        var buf = new float[outV.Length * 2];
        if (!ReadMeshStreamFlat(m, attr, buf, 2, false)) return false;
        for (int i = 0; i < outV.Length; i++)
            outV[i] = new Vector2(buf[i * 2], buf[i * 2 + 1]);
        return true;
    }

    // ---- materials (.mat Data assets through the Unity material rules) ----
    // A cooked .mat keeps Unity's serialized Material fields (m_SavedProperties, m_ValidKeywords, stringTagMap …), so it is
    // bridged into an AssetStudio Material and built by GetMaterialFrom (Main.WorldLayers.cs): every Rust shader rule of
    // the bundle path — detail layer paint (loot barrels), 4-way / detail blend layers (LayerBlend.cs), biome tint and tint
    // masks (MaterialExtras.cs, MatFidelity.cs), foliage tint, glass, glow, terrain layer, emission, blend modes — applies
    // to Ferrite content too. Texture references become synthetic path ids (FerriteSynthTexId) that GetGodotTexture,
    // GetNormalTexture, MatTex2D and SmallMip resolve to Ferrite GPU textures. The shader's declared properties come from
    // the material's RenderMaterial (its constant and texture names), standing in for ShaderInfo.
    // Parsing is pure (worker-safe: the warm pass fills _ferriteMatRaw); GetMaterialFrom runs on the main thread.

    unsafe StandardMaterial3D GetFerriteMaterial(AssetGuid guid)
    {
        if (guid.IsEmpty) return null;
        string key = guid.ToString();
        if (_ferriteMaterials.TryGetValue(key, out var cached)) return cached;
        long t0 = System.Environment.TickCount64;
        var um = GetFerriteMatRaw(guid);
        StandardMaterial3D mat = null;
        if (um != null)
        {
            try { mat = GetMaterialFrom(um); }
            catch (System.Exception ex) { GD.PrintErr($"[ferrite] material '{um.m_Name}' ({guid}): {ex.Message}"); }
        }
        _ferriteMaterials[key] = mat;   // cache null too: never retry a miss
        _fMsMat += System.Environment.TickCount64 - t0;
        _fMissMat++;
        return mat;
    }

    unsafe ASMMat GetFerriteMatRaw(AssetGuid guid)
    {
        string key = guid.ToString();
        if (_ferriteMatRaw.TryGetValue(key, out var cached)) return cached;
        using var blob = FerriteReadRefUncached(guid, 0L);   // parsed then released: only the parameters are kept
        if (blob == null) return null;
        if (!CookedAsset.TryOpen(blob.Pointer, blob.Length, out CookedAsset ca)) return null;
        for (int o = 0; o < ca.ObjectCount; o++)
        {
            if (ca.Object(o).ClassId != 21) continue;   // Unity Material
            var um = ParseFerriteUnityMat(ca, o, guid);
            _ferriteMatRaw.TryAdd(key, um);
            return um;
        }
        return null;
    }

    unsafe void ApplyFerriteMaterials(MeshInstance3D mi, CookedAsset ca, int rendererObj)
    {
        var am = mi.Mesh as ArrayMesh;
        int surf = am?.GetSurfaceCount() ?? 0;
        if (rendererObj < 0 || surf == 0) { mi.MaterialOverride = debugMat; return; }
        var rf = ca.FieldsOf(rendererObj);
        if (!rf.TryGet("m_Materials"u8, out var mv) || !mv.TryGetBlock(out var list) || list.Count == 0)
        { mi.MaterialOverride = debugMat; return; }
        for (int i = 0; i < surf; i++)
        {
            if (i >= list.Count) { mi.SetSurfaceOverrideMaterial(i, NoDrawMat); continue; }
            var mp = list[i];
            StandardMaterial3D gm = null;
            if (FerriteTryRef(mp, out var guid, out _)) gm = GetFerriteMaterial(guid);
            mi.SetSurfaceOverrideMaterial(i, BiomeMaterial(gm) ?? debugMat);   // per-biome copy of _BIOMELAYER_ON / foliage-tinted materials (MaterialExtras.cs)
        }
    }

    // ---- the bridge: synthetic ids, Material objects, Texture2D stand-ins, declared properties ----

    // Synthetic path ids of Ferrite textures inside bridged materials: one id per texture guid, far below any real
    // Unity path id range in use (negative, 2^52 down). Materials get their own range (unique matCache keys).
    const long FSynthTexBase = -(1L << 52), FSynthMatBase = -(1L << 56);
    static readonly object _fSynthLock = new();
    static readonly System.Collections.Generic.Dictionary<long, AssetGuid> _fSynthTexGuid = new();
    static readonly System.Collections.Generic.Dictionary<AssetGuid, long> _fSynthTexIds = new();
    static readonly System.Collections.Generic.Dictionary<AssetGuid, long> _fSynthMatIds = new();
    static long _fSynthTexNext = FSynthTexBase, _fSynthMatNext = FSynthMatBase;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<long, AssetStudio.Texture2D> _fSynthT2d = new();
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ASMMat, AssetStudio.ShaderInfo> _fShaderInfo = new();
    static Main _fMain;   // the editor instance owning the store (static helpers called from static Unity-path code)

    static long FerriteSynthTexId(AssetGuid g)
    {
        lock (_fSynthLock)
        {
            if (_fSynthTexIds.TryGetValue(g, out long id)) return id;
            id = --_fSynthTexNext;
            _fSynthTexIds[g] = id; _fSynthTexGuid[id] = g;
            return id;
        }
    }

    static long FerriteSynthMatId(AssetGuid g)
    {
        lock (_fSynthLock)
        {
            if (_fSynthMatIds.TryGetValue(g, out long id)) return id;
            return _fSynthMatIds[g] = --_fSynthMatNext;
        }
    }

    /// <summary>True when pathId is a bridged Ferrite texture (from a Ferrite material).</summary>
    static bool FerriteSynthTex(long pathId, out AssetGuid guid)
    {
        guid = default;
        if (pathId >= FSynthTexBase || pathId < FSynthMatBase) return false;
        lock (_fSynthLock) return _fSynthTexGuid.TryGetValue(pathId, out guid);
    }

    static AssetStudio.ShaderInfo FerriteShaderInfo(ASMMat um) => um.assetsFile == null && _fShaderInfo.TryGetValue(um, out var si) ? si : null;

    static T FerriteUninit<T>() => (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));

    // Cooked .mat Material object -> AssetStudio Material with the same saved properties (worker-safe).
    unsafe ASMMat ParseFerriteUnityMat(CookedAsset ca, int matObj, AssetGuid guid)
    {
        var fields = ca.FieldsOf(matObj);
        var um = FerriteUninit<ASMMat>();
        um.m_Name = FerriteText(ca, fields, "m_Name"u8) ?? "";
        um.m_PathID = FerriteSynthMatId(guid);
        um.type = AssetStudio.ClassIDType.Material;
        um.m_Shader = new AssetStudio.PPtr<AssetStudio.Shader>(0, 0, null);
        um.m_CustomRenderQueue = FerriteFieldInt(fields, "m_CustomRenderQueue"u8, out int rq) ? rq : -1;
        um.m_StringTagMap = new System.Collections.Generic.Dictionary<string, string>();
        um.m_ValidKeywords = System.Array.Empty<string>();
        if (fields.TryGet("m_ValidKeywords"u8, out var kwV) && kwV.TryGetBlock(out var kwB))
        {
            var kws = new System.Collections.Generic.List<string>(kwB.Count);
            for (int i = 0; i < kwB.Count; i++)
                if (kwB[i].Kind == CookedValueKind.String) kws.Add(Encoding.UTF8.GetString(kwB[i].Text));
            um.m_ValidKeywords = kws.ToArray();
        }
        else if (fields.TryGet("m_ShaderKeywords"u8, out var skV) && skV.Kind == CookedValueKind.String)   // older serialized form: one space-separated string
            um.m_ValidKeywords = Encoding.UTF8.GetString(skV.Text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if ((fields.TryGet("stringTagMap"u8, out var tmV) || fields.TryGet("m_StringTagMap"u8, out tmV)) && tmV.TryGetBlock(out var tmB) && tmB.IsMap)
            for (int i = 0; i < tmB.Count; i++)
                if (tmB[i].Kind == CookedValueKind.String) um.m_StringTagMap[Encoding.UTF8.GetString(tmB.KeyAt(i))] = Encoding.UTF8.GetString(tmB[i].Text);

        var sheet = FerriteUninit<AssetStudio.UnityPropertySheet>();
        um.m_SavedProperties = sheet;
        var texs = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, AssetStudio.UnityTexEnv>>();
        var floats = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, float>>();
        var ints = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, int>>();
        var cols = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, AssetStudio.Color>>();
        if (fields.TryGet("m_SavedProperties"u8, out var sv) && sv.TryGetBlock(out var sp))
        {
            if (sp.TryGet("m_TexEnvs"u8, out var texsV) && texsV.TryGetBlock(out var texEnvs))
                for (int i = 0; i < texEnvs.Count; i++)
                {
                    if (!texEnvs[i].TryGetBlock(out var em) || em.Count == 0 || !em[0].TryGetBlock(out var envMap)) continue;
                    long pid = 0;
                    if (envMap.TryGet("m_Texture"u8, out var tv) && tv.Kind == CookedValueKind.Ref
                        && tv.TryGetReference(out _, out var texGuid, out _) && !texGuid.IsEmpty)
                        pid = FerriteSynthTexId(texGuid);
                    Vector2 scale = Vector2.One, offset = Vector2.Zero;
                    if (envMap.TryGet("m_Scale"u8, out var scv)) FerriteVec2(scv, out scale);
                    if (envMap.TryGet("m_Offset"u8, out var ovv)) FerriteVec2(ovv, out offset);
                    var env = FerriteUninit<AssetStudio.UnityTexEnv>();
                    env.m_Texture = new AssetStudio.PPtr<AssetStudio.Texture>(0, pid, null);
                    env.m_Scale = new AssetStudio.Vector2(scale.X, scale.Y);
                    env.m_Offset = new AssetStudio.Vector2(offset.X, offset.Y);
                    texs.Add(new(Encoding.UTF8.GetString(em.KeyAt(0)), env));
                }
            if (sp.TryGet("m_Floats"u8, out var floatsV) && floatsV.TryGetBlock(out var fl))
                for (int i = 0; i < fl.Count; i++)
                    if (fl[i].TryGetBlock(out var em) && em.Count > 0 && FerriteSingle(em[0], out float f))
                        floats.Add(new(Encoding.UTF8.GetString(em.KeyAt(0)), f));
            if (sp.TryGet("m_Ints"u8, out var intsV) && intsV.TryGetBlock(out var il))
                for (int i = 0; i < il.Count; i++)
                    if (il[i].TryGetBlock(out var em) && em.Count > 0 && FerriteInt(em[0], out int iv))
                        ints.Add(new(Encoding.UTF8.GetString(em.KeyAt(0)), iv));
            if (sp.TryGet("m_Colors"u8, out var colsV) && colsV.TryGetBlock(out var cl))
                for (int i = 0; i < cl.Count; i++)
                    if (cl[i].TryGetBlock(out var em) && em.Count > 0 && FerriteVec4(em[0], out float r, out float g, out float b, out float a))
                        cols.Add(new(Encoding.UTF8.GetString(em.KeyAt(0)), new AssetStudio.Color(r, g, b, a)));
        }
        var si = FerriteDeclaredProps(guid, out var bound);
        // only the slots the shader declares, each with the texture the RenderMaterial binds (what Ferrite's renderer samples):
        // a cooked .mat keeps every slot the editor ever saved, and stale ones outranked the real ones (swamp trees)
        if (si != null && si.Props.Count > 0) texs.RemoveAll(t => !si.Props.Contains(t.Key));
        if (bound != null)
            foreach (var t in texs)
                if (bound.TryGetValue(t.Key, out var bg)) t.Value.m_Texture = new AssetStudio.PPtr<AssetStudio.Texture>(0, bg.IsEmpty ? 0 : FerriteSynthTexId(bg), null);
        // _MainTex is the legacy copy of _BaseColorMap; where they differ the copy is stale and so are the other legacy slots
        long Pid(string k) { foreach (var t in texs) if (t.Key == k) return t.Value.m_Texture.m_PathID; return 0; }
        void SetPid(string k, long pid) { foreach (var t in texs) if (t.Key == k) t.Value.m_Texture = new AssetStudio.PPtr<AssetStudio.Texture>(0, pid, null); }
        long pBase = Pid("_BaseColorMap"), pMain = Pid("_MainTex");
        if (pBase != 0 && pMain != 0 && pMain != pBase)
        {
            SetPid("_MainTex", pBase);
            if (Pid("_NormalMap") is long pn && pn != 0) SetPid("_BumpMap", pn);
            SetPid("_OcclusionMap", 0); SetPid("_MetallicGlossMap", 0);
        }
        sheet.m_TexEnvs = texs.ToArray();
        sheet.m_Floats = floats.ToArray();
        sheet.m_Ints = ints.ToArray();
        sheet.m_Colors = cols.ToArray();
        if (si != null) _fShaderInfo.AddOrUpdate(um, si);
        return um;
    }

    // The shader's declared properties, from the material's RenderMaterial: it carries one constant per declared
    // number / colour / vector property and one texture per declared texture property (unassigned ones included).
    // bound: the texture it binds per slot (empty guid = none), null without a RenderMaterial.
    unsafe AssetStudio.ShaderInfo FerriteDeclaredProps(AssetGuid guid, out Dictionary<string, AssetGuid> bound)
    {
        bound = null;
        if (!_ferrite.TryFindById(RenderMaterialFormat.Id(new AssetId(guid, 0L)), out var rp, out int re)) return null;
        byte[] rb = _ferrite.ReadBlob(rp, re);
        if (rb == null) return null;
        using var pin = _ferrite.Pin(rb);
        if (!CookedRenderMaterial.TryOpen(pin.Pointer, pin.Length, out CookedRenderMaterial rm)) return null;
        if (rm.Constants.Length + rm.Textures.Length == 0) return null;
        var si = new AssetStudio.ShaderInfo { Name = Encoding.UTF8.GetString(rm.String(rm.Header.ShaderPath)) };
        foreach (var c in rm.Constants) si.Props.Add(Encoding.UTF8.GetString(rm.String(c.Name)));
        bound = new Dictionary<string, AssetGuid>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in rm.Textures) { string tn = Encoding.UTF8.GetString(rm.String(t.Name)); si.Props.Add(tn); bound[tn] = t.Texture.Guid; }
        return si;
    }

    // MatTex2D for a bridged texture: an AssetStudio Texture2D carrying the Ferrite texture's size / format / colour
    // space (the Unity-path helpers read those; their pixels come from SmallMip -> FerriteSmallImage).
    static unsafe AssetStudio.Texture2D FerriteSynthT2d(long pathId)
    {
        if (_fSynthT2d.TryGetValue(pathId, out var t)) return t;
        var m = _fMain;
        if (m?._ferrite == null || !FerriteSynthTex(pathId, out var g)) return null;
        if (!m._ferrite.TryFindById(new AssetId(g, 0L), out var pack, out int entry) && !m._ferrite.TryFindByGuidOnly(g, out pack, out entry)) return null;
        if (m._ferrite.KindOf(pack, entry) != CookedKind.GpuTexture) return null;
        byte[] blob = m._ferrite.ReadBlob(pack, entry);
        if (blob == null) return null;
        using var pin = m._ferrite.Pin(blob);
        if (!CookedGpuTexture.TryOpen(pin.Pointer, pin.Length, out CookedGpuTexture gt)) return null;
        t = FerriteUninit<AssetStudio.Texture2D>();
        t.m_PathID = pathId;
        t.type = AssetStudio.ClassIDType.Texture2D;
        t.m_Name = m._ferrite.PathOf(pack, entry);
        t.m_Width = gt.Width; t.m_Height = gt.Height; t.m_MipCount = gt.MipCount; t.m_MipMap = gt.MipCount > 1;
        t.m_ColorSpace = gt.Srgb ? 1 : 0;
        bool alpha = gt.Header.SwizzleA != GpuSwizzle.One;
        t.m_TextureFormat = (AssetStudio.TextureFormat)(gt.Format switch
        {
            GpuPixelFormat.Bc1Rgb => 10,                // DXT1
            GpuPixelFormat.Bc3 => alpha ? 12 : 10,     // DXT5
            GpuPixelFormat.Bc4 => 26,                  // BC4
            GpuPixelFormat.Bc5 => 27,                  // BC5
            GpuPixelFormat.Bc7 => alpha ? 25 : 3,      // BC7 (no alpha: report RGB24 so alpha means are not read)
            _ => alpha ? 4 : 3,                        // RGBA32 / RGB24
        });
        _fSynthT2d[pathId] = t;
        return t;
    }

    // SmallMip for a bridged texture: a CPU-decoded RGBA8 picture (swizzles applied, like the GPU colour path),
    // largest side <= size. Unity row order (bottom-up), as the bundle path reads it.
    static unsafe Image FerriteSmallImage(AssetGuid g, int size)
    {
        var m = _fMain;
        if (m?._ferrite == null) return null;
        if (!m._ferrite.TryFindById(new AssetId(g, 0L), out var pack, out int entry) && !m._ferrite.TryFindByGuidOnly(g, out pack, out entry)) return null;
        byte[] blob = m._ferrite.ReadBlob(pack, entry);
        if (blob == null) return null;
        using var pin = m._ferrite.Pin(blob);
        var raw = ConvertFerriteTexture(pin, FTexColor, System.Math.Max(4, size));
        if (raw == null) return null;
        var img = Image.CreateFromData(raw.W, raw.H, raw.Mips, raw.Fmt, raw.Data);
        if (img == null) return null;
        if (img.IsCompressed()) img.Decompress();
        img.ClearMipmaps();
        if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
        if (img.GetWidth() > size) img.Resize(size, System.Math.Max(1, img.GetHeight() * size / img.GetWidth()));
        return img;
    }

    // ---- textures (FGTX -> RGBA8 / normal unpack; mirrors GetGodotTexture/GetNormalTexture) ----
    // The scalar BC decode costs ~100ms per 1k-2k texture — on a big map that dominated load time (310s of a
    // 362s build). Like the Unity path's normal maps (DrainNormalDecodes), the decode runs on worker threads:
    // a flat placeholder ImageTexture is bound now, the finished image is swapped in on the main thread
    // (SetImage keeps the texture object the materials hold), drained per frame and during map-load slices.

    System.Threading.SemaphoreSlim _ferriteTexSem;   // lazily created decode-worker bound (half the cores: the main thread keeps walking the graph)
    System.Threading.SemaphoreSlim FerriteTexSem =>
        _ferriteTexSem ??= new System.Threading.SemaphoreSlim(System.Math.Max(2, System.Environment.ProcessorCount / 2), System.Math.Max(2, System.Environment.ProcessorCount / 2));

    // Shared placeholder images: every texture binds one of these until its decode lands (CreateFromImage
    // copies, so the sources can be shared); the drain then SetImage's the real one per texture.
    Image _ferriteTexFlatAlbedo, _ferriteTexFlatNormal;

    Image FerriteTexPlaceholder(bool normal)
    {
        // 2x2 flat: neutral grey albedo, flat normal (128,128,255) like _flatNormal (Main.WorldLayers.cs).
        // 2x2 Rgba8 = 16 bytes — CreateFromData returns null on a short array, so keep the sizes matched.
        if (normal)
        {
            _ferriteTexFlatNormal ??= Image.CreateFromData(2, 2, false, Image.Format.Rgba8,
                new byte[] { 128, 128, 255, 255, 128, 128, 255, 255, 128, 128, 255, 255, 128, 128, 255, 255 });
            return _ferriteTexFlatNormal;
        }
        _ferriteTexFlatAlbedo ??= Image.CreateFromData(2, 2, false, Image.Format.Rgba8,
            new byte[] { 127, 127, 127, 255, 127, 127, 127, 255, 127, 127, 127, 255, 127, 127, 127, 255 });
        return _ferriteTexFlatAlbedo;
    }

    // Terrain layer normal map (splat shader "nrm{j}"): FGTX -> the SbNormalFromImage rule
    // (x = R*A, y = G) into RG8, top mip under the normal cap, mipmaps generated.
    Godot.Texture2D[] BuildFerriteNormalTextures(string[] names)
    {
        var raw = FerriteDecodeLayersParallel(names, names.Length, MaxNormalTexSize);
        var rgs = new (byte[] data, bool mips)[names.Length];
        System.Threading.Tasks.Parallel.For(0, names.Length, j =>
        {
            var (rgba, w, h) = raw[j];
            if (rgba == null || w < 4 || h < 4) return;
            var rg = new byte[w * h * 2];
            for (int i = 0; i < w * h; i++)
            {
                rg[i * 2] = (byte)((rgba[i * 4] * rgba[i * 4 + 3] + 127) / 255);   // x = R*A
                rg[i * 2 + 1] = rgba[i * 4 + 1];                                    // y = G
            }
            bool po2 = w == h && IsPo2(w);
            rgs[j] = (po2 ? MipChain(rg, w, 2) : rg, po2);
        });
        var res = new Godot.Texture2D[names.Length];
        for (int j = 0; j < names.Length; j++)
        {
            if (rgs[j].data == null) continue;
            var img = Image.CreateFromData(raw[j].w, raw[j].h, rgs[j].mips, Image.Format.Rg8, rgs[j].data);
            if (img == null) continue;
            if (!rgs[j].mips) img.GenerateMipmaps();
            res[j] = ImageTexture.CreateFromImage(img);
        }
        return res;
    }

    // Texture usage decides the conversion: colour (albedo / emission: swizzles applied), normal (Godot RG
    // normal map: BC5 as-is, others unpacked x = R*A, y = G) and data (metallic / occlusion masks: sampled
    // through RED, so single-channel BC4 uploads as RGTC-R untouched).
    const int FTexColor = 0, FTexNormal = 1, FTexData = 2;

    unsafe Godot.Texture2D GetFerriteTexture(AssetGuid guid, bool normal) => GetFerriteTexture(guid, normal ? FTexNormal : FTexColor);

    unsafe Godot.Texture2D GetFerriteTexture(AssetGuid guid, int usage)
    {
        if (guid.IsEmpty) return null;
        if (usage == FTexNormal && !_gfx.NormalMaps) return null;   // GraphicsSettings.cs (GetNormalTexture parity)
        string key = guid.ToString() + (usage == FTexNormal ? "|n" : usage == FTexData ? "|d" : "");
        if (_ferriteTextures.TryGetValue(key, out var cached)) return cached;
        if (FWeakTake<Godot.Texture2D>(_fWeakTex, key) is { } alive) return _ferriteTextures[key] = alive;   // FerriteMem.cs
        long t0 = System.Environment.TickCount64;
        // a decoded raw landed already: build the texture synchronously — no placeholder
        if (_ferriteTexRaw.TryRemove(key, out var raw))
        {
            var tex = BuildFerriteTextureRaw(raw);
            _ferriteTextures[key] = tex;
            _fMsTex += System.Environment.TickCount64 - t0;
            _fMissTex++;
            return tex;
        }
        if (!_ferrite.TryFindById(new AssetId(guid, 0L), out var pack, out int entry) && !_ferrite.TryFindByGuidOnly(guid, out pack, out entry))
        { _ferriteTextures[key] = null; _fMissTex++; return null; }   // no texture at all: material keeps its colour
        // placeholder bound immediately; the worker reads + converts the blob, the drain swaps the image in
        var ph = ImageTexture.CreateFromImage(FerriteTexPlaceholder(usage == FTexNormal));
        _ferriteTextures[key] = ph;
        _fMsTex += System.Environment.TickCount64 - t0;
        _fMissTex++;
        int cap = usage == FTexNormal ? System.Math.Min(GfxMaxTex, System.Math.Max(MaxNormalTexSize, 64)) : GfxMaxTex;
        ScheduleFerriteTexDecode(guid, pack, entry, usage, cap, ph, key);
        return ph;
    }

    static Godot.Texture2D BuildFerriteTextureRaw(FerriteTexRaw raw)
    {
        var img = BuildFerriteImage(raw);
        return img == null ? null : ImageTexture.CreateFromImage(img);
    }

    // Converted texture -> Image. Block-compressed data goes to the GPU as-is (BC1/BC3/BC4/BC5/BC7 with the
    // cooked mip chain, like the Unity path's DDS textures); decoded RGBA8/RG8 gets a generated mip chain or
    // it aliases at distance.
    static Image BuildFerriteImage(FerriteTexRaw raw)
    {
        if (raw == null || raw.W <= 0 || raw.H <= 0 || raw.Data == null) return null;
        var img = Image.CreateFromData(raw.W, raw.H, raw.Mips, raw.Fmt, raw.Data);
        if (img == null) return null;
        // D3D12 / Vulkan refuse a block-compressed texture whose size is not a multiple of the 4x4 block
        // (a few UI / decal textures cook at odd sizes): decompress those, as Godot's own importer would.
        if (img.IsCompressed() && ((raw.W & 3) != 0 || (raw.H & 3) != 0)) { img.Decompress(); img.ClearMipmaps(); }
        if (!img.IsCompressed() && !img.HasMipmaps()) img.GenerateMipmaps();
        return img;
    }

    void ScheduleFerriteTexDecode(AssetGuid guid, ContentPack pack, int entry, int usage, int cap, ImageTexture ph, string key)
    {
        var sem = FerriteTexSem;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await sem.WaitAsync().ConfigureAwait(false);
            try
            {
                byte[] blob = _ferrite?.ReadBlob(pack, entry);
                if (blob == null) return;
                using var pin = _ferrite.Pin(blob);   // released as soon as the converted bytes are copied out
                var raw = ConvertFerriteTexture(pin, usage, cap);
                if (raw != null) { _ferriteTexRaw[key] = raw; _ferriteTexDoneQ.Enqueue((ph, key, raw)); }
                else FerriteTexMiss(guid, pin, usage);   // the placeholder stays: say why, once
            }
            catch (System.Exception ex) { GD.PrintErr($"[ferrite] texture decode failed {guid}: {ex.Message}"); }
            finally { sem.Release(); }
        });
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<AssetGuid, byte> _fTexMissLogged = new();
    static unsafe void FerriteTexMiss(AssetGuid guid, PinnedBlob pin, int usage)
    {
        if (!_fTexMissLogged.TryAdd(guid, 0)) return;
        string why = "unreadable";
        if (CookedGpuTexture.TryOpen(pin.Pointer, pin.Length, out CookedGpuTexture t))
            why = $"{t.Header.Format} {t.Width}x{t.Height} mips {t.MipCount} cube {t.IsCube} volume {t.IsVolume} array {t.IsArray}";
        GD.PrintErr($"[ferrite] texture {guid} not converted ({why}, usage {usage}): its placeholder stays");
    }

    static Image.Format? FerriteGodotFormat(GpuPixelFormat f) => f switch
    {
        GpuPixelFormat.Bc1Rgb => Image.Format.Dxt1,
        GpuPixelFormat.Bc3 => Image.Format.Dxt5,
        GpuPixelFormat.Bc4 => Image.Format.RgtcR,
        GpuPixelFormat.Bc5 => Image.Format.RgtcRg,
        GpuPixelFormat.Bc7 => Image.Format.BptcRgba,
        GpuPixelFormat.Rgba8 => Image.Format.Rgba8,
        _ => null,
    };

    // Bytes of one mip level as Godot lays it out (Image::_get_dst_image_size): block formats round up to whole 4x4 blocks.
    static long FerriteGodotLevelBytes(int w, int h, GpuPixelFormat f)
    {
        if (f == GpuPixelFormat.Rgba8) return (long)w * h * 4;
        long bw = (w + 3) / 4, bh = (h + 3) / 4;
        return bw * bh * GpuTextureFormat.UnitBytes(f);
    }

    // FGTX -> converted bytes (worker thread). The top mip at or under the size cap is the base level; its
    // cooked mip chain is reused when it matches Godot's layout (down to 1x1, one block per tiny level).
    // Swizzled colour textures (single-channel BC4 greys / alpha masks, Rgba8 with a swizzle) are decoded and
    // swizzled on the CPU — the GPU path would read them as red-only.
    static unsafe FerriteTexRaw ConvertFerriteTexture(PinnedBlob blob, int usage, int cap)
    {
        if (!CookedGpuTexture.TryOpen(blob.Pointer, blob.Length, out CookedGpuTexture t) || t.MipCount <= 0) return null;
        if (t.IsCube || t.IsVolume) return null;
        var h = t.Header;
        var fmt = h.Format;
        var gfmt = FerriteGodotFormat(fmt);
        if (gfmt == null) return null;
        cap = System.Math.Clamp(cap, 4, 8192);
        int lvl = t.MipCount - 1;   // smallest as a last resort
        for (int i = 0; i < t.MipCount; i++)
            if (t.Mips[i].Width <= cap && t.Mips[i].Height <= cap) { lvl = i; break; }
        var mip = t.Mips[lvl];
        int w = mip.Width, hh = mip.Height;
        if (w <= 0 || hh <= 0) return null;

        bool identity = h.SwizzleR == GpuSwizzle.Identity && h.SwizzleG == GpuSwizzle.Identity && h.SwizzleB == GpuSwizzle.Identity;
        bool alphaOk = h.SwizzleA == GpuSwizzle.Identity || h.SwizzleA == GpuSwizzle.One;   // forced-opaque alpha: BC7/BC3 alpha is 255 there anyway
        bool direct = usage switch
        {
            FTexNormal => fmt == GpuPixelFormat.Bc5,                       // RG normal: exactly Godot's normal-map input
            FTexData => fmt != GpuPixelFormat.Rgba8 || (identity && alphaOk),   // red channel is all a data slot samples (BC4 RRR1: R is the value)
            _ => fmt != GpuPixelFormat.Bc4 && fmt != GpuPixelFormat.Bc5 && identity && alphaOk,
        };
        if (direct)
        {
            // concatenate the cooked levels from lvl while they match Godot's chain; else the base level alone
            var sizes = new List<long>();
            int gw = w, gh = hh;
            while (true)   // Godot's chain runs to 1x1 for block formats too (each tiny level is one block)
            {
                sizes.Add(FerriteGodotLevelBytes(gw, gh, fmt));
                if (gw <= 1 && gh <= 1) break;
                gw = System.Math.Max(1, gw >> 1); gh = System.Math.Max(1, gh >> 1);
            }
            bool chain = sizes.Count > 1 && lvl + sizes.Count <= t.MipCount;
            if (chain)
                for (int k = 0; k < sizes.Count; k++)
                    if (t.Mips[lvl + k].Size != sizes[k]) { chain = false; break; }
            long total = 0;
            int levels = chain ? sizes.Count : 1;
            for (int k = 0; k < levels; k++) total += sizes[k];
            if (!chain && t.Mips[lvl].Size != sizes[0]) return null;
            var data = new byte[total];
            long o = 0;
            for (int k = 0; k < levels; k++)
            {
                var src = t.IsArray ? t.Layer(lvl + k, 0) : t.Level(lvl + k);
                if (src.Length < sizes[k]) return null;
                src.Slice(0, (int)sizes[k]).CopyTo(new Span<byte>(data, (int)o, (int)sizes[k]));
                o += sizes[k];
            }
            return new FerriteTexRaw { W = w, H = hh, Data = data, Fmt = gfmt.Value, Mips = chain };
        }

        // a one-channel map spread by a swizzle: its blocks rewritten as BC7, an eighth of RGBA8's size (Bc4ToBc7.cs)
        if (usage == FTexColor && fmt == GpuPixelFormat.Bc4 && !t.IsArray && (w & 3) == 0 && (hh & 3) == 0
            && Bc4ToBc7.Plan(h.SwizzleR, h.SwizzleG, h.SwizzleB, h.SwizzleA, out bool rgbV, out byte rgbC, out bool alV))
        {
            var lens = new List<int>(); int gw = w, gh = hh;
            while (true) { lens.Add((gw + 3) / 4 * ((gh + 3) / 4)); if (gw <= 1 && gh <= 1) break; gw = System.Math.Max(1, gw >> 1); gh = System.Math.Max(1, gh >> 1); }
            bool all = lvl + lens.Count <= t.MipCount;
            for (int k = 0; all && k < lens.Count; k++) if (t.Mips[lvl + k].Size != lens[k] * 8) all = false;
            if (all)
            {
                long tot = 0; foreach (int l in lens) tot += l * 16L;
                var o7 = new byte[tot]; int at = 0;
                for (int k = 0; k < lens.Count; k++) { Bc4ToBc7.Level(t.Level(lvl + k), new Span<byte>(o7, at, lens[k] * 16), rgbV, rgbC, alV); at += lens[k] * 16; }
                return new FerriteTexRaw { W = w, H = hh, Data = o7, Fmt = Image.Format.BptcRgba, Mips = true };
            }
        }

        // CPU path: decode the base level to RGBA8, swizzle, then RG8 for normals
        ReadOnlySpan<byte> lv = t.IsArray ? t.Layer(lvl, 0) : t.Level(lvl);
        byte[] rgba = GpuTexturePixels.Decode(lv, w, hh, fmt);
        if (rgba == null) return null;
        if (!identity || !alphaOk || fmt == GpuPixelFormat.Bc4) FerriteSwizzle(rgba, fmt, h.SwizzleR, h.SwizzleG, h.SwizzleB, h.SwizzleA);
        if (usage == FTexNormal)
        {
            var rg = new byte[w * hh * 2];
            for (int i = 0; i < w * hh; i++)
            {
                rg[i * 2] = (byte)((rgba[i * 4] * rgba[i * 4 + 3] + 127) / 255);   // UnpackNormalmapRGorAG: x = R*A
                rg[i * 2 + 1] = rgba[i * 4 + 1];                                    // y = G
            }
            return new FerriteTexRaw { W = w, H = hh, Data = rg, Fmt = Image.Format.Rg8 };
        }
        return new FerriteTexRaw { W = w, H = hh, Data = rgba, Fmt = Image.Format.Rgba8 };
    }

    // Apply the texture's sampler swizzle to decoded RGBA8 (Identity keeps the channel). Decoded BC4 holds its
    // value in R; an Identity swizzle on BC4 still means "R only" (G/B 0, A 1), like the GPU's view.
    static void FerriteSwizzle(byte[] px, GpuPixelFormat fmt, GpuSwizzle sr, GpuSwizzle sg, GpuSwizzle sb, GpuSwizzle sa)
    {
        bool bc4 = fmt == GpuPixelFormat.Bc4;
        static byte Pick(GpuSwizzle s, byte r, byte g, byte b, byte a, byte self) => s switch
        {
            GpuSwizzle.Zero => 0,
            GpuSwizzle.One => 255,
            GpuSwizzle.R => r,
            GpuSwizzle.G => g,
            GpuSwizzle.B => b,
            GpuSwizzle.A => a,
            _ => self,
        };
        for (int i = 0; i + 3 < px.Length; i += 4)
        {
            byte r = px[i], g = bc4 ? (byte)0 : px[i + 1], b = bc4 ? (byte)0 : px[i + 2], a = bc4 ? (byte)255 : px[i + 3];
            px[i] = Pick(sr, r, g, b, a, r);
            px[i + 1] = Pick(sg, r, g, b, a, g);
            px[i + 2] = Pick(sb, r, g, b, a, b);
            px[i + 3] = Pick(sa, r, g, b, a, a);
        }
    }

    // Main-thread swap-in (call per frame + during map-load slices). Time-budgeted so the UI keeps moving.
    static readonly System.Collections.Concurrent.ConcurrentQueue<(ImageTexture tex, string key, FerriteTexRaw raw)> _ferriteTexDoneQ = new();

    void DrainFerriteTexDecodes(int budgetMs = 4, int max = 512)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int n = 0;
        while (n < max && _ferriteTexDoneQ.TryDequeue(out var r))
        {
            n++;
            if (GodotObject.IsInstanceValid(r.tex))
            {
                try
                {
                    var img = BuildFerriteImage(r.raw);
                    if (img != null && _vramTexCap < 8192) img = VramFitImage(img, GfxMaxTex);   // FerriteTexPlan: the video memory limit
                    if (img != null) r.tex.SetImage(img);
                }
                catch (System.Exception ex) { GD.PrintErr($"[ferrite] texture swap failed: {ex.Message}"); }
            }
            _ferriteTexRaw.TryRemove(r.key, out _);   // the texture (or its placeholder) holds the data now
            if (sw.ElapsedMilliseconds > budgetMs) break;
        }
        // a big burst (map load) finished: log where memory settled once the textures are in
        _ferriteTexSwapped += n;
        if (n > 0 && _ferriteTexDoneQ.IsEmpty && _ferriteTexSwapped >= 200) { _ferriteTexSwapped = 0; GD.Print(FerriteMemReport() + " (textures in)"); }
    }
    int _ferriteTexSwapped;

    // End of a map load: the decodes are done by then but thousands of textures can still wait for their main-thread
    // swap. At 8 ms a frame (and load-time frame rates) that took ~20 s, with prefabs grey meanwhile (jungle vine trees
    // on NZ5K); the swaps themselves are ~2 s, so they are finished here, before the map is handed over.
    void FerriteTexFinishLoad()
    {
        if (FerriteReady) FerriteLoadSettled();   // FerriteMem.cs
        if (_ferriteTexDoneQ.IsEmpty) return;
        FerriteTexPlan();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int before = _ferriteTexDoneQ.Count;
        while (!_ferriteTexDoneQ.IsEmpty && sw.ElapsedMilliseconds < 6000) DrainFerriteTexDecodes(100, 4096);
        GD.Print($"[ferrite] {before - _ferriteTexDoneQ.Count} decoded textures swapped in at load end ({sw.ElapsedMilliseconds} ms, {_ferriteTexDoneQ.Count} left)");
    }

    /// <summary>Wait until every scheduled ferrite texture decode has been swapped in (dev/headless use).</summary>
    void DrainFerriteTexDecodesAll()
    {
        for (int i = 0; i < 20000 && !_ferriteTexDoneQ.IsEmpty; i++) DrainFerriteTexDecodes(50, 4096);
    }

    /// <summary>Per-frame tick (Main.PlayMode._Process): swap in decoded ferrite textures, time-budgeted.
    /// Runs even while a worker holds the map (grid test, map loads) — Main.PlayMode._Process calls it before
    /// the _busyExclusive gate.</summary>
    void FerriteTexDrainTick() => DrainFerriteTexDecodes(_ferriteTexDoneQ.Count > 64 ? 24 : 8);   // a backlog (new prefabs, a camera move) clears faster

    // ---- cooked-value helpers (Unity-shaped fields; numbers may be numeric forms OR text) ----

    static unsafe string FerriteText(CookedAsset ca, CookedBlock block, ReadOnlySpan<byte> key)
    {
        if (!block.TryGet(key, out var v) || v.Kind != CookedValueKind.String) return null;
        int si = v.StringIndex;
        return si >= 0 ? Encoding.UTF8.GetString(ca.String(si).ToArray()) : null;
    }

    static bool FerriteSingle(CookedValueRef v, out float f)
    {
        f = 0f;
        if (CookedNumbers.IsNumber(v.Form)) { f = CookedNumbers.Single(in v.Record); return true; }
        if (v.Kind == CookedValueKind.String)
        {
            var t = v.Text;
            if (t.IsEmpty) return false;
            return float.TryParse(Encoding.UTF8.GetString(t.ToArray()), NumberStyles.Float, CultureInfo.InvariantCulture, out f);
        }
        return false;
    }

    static bool FerriteInt(CookedValueRef v, out int i)
    {
        i = 0;
        if (v.Form == CookedValueForm.Int32) { i = v.Record.B; return true; }
        if (v.Form == CookedValueForm.UInt32) { i = (int)(uint)v.Record.B; return true; }
        if (v.Kind == CookedValueKind.String)
        {
            var t = v.Text;
            if (t.IsEmpty) return false;
            return int.TryParse(Encoding.UTF8.GetString(t.ToArray()), NumberStyles.Integer, CultureInfo.InvariantCulture, out i);
        }
        return false;
    }

    static bool FerriteFieldBool(CookedAsset ca, CookedBlock block, ReadOnlySpan<byte> key, bool whenMissing)
    {
        if (!block.TryGet(key, out var v)) return whenMissing;
        if (FerriteInt(v, out int i)) return i != 0;
        if (v.Kind == CookedValueKind.String)
        {
            var t = v.Text;
            if (!t.IsEmpty) return Encoding.UTF8.GetString(t.ToArray()) == "true";
        }
        return whenMissing;
    }

    static bool FerriteFieldInt(CookedBlock block, ReadOnlySpan<byte> key, out int value)
    {
        value = 0;
        return block.TryGet(key, out var v) && FerriteInt(v, out value);
    }

    static bool FerriteTryRef(CookedValueRef v, out AssetGuid guid, out long fileId)
    {
        guid = default; fileId = 0;
        if (v.Kind != CookedValueKind.Ref && v.Kind != CookedValueKind.LocalRef) return false;
        if (!v.TryGetReference(out fileId, out guid, out _)) return false;
        return !guid.IsEmpty;
    }

    // Vector-ish read: Form VectorN/Color -> block of numbers; Map -> x/y/z/w (or r/g/b/a) keys.
    static bool FerriteVec(CookedValueRef v, int dim, out float x, out float y, out float z, out float w)
    {
        x = y = z = w = 0f;
        if (v.Form is CookedValueForm.Vector2 or CookedValueForm.Vector3 or CookedValueForm.Vector4 or CookedValueForm.Color)
        {
            if (v.TryGetBlock(out var b) && b.Count >= dim)
            {
                x = CookedNumbers.Single(in b.ValueAt(0));
                y = b.Count >= 2 ? CookedNumbers.Single(in b.ValueAt(1)) : 0f;
                z = b.Count >= 3 ? CookedNumbers.Single(in b.ValueAt(2)) : 0f;
                w = (dim >= 4 && b.Count >= 4) ? CookedNumbers.Single(in b.ValueAt(3)) : 0f;
                return true;
            }
        }
        if (v.Kind == CookedValueKind.Map && v.TryGetBlock(out var mb))
        {
            bool got = false;
            for (int i = 0; i < mb.Count; i++)
            {
                if (!FerriteSingle(mb[i], out float cv)) continue;
                var k = mb.KeyAt(i);
                if (k.Length == 1)
                {
                    char c = (char)k[0];
                    switch (c)
                    {
                        case 'x': case 'r': x = cv; got = true; break;
                        case 'y': case 'g': y = cv; got = true; break;
                        case 'z': case 'b': z = cv; got = true; break;
                        case 'w': case 'a': w = cv; got = true; break;
                    }
                }
            }
            return got;
        }
        return false;
    }

    static bool FerriteVec2(CookedValueRef v, out Vector2 outV)
    {
        outV = Vector2.One;
        if (!FerriteVec(v, 2, out float x, out float y, out _, out _)) { outV = Vector2.Zero; return false; }
        outV = new Vector2(x, y);
        return true;
    }

    static bool FerriteVec3(CookedValueRef v, out Vector3 outV)
    {
        outV = Vector3.One;
        if (!FerriteVec(v, 3, out float x, out float y, out float z, out _)) { outV = Vector3.Zero; return false; }
        outV = new Vector3(x, y, z);
        return true;
    }

    static bool FerriteVec4(CookedValueRef v, out float x, out float y, out float z, out float w)
        => FerriteVec(v, 4, out x, out y, out z, out w);

    static bool FerriteQuat(CookedValueRef v, out Quaternion q)
    {
        q = Quaternion.Identity;
        if (!FerriteVec(v, 4, out float x, out float y, out float z, out float w)) return false;
        q = new Quaternion(x, y, z, w);
        return true;
    }
}