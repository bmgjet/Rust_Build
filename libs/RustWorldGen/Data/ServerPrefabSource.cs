namespace RustWorldGen.Data;

// usings inside the namespace: they take precedence over global-namespace types of the ported game code (e.g. its Enum, StringPool)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AssetStudio;
using RustBuild.Core;

/// <summary>
/// <see cref="IPrefabSource"/> over a Rust dedicated-server install (the server bundles keep the server-only
/// components the generator needs: TerrainPlacement, TerrainCheck, MonumentInfo, PrefabParameters, SpawnGroup …).
///
/// Data sources:
///   • prefab index: GameObjects in the server bundles whose name is a full asset path ("assets/….prefab") and that
///     are scene roots (asset scenes name their roots by path), plus AssetBundle container entries ending in .prefab;
///   • guid → path map and string-pool ids: the client's GameManifest (client shared/content.bundle) — the server
///     bundles ship no manifest, guids are identical between client and server builds;
///   • textures: server bundle containers (Texture2DRef paths) or direct PPtrs.
///
/// Conventions beyond PrefabModel.cs: node index path "" = the prefab root, "0/3" = root.Children[0].Children[3];
/// PPtrs to a component of the same prefab get "node" plus "component" (index into that node's Components);
/// Transform/RectTransform are folded into the node (not listed as components); MonoBehaviour fields keep m_Enabled
/// (byte) but drop m_GameObject/m_Script/m_Name; built-ins other than colliders/MeshRenderer are listed by Unity class
/// name with empty Fields. TerrainPlacement is abstract in the game: monuments carry "Monument", mountains "Mountain".
/// Missing server textures (e.g. a Texture2DRef to a client-only map) load as null, as Texture2DRef.Get() does in-game.
///
/// Caching (cacheDir): the prefab index, guid map and pool are persisted keyed by bundle signatures (name/size/mtime),
/// so a second start opens no bundle at all. Converted prefabs and decoded textures are cached in memory and on disk;
/// the server bundles are opened lazily on the first Load/LoadTexture that misses the disk cache (~7 s, ~400 MB).
///
/// Thread-safe: every public call takes one lock (bundle readers share file streams).
/// </summary>
public sealed partial class ServerPrefabSource : IPrefabSource
{
    public const string AutospawnRoot = "assets/bundled/prefabs/autospawn/";
    const int CacheVersion = 5;   // 5: MeshCollider "builtin" (Unity primitives)

    readonly object _sync = new();
    readonly Action<string> _log;
    readonly string _serverBundles, _clientBundles, _cacheDir;
    readonly string[] _serverBundleFiles;
    readonly string[] _lazyBundleFiles;   // client texture bundles: opened only when a texture is not in the others
    readonly string _serverSig, _clientSig;
    bool _lazyOpened;

    // index: lowercase asset path → (serialized file name, root GameObject pathID)
    Dictionary<string, (string file, long pathID)> _index = new(StringComparer.Ordinal);
    string[] _sortedPaths = Array.Empty<string>();
    Dictionary<string, string> _guidToPath = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, uint> _pathToId = new(StringComparer.Ordinal);
    Dictionary<uint, string> _idToPath = new();

    // lazily opened server bundles
    BundleIndex _bundles;
    Dictionary<string, SerializedFile> _fileByName;
    Dictionary<(string file, long pathID), string> _containerPathOf;   // reverse container map (texture keys)
    string[] _tags;   // TagManager tags (index = tag - 20000), null if unavailable

    readonly Dictionary<string, PrefabAsset> _prefabCache = new(StringComparer.Ordinal);
    readonly Dictionary<string, LinkedListNode<(string key, TextureData tex)>> _textureCache = new(StringComparer.Ordinal);

    /// <summary>Statistics for diagnostics.</summary>
    public int PrefabCount => _index.Count;
    public int GuidCount => _guidToPath.Count;
    public int PoolCount => _idToPath.Count;
    public bool BundlesOpen => _bundles != null;
    /// <summary>True when the prefab bundles are a Rust CLIENT install (RustClient_Data next to Bundles).</summary>
    public bool IsClient { get; }
    /// <summary>Root folder the prefab bundles were read from.</summary>
    public string PrefabRoot { get; }
    public int DiskCacheHits { get; private set; }
    public int Conversions { get; private set; }
    /// <summary>Disable writing/reading converted prefabs + textures to/from cacheDir (index/guid caches stay on).</summary>
    public bool UseDiskCache { get; set; } = true;

    /// <param name="serverRoot">Rust dedicated server folder (contains Bundles\), or its Bundles folder. A Rust CLIENT
    /// folder works too: the client bundles carry the same monument prefabs (monuments.bundle is byte-identical),
    /// TerrainPlacements/Modifiers, MonumentInfo, DungeonGridInfo and terrain-stamp textures; components the client
    /// build strips are listed by <c>worldgen-cli --compare-sources</c>.</param>
    /// <param name="clientRoot">Rust client folder (contains Bundles\), or its Bundles folder; used for the GameManifest.</param>
    /// <param name="cacheDir">Writable folder for the persisted index/guid/prefab caches (created if missing).</param>
    /// <param name="log">Progress messages (may be null).</param>
    public ServerPrefabSource(string serverRoot, string clientRoot, string cacheDir, Action<string> log)
    {
        _log = log ?? (_ => { });
        _serverBundles = BundlesDir(serverRoot) ?? throw new DirectoryNotFoundException(ClientLayout.IsFerrite(serverRoot)
            ? $"'{serverRoot}' is a Ferrite install (data\\content\\*.fpack) — the world generator needs Unity Bundles content"
            : $"no Bundles folder in server root '{serverRoot}'");
        _clientBundles = BundlesDir(clientRoot) ?? (IsClientRoot(serverRoot) ? _serverBundles : null);
        PrefabRoot = Path.GetDirectoryName(_serverBundles.TrimEnd('\\', '/'));
        IsClient = IsClientRoot(PrefabRoot);
        _cacheDir = string.IsNullOrEmpty(cacheDir) ? Path.Combine(Path.GetTempPath(), "RustWorldGen") : cacheDir;
        Directory.CreateDirectory(_cacheDir);

        // every server bundle except the procedural/custom map bundle; scene bundles (assetscenes, monuments) hold
        // the prefab roots, content.bundle the container assets (textures, scriptable objects, shared meshes)
        var all = Directory.EnumerateFiles(_serverBundles, "*.bundle", SearchOption.AllDirectories)
            .Where(f => !string.Equals(Path.GetFileName(Path.GetDirectoryName(f)), "maps", StringComparison.OrdinalIgnoreCase))
            .Where(f => new FileInfo(f).Length > 0)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        // client: audio/ui hold nothing the generator reads; texture bundles (~60 GB) only on a texture miss
        static bool IsTex(string f) => Path.GetFileName(f).StartsWith("textures", StringComparison.OrdinalIgnoreCase);
        static bool Skip(string f) => Path.GetFileName(f).StartsWith("audio", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileName(Path.GetDirectoryName(f)), "ui", StringComparison.OrdinalIgnoreCase);
        _serverBundleFiles = IsClient ? all.Where(f => !IsTex(f) && !Skip(f)).ToArray() : all;
        _lazyBundleFiles = IsClient ? all.Where(IsTex).ToArray() : Array.Empty<string>();
        if (_serverBundleFiles.Length == 0) throw new FileNotFoundException($"no bundles under {_serverBundles}");
        var sigFiles = _serverBundleFiles.ToList();
        string sceneManifest = Path.Combine(_serverBundles, "AssetSceneManifest.json");
        if (File.Exists(sceneManifest)) sigFiles.Add(sceneManifest);
        _serverSig = Signature(sigFiles);
        _clientSig = _clientBundles != null ? Signature(ClientManifestCandidates()) : "noclient";

        var sw = Stopwatch.StartNew();
        LoadOrBuildGuidMap();
        LoadOrBuildIndex();
        _log($"[prefabs] ready: {_index.Count} prefabs, {_guidToPath.Count} guids, {_idToPath.Count} pooled strings ({sw.ElapsedMilliseconds} ms)");
    }

    // ------------------------------------------------------------------------------------------------ IPrefabSource

    public IReadOnlyList<string> PrefabsInFolder(string folder)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(folder)) return result;
        foreach (var raw in folder.Split(','))
        {
            string f = raw.Trim().Replace('\\', '/').Trim('/').ToLowerInvariant();
            if (f.Length == 0) continue;
            string prefix = f.StartsWith("assets/", StringComparison.Ordinal) ? f + "/" : AutospawnRoot + f + "/";
            // _sortedPaths is ordinal-sorted: binary search the first path >= prefix, then walk while it matches
            int lo = Array.BinarySearch(_sortedPaths, prefix, StringComparer.Ordinal);
            if (lo < 0) lo = ~lo;
            for (int i = lo; i < _sortedPaths.Length && _sortedPaths[i].StartsWith(prefix, StringComparison.Ordinal); i++)
                result.Add(_sortedPaths[i]);
        }
        return result;
    }

    public PrefabAsset Load(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        string key = NormalizePath(path);
        lock (_sync)
        {
            if (_prefabCache.TryGetValue(key, out var cached)) return cached;
            if (!_index.TryGetValue(key, out var loc)) { _prefabCache[key] = null; return null; }
            PrefabAsset asset = UseDiskCache ? TryReadPrefabCache(key) : null;
            if (asset != null) DiskCacheHits++;
            else
            {
                EnsureBundles();
                asset = ConvertPrefab(key, loc.file, loc.pathID);
                if (asset != null)
                {
                    Conversions++;
                    if (UseDiskCache) TryWritePrefabCache(key, asset);
                }
            }
            _prefabCache[key] = asset;
            return asset;
        }
    }

    public TextureData LoadTexture(object textureField)
    {
        string key = TextureKey(textureField);
        if (key == null) return null;
        lock (_sync)
        {
            if (_textureCache.TryGetValue(key, out var node))
            {
                _textureLru.Remove(node);
                _textureLru.AddFirst(node);
                return node.Value.tex;
            }
            if (_missingTextures.Contains(key)) return null;
            if (UseDiskCache && TextureKnownMissing(key)) { _missingTextures.Add(key); return null; }
            TextureData tex = UseDiskCache ? TryReadTextureCache(key) : null;
            if (tex == null)
            {
                EnsureBundles();
                tex = DecodeTextureByKey(key, out _);
                if (tex == null && OpenLazyBundles()) tex = DecodeTextureByKey(key, out _);
                if (tex == null)
                {
                    _missingTextures.Add(key);
                    if (UseDiskCache) MarkTextureMissing(key);
                    return null;
                }
                if (UseDiskCache) TryWriteTextureCache(key, tex);
            }
            // bounded LRU: decoded maps are large (a 2049² RGBA heightmap is 64 MB as floats)
            node = _textureLru.AddFirst((key, tex));
            _textureCache[key] = node;
            _textureBytes += tex.Pixels.LongLength * 4;
            while (_textureBytes > TextureMemoryBudgetMB * (1L << 20) && _textureLru.Count > 1)
            {
                var last = _textureLru.Last;
                _textureLru.RemoveLast();
                _textureCache.Remove(last.Value.key);
                _textureBytes -= last.Value.tex.Pixels.LongLength * 4;
            }
            return tex;
        }
    }

    readonly LinkedList<(string key, TextureData tex)> _textureLru = new();
    readonly HashSet<string> _missingTextures = new(StringComparer.Ordinal);
    long _textureBytes;
    /// <summary>Upper bound for decoded textures kept in memory (least recently used are dropped; the disk cache
    /// makes reloading cheap). Callers may keep their own references.</summary>
    public int TextureMemoryBudgetMB { get; set; } = 768;
    /// <summary>Bytes of decoded textures currently held by the memory cache.</summary>
    public long TextureMemoryBytes => _textureBytes;
    /// <summary>Prefabs currently held by the memory cache.</summary>
    public int CachedPrefabCount => _prefabCache.Count;

    public uint Id(string path)
    {
        if (string.IsNullOrEmpty(path)) return 0;
        return _pathToId.TryGetValue(NormalizePath(path), out var id) ? id : 0;
    }

    public string GuidToPath(string guid)
    {
        if (string.IsNullOrEmpty(guid)) return null;
        return _guidToPath.TryGetValue(guid, out var p) ? p : null;
    }

    // ------------------------------------------------------------------------------------------------ extras

    /// <summary>Path for a string-pool id (null if unknown).</summary>
    public string PathOf(uint id) => _idToPath.TryGetValue(id, out var p) ? p : null;

    /// <summary>True if the path is a known prefab.</summary>
    public bool Exists(string path) => !string.IsNullOrEmpty(path) && _index.ContainsKey(NormalizePath(path));

    /// <summary>All indexed prefab paths (ordinal order).</summary>
    public IReadOnlyList<string> AllPrefabs => _sortedPaths;

    /// <summary>Texture key, Unity format name and size of a texture field, without decoding (opens bundles).
    /// For diagnostics.</summary>
    public string DescribeTexture(object textureField)
    {
        string key = TextureKey(textureField);
        if (key == null) return null;
        lock (_sync)
        {
            EnsureBundles();
            var t = FindTexture(key);
            return t == null ? $"{key}: not found" : $"{key}: {t.Width}x{t.Height} {t.Format} mips={t.MipCount} {(t.Inline?.Length > 0 ? "inline" : "streamed")} file={t.File}";
        }
    }

    /// <summary>Drops the in-memory prefab/texture caches (disk caches stay).</summary>
    public void ClearMemoryCache()
    {
        lock (_sync) { _prefabCache.Clear(); _textureCache.Clear(); _textureLru.Clear(); _textureBytes = 0; }
    }

    // ------------------------------------------------------------------------------------------------ helpers

    static string NormalizePath(string p) => p.Trim().Replace('\\', '/').ToLowerInvariant();

    /// <summary>True for a Rust client install folder (or its Bundles folder).</summary>
    public static bool IsClientRoot(string root)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return false;
        string r = root.TrimEnd('\\', '/');
        if (string.Equals(Path.GetFileName(r), "Bundles", StringComparison.OrdinalIgnoreCase)) r = Path.GetDirectoryName(r) ?? r;
        return Directory.Exists(Path.Combine(r, "RustClient_Data")) && !File.Exists(Path.Combine(r, "RustDedicated.exe"));
    }

    static string BundlesDir(string root)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return null;
        string b = Path.Combine(root, "Bundles");
        if (Directory.Exists(b)) return b;
        if (Directory.Exists(Path.Combine(root, "shared"))) return root;
        return null;
    }

    IEnumerable<string> ClientManifestCandidates()
    {
        string c = Path.Combine(_clientBundles, "shared", "content.bundle");
        return File.Exists(c) ? new[] { c } : Directory.EnumerateFiles(_clientBundles, "*.bundle", SearchOption.AllDirectories);
    }

    static string Signature(IEnumerable<string> files)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("v").Append(CacheVersion).Append(';');
        foreach (var f in files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var fi = new FileInfo(f);
            sb.Append(fi.FullName.ToLowerInvariant()).Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append(';');
        }
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash, 0, 12);
    }

    static long WorkingSetMB => Process.GetCurrentProcess().WorkingSet64 >> 20;

    // ------------------------------------------------------------------------------------------------ server bundles

    void EnsureBundles()
    {
        if (_bundles != null) return;
        var sw = Stopwatch.StartNew();
        var idx = new BundleIndex();
        foreach (var f in _serverBundleFiles)
        {
            try { idx.LoadBundle(f); }
            catch (Exception ex) { _log($"[prefabs] skip {f}: {ex.Message}"); }
        }
        _bundles = idx;
        _fileByName = new Dictionary<string, SerializedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var sf in idx.Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            _fileByName.TryAdd(sf.fileName, sf);
        }
        _containerPathOf = new Dictionary<(string, long), string>();
        foreach (var sf in idx.Manager.assetsFileList)
            foreach (var o in sf.Objects)
                if (o is AssetBundle ab)
                    foreach (var kv in ab.m_Container)
                    {
                        var tf = ResolveFile(sf, kv.Value.asset.m_FileID);
                        if (tf != null) _containerPathOf.TryAdd((tf.fileName, kv.Value.asset.m_PathID), kv.Key.ToLowerInvariant());
                    }
        _tags = ReadTags();
        _log($"[prefabs] opened {_serverBundleFiles.Length} {(IsClient ? "client" : "server")} bundles ({_fileByName.Count} files) in {sw.ElapsedMilliseconds} ms, ws {WorkingSetMB} MB");
    }

    /// <summary>Opens the client texture bundles (once). True if any were opened by this call.</summary>
    bool OpenLazyBundles()
    {
        if (_lazyOpened || _lazyBundleFiles.Length == 0 || _bundles == null) return false;
        _lazyOpened = true;
        var sw = Stopwatch.StartNew();
        foreach (var f in _lazyBundleFiles)
        {
            try { _bundles.LoadBundle(f); }
            catch (Exception ex) { _log($"[prefabs] skip {f}: {ex.Message}"); }
        }
        foreach (var sf in _bundles.Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            _fileByName.TryAdd(sf.fileName, sf);
        }
        _log($"[prefabs] opened {_lazyBundleFiles.Length} client texture bundles in {sw.ElapsedMilliseconds} ms, ws {WorkingSetMB} MB");
        return true;
    }

    /// <summary>Serialized file a PPtr's m_FileID points at (0 = self), demand-loading lazy bundle nodes.</summary>
    SerializedFile ResolveFile(SerializedFile self, int fileID)
    {
        if (fileID == 0) return self;
        if (self.m_Externals == null || fileID < 1 || fileID > self.m_Externals.Count) return null;
        string name = self.m_Externals[fileID - 1].fileName;
        if (_fileByName != null && _fileByName.TryGetValue(name, out var sf)) return sf;
        var mgr = self.assetsManager;
        sf = mgr.assetsFileList.FirstOrDefault(x => string.Equals(x.fileName, name, StringComparison.OrdinalIgnoreCase));
        if (sf == null && mgr.TryLoadNode(name))
            sf = mgr.assetsFileList.FirstOrDefault(x => string.Equals(x.fileName, name, StringComparison.OrdinalIgnoreCase));
        if (sf != null)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            _fileByName?.TryAdd(name, sf);
        }
        return sf;
    }

    /// <summary>Unity TagManager tags from the server's globalgamemanagers (custom tag n = 20000 + index).</summary>
    string[] ReadTags()
    {
        try
        {
            string serverRoot = Path.GetDirectoryName(_serverBundles.TrimEnd('\\', '/'));
            string ggm = Path.Combine(serverRoot ?? "", IsClient ? "RustClient_Data" : "RustDedicated_Data", "globalgamemanagers");
            if (!File.Exists(ggm)) return null;
            var am = new AssetsManager();
            am.LoadFile(ggm);
            foreach (var sf in am.assetsFileList)
                foreach (var info in sf.m_Objects)
                {
                    if (info.classID != 78) continue;   // TagManager: tags vector<string> first
                    var r = new ObjectReader(sf.reader, sf, info);
                    r.Reset();
                    int n = r.ReadInt32();
                    string[] tags = null;
                    if (n >= 0 && n < 10000)
                    {
                        tags = new string[n];
                        for (int i = 0; i < n; i++) tags[i] = r.ReadAlignedString();
                    }
                    sf.reader.Dispose();
                    return tags;
                }
        }
        catch (Exception ex) { _log($"[prefabs] tag manager unreadable: {ex.Message}"); }
        return null;
    }

    string TagName(int tag)
    {
        switch (tag)
        {
            case 0: return "Untagged";
            case 1: return "Respawn";
            case 2: return "Finish";
            case 3: return "EditorOnly";
            case 5: return "MainCamera";
            case 6: return "Player";
            case 7: return "GameController";
        }
        if (tag >= 20000 && _tags != null && tag - 20000 < _tags.Length) return _tags[tag - 20000];
        return "tag:" + tag;
    }

    // ------------------------------------------------------------------------------------------------ index build

    void LoadOrBuildIndex()
    {
        string file = Path.Combine(_cacheDir, IsClient ? "client_prefab_index.bin" : "server_prefab_index.bin");
        if (TryReadIndexCache(file)) { _log($"[prefabs] index from cache: {_index.Count} prefabs"); return; }
        var sw = Stopwatch.StartNew();
        EnsureBundles();
        BuildIndex();
        _log($"[prefabs] indexed {_index.Count} prefabs in {sw.ElapsedMilliseconds} ms, ws {WorkingSetMB} MB");
        TryWriteIndexCache(file);
    }

    void BuildIndex()
    {
        // asset scene manifest: which scene each prefab belongs to (tie-break between duplicate copies)
        var sceneOf = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            string json = Path.Combine(_serverBundles, "AssetSceneManifest.json");
            if (File.Exists(json))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(json));
                foreach (var scene in doc.RootElement.GetProperty("Scenes").EnumerateArray())
                {
                    string name = scene.GetProperty("Name").GetString();
                    foreach (var a in scene.GetProperty("IncludedAssets").EnumerateArray())
                        sceneOf.TryAdd(a.GetString().ToLowerInvariant(), "BuildPlayer-" + name);
                }
            }
        }
        catch (Exception ex) { _log($"[prefabs] AssetSceneManifest.json unreadable: {ex.Message}"); }

        var index = new Dictionary<string, (string file, long pathID)>(StringComparer.Ordinal);
        int nested = 0, dup = 0;
        foreach (var sf in _bundles.Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var info in sf.m_Objects)
            {
                if (info.classID != 1) continue;   // GameObject
                string name = ReadGameObjectName(sf, info);
                if (name == null || name.Length < 14 || !name.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)
                    || !name.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) continue;
                string key = name.ToLowerInvariant();
                if (!IsSceneRoot(sf, info.m_PathID)) { nested++; continue; }
                if (index.TryGetValue(key, out var prev))
                {
                    dup++;
                    // keep the copy in the scene the manifest assigns (the one the game loads)
                    if (sceneOf.TryGetValue(key, out var scene) && string.Equals(sf.fileName, scene, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(prev.file, scene, StringComparison.OrdinalIgnoreCase))
                        index[key] = (sf.fileName, info.m_PathID);
                    continue;
                }
                index[key] = (sf.fileName, info.m_PathID);
            }
        }
        int sceneRoots = index.Count, containerPrefabs = 0;
        // container prefabs (asset bundles proper): AssetBundle.m_Container path → root GameObject
        foreach (var sf in _bundles.Manager.assetsFileList)
            foreach (var o in sf.Objects.ToList())
                if (o is AssetBundle ab)
                    foreach (var kv in ab.m_Container)
                    {
                        string key = kv.Key.ToLowerInvariant();
                        if (!key.EndsWith(".prefab", StringComparison.Ordinal) || index.ContainsKey(key)) continue;
                        var tf = ResolveFile(sf, kv.Value.asset.m_FileID);
                        if (tf == null || !tf.m_ObjectsDic.TryGetValue(kv.Value.asset.m_PathID, out var oi) || oi.classID != 1) continue;
                        index[key] = (tf.fileName, kv.Value.asset.m_PathID);
                        containerPrefabs++;
                    }
        var missing = sceneOf.Keys.Where(k => k.EndsWith(".prefab", StringComparison.Ordinal) && !index.ContainsKey(k)).ToList();
        _log($"[prefabs] index: {sceneRoots} scene roots ({nested} nested path-named objects skipped, {dup} duplicates), "
             + $"{containerPrefabs} container prefabs; {missing.Count} AssetSceneManifest prefabs not found"
             + (missing.Count > 0 ? ": " + string.Join(", ", missing.Take(5)) : ""));
        SetIndex(index);
    }

    void SetIndex(Dictionary<string, (string file, long pathID)> index)
    {
        _index = index;
        _sortedPaths = index.Keys.ToArray();
        Array.Sort(_sortedPaths, StringComparer.Ordinal);
    }

    /// <summary>GameObject m_Name without instantiating (m_Component vector, m_Layer, m_Name).</summary>
    static string ReadGameObjectName(SerializedFile sf, ObjectInfo info)
    {
        try
        {
            var r = new ObjectReader(sf.reader, sf, info);
            r.Reset();
            int n = r.ReadInt32();
            if (n < 0 || n > 100000) return null;
            r.Position += n * 12L + 4;
            return r.ReadAlignedString();
        }
        catch { return null; }
    }

    /// <summary>True when the GameObject's Transform has no parent (scene root).</summary>
    bool IsSceneRoot(SerializedFile sf, long goPathID)
    {
        if (sf.TryInstantiate(goPathID) is not GameObject go) return false;
        foreach (var c in go.m_Components)
        {
            if (c.m_FileID != 0 || !sf.m_ObjectsDic.TryGetValue(c.m_PathID, out var ci)) continue;
            if (ci.classID != 4 && ci.classID != 224) continue;   // Transform / RectTransform
            if (sf.TryInstantiate(c.m_PathID) is Transform t) return t.m_Father == null || t.m_Father.m_PathID == 0;
        }
        return false;
    }

    // ------------------------------------------------------------------------------------------------ guid map / pool

    void LoadOrBuildGuidMap()
    {
        string file = Path.Combine(_cacheDir, "client_manifest.bin");
        if (TryReadGuidCache(file)) { _log($"[prefabs] guid map from cache: {_guidToPath.Count} guids, {_idToPath.Count} strings"); return; }
        if (_clientBundles == null) { _log("[prefabs] no client bundles: guid map and ids unavailable"); return; }
        var sw = Stopwatch.StartNew();
        var am = new AssetsManager();
        System.Collections.Specialized.OrderedDictionary manifest = null;
        foreach (var b in ClientManifestCandidates())
        {
            try { am.LoadFile(b); } catch (Exception ex) { _log($"[prefabs] skip client {b}: {ex.Message}"); continue; }
            manifest = FindManifest(am);
            if (manifest != null) break;
        }
        if (manifest == null)
        {
            // fallback: the slow full scan over every non-texture client bundle
            _log("[prefabs] GameManifest not in client content.bundle, scanning all client bundles…");
            var idx = new BundleIndex();
            foreach (var b in Directory.EnumerateFiles(_clientBundles, "*.bundle", SearchOption.AllDirectories))
                if (!b.Contains("textures", StringComparison.OrdinalIgnoreCase) && !b.Contains("audio", StringComparison.OrdinalIgnoreCase))
                    try { idx.LoadBundle(b); } catch { }
            var pool = idx.BuildStringPoolFromManifest();
            if (pool != null)
            {
                _guidToPath = idx.GuidToPath ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in pool.Paths) { var id = pool.TryGetId(p); if (id.HasValue) { _pathToId[p] = id.Value; _idToPath[id.Value] = p; } }
            }
        }
        else ParseManifest(manifest);
        _log($"[prefabs] client GameManifest: {_guidToPath.Count} guids, {_idToPath.Count} strings in {sw.ElapsedMilliseconds} ms");
        if (_guidToPath.Count > 0) TryWriteGuidCache(file);
    }

    /// <summary>The MonoBehaviour named "manifest" (GameManifest), found by reading names only.</summary>
    static System.Collections.Specialized.OrderedDictionary FindManifest(AssetsManager am)
    {
        foreach (var sf in am.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var info in sf.m_Objects)
            {
                if (info.classID != 114) continue;
                string nm;
                try
                {
                    var r = new ObjectReader(sf.reader, sf, info);
                    r.Reset();
                    r.Position += 28;   // m_GameObject(12) m_Enabled(1+3) m_Script(12)
                    nm = r.ReadAlignedString();
                }
                catch { continue; }
                if (nm != "manifest") continue;
                if (am.LoadObjectByPathID(sf, info.m_PathID) is not MonoBehaviour mb) continue;
                try
                {
                    var d = mb.ToType();
                    if (d != null && d.Contains("pooledStrings")) return d;
                }
                catch { }
            }
        }
        return null;
    }

    void ParseManifest(System.Collections.Specialized.OrderedDictionary d)
    {
        _guidToPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (d["guidPaths"] is System.Collections.IList gp)
            foreach (var o in gp)
                if (o is System.Collections.Specialized.OrderedDictionary g && g["guid"] is string gid && g["name"] is string gname && gid.Length > 0)
                    _guidToPath[gid] = gname;
        if (d["prefabProperties"] is System.Collections.IList pp)
            foreach (var o in pp)
                if (o is System.Collections.Specialized.OrderedDictionary g && g["guid"] is string gid && g["name"] is string gname && gid.Length > 0)
                    _guidToPath.TryAdd(gid, gname);
        if (d["pooledStrings"] is System.Collections.IList pooled)
            foreach (var o in pooled)
            {
                if (o is not System.Collections.Specialized.OrderedDictionary e || e["str"] is not string s || s.Length == 0) continue;
                uint h;
                try { h = Convert.ToUInt32(e["hash"]); } catch { continue; }
                _idToPath[h] = s;
                _pathToId[s.ToLowerInvariant()] = h;
            }
    }
}
