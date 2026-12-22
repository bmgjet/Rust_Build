using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace AssetStudio
{
    /// <summary>
    /// Minimal AssetsManager: loads bundles/serialized files into assetsFileList so that
    /// PPtr cross-file references (m_Externals) resolve. No GUI/progress/web/7zip.
    /// </summary>
    public class AssetsManager
    {
        // Load profiling: Stopwatch ticks spent instantiating objects, per class id (Interlocked; any thread).
        public static readonly long[] ProfTicks = new long[512];
        public static readonly int[] ProfCount = new int[512];

        // Concurrent mode (worker threads instantiate objects, e.g. RustBuild's map-load warm-up): every object is parsed
        // from a private copy of its bytes, ObjectsDic / file lists / resource readers are locked. Switch it on only
        // through BeginConcurrent / EndConcurrent while no other thread uses the manager in the default mode.
        public static volatile bool Concurrent;
        internal readonly object Sync = new();

        public void BeginConcurrent()
        {
            foreach (var af in assetsFileList) if (af.m_ObjectsDic == null) af.BuildObjectInfoIndex();
            Concurrent = true;
        }
        public void EndConcurrent() => Concurrent = false;
        public List<SerializedFile> assetsFileList = new();

        internal Dictionary<string, int> assetsFileIndexCache = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, BinaryReader> resourceFileReaders = new(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> loadedHash = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>When set, only bundle nodes it accepts are parsed at load time; the rest stay pending until a PPtr
        /// or resource lookup needs them (fast scan: parse CAB-* asset files, not the 1M-object AssetScene files).</summary>
        public Func<string, bool> EagerNodeFilter;

        /// <summary>Nodes registered by loaded bundle headers but not yet decompressed (name → bundle+node).</summary>
        internal Dictionary<string, (BundleFile bf, BundleFile.Node node)> pendingNodes = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Directories of every on-disk bundle loaded so far — CAB nodes have no real path, and
        /// their streamed .resS siblings live next to the .bundle on disk (Rust ships unpacked CAB assets
        /// in <name>.bundle_unpacked\ dirs whose .bundle files are 0-byte placeholders). Keyed by the CAB
        /// pseudo-dir (== the bundle's own directory, since CAB fullName = bundleDir + CAB name).</summary>
        private readonly HashSet<string> bundleDirsSeen = new(StringComparer.OrdinalIgnoreCase);
        private string lastBundleDir;

        /// <summary>Register a disk bundle's directory for later .resS resolution.</summary>
        public void NoteBundleDir(string dir)
        {
            if (!string.IsNullOrEmpty(dir)) bundleDirsSeen.Add(dir);
        }

        /// <summary>All registered bundle/unpacked directories (for ResourceReader fallback search).</summary>
        public IEnumerable<string> BundleDirs => bundleDirsSeen;

        private readonly HashSet<string> staleUnpackedLogged = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>True for a real Unity bundle: any readable UnityFS / UnityWeb / UnityRaw / UnityArchive file with data.
        /// A 0-byte <c>&lt;name&gt;.bundle</c> is a placeholder. Size alone cannot decide (a small real bundle is misclassified by
        /// a 1 MB threshold), so this reads the header.</summary>
        public static bool IsRealBundle(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path) || new FileInfo(path).Length == 0) return false;
                using var fr = new FileReader(path);
                return fr.FileType == FileType.BundleFile;
            }
            catch { return false; }
        }

        /// <summary>True unless <paramref name="dir"/> is a <c>&lt;name&gt;.bundle_unpacked</c> dir whose .bundle still holds a real
        /// bundle. Asset Studio and other tools leave such dirs behind after they unpack a bundle: their CAB names match the
        /// current bundle's but the data is old, and textures then read the new headers' offsets out of the old .resS (noise).
        /// A 0-byte placeholder (the live Rust unpacked layout) keeps the dir live. Plain directories are always fine.</summary>
        public static bool IsLiveUnpackedDir(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir)) return true;
                var d = dir.TrimEnd('\\', '/');
                if (!d.EndsWith("_unpacked", StringComparison.OrdinalIgnoreCase)) return true;
                var bundle = d.Substring(0, d.Length - "_unpacked".Length);
                return !File.Exists(bundle) || !IsRealBundle(bundle);
            }
            catch { return true; }
        }

        /// <summary>True when <paramref name="path"/> sits inside a stale <c>&lt;name&gt;.bundle_unpacked</c> dir (left by Asset
        /// Studio or an older client). Such files must never be scanned for bundles or resources next to a real bundle.</summary>
        public static bool IsStaleUnpackedPath(string path)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir)) return false;
                dir = dir.TrimEnd('\\', '/');
                return dir.EndsWith("_unpacked", StringComparison.OrdinalIgnoreCase) && !IsLiveUnpackedDir(dir);
            }
            catch { return false; }
        }

        /// <summary>If <paramref name="assetsFullName"/> is a CAB pseudo-path (its directory matches a disk
        /// bundle's directory), return that bundle dir; else null.</summary>
        public string BundleDirFor(string assetsFullName)
        {
            if (string.IsNullOrEmpty(assetsFullName)) return null;
            try
            {
                var dir = Path.GetDirectoryName(assetsFullName);
                if (string.IsNullOrEmpty(dir)) return null;
                if (bundleDirsSeen.Contains(dir)) return dir;
            }
            catch { }
            return null;
        }

        public void LoadFile(string path)
        {
            LoadFile(new FileReader(path));
        }

        public void LoadFile(FileReader reader)
        {
            try
            {
                if (reader.FullPath != null && File.Exists(reader.FullPath))
                {
                    lastBundleDir = Path.GetDirectoryName(reader.FullPath);
                    bundleDirsSeen.Add(lastBundleDir);
                }
            }
            catch { }
            switch (reader.FileType)
            {
                case FileType.AssetsFile:
                    LoadAssetsFile(reader);
                    break;
                case FileType.BundleFile:
                    LoadBundleFile(reader);
                    break;
                case FileType.GZipFile:
                    using (var gz = new GZipStream(reader.BaseStream, CompressionMode.Decompress))
                    using (var ms = new MemoryStream())
                    {
                        gz.CopyTo(ms);
                        LoadFile(new FileReader(reader.FileName, new MemoryStream(ms.ToArray())));
                    }
                    break;
                case FileType.BrotliFile:
                    using (var br = new BrotliStream(reader.BaseStream, CompressionMode.Decompress))
                    using (var ms2 = new MemoryStream())
                    {
                        br.CopyTo(ms2);
                        LoadFile(new FileReader(reader.FileName, new MemoryStream(ms2.ToArray())));
                    }
                    break;
                case FileType.ZipFile:
                    LoadZipFile(reader);
                    break;
            }
        }

        private void LoadAssetsFile(FileReader reader)
        {
            if (loadedHash.Add(reader.FileName))
            {
                try
                {
                    var sf = new SerializedFile(reader, this);
                    assetsFileList.Add(sf);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[AssetsManager] failed to load {reader.FileName}: {ex.Message}");
                }
            }
        }

        /// <summary>Load a bundle's real content from its <c>&lt;name&gt;.bundle_unpacked</c> directory
        /// (Rust's AssetStudio-style unpacked layout). Registers CAB assets files with fullName =
        /// unpackedDir + CAB name so ResourceReader finds the .resS sibling there. Returns false when the
        /// bundle has no unpacked dir (normal packed bundle path continues).</summary>
        private bool TryLoadUnpackedBundle(FileReader reader)
        {
            try
            {
                if (string.IsNullOrEmpty(reader.FullPath) || !File.Exists(reader.FullPath)) return false;
                var dir = Path.GetDirectoryName(reader.FullPath);
                var up = Path.Combine(dir, Path.GetFileName(reader.FullPath) + "_unpacked");
                if (!Directory.Exists(up)) return false;
                if (!IsLiveUnpackedDir(up))
                {
                    if (staleUnpackedLogged.Add(up))
                        Console.Error.WriteLine($"[AssetsManager] ignoring {Path.GetFileName(up)}: {Path.GetFileName(reader.FullPath)} is a full bundle, so the unpacked dir is left over from an older client");
                    return false;
                }
                NoteBundleDir(dir);
                NoteBundleDir(up);
                int n = 0;
                foreach (var f in Directory.EnumerateFiles(up))
                {
                    var name = Path.GetFileName(f);
                    if (name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        // SerializedFile header pre-check (little-endian, version 6..99, sizes sane):
                        // unpacked dirs also hold loose non-SerializedFile blobs; parsing those throws
                        // per object and spams stderr for minutes.
                        long flen = new FileInfo(f).Length;
                        if (flen < 48) continue;
                        uint metaSize, fsize, sver;
                        ulong dataOff;
                        using (var fs0 = File.OpenRead(f))
                        using (var br = new BinaryReader(fs0))
                        {
                            metaSize = br.ReadUInt32();
                            fsize = br.ReadUInt32();
                            sver = br.ReadUInt32();
                            dataOff = br.ReadUInt32();
                        }
                        if (sver < 6 || sver > 99) continue;
                        if (fsize != (ulong)flen || dataOff > (ulong)flen) continue;
                        var fr = new FileReader(f);
                        if (fr.FileType == FileType.AssetsFile) { LoadAssetsFile(fr); n++; }
                        else fr.Dispose();
                    }
                    catch { }
                }
                // Register the .resS/.resource siblings so ResourceReader finds them by name.
                foreach (var f in Directory.EnumerateFiles(up))
                {
                    var name = Path.GetFileName(f);
                    if (!name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                        && !name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (resourceFileReaders.ContainsKey(name)) continue;
                    try { resourceFileReaders[name] = new BinaryReader(File.Open(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)); }
                    catch { }
                }
                // Safety net: any streamed CAB whose .resS was not found next to it (e.g. CAB parsed from
                // the packed .bundle while the unpacked dir holds a different set) — register every
                // .resS/.resource under the client Bundles tree by name. Walk UP to the Bundles root:
                // unpacked dirs can sit at Bundles\<cat>\<name>.bundle_unpacked (shared\textures.0...),
                // two levels below the root, so a single dirname() would miss them.
                try
                {
                    var bundlesRoot = Path.GetDirectoryName(dir); // dir = Bundles\<cat>
                    for (int hop = 0; hop < 4 && !string.IsNullOrEmpty(bundlesRoot)
                         && !string.Equals(Path.GetFileName(bundlesRoot), "Bundles", StringComparison.OrdinalIgnoreCase); hop++)
                        bundlesRoot = Path.GetDirectoryName(bundlesRoot);
                    if (!string.IsNullOrEmpty(bundlesRoot) && Directory.Exists(bundlesRoot))
                    {
                        foreach (var f in Directory.EnumerateFiles(bundlesRoot, "*.resS", SearchOption.AllDirectories))
                        {
                            var name = Path.GetFileName(f);
                            if (resourceFileReaders.ContainsKey(name) || !IsLiveUnpackedDir(Path.GetDirectoryName(f))) continue;
                            try { resourceFileReaders[name] = new BinaryReader(File.Open(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)); }
                            catch { }
                        }
                        foreach (var f in Directory.EnumerateFiles(bundlesRoot, "*.resource", SearchOption.AllDirectories))
                        {
                            var name = Path.GetFileName(f);
                            if (resourceFileReaders.ContainsKey(name) || !IsLiveUnpackedDir(Path.GetDirectoryName(f))) continue;
                            try { resourceFileReaders[name] = new BinaryReader(File.Open(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)); }
                            catch { }
                        }
                    }
                }
                catch { }
                // Safety net 2: CABs parsed from packed .bundle files carry fullName = bundleDir + CAB
                // name, so their streamed .resS may live in ANY sibling *_unpacked dir. Register every
                // *_unpacked dir under the bundles root for ResourceReader fallback.
                try
                {
                    var bundlesRoot2 = Path.GetDirectoryName(dir);
                    for (int hop = 0; hop < 4 && !string.IsNullOrEmpty(bundlesRoot2)
                         && !string.Equals(Path.GetFileName(bundlesRoot2), "Bundles", StringComparison.OrdinalIgnoreCase); hop++)
                        bundlesRoot2 = Path.GetDirectoryName(bundlesRoot2);
                    if (!string.IsNullOrEmpty(bundlesRoot2) && Directory.Exists(bundlesRoot2))
                    {
                        foreach (var d in Directory.EnumerateDirectories(bundlesRoot2, "*_unpacked", SearchOption.AllDirectories))
                            if (IsLiveUnpackedDir(d)) NoteBundleDir(d);
                    }
                }
                catch { }
                return n > 0;
            }
            catch { return false; }
        }

        private void LoadBundleFile(FileReader reader)
        {
            // Rust ships "unpacked" bundles: a 0-byte .bundle placeholder next to a *_unpacked\ dir that
            // holds the real CAB + .resS files. The .bundle itself then parses to nothing — load from the
            // unpacked dir instead (this is also where streamed texture data resolves from).
            if (TryLoadUnpackedBundle(reader)) return;
            try
            {
                if (!string.IsNullOrEmpty(reader.FullPath) && File.Exists(reader.FullPath))
                    NoteBundleDir(Path.GetDirectoryName(reader.FullPath));
            }
            catch { }
            var bf = new BundleFile(reader);
            if (bf.Nodes == null) return;
            foreach (var node in bf.Nodes)
            {
                var name = Path.GetFileName(node.path);
                if (pendingNodes.ContainsKey(name)) continue;
                pendingNodes.Add(name, (bf, node));
            }
            // Eagerly parse SerializedFile nodes (header+tables only, objects stay lazy);
            // pure resource nodes (.resS/.resource) stay fully lazy.
            foreach (var node in bf.Nodes)
            {
                var name = Path.GetFileName(node.path);
                if (name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)) continue;
                if (EagerNodeFilter != null && !EagerNodeFilter(name)) continue;
                TryLoadNode(name);
            }
        }

        /// <summary>Lazily decompress + load a pending node (CAB or assets file). Returns success.</summary>
        public bool TryLoadNode(string fileName)
        {
            if (Concurrent) { lock (Sync) return TryLoadNodeCore(fileName); }
            return TryLoadNodeCore(fileName);
        }

        private bool TryLoadNodeCore(string fileName)
        {
            if (!pendingNodes.TryGetValue(fileName, out var entry))
            {
                var baseName = Path.GetFileName(fileName.Replace('\\', '/'));
                if (!pendingNodes.TryGetValue(baseName, out entry)) return false;
                fileName = baseName;
            }
            pendingNodes.Remove(fileName);
            try
            {
                // Register raw reader first so ResourceReader finds CAB data even if the node
                // is not a parseable SerializedFile. Separate stream instances per consumer.
                resourceFileReaders[fileName] = new BinaryReader(entry.bf.GetNodeStream(entry.node));   // bulk resource reads: ReadFile beats page faults on a mapping
                var fr = new FileReader(fileName, entry.bf.OpenNodeStream(entry.node));
                if (fr.FileType == FileType.AssetsFile)
                    LoadAssetsFile(fr);
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[AssetsManager] failed to load node {fileName}: {ex.Message}");
                return false;
            }
        }

        /// <summary>Resolve a resource (CAB) by name. A node inside the real bundle always wins over a name already registered
        /// from disk: stale <c>*_unpacked</c> dirs left by Asset Studio / an older client can hold an old .resS under the same name.</summary>
        public bool TryLoadResource(string fileName)
        {
            if (Concurrent) { lock (Sync) return TryLoadResourceCore(fileName); }
            return TryLoadResourceCore(fileName);
        }

        private bool TryLoadResourceCore(string fileName)
        {
            bool nodeLoaded = TryLoadNodeCore(fileName);   // registers the node's raw stream before parsing
            if (nodeLoaded && resourceFileReaders.ContainsKey(fileName)) return true;
            return resourceFileReaders.ContainsKey(fileName);
        }

        private void LoadZipFile(FileReader reader)
        {
            using var archive = new ZipArchive(reader.BaseStream, ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                using var es = entry.Open();
                using var ms = new MemoryStream();
                es.CopyTo(ms);
                LoadFile(new FileReader(entry.Name, ms));
            }
        }

        /// <summary>Instantiate all object entries (TypeTree-driven readers). Call after loading files.</summary>
        public void ReadAssets()
        {
            foreach (var af in assetsFileList)
            {
                foreach (var objectInfo in af.m_Objects)
                {
                    if (af.ObjectsDic.ContainsKey(objectInfo.m_PathID)) continue;
                    InstantiateObject(af, objectInfo);
                }
            }
            ProcessAssets();
        }

        /// <summary>Instantiate one object entry via the class factory and register it. Returns null on failure.</summary>
        public Object InstantiateObject(SerializedFile af, ObjectInfo objectInfo)
        {
            bool conc = Concurrent;
            if (conc) { lock (af.Sync) if (af.ObjectsDic.TryGetValue(objectInfo.m_PathID, out var ex0)) return ex0; }
            else if (af.ObjectsDic.TryGetValue(objectInfo.m_PathID, out var existing)) return existing;
            var reader = conc ? new ObjectReader(af.PrivateReader(objectInfo), af, objectInfo) : new ObjectReader(af.reader, af, objectInfo);
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                Object obj = reader.type switch
                {
                    ClassIDType.Animation => new Animation(reader),
                    ClassIDType.AnimationClip => new AnimationClip(reader),
                    ClassIDType.Animator => new Animator(reader),
                    ClassIDType.AnimatorController => new AnimatorController(reader),
                    ClassIDType.AnimatorOverrideController => new AnimatorOverrideController(reader),
                    ClassIDType.AssetBundle => new AssetBundle(reader),
                    ClassIDType.AudioClip => new AudioClip(reader),
                    ClassIDType.Avatar => new Avatar(reader),
                    ClassIDType.Font => new Font(reader),
                    ClassIDType.GameObject => new GameObject(reader),
                    ClassIDType.Material => new Material(reader),
                    ClassIDType.Mesh => new Mesh(reader),
                    ClassIDType.MeshFilter => new MeshFilter(reader),
                    ClassIDType.MeshRenderer => new MeshRenderer(reader),
                    ClassIDType.MonoBehaviour => new MonoBehaviour(reader),
                    ClassIDType.MonoScript => new MonoScript(reader),
                    ClassIDType.MovieTexture => new MovieTexture(reader),
                    ClassIDType.PlayerSettings => new PlayerSettings(reader),
                    ClassIDType.RectTransform => new RectTransform(reader),
                    ClassIDType.Shader => new Shader(reader),
                    ClassIDType.SkinnedMeshRenderer => new SkinnedMeshRenderer(reader),
                    ClassIDType.Sprite => new Sprite(reader),
                    ClassIDType.SpriteAtlas => new SpriteAtlas(reader),
                    ClassIDType.TextAsset => new TextAsset(reader),
                    ClassIDType.Texture2D => new Texture2D(reader),
                    ClassIDType.Transform => new Transform(reader),
                    ClassIDType.VideoClip => new VideoClip(reader),
                    ClassIDType.ResourceManager => new ResourceManager(reader),
                    _ => new Object(reader),
                };
                if (conc)
                {
                    lock (af.Sync) { if (af.ObjectsDic.TryGetValue(objectInfo.m_PathID, out var won)) return won; af.AddObject(obj); }
                    obj.reader = new ObjectReader(af.reader, af, objectInfo);   // later reads (ToType) go through the shared stream
                }
                else af.AddObject(obj);
                int ci = objectInfo.classID & 511;
                System.Threading.Interlocked.Add(ref ProfTicks[ci], System.Diagnostics.Stopwatch.GetTimestamp() - t0);
                System.Threading.Interlocked.Increment(ref ProfCount[ci]);
                return obj;
            }
            catch (Exception ex)
            {
                Logger.Error($"Unable to load object: Assets {af.fileName} Type {reader.type} PathID {objectInfo.m_PathID}: {ex.Message}");
                return null;
            }
        }

        /// <summary>Demand-load: instantiate the object with the given pathID in this file (if not already).</summary>
        public Object LoadObjectByPathID(SerializedFile af, long pathID)
        {
            if (Concurrent)
            {
                ObjectInfo ci;
                if (af.VirtualResolver != null) { lock (af.Sync) { if (af.ObjectsDic.TryGetValue(pathID, out var vx)) return vx; } return af.VirtualResolver(pathID); }
                lock (af.Sync)
                {
                    if (af.ObjectsDic.TryGetValue(pathID, out var ex)) return ex;
                    if (af.m_ObjectsDic == null) af.BuildObjectInfoIndex();
                    if (!af.m_ObjectsDic.TryGetValue(pathID, out ci)) return null;
                }
                return InstantiateObject(af, ci);
            }
            if (af.ObjectsDic.TryGetValue(pathID, out var existing)) return existing;
            if (af.VirtualResolver != null) return af.VirtualResolver(pathID);
            if (af.m_ObjectsDic == null) af.BuildObjectInfoIndex();
            if (!af.m_ObjectsDic.TryGetValue(pathID, out var info)) return null;
            return InstantiateObject(af, info);
        }

        private void ProcessAssets()
        {
            // Mark externals resolution done for every loaded assets file (enables the PPtr global-pathID
            // fallback for Rust's unpacked CABs whose externals table is empty).
            foreach (var af in assetsFileList)
                af.externalsResolved = true;
            foreach (var af in assetsFileList)
            {
                foreach (var obj in af.Objects)
                {
                    if (obj is GameObject go)
                    {
                        foreach (var pptr in go.m_Components)
                        {
                            if (pptr.TryGet(out var comp))
                            {
                                switch (comp)
                                {
                                    case Transform t: go.m_Transform = t; break;
                                    case MeshRenderer mr: go.m_MeshRenderer = mr; break;
                                    case MeshFilter mf: go.m_MeshFilter = mf; break;
                                    case SkinnedMeshRenderer smr: go.m_SkinnedMeshRenderer = smr; break;
                                    case Animator a: go.m_Animator = a; break;
                                    case Animation an: go.m_Animation = an; break;
                                }
                            }
                        }
                    }
                    else if (obj is SpriteAtlas atlas)
                    {
                        foreach (var pptr in atlas.m_PackedSprites)
                        {
                            if (pptr.TryGet(out var sprite))
                            {
                                if (sprite.m_SpriteAtlas.IsNull)
                                    sprite.m_SpriteAtlas.Set(atlas);
                                else
                                {
                                    sprite.m_SpriteAtlas.TryGet(out var old);
                                    if (old != null && old.m_IsVariant)
                                        sprite.m_SpriteAtlas.Set(atlas);
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}
