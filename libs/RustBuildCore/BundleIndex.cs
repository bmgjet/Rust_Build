using AssetStudio;

namespace RustBuild.Core;

/// <summary>
/// Opens bundle headers, builds assetPath -> (SerializedFile, pathID) from
/// AssetBundle.m_Container, plus a GameObject-name multimap fallback.
/// Objects instantiate on demand; nothing eager-loads.
/// </summary>
public sealed class BundleIndex
{
    public AssetsManager Manager { get; } = new();

    private readonly Dictionary<string, (SerializedFile sf, long pathID)> index = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<(SerializedFile sf, long pathID)>> goByName;

    // mesh object ref -> MeshRenderer material array taken from a scene-instance copy (which carries the
    // real material, unlike the autospawn prefab asset that ships "Default-Material"). Built lazily.
    private Dictionary<(SerializedFile, long), PPtr<Material>[]> matByMesh;
    private bool matByMeshBuilt;

    public int FileCount => Manager.assetsFileList.Count;
    public int AssetCount => index.Count;
    public IEnumerable<string> AllKeys => VirtualKeys != null ? index.Keys.Concat(VirtualKeys()) : index.Keys;

    /// <summary>Extra keys / resolution for assets outside the Unity bundles (RustBuild's Ferrite shim: ScriptableObject .assets).</summary>
    public Func<IEnumerable<string>> VirtualKeys { get; set; }
    public delegate bool VirtualResolveFn(string assetPath, out SerializedFile sf, out long pathID);
    public VirtualResolveFn VirtualResolve { get; set; }

    public void LoadBundle(string path) => LoadBundle(new FileReader(path));

    /// <summary>Bundle from any seekable stream (e.g. a file opened by another process or held in memory).</summary>
    public void LoadBundle(FileReader reader)
    {
        pathByObject = null;   // rebuilt from the grown index on the next PathOfObject
        Manager.LoadFile(reader);
        foreach (var sf in Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var info in sf.m_Objects)
            {
                if ((ClassIDType)info.classID != ClassIDType.AssetBundle) continue;
                if (sf.ObjectsDic.ContainsKey(info.m_PathID)) continue;
                if (Manager.InstantiateObject(sf, info) is not AssetBundle ab) continue;
                foreach (var kv in ab.m_Container)
                {
                    var key = Normalize(kv.Key);
                    if (!index.ContainsKey(key))
                        index.Add(key, (sf, kv.Value.asset.m_PathID));
                }
            }
        }
    }

    public void LoadBundleDirectory(string root)
    {
        foreach (var b in Directory.EnumerateFiles(root, "*.bundle", SearchOption.AllDirectories))
        {
            if (AssetsManager.IsStaleUnpackedPath(b)) continue;   // Asset Studio / older client leftovers next to a real bundle
            try { LoadBundle(b); }
            catch (Exception ex) { Console.Error.WriteLine($"skip {b}: {ex.Message}"); }
        }
    }

    public static string Normalize(string assetPath)
    {
        var p = assetPath.Trim().ToLowerInvariant();
        int slash = p.LastIndexOf('/');
        int dot = p.LastIndexOf('.');
        if (dot > slash) p = p[..dot];
        return p;
    }

    public bool TryResolve(string assetPath, out SerializedFile sf, out long pathID)
    {
        if (index.TryGetValue(Normalize(assetPath), out var hit))
        {
            sf = hit.sf; pathID = hit.pathID; return true;
        }
        if (VirtualResolve != null && VirtualResolve(assetPath, out sf, out pathID)) return true;
        sf = null; pathID = 0; return false;
    }

    /// <summary>Builds GameObject name -> refs multimap. Only each GameObject's name is read (files in parallel, each on its
    /// own stream, objects in file order through a 1 MB window); the objects stay uninstantiated until something resolves
    /// them. Instantiating all 1.5M GameObjects of the Rust client took ~15 s and kept ~1 GB of managed heap for the whole
    /// session (and slowed every full GC).</summary>
    public void BuildGameObjectNameIndex()
    {
        var files = Manager.assetsFileList.ToArray();
        var perFile = new List<(string name, long pathID)>[files.Length];
        System.Threading.Tasks.Parallel.For(0, files.Length, i =>
        {
            var sf = files[i];
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            var gos = new List<ObjectInfo>();
            foreach (var info in sf.m_Objects) if ((ClassIDType)info.classID == ClassIDType.GameObject) gos.Add(info);
            var names = ReadGameObjectNames(sf, gos);
            var l = new List<(string, long)>(gos.Count);
            for (int k = 0; k < gos.Count; k++)
            {
                string n = names[k];
                if (n == null && Manager.LoadObjectByPathID(sf, gos[k].m_PathID) is GameObject go) n = go.m_Name;   // unusual layout: parse it fully
                if (n != null) l.Add((n, gos[k].m_PathID));
            }
            perFile[i] = l;
        });
        goByName = new Dictionary<string, List<(SerializedFile sf, long pathID)>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < files.Length; i++)
            foreach (var (n, pid) in perFile[i])
            {
                if (!goByName.TryGetValue(n, out var lst)) goByName[n] = lst = new();
                lst.Add((files[i], pid));
            }
    }

    /// <summary>m_Name of GameObjects read straight from the file (same layout as AssetStudio.GameObject's constructor); null
    /// where the bytes do not look like one. The file's reader must not be in use on another thread.</summary>
    const int NameWindow = 1 << 20;
    public static string[] ReadGameObjectNames(SerializedFile sf, IReadOnlyList<ObjectInfo> infos)
    {
        var res = new string[infos.Count];
        if (AssetsManager.Concurrent || infos.Count == 0) return res;
        var order = new int[infos.Count];
        for (int k = 0; k < order.Length; k++) order[k] = k;
        Array.Sort(order, (a, b) => infos[a].byteStart.CompareTo(infos[b].byteStart));
        bool big = sf.reader.Endian == EndianType.BigEndian;
        bool noTarget = sf.m_TargetPlatform == BuildTarget.NoTarget;
        int pptr = sf.header.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
        var v = sf.version;
        int per = pptr + ((v[0] == 5 && v[1] < 5) || v[0] < 5 ? 4 : 0);
        var bs = sf.reader.BaseStream;
        long lo = long.MaxValue, hi = 0;
        foreach (var info in infos) { lo = Math.Min(lo, info.byteStart); hi = Math.Max(hi, info.byteStart + info.byteSize); }
        byte[] buf = new byte[(int)Math.Clamp(hi - lo, 64, NameWindow)];
        long winStart = 0; int winLen = 0;
        int I32(int o) => big ? System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(o)) : System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(o));
        try
        {
            foreach (int k in order)
            {
                var info = infos[k];
                long end = info.byteStart + info.byteSize;
                if (info.byteStart < winStart || end > winStart + winLen)
                {
                    if (info.byteSize > buf.Length) continue;   // left null: parsed in full
                    winStart = info.byteStart;
                    bs.Position = winStart;
                    int want = (int)Math.Min(buf.Length, bs.Length - winStart), got = 0;
                    while (got < want) { int r = bs.Read(buf, got, want - got); if (r <= 0) break; got += r; }
                    winLen = got;
                    if (end > winStart + winLen) continue;
                }
                int o = (int)(info.byteStart - winStart), lim = (int)(end - winStart);
                if (noTarget) o += 4 + 2 * pptr;   // m_ObjectHideFlags, m_PrefabParentObject, m_PrefabInternal
                if (o + 4 > lim) continue;
                int count = I32(o); o += 4;
                if (count < 0 || o + (long)count * per + 8 > lim) continue;
                o += count * per + 4;   // components, m_Layer
                int len = I32(o); o += 4;
                if (len < 0 || o + len > lim) continue;
                res[k] = len == 0 ? "" : System.Text.Encoding.UTF8.GetString(buf, o, len);
            }
        }
        catch { }
        return res;
    }

    /// <summary>One GameObject's m_Name read from the file (see ReadGameObjectNames), or null.</summary>
    public static string ReadGameObjectName(SerializedFile sf, ObjectInfo info) => ReadGameObjectNames(sf, new[] { info })[0];

    public bool HasGameObjectName(string name) => goByName != null && goByName.ContainsKey(name);

    /// <summary>All distinct GameObject names containing `sub` (case-insensitive substring).</summary>
    public IEnumerable<string> GoNamesContaining(string sub)
    {
        if (goByName == null) yield break;
        foreach (var k in goByName.Keys)
            if (k.IndexOf(sub, StringComparison.OrdinalIgnoreCase) >= 0) yield return k;
    }

    /// <summary>Per-loaded-SerializedFile GameObject counts (no instantiation) for diagnosing coverage.</summary>
    public List<(string file, int goCount, int meshCount)> FileCoverage()
    {
        var outp = new List<(string, int, int)>();
        foreach (var sf in Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            int go = 0, me = 0;
            foreach (var info in sf.m_Objects)
            {
                var c = (ClassIDType)info.classID;
                if (c == ClassIDType.GameObject) go++;
                else if (c == ClassIDType.Mesh) me++;
            }
            outp.Add((sf.fileName, go, me));
        }
        return outp;
    }

    /// <summary>
    /// Builds the id&lt;-&gt;path StringPool from the GameManifest MonoBehaviour ("manifest") shipped in the
    /// client bundles (pooledStrings: {str, hash} per pooled asset path). This is the game's own table,
    /// so it stays current with client updates — no hash function needed. Returns null if not found.
    /// </summary>
    /// <summary>guid → asset path from the manifest's guidPaths (filled by BuildStringPoolFromManifest).</summary>
    public Dictionary<string, string> GuidToPath { get; set; }

    /// <param name="candidate">optional cheap pre-filter (e.g. a raw name check) so not every MonoBehaviour is instantiated</param>
    public StringPool BuildStringPoolFromManifest(Func<SerializedFile, ObjectInfo, bool> candidate = null)
    {
        foreach (var sf in Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var info in sf.m_Objects)
            {
                if ((ClassIDType)info.classID != ClassIDType.MonoBehaviour) continue;
                if (candidate != null && !candidate(sf, info)) continue;
                if (Manager.LoadObjectByPathID(sf, info.m_PathID) is not MonoBehaviour mb) continue;
                if (mb.m_Name != "manifest") continue;
                if (!mb.m_Script.TryGet(out var ms) || ms.m_ClassName != "GameManifest") continue;
                System.Collections.Specialized.OrderedDictionary d;
                try { d = mb.ToType(); } catch { continue; }
                if (d?["pooledStrings"] is not System.Collections.IList pooled) continue;
                var pool = new StringPool();
                // guidPaths {name, guid}: what GameObjectRef / ResourceRef guids resolve to (GameManifest.GUIDToPath)
                GuidToPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (d["guidPaths"] is System.Collections.IList gp)
                    foreach (var o in gp)
                        if (o is System.Collections.Specialized.OrderedDictionary g && g["guid"] is string gid && g["name"] is string gname && gid.Length > 0)
                            GuidToPath[gid] = gname;
                // prefabProperties {name, guid, hash, pool}: every prefab — what GameObjectRef fields point at
                if (d["prefabProperties"] is System.Collections.IList pp)
                    foreach (var o in pp)
                        if (o is System.Collections.Specialized.OrderedDictionary g && g["guid"] is string gid && g["name"] is string gname && gid.Length > 0)
                            GuidToPath.TryAdd(gid, gname);
                foreach (var o in pooled)
                {
                    if (o is not System.Collections.Specialized.OrderedDictionary e) continue;
                    var s = e["str"] as string;
                    if (string.IsNullOrEmpty(s)) continue;
                    uint h;
                    try { h = Convert.ToUInt32(e["hash"]); } catch { continue; }
                    pool.Add(h, s);
                }
                if (pool.Count > 0) return pool;
            }
        }
        return null;
    }

    /// <summary>Resolve a map prefab path to a GameObject. Rust prefab ROOT GameObjects are named by their
    /// FULL asset path (e.g. "assets/bundled/prefabs/autospawn/monument/lighthouse/lighthouse.prefab"), so
    /// match the full path first, then normalized (no ext), then basename. Basename-only matching caused
    /// wrong hits (e.g. "lighthouse" → an unrelated wall-lamp prop). Among candidates prefers a copy whose
    /// tree contains a MeshFilter.</summary>
    /// <summary>Paths that are not in the bundles but should resolve (RustBuild's imported 3D models): returns a stand-in or null.</summary>
    public Func<string, GameObject> Virtual { get; set; }

    public GameObject ResolveGameObject(string assetPath)
    {
        if (Virtual != null && Virtual(assetPath) is GameObject vg) return vg;
        if (TryResolve(assetPath, out var sf, out var pathID) && sf.TryInstantiate(pathID) is GameObject g)
        {
            // The raw prefab asset (CAB-*) is not always the copy the game instantiates: Rust also ships the
            // autoload "AssetScene-prefabs" scene, whose prefab copies carry the current local transforms
            // (raw skull LOD0 is -90X/2.54, while the scene copy is identity). Prefer that canonical copy.
            if (g.assetsFile != null && g.assetsFile.fileName.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase)
                && CanonicalPrefabCopy(assetPath, g.m_Name) is GameObject canonical)
                return canonical;
            return g;
        }
        if (goByName == null) return null;
        // 1. full asset path as-is (Rust prefab-root naming convention)
        if (goByName.TryGetValue(assetPath, out var lstFull))
        {
            if (AssetSceneCopy(lstFull) is GameObject gs) return gs;
            if (PickBestCopy(lstFull) is GameObject gf) return gf;
        }
        // 2. normalized (lowercase, extension stripped)
        var norm = Normalize(assetPath);
        if (goByName.TryGetValue(norm, out var lstNorm))
            if (PickBestCopy(lstNorm) is GameObject gn) return gn;
        // 3. basename without extension (legacy fallback)
        var nm = Path.GetFileNameWithoutExtension(assetPath);
        if (goByName.TryGetValue(nm, out var lstBase))
            if (PickBestCopy(lstBase) is GameObject gb) return gb;
        return null;
    }

    // A prefab copy in the always-loaded AssetScene-prefabs bundle. First in scene order is the template the
    // game uses; later copies in that bundle are scene instances with baked transforms (skull pid 73892).
    GameObject CanonicalPrefabCopy(string assetPath, string rawName)
    {
        if (goByName == null) return null;
        foreach (var key in new[] { assetPath, Normalize(assetPath), rawName, Path.GetFileNameWithoutExtension(assetPath) })
        {
            if (string.IsNullOrEmpty(key) || !goByName.TryGetValue(key, out var lst)) continue;
            foreach (var (sf2, pid) in lst)
            {
                if (!sf2.fileName.StartsWith("BuildPlayer-AssetScene-prefabs", StringComparison.OrdinalIgnoreCase)) continue;
                if (Manager.LoadObjectByPathID(sf2, pid) is not GameObject g) continue;
                g.EnsureLinks();
                var t = g.m_Transform;
                if (t != null && t.m_Father != null && t.m_Father.m_PathID != 0) continue;   // nested prop, not a prefab root
                return g;
            }
        }
        return null;
    }

    // The game instantiates prefabs from their asset scene (AssetSceneManifest -> "BuildPlayer-AssetScene-*"):
    // full hierarchy, components, skinned parts, LOD renderers. Monuments also have a flattened copy in
    // "BuildPlayer-Prefabs" (SceneToPrefab HLOD bake input) with HLOD-excluded meshes/materials nulled and
    // animated parts (pumpjack arm), cave interiors etc. missing - never prefer that one.
    GameObject AssetSceneCopy(List<(SerializedFile sf, long pathID)> lst)
    {
        foreach (var (sf2, pid) in lst)
            if (sf2.fileName.StartsWith("BuildPlayer-AssetScene-", StringComparison.OrdinalIgnoreCase)
                && Manager.LoadObjectByPathID(sf2, pid) is GameObject g) return g;
        return null;
    }

    GameObject PickBestCopy(List<(SerializedFile sf, long pathID)> lst)
    {
        // Score every copy and keep the best. A copy only qualifies if it carries REAL resolvable
        // geometry (verts>0); among those we prefer one with a real (non-Default) material and a
        // scene-instance file (non-CAB) over the raw prefab asset, which ships the "Default-Material"
        // placeholder with every LOD level stacked at the same transform (rocks looked like gray
        // z-fighting blobs because the raw CAB copy was being picked).
        GameObject best = null; int bestScore = -1; GameObject first = null;
        foreach (var (sf2, pid) in lst)
        {
            if (Manager.LoadObjectByPathID(sf2, pid) is not GameObject go2) continue;
            first ??= go2;
            int sc = CopyScore(go2);
            if (sc > bestScore) { bestScore = sc; best = go2; }
        }
        return best ?? first;
    }

    // -1 = no resolvable geometry (never beats a mesh copy). Otherwise 4 (has mesh) + 2 (real material)
    // + 1 (scene-instance file, not a raw CAB prefab asset).
    int CopyScore(GameObject go)
    {
        int budget = 24; bool hasMesh = false, hasRealMat = false;
        var seen = new HashSet<long>();
        void Walk(GameObject g)
        {
            if (budget-- <= 0 || g == null) return;
            g.EnsureLinks();
            if (g.m_MeshFilter != null && g.m_MeshFilter.m_Mesh.TryGet(out var mm) && mm != null && mm.m_VertexCount > 0)
                hasMesh = true;
            if (!hasRealMat && g.m_MeshRenderer?.m_Materials != null)
                foreach (var mp in g.m_MeshRenderer.m_Materials)
                {
                    var nm = mp.TryGet(out var m) && m != null ? m.m_Name : null;
                    if (!string.IsNullOrEmpty(nm)
                        && nm.IndexOf("default", StringComparison.OrdinalIgnoreCase) < 0
                        && nm.IndexOf("standard", StringComparison.OrdinalIgnoreCase) < 0)
                    { hasRealMat = true; break; }
                }
            var t = g.m_Transform;
            if (t == null || !seen.Add(t.m_PathID)) return;
            foreach (var c in t.m_Children)
                if (c.TryGet(out Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo)) Walk(cgo);
        }
        Walk(go);
        if (!hasMesh) return -1;
        int sc = 4;
        if (hasRealMat) sc += 2;
        if (go.assetsFile != null && !go.assetsFile.fileName.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase)) sc += 1;
        return sc;
    }

    static bool TreeHasMesh(GameObject go, int budget = 24)
    {
        var seen = new HashSet<long>();
        return HasMeshRec(go, ref budget, seen);
    }

    static bool HasMeshRec(GameObject go, ref int budget, HashSet<long> seen)
    {
        if (budget-- <= 0 || go == null) return false;
        go.EnsureLinks();
        if (go.m_MeshFilter != null && go.m_MeshFilter.m_Mesh.TryGet(out var mm) && mm != null && mm.m_VertexCount > 0)
            return true;
        var t = go.m_Transform;
        if (t == null || !seen.Add(t.m_PathID)) return false;
        foreach (var c in t.m_Children)
            if (c.TryGet(out Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo) && HasMeshRec(cgo, ref budget, seen))
                return true;
        return false;
    }

    // The asset path a GameObject is listed under in the bundles' m_Container, or null. Why: a reference to a prefab inside
    // another prefab (for example a DeployVolume's entityList) points at the referenced prefab's root object, and that
    // root is not always named by its full path ("floor", "roof"), so its name alone can't give the prefab's path or id.
    private Dictionary<(SerializedFile, long), string> pathByObject;
    public string PathOfObject(SerializedFile sf, long pathID)
    {
        if (sf == null) return null;
        if (pathByObject == null)
        {
            pathByObject = new Dictionary<(SerializedFile, long), string>();
            foreach (var (path, loc) in index) pathByObject.TryAdd(loc, path);
        }
        return pathByObject.TryGetValue((sf, pathID), out var p) ? p : null;
    }

    public IEnumerable<GameObject> ResolveAllGameObjects(string assetPath)
    {
        if (Virtual != null && Virtual(assetPath) is GameObject vg) { yield return vg; yield break; }
        if (goByName != null)
        {
            var seen = new HashSet<(SerializedFile, long)>();
            foreach (var key in new[] { assetPath, Normalize(assetPath), Path.GetFileNameWithoutExtension(assetPath) })
                if (goByName.TryGetValue(key, out var lst))
                    foreach (var (sf2, pid) in lst)
                        if (seen.Add((sf2, pid)) && Manager.LoadObjectByPathID(sf2, pid) is GameObject go2)
                            yield return go2;
        }
        else if (TryResolve(assetPath, out var sf, out var pathID) && sf.TryInstantiate(pathID) is GameObject g)
            yield return g;
    }

    SerializedFile PPtrFile(SerializedFile self, int fileID)
    {
        if (fileID == 0) return self;
        if (self.m_Externals == null || fileID - 1 >= self.m_Externals.Count) return null;
        var ext = self.m_Externals[fileID - 1].fileName;
        return Manager.assetsFileList.FirstOrDefault(x => string.Equals(x.fileName, ext, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Material array for a mesh, taken from a scene-instance copy. Builds the index lazily on
    /// first call (only needed when a prefab asset ships the Default-Material placeholder). Returns false
    /// when no scene copy of this mesh carries a real material.</summary>
    public bool TryGetMaterialFallback(SerializedFile meshSF, long meshPathID, out PPtr<Material>[] arr)
    {
        arr = null;
        if (!matByMeshBuilt) { BuildMaterialByMeshIndex(); matByMeshBuilt = true; }
        return matByMesh != null && matByMesh.TryGetValue((meshSF, meshPathID), out arr);
    }

    void BuildMaterialByMeshIndex()
    {
        matByMesh = new Dictionary<(SerializedFile, long), PPtr<Material>[]>();
        foreach (var sf in Manager.assetsFileList)
        {
            if (sf.fileName.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase)) continue; // raw prefab assets: Default-Material
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            // pass A: gameObject ref -> mesh object ref (from MeshFilter, no mesh instantiation)
            var goMesh = new Dictionary<(SerializedFile, long), (SerializedFile, long)>();
            foreach (var info in sf.m_Objects)
            {
                if ((ClassIDType)info.classID != ClassIDType.MeshFilter) continue;
                if (Manager.LoadObjectByPathID(sf, info.m_PathID) is not MeshFilter mf) continue;
                var meshSF = PPtrFile(sf, mf.m_Mesh.m_FileID);
                var goSF = PPtrFile(sf, mf.m_GameObject.m_FileID);
                if (meshSF == null || goSF == null || mf.m_Mesh.m_PathID == 0) continue;
                goMesh[(goSF, mf.m_GameObject.m_PathID)] = (meshSF, mf.m_Mesh.m_PathID);
            }
            // pass B: mesh object ref -> MeshRenderer materials (first scene copy wins)
            foreach (var info in sf.m_Objects)
            {
                if ((ClassIDType)info.classID != ClassIDType.MeshRenderer) continue;
                if (Manager.LoadObjectByPathID(sf, info.m_PathID) is not MeshRenderer mr) continue;
                if (mr.m_Materials == null || mr.m_Materials.Length == 0) continue;
                var goSF = PPtrFile(sf, mr.m_GameObject.m_FileID);
                if (goSF == null) continue;
                if (goMesh.TryGetValue((goSF, mr.m_GameObject.m_PathID), out var meshRef) && !matByMesh.ContainsKey(meshRef))
                    matByMesh[meshRef] = mr.m_Materials;
            }
        }
    }

    /// <summary>Scan loaded SerializedFiles for Material objects with exact m_Name match (early-exit).</summary>
    public bool FindMaterialByName(string name, out SerializedFile sfOut, out long pathIDOut)
    {
        foreach (var sf in Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var info in sf.m_Objects)
            {
                if ((ClassIDType)info.classID != ClassIDType.Material) continue;
                if (Manager.LoadObjectByPathID(sf, info.m_PathID) is Material mt
                    && string.Equals(mt.m_Name, name, StringComparison.OrdinalIgnoreCase))
                { sfOut = sf; pathIDOut = info.m_PathID; return true; }
            }
        }
        sfOut = null; pathIDOut = 0; return false;
    }

    /// <summary>
    /// Find named objects of one class WITHOUT instantiating them: every NamedObject serializes m_Name
    /// first, so only the name string is read. Used for template meshes (road/rail/river) where loading
    /// every Mesh to compare names would decode all vertex data.
    /// </summary>
    public Dictionary<string, (SerializedFile sf, long pathID)> FindByName(ClassIDType cls, HashSet<string> names)
    {
        var found = new Dictionary<string, (SerializedFile, long)>(StringComparer.OrdinalIgnoreCase);
        foreach (var sf in Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var info in sf.m_Objects)
            {
                if ((ClassIDType)info.classID != cls) continue;
                string n;
                try
                {
                    var r = new ObjectReader(sf.reader, sf, info);
                    r.Reset();
                    n = r.ReadAlignedString();
                }
                catch { continue; }
                if (n != null && names.Contains(n) && !found.ContainsKey(n)) found[n] = (sf, info.m_PathID);
            }
            if (found.Count >= names.Count) break;
        }
        return found;
    }

    public Dictionary<string, (SerializedFile sf, long pathID)> FindTexturesByName(HashSet<string> names)
    {
        var found = new Dictionary<string, (SerializedFile, long)>(StringComparer.OrdinalIgnoreCase);
        foreach (var sf in Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var info in sf.m_Objects)
            {
                if ((ClassIDType)info.classID != ClassIDType.Texture2D) continue;
                if (Manager.LoadObjectByPathID(sf, info.m_PathID) is Texture2D t2 && t2.m_Name != null
                    && names.Contains(t2.m_Name) && !found.ContainsKey(t2.m_Name))
                    found[t2.m_Name] = (sf, info.m_PathID);
            }
            if (found.Count >= names.Count) break;
        }
        return found;
    }

    /// <summary>
    /// DIAGNOSTIC: for a named Texture2D, dump the raw serialized object bytes (from the object table's
    /// authoritative byteStart/byteSize) so the Unity-6 class layout — especially the trailing m_Swizzle
    /// byte — can be decoded offline.
    /// </summary>
    public string DumpTextureObjectBytes(string name, string outPath)
    {
        foreach (var sf in Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var info in sf.m_Objects)
            {
                if ((ClassIDType)info.classID != ClassIDType.Texture2D) continue;
                if (Manager.LoadObjectByPathID(sf, info.m_PathID) is not Texture2D t2 || t2.m_Name != name) continue;
                // CAB objects live inside compressed bundle blocks — read through AssetStudio's
                // decompressed FileReader stream (byteStart is relative to the SerializedFile data).
                var rdr = sf.reader;
                rdr.Position = info.byteStart;
                var buf = rdr.ReadBytes((int)info.byteSize);
                File.WriteAllBytes(outPath, buf);
                return $"dumped {buf.Length} bytes via reader @ {info.byteStart} (w={t2.m_Width} h={t2.m_Height} fmt={(int)t2.m_TextureFormat} mips={t2.m_MipCount} swizzle={t2.m_Swizzle})";
            }
        }
        return "not found";
    }
}
