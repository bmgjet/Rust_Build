using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using RustBuild.Core;
using GameObject = AssetStudio.GameObject;

namespace RustBuild;

// Data that only exists in the Rust SERVER files (File ▸ Server Folder…): server-side components are stripped from
// the client bundles, so a spawner prefab (barrel_spawner, roadsign1spawner, dwellingspawner…) is an empty
// GameObject there. Its SpawnGroup / IndividualSpawner lists are read once from the server's scene bundle and
// cached per server build; the editor then draws the most likely spawned prefab instead of a name label.
// Client-side visuals are also resolved here: trees keep their model in TreeEntity.prefab (a GameObjectRef).
public partial class Main
{
    string _serverRoot = "";   // folder containing RustDedicated.exe (prefs: server/root)
    Dictionary<string, List<(string path, int weight)>> _spawnerMap;   // spawner prefab path → spawnable prefabs
    bool _spawnerScanRunning;

    static string SpawnerCachePath => System.IO.Path.Combine(UserDataDir, "server_spawners.txt");
    string ServerBundlesDir => string.IsNullOrEmpty(_serverRoot) ? null : System.IO.Path.Combine(_serverRoot, "Bundles");
    bool ServerFolderValid => IsServerFolder(_serverRoot);

    static string FilesSignature(string dir)
    {
        if (dir == null || !Directory.Exists(dir)) return "";
        var sb = new System.Text.StringBuilder();
        foreach (var f in Directory.EnumerateFiles(dir, "*.bundle", SearchOption.AllDirectories).OrderBy(x => x, System.StringComparer.OrdinalIgnoreCase))
        {
            var fi = new FileInfo(f);
            sb.Append(fi.Name).Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append(';');
        }
        return System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString())));
    }

    // Load the cached spawner table, or rebuild it in the background when the server files changed.
    void InitServerData()
    {
        if (!ServerFolderValid || _spawnerScanRunning) return;
        string sig = FilesSignature(ServerBundlesDir);
        if (sig == "") return;
        try
        {
            if (File.Exists(SpawnerCachePath))
            {
                var lines = File.ReadAllLines(SpawnerCachePath);
                if (lines.Length > 0 && lines[0] == "sig " + sig)
                {
                    _spawnerMap = ParseSpawnerCache(lines);
                    GD.Print($"[server] spawner table from cache: {_spawnerMap.Count} spawners");
                    return;
                }
            }
        }
        catch (System.Exception ex) { GD.Print($"[server] spawner cache unreadable: {ex.Message}"); }
        _spawnerScanRunning = true;
        string bundles = ServerBundlesDir;
        var clientGuids = bundles != null && this.bundles.GuidToPath != null ? new Dictionary<string, string>(this.bundles.GuidToPath, System.StringComparer.OrdinalIgnoreCase) : null;
        GD.Print("[server] scanning server bundles for spawners…");
        System.Threading.Tasks.Task.Run(() =>
        {
            Dictionary<string, List<(string, int)>> map = null;
            try { map = ScanServerSpawners(bundles, clientGuids); }
            catch (System.Exception ex) { GD.PrintErr($"[server] spawner scan failed: {ex.Message}"); }
            try
            {
                if (map != null && map.Count > 0)
                {
                    var outp = new List<string> { "sig " + sig };
                    foreach (var kv in map) outp.Add(kv.Key + "\t" + string.Join("\t", kv.Value.Select(e => e.Item2 + "|" + e.Item1)));
                    File.WriteAllLines(SpawnerCachePath, outp);
                }
            }
            catch { }
            System.GC.Collect();
            Callable.From(() =>
            {
                _spawnerScanRunning = false;
                if (map == null) return;
                _spawnerMap = map;
                _proxyPathCache.Clear();
                GD.Print($"[server] spawner table built: {map.Count} spawners");
                RefreshProxyVisuals();
            }).CallDeferred();
        });
    }

    static Dictionary<string, List<(string path, int weight)>> ParseSpawnerCache(string[] lines)
    {
        var map = new Dictionary<string, List<(string, int)>>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var parts = line.Split('\t');
            if (parts.Length < 2) continue;
            var l = new List<(string, int)>();
            foreach (var p in parts.Skip(1))
            {
                int bar = p.IndexOf('|');
                if (bar > 0 && int.TryParse(p[..bar], out int w)) l.Add((p[(bar + 1)..], w));
            }
            if (l.Count > 0) map[parts[0]] = l;
        }
        return map;
    }

    // Spawner prefabs live in the server's scene bundle as GameObjects named by their full asset path.
    static Dictionary<string, List<(string path, int weight)>> ScanServerSpawners(string bundlesDir, Dictionary<string, string> clientGuids)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var idx = new BundleIndex();
        foreach (var b in new[] { "shared/content.bundle", "shared/assetscenes.bundle" })
        {
            string f = System.IO.Path.Combine(bundlesDir, b);
            if (File.Exists(f)) idx.LoadBundle(f);
        }
        // asset guids are the same in client and server builds; the server's GameManifest is not in its bundles
        try { idx.BuildStringPoolFromManifest(); } catch { }
        var guids = idx.GuidToPath is { Count: > 0 } g0 ? g0 : clientGuids ?? new Dictionary<string, string>();
        string Path(object field) => field is System.Collections.IDictionary d && d["guid"] is string g && guids.TryGetValue(g, out var p) ? p : null;
        var map = new Dictionary<string, List<(string, int)>>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var sf in idx.Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var info in sf.m_Objects)
            {
                if ((ClassIDType)info.classID != ClassIDType.GameObject) continue;
                if (idx.Manager.LoadObjectByPathID(sf, info.m_PathID) is not GameObject go) continue;
                string nm = go.m_Name ?? "";
                if (!nm.StartsWith("assets/", System.StringComparison.Ordinal) || !nm.EndsWith(".prefab", System.StringComparison.Ordinal)) continue;
                if (map.ContainsKey(nm)) continue;
                go.EnsureLinks();
                var list = new List<(string, int)>();
                foreach (var cp in go.m_Components)
                {
                    if (!cp.TryGet(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                    string cls = ms.m_ClassName;
                    if (cls != "SpawnGroup" && cls != "IndividualSpawner" && !cls.EndsWith("Spawner", System.StringComparison.Ordinal)) continue;
                    System.Collections.Specialized.OrderedDictionary t;
                    try { t = mb.ToType(); } catch { continue; }
                    foreach (System.Collections.DictionaryEntry kv in t)
                    {
                        if (Path(kv.Value) is string p1) list.Add((p1, 1));
                        else if (kv.Value is System.Collections.IList l)
                            foreach (var e in l)
                                if (e is System.Collections.IDictionary ed && Path(ed["prefab"]) is string p2)
                                    list.Add((p2, ed["weight"] is int w ? w : 1));
                    }
                }
                if (list.Count > 0) map[nm] = list;
            }
        }
        GD.Print($"[server] scanned server bundles in {sw.ElapsedMilliseconds} ms: {map.Count} spawners");
        return map;
    }

    // ---------------------------------------------------------------- visual proxies
    // A prefab whose own hierarchy renders nothing can still show what it represents:
    //   • TreeEntity.prefab (client) — the tree model;
    //   • the most likely entry of a server spawner (barrel_spawner → a barrel).
    readonly Dictionary<string, string> _proxyPathCache = new(System.StringComparer.OrdinalIgnoreCase);
    string VisualProxyPath(GameObject go, string path)
    {
        if (path != null && _proxyPathCache.TryGetValue(path, out var cachedP)) return cachedP;
        string r = VisualProxyPathUncached(go, path);
        if (path != null && (r != null || _spawnerMap != null)) _proxyPathCache[path] = r;
        return r;
    }

    string VisualProxyPathUncached(GameObject go, string path)
    {
        if (FerriteReady && FerriteHasPrefab(path) && FerriteEntityModelPath(path) is string fp) return fp;   // FerriteAssets.cs: the stand-in GameObject carries no MonoBehaviours
        if (go != null && go.assetsFile == null && FerriteReady && FerriteHasPrefab(path)) go = ResolveDataGo(path) ?? go;   // … the data shim does (items, corpses, vehicle spawners: ModelRefProxy below)
        if (go != null)
        {
            go.EnsureLinks();
            foreach (var cp in go.m_Components)
            {
                if (!cp.TryGet(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                if (ms.m_ClassName != "TreeEntity" && ms.m_ClassName != "BushEntity" && ms.m_ClassName != "ResourceEntity") continue;
                System.Collections.Specialized.OrderedDictionary t;
                try { t = mb.ToType(); } catch { continue; }
                if (t["prefab"] != null && RefPath(t["prefab"]) is string p) return p;
            }
        }
        if (ModelRefProxy(go, path) is string mref) return mref;   // MissingPrefabFallbacks.cs: items, pickups, corpses, human NPCs, vehicle spawners
        if (_spawnerMap != null && path != null && _spawnerMap.TryGetValue(path, out var list) && list.Count > 0)
            return list.OrderByDescending(e => e.weight).First().path;
        return _spawnerMap == null ? ClientSpawnerGuess(path) : null;   // no server table: name-based guess (MissingModels.cs)
    }

    // Build the proxy model under `root` (instance space). Returns true when something visible was added.
    bool AddVisualProxy(Node3D root, GameObject go, string path, int depth = 0)
    {
        if (depth == 0 && AddSwarmProxy(root, go)) return true;   // PlayModeDoorsBarricades.cs: crab / jellyfish swarms
        string proxy = VisualProxyPath(go, path);
        if (proxy == null || depth > 2) return false;
        var pgo = ResolveDataGo(proxy);
        if (pgo == null) return false;
        var holder = new Node3D { Name = "Proxy" };
        root.AddChild(holder);
        int budget = MaxPrefabGameObjects;
        if (FerriteReady && FerriteHasPrefab(proxy)) FerriteRecurseAt(proxy, holder, true, ref budget);   // FerriteAssets.cs: cooked graph
        else Recurse(pgo, holder, true, ref budget, new HashSet<long>());
        if (CountMeshes(holder) == 0)
        {
            holder.QueueFree(); root.RemoveChild(holder);
            return AddVisualProxy(root, pgo, proxy, depth + 1);   // e.g. a spawner that spawns a spawner
        }
        return true;
    }

    // After the spawner table arrives (or the server folder changes) give label-only instances their proxy model.
    void RefreshProxyVisuals()
    {
        int n = 0;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || ins.Node.GetNodeOrNull("GizmoLabel") == null) continue;
            string path = InstPath(ins);
            var go = path != null ? ResolveDataGo(path) : null;
            BeginInstanceBiome(ins.Node.GlobalPosition.X, ins.Node.GlobalPosition.Z);
            if (!AddVisualProxy(ins.Node, go, path)) continue;
            ins.Node.GetNodeOrNull("GizmoLabel")?.QueueFree();
            ins.Node.GetNodeOrNull("Gizmo")?.QueueFree();
            InvisiblePrefabsDrop(ins);   // InvisiblePrefabs.cs
            n++;
        }
        if (n > 0) GD.Print($"[server] {n} label-only prefabs now show their spawned / referenced model");
    }
}
