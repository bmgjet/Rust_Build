using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using RustBuild.Core;
using GameObject = AssetStudio.GameObject;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// What a monument spawns on the server (desert_military_base_a–d: MLRSSpawner = IndividualSpawner, DwellingSpawner_Desert_
// Double/_Single = SpawnGroups that fill every SpaceCheckingSpawnPoint once with a weighted pick of desert_dwelling_*
// prefabs, preventDuplicates; each dwelling then runs its own NPCSpawner / crate / barrel groups). Those components exist
// only in the SERVER bundles, so the editor showed an empty lot. The spawn plan of every monument with one-time spawners
// (forceInitialSpawn + infinite respawn delay, or IndividualSpawner.oneTimeSpawner) is read from the server's asset scenes
// (File ▸ Server Folder; cached per server build) or, without a server folder, from the copy shipped in data/.
// The inspector Layout row cycles seeded fills made with the server's own algorithm (SpawnGroup.GetPrefab/GetSpawnPoint);
// layout 0 is the empty lot. View-only: the map file stores only the monument (the server rolls its own fill).
public partial class Main
{
    sealed class SpawnSet
    {
        public bool OneTime, NoDup; public int MaxPop; public string Name = "";
        public readonly List<(string path, int w)> Prefabs = new();
        public readonly List<Transform3D> Points = new();   // Godot space, relative to the prefab root
    }

    Dictionary<string, List<SpawnSet>> _monSpawns;           // prefab path -> its spawners (monuments + what they spawn)
    readonly HashSet<string> _layoutMonuments = new(System.StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<Inst, int> _spawnLayoutOf = new();
    string _monSpawnRootSeen; bool _monSpawnScanRunning; string _monSpawnSource = "";
    int _spawnScan;
    public const int SpawnLayoutCount = 8;
    const string MonSpawnFile = "monument_spawns.txt";
    static string MonSpawnCachePath => System.IO.Path.Combine(UserDataDir, "server_" + MonSpawnFile);

    static readonly HashSet<string> SpawnGroupClasses = new() { "SpawnGroup", "NPCSpawner", "GameModeSpawnGroup", "JunkPileWaterSpawner", "SingleSpawn" };

    bool HasSpawnLayout(string path) => path != null && _layoutMonuments.Contains(path);
    int SpawnLayoutOf(Inst ins) => _spawnLayoutOf.TryGetValue(ins, out var k) ? k : 1;

    // ------------------------------------------------------------------ table (server scan / cache / embedded copy)
    void InitMonumentSpawns()
    {
        _monSpawnRootSeen = _serverRoot ?? "";
        if (ServerFolderValid && !_monSpawnScanRunning)
        {
            string sig = FilesSignature(ServerBundlesDir);
            try
            {
                if (sig != "" && File.Exists(MonSpawnCachePath) && ReadServerEntityCache(sig) is { } entCache)   // ServerEntities.cs: same scan
                {
                    var lines = File.ReadAllLines(MonSpawnCachePath);
                    if (lines.Length > 0 && lines[0] == "sig " + sig) { SetMonumentSpawns(ParseMonSpawns(lines), "server cache"); SetServerEntities(entCache, "server cache"); return; }
                }
            }
            catch (System.Exception ex) { GD.Print($"[spawns] cache unreadable: {ex.Message}"); }
            if (sig != "")
            {
                _monSpawnScanRunning = true;
                string dir = ServerBundlesDir;
                var clientGuids = bundles?.GuidToPath != null ? new Dictionary<string, string>(bundles.GuidToPath, System.StringComparer.OrdinalIgnoreCase) : null;
                GD.Print("[spawns] scanning server bundles for monument spawners…");
                System.Threading.Tasks.Task.Run(() =>
                {
                    Dictionary<string, List<SpawnSet>> map = null;
                    var ents = new Dictionary<string, List<SrvEnt>>(System.StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        map = ScanMonumentSpawns(dir, clientGuids, ents);
                        File.WriteAllLines(MonSpawnCachePath, SerializeMonSpawns(map, "sig " + sig));
                        File.WriteAllLines(SrvEntCachePath, SerializeServerEntities(ents, "sig " + sig));
                    }
                    catch (System.Exception ex) { GD.PrintErr($"[spawns] scan failed: {ex.Message}"); }
                    System.GC.Collect();
                    Callable.From(() => { _monSpawnScanRunning = false; if (map != null) { SetMonumentSpawns(map, "server scan"); SetServerEntities(ents, "server scan"); } }).CallDeferred();
                });
            }
        }
        if (_monSpawns == null)
        {
            string emb = EmbeddedFile(MonSpawnFile);
            if (emb != null && File.Exists(emb)) SetMonumentSpawns(ParseMonSpawns(File.ReadAllLines(emb)), "embedded");
        }
    }

    void SetMonumentSpawns(Dictionary<string, List<SpawnSet>> map, string source)
    {
        _monSpawns = map; _monSpawnSource = source;
        _layoutMonuments.Clear();
        // a layout = a one-time spawner with a real choice of structures (dwellings), not only NPC spawners
        foreach (var kv in map)
            if (kv.Key.Contains("/monument/") && kv.Value.Any(s => s.OneTime && s.Prefabs.Count(e => !e.path.Contains("/rust.ai/agents/")) >= 2)) _layoutMonuments.Add(kv.Key);
        _layoutFor = null;   // refresh the inspector row
        GD.Print($"[spawns] {map.Count} spawner prefabs, {_layoutMonuments.Count} monuments with spawn layouts ({source})");
    }

    static List<string> SerializeMonSpawns(Dictionary<string, List<SpawnSet>> map, string header)
    {
        var o = new List<string> { header };
        var ic = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var kv in map.OrderBy(k => k.Key, System.StringComparer.Ordinal))
        {
            o.Add("P\t" + kv.Key);
            foreach (var s in kv.Value)
            {
                o.Add($"S\t{(s.OneTime ? 1 : 0)}\t{s.MaxPop}\t{(s.NoDup ? 1 : 0)}\t{s.Name}\t" + string.Join("\t", s.Prefabs.Select(p => p.w + "|" + p.path)));
                foreach (var t in s.Points)
                {
                    var q = t.Basis.GetRotationQuaternion();
                    o.Add(string.Format(ic, "T\t{0:0.###}\t{1:0.###}\t{2:0.###}\t{3:0.#####}\t{4:0.#####}\t{5:0.#####}\t{6:0.#####}", t.Origin.X, t.Origin.Y, t.Origin.Z, q.X, q.Y, q.Z, q.W));
                }
            }
        }
        return o;
    }

    static Dictionary<string, List<SpawnSet>> ParseMonSpawns(string[] lines)
    {
        var map = new Dictionary<string, List<SpawnSet>>(System.StringComparer.OrdinalIgnoreCase);
        var ic = System.Globalization.CultureInfo.InvariantCulture;
        List<SpawnSet> cur = null; SpawnSet set = null;
        foreach (var line in lines)
        {
            var f = line.Split('\t');
            if (f[0] == "P" && f.Length > 1) { map[f[1]] = cur = new List<SpawnSet>(); set = null; }
            else if (f[0] == "S" && cur != null && f.Length >= 5)
            {
                set = new SpawnSet { OneTime = f[1] == "1", MaxPop = int.Parse(f[2], ic), NoDup = f[3] == "1", Name = f[4] };
                for (int i = 5; i < f.Length; i++) { int bar = f[i].IndexOf('|'); if (bar > 0 && int.TryParse(f[i][..bar], out int w)) set.Prefabs.Add((f[i][(bar + 1)..], w)); }
                cur.Add(set);
            }
            else if (f[0] == "T" && set != null && f.Length >= 8)
            {
                float F(int i) => float.Parse(f[i], ic);
                set.Points.Add(new Transform3D(new Basis(new Godot.Quaternion(F(4), F(5), F(6), F(7)).Normalized()), new Vector3(F(1), F(2), F(3))));
            }
        }
        return map;
    }

    // Server asset scenes: every prefab root ("assets/…prefab") with SpawnGroup-family / IndividualSpawner components.
    // Kept: monuments with a one-time spawner, plus (two levels deep) the prefabs those spawn that have spawners themselves.
    // `ents` (optional) gets every /autospawn/ prefab's nested server entities (ServerEntities.cs).
    static Dictionary<string, List<SpawnSet>> ScanMonumentSpawns(string bundlesDir, Dictionary<string, string> clientGuids, Dictionary<string, List<SrvEnt>> ents = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var idx = new BundleIndex();
        foreach (var b in new[] { "shared/content.bundle", "shared/assetscenes.bundle" })
        {
            string f = System.IO.Path.Combine(bundlesDir, b);
            if (File.Exists(f)) idx.LoadBundle(f);
        }
        StringPool spool = null;
        try { spool = idx.BuildStringPoolFromManifest(); } catch { }
        var guids = idx.GuidToPath is { Count: > 0 } g0 ? g0 : clientGuids ?? new Dictionary<string, string>();
        string Ref(object field) => field is System.Collections.IDictionary d && d.Contains("guid") && d["guid"] is string g && guids.TryGetValue(g, out var p) ? p : null;
        static float Fl(System.Collections.IDictionary t, string k, float def) { try { return t.Contains(k) ? System.Convert.ToSingle(t[k], System.Globalization.CultureInfo.InvariantCulture) : def; } catch { return def; } }
        static int In(System.Collections.IDictionary t, string k, int def) { try { return t.Contains(k) ? System.Convert.ToInt32(t[k]) : def; } catch { return def; } }
        static string Cls(Component c) => c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) ? ms.m_ClassName : null;

        var all = new Dictionary<string, List<SpawnSet>>(System.StringComparer.OrdinalIgnoreCase);
        void Points(GameObject go, Transform3D xf, bool self, List<Transform3D> pts)
        {
            go.EnsureLinks();
            var t = go.m_Transform;
            if (t == null || (!self && !go.m_IsActive)) return;
            var here = self ? xf : xf * LocalTransform(t);
            foreach (var cp in go.m_Components)
                if (cp.TryGet(out var c) && Cls(c) is string cl && cl.EndsWith("SpawnPoint", System.StringComparison.Ordinal)) { pts.Add(here.Orthonormalized()); break; }
            foreach (var ch in t.m_Children)
                if (ch.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Points(cg, here, false, pts);
        }
        void Walk(GameObject go, Transform3D xf, bool isRoot, List<SpawnSet> sets, int depth)
        {
            if (go == null || depth > 64) return;
            go.EnsureLinks();
            var t = go.m_Transform;
            if (t == null || (!isRoot && !go.m_IsActive)) return;
            var here = isRoot ? Transform3D.Identity : xf * LocalTransform(t);
            foreach (var cp in go.m_Components)
            {
                if (!cp.TryGet(out var c) || Cls(c) is not string cl) continue;
                bool grp = SpawnGroupClasses.Contains(cl), ind = cl == "IndividualSpawner";
                if (!grp && !ind) continue;
                System.Collections.Specialized.OrderedDictionary f;
                try { f = ((MonoBehaviour)c).ToType(); } catch { continue; }
                var s = new SpawnSet { Name = go.m_Name ?? "" };
                if (ind)
                {
                    if (Ref(f["entityPrefab"]) is not string p) continue;
                    s.Prefabs.Add((p, 1)); s.Points.Add(here.Orthonormalized()); s.MaxPop = 1;
                    s.OneTime = In(f, "oneTimeSpawner", 0) != 0;
                }
                else
                {
                    if (f["prefabs"] is System.Collections.IList l)
                        foreach (var e in l)
                            if (e is System.Collections.IDictionary ed && Ref(ed["prefab"]) is string p2) s.Prefabs.Add((p2, In(ed, "weight", 1)));
                    if (s.Prefabs.Count == 0 || In(f, "isSpawnerActive", 1) == 0) continue;
                    s.MaxPop = System.Math.Max(1, In(f, "maxPopulation", 1));
                    s.NoDup = In(f, "preventDuplicates", 0) != 0;
                    s.OneTime = In(f, "forceInitialSpawn", 0) != 0 && !float.IsFinite(Fl(f, "respawnDelayMin", 0f));
                    Points(go, here, true, s.Points);
                    if (s.Points.Count == 0) continue;
                }
                sets.Add(s);
            }
            foreach (var ch in t.m_Children)
                if (ch.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, here, false, sets, depth + 1);
        }
        foreach (var sf in idx.Manager.assetsFileList)
        {
            if (!sf.fileName.StartsWith("BuildPlayer-AssetScene-", System.StringComparison.OrdinalIgnoreCase)) continue;
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var info in sf.m_Objects)
            {
                if ((ClassIDType)info.classID != ClassIDType.GameObject) continue;
                if (idx.Manager.LoadObjectByPathID(sf, info.m_PathID) is not GameObject go) continue;
                string nm = go.m_Name ?? "";
                if (!nm.StartsWith("assets/", System.StringComparison.Ordinal) || !nm.EndsWith(".prefab", System.StringComparison.Ordinal) || all.ContainsKey(nm)) continue;
                var sets = new List<SpawnSet>();
                Walk(go, Transform3D.Identity, true, sets, 0);
                if (sets.Count > 0) all[nm] = sets;
                if (ents != null && nm.Contains("/autospawn/", System.StringComparison.Ordinal) && !ents.ContainsKey(nm) && ScanServerEntities(go, spool) is { Count: > 0 } el) ents[nm] = el;
            }
        }
        var keep = new Dictionary<string, List<SpawnSet>>(System.StringComparer.OrdinalIgnoreCase);
        var frontier = all.Where(kv => kv.Key.Contains("/monument/") && kv.Value.Any(s => s.OneTime)).Select(kv => kv.Key).ToList();
        for (int d = 0; d < 3 && frontier.Count > 0; d++)
        {
            var next = new List<string>();
            foreach (var p in frontier)
            {
                if (keep.ContainsKey(p) || !all.TryGetValue(p, out var sets)) continue;
                keep[p] = sets;
                foreach (var s in sets) if (d == 0 ? s.OneTime : true) foreach (var e in s.Prefabs) next.Add(e.path);
            }
            frontier = next;
        }
        GD.Print($"[spawns] scanned server asset scenes in {sw.ElapsedMilliseconds} ms: {all.Count} prefabs with spawners, kept {keep.Count}");
        return keep;
    }

    // ------------------------------------------------------------------ fill (server algorithm, seeded per layout)
    static uint Fnv(string s) { uint h = 2166136261; foreach (char c in s) { h ^= c; h *= 16777619; } return h; }

    // Spawned (path, transform relative to the monument root). Top level: the monument's one-time spawners; below that
    // every spawner of the spawned prefab (dwelling NPCs, crates, barrels), up to two levels.
    List<(string path, Transform3D xf)> PlanSpawnLayout(string path, int layout)
    {
        var res = new List<(string, Transform3D)>();
        if (layout <= 0 || _monSpawns == null || !_monSpawns.TryGetValue(path, out var top)) return res;
        var rng = new System.Random((int)(Fnv(path.ToLowerInvariant()) ^ (uint)(layout * 7919)));
        void Fill(List<SpawnSet> sets, Transform3D at, bool onlyOneTime, int depth)
        {
            foreach (var s in sets)
            {
                if (onlyOneTime && !s.OneTime) continue;
                var used = new bool[s.Points.Count]; var spawned = new HashSet<string>();
                int n = System.Math.Min(s.MaxPop, s.Points.Count);
                for (int i = 0; i < n; i++)
                {
                    // SpawnGroup.GetPrefab: weighted pick, prefabs already spawned weigh 0 with preventDuplicates
                    double total = s.Prefabs.Sum(e => s.NoDup && spawned.Contains(e.path) ? 0 : e.w);
                    if (total <= 0) break;
                    double r = rng.NextDouble() * total; string pick = s.Prefabs[^1].path;
                    foreach (var e in s.Prefabs) { int w = s.NoDup && spawned.Contains(e.path) ? 0 : e.w; if ((r -= w) <= 0) { pick = e.path; break; } }
                    // GetSpawnPoint: random start, first free point
                    int start = rng.Next(s.Points.Count), j = -1;
                    for (int k = 0; k < s.Points.Count; k++) if (!used[(start + k) % s.Points.Count]) { j = (start + k) % s.Points.Count; break; }
                    if (j < 0) break;
                    used[j] = true; spawned.Add(pick);
                    var xf = at * s.Points[j];
                    res.Add((pick, xf));
                    if (depth < 2 && _monSpawns.TryGetValue(pick, out var sub)) Fill(sub, xf, false, depth + 1);
                }
            }
        }
        Fill(top, Transform3D.Identity, true, 0);
        return res;
    }

    // Build (or clear, layout 0) the spawned content under the instance node ("SpawnLayout").
    void BuildSpawnLayout(Inst ins, int layout)
    {
        InstGeoDirty(ins);   // PickCache.cs: children change
        var old = ins.Node.GetNodeOrNull("SpawnLayout");
        if (old != null) { ins.Node.RemoveChild(old); old.QueueFree(); }
        ins.Node.SetMeta("spawn_layout", layout);
        if (layout <= 0) return;
        string path = InstPath(ins);
        var holder = new Node3D { Name = "SpawnLayout" };
        var gp = ins.Node.GlobalPosition;
        int n = 0, markers = 0;
        foreach (var (p, xf) in PlanSpawnLayout(path, layout))
        {
            var go = ResolveDataGo(p);
            var node = new Node3D { Name = System.IO.Path.GetFileNameWithoutExtension(p), Transform = xf };
            node.SetMeta("spawn_path", p);
            holder.AddChild(node);
            if (go != null)
            {
                BeginInstanceBiome(gp.X, gp.Z);
                int budget = MaxPrefabGameObjects;
                Recurse(go, node, true, ref budget, new HashSet<long>());
                DedupeOverlaps(node);
                if (CountMeshes(node) == 0) AddVisualProxy(node, go, p);
                if (CountMeshes(node) == 0) AddNpcModel(node, p);   // MaterialsFoliageWater.cs: NPCs wear their loadout
            }
            if (CountMeshes(node) == 0) { AddPrefabGizmo(node, p); markers++; }
            n++;
        }
        ins.Node.AddChild(holder);
        GD.Print($"[spawns] {System.IO.Path.GetFileName(path)} layout {layout}: {n} spawned, {n - markers} with models, {markers} markers");
        _layoutFor = null;
    }

    // Called from LayoutRowTick: give monuments their spawned content (round robin, one build per frame).
    void SpawnLayoutTick()
    {
        if (_monSpawnRootSeen != (_serverRoot ?? "") && bundles != null) InitMonumentSpawns();
        if (_monSpawns == null || _layoutMonuments.Count == 0 || instances.Count == 0) return;
        int n = SweepCount(instances.Count, GetProcessDeltaTime(), 1.5, 50, 500);   // BackgroundSaver.cs
        for (int k = 0; k < n; k++)
        {
            if (_spawnScan >= instances.Count) _spawnScan = 0;
            var ins = instances[_spawnScan++];
            if (!InstAlive(ins) || !HasSpawnLayout(InstPath(ins))) continue;
            int want = SpawnLayoutOf(ins);
            if (ins.Node.HasMeta("spawn_layout") && (int)ins.Node.GetMeta("spawn_layout") == want) continue;
            BuildSpawnLayout(ins, want);
            return;
        }
    }

    bool CycleSpawnLayout(Inst ins, int dir)
    {
        if (!InstAlive(ins) || !HasSpawnLayout(InstPath(ins))) return false;
        int k = ((SpawnLayoutOf(ins) + dir) % (SpawnLayoutCount + 1) + SpawnLayoutCount + 1) % (SpawnLayoutCount + 1);   // 1..N, 0 = empty lot
        _spawnLayoutOf[ins] = k;
        BuildSpawnLayout(ins, k);
        GD.Print($"[spawns] {System.IO.Path.GetFileName(InstPath(ins))} layout {k}");
        return true;
    }

    string SpawnLayoutLabel(Inst ins) { int k = SpawnLayoutOf(ins); return k == 0 ? $"Empty lot  (0/{SpawnLayoutCount})" : $"Spawns {k}/{SpawnLayoutCount}"; }



}
