using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RustBuild.MapIO;
using RustWorldGen.Data;
using UnityEngine;
using Debug = UnityEngine.Debug;
using NVec3 = System.Numerics.Vector3;

namespace RustWorldGen
{
    /// <summary>A prefab already on the map (Unity space, euler degrees as stored in a .map).</summary>
    public sealed class ExistingPrefab
    {
        public string Path, Category = "Decor";
        public NVec3 Position, Euler, Scale = NVec3.One;
    }

    public sealed class StepRunResult
    {
        /// <summary>Prefabs the steps placed (ids from the prefab source), in placement order.</summary>
        public List<PrefabData> AddedPrefabs = new();
        public List<string> AddedPrefabPaths = new();
        /// <summary>Paths the steps created (roads, rivers, power lines, rails — the order a full run saves them).</summary>
        public List<PathData> AddedPaths = new();
        /// <summary>Existing paths (index into the input list) whose nodes or settings the steps changed.</summary>
        public List<(int index, PathData data)> ChangedPaths = new();
        public WorldGenReport Report;
        public int RegisteredPrefabs, RegisteredMonuments, RegisteredPaths;
        public bool HeightChanged, SplatChanged, BiomeChanged, AlphaChanged, TopologyChanged, WaterChanged;
    }

    /// <summary>
    /// Runs selected world-setup steps on an EXISTING map (the editor's Procedural Manager): the terrain maps wrap the
    /// caller's arrays, existing paths are registered in TerrainMeta.Path (roads/rivers/rails/power lines), existing
    /// monuments/tunnel entrances are spawned so their MonumentInfo / DungeonGridInfo / … register like in the game,
    /// and the placement map is rebuilt from their TerrainPlacementBlocked modifiers and the road/rail widths (as
    /// map editors do). Step i gets seed = Seed + i, the seed it has in a full generation.
    /// </summary>
    public static class StepRunner
    {
        /// <summary>Prefab folders whose prefabs carry nothing later steps look up (skipped when registering).</summary>
        static readonly string[] SkipRegister = { "/autospawn/resource/", "/autospawn/collectable/", "/autospawn/clutter/", "/autospawn/decor/" };
        static readonly string[] KeepRegister = { "/decor/powerline" };

        /// <param name="maps">Terrain maps (library layout), modified in place. Height is required.</param>
        /// <param name="steps">Pipeline indices to run (any order; they run in pipeline order).</param>
        public static StepRunResult Run(WorldGenConfig cfg, IPrefabSource src, TerrainStampMaps maps, IReadOnlyList<ExistingPrefab> prefabs,
            IReadOnlyList<PathData> paths, IEnumerable<int> steps, Action<string, float> progress = null)
        {
            if (maps?.Height == null || maps.HeightRes < 2 || maps.WorldSize <= 0) throw new ArgumentException("no height map");
            src ??= new NullSource();
            var result = new StepRunResult();
            var report = new WorldGenReport();
            result.Report = report;
            var want = new HashSet<int>(steps ?? Enumerable.Empty<int>());
            lock (WorldGenerator.gate)
            {
                var total = Stopwatch.StartNew();
                byte[] biome5 = maps.Biome;
                if (maps.Biome != null && maps.BiomeChannels != 5)
                {
                    int plane = maps.BiomeRes * maps.BiomeRes;
                    biome5 = new byte[plane * 5];
                    Buffer.BlockCopy(maps.Biome, 0, biome5, 0, Math.Min(maps.Biome.Length, plane * maps.BiomeChannels));
                }
                // change detection: hashes before
                ulong hH = Hash(maps.Height), hS = Hash(maps.Splat), hB = Hash(biome5), hA = Hash(maps.Alpha), hT = Hash(maps.Topology), hW = Hash(maps.Water);
                try
                {
                    MessageCache.Clear();
                    WorldGenContext.Source = src;
                    WorldGenContext.Config = cfg;
                    WorldGenContext.ExistingMap = true;
                    WorldGenContext.PathHierarchies = new List<int>();
                    StringPool.Clear();
                    PrefabAttribute.server = new PrefabAttribute.Library(clientside: false, serverside: true);
                    GameManager.server = new GameManager();
                    TerrainMeta.Reset();
                    World.Reset();
                    World.Size = (uint)Math.Round(maps.WorldSize);   // editor maps may exceed the generator's 6000 clamp
                    World.InitSeed(cfg.Seed);
                    World.InitSalt(cfg.Salt);
                    World.Config = cfg.ToWorldConfig();
                    var setupGo = new GameObject("World Setup");
                    var ws = setupGo.AddComponent<WorldSetup>();
                    SingletonComponent<WorldSetup>.Instance = ws;
                    KeepOut.Begin(cfg);
                    EveryMonumentLog.Clear(); MoreMonumentsLog.Clear();
                    TerrainStamper.SetupTerrain(maps, biome5);
                    KeepOut.Rasterize(TerrainMeta.PlacementMap);
                    placementLoaded = maps.Placement != null && TerrainMeta.PlacementMap != null && TerrainMeta.PlacementMap.src.Length == maps.Placement.Length;
                    if (placementLoaded)
                        for (int pi = 0; pi < maps.Placement.Length; pi++) TerrainMeta.PlacementMap.src[pi] = maps.Placement[pi] != 0;
                    IslandMap.Reset();
                    GennyMods.Reset();

                    // the game resets the placement map in GenerateRoadTopology / GenerateRailTopology: steps after that don't see
                    // the road, rail and monument blocking any more (and a dumped placement map already holds what they see)
                    var pipe0 = cfg.Pipeline ?? WorldSetupPipeline.LoadEmbedded();
                    int first = want.Count > 0 ? want.Min() : 0;
                    skipBlocking = placementLoaded || pipe0.Take(Math.Min(first, pipe0.Count)).Any(e => e.Type == "GenerateRoadTopology" || e.Type == "GenerateRailTopology" || e.Type == "ResetPlacementMap");
                    progress?.Invoke("Registering existing paths", 0f);
                    var initialPaths = RegisterPaths(paths, result);
                    progress?.Invoke("Registering existing prefabs", 0.02f);
                    RegisterPrefabs(prefabs, result); skipBlocking = false;
                    UnmarkRemoved(cfg.Removed, prefabs);
                    try { MessageCache.RunPendingStarts(); } catch (Exception ex) { Debug.LogWarning("[steps] Start(): " + ex.Message); }
                    ws.ProceduralObjects.Clear();   // existing prefabs' AddTo*Map objects were applied when they were placed
                    int baseIndex = World.Serialization.world.prefabs.Count;

                    List<PipelineEntry> pipeline = cfg.Pipeline ?? WorldSetupPipeline.LoadEmbedded();
                    var order = want.Where(i => i >= 0 && i < pipeline.Count).OrderBy(i => i).ToList();
                    for (int k = 0; k < order.Count; k++)
                    {
                        int i = order[k];
                        PipelineEntry e = pipeline[i];
                        var sr = new StepReport { Index = i, Type = e.Type, Description = e.Description };
                        report.Steps.Add(sr);
                        cfg.Cancel.ThrowIfCancellationRequested();
                        progress?.Invoke(e.Description, 0.05f + 0.95f * k / Math.Max(1, order.Count));
                        if (!WorldGenerator.ComponentTypes.TryGetValue(e.Type, out Type t)) { sr.Status = "skipped:not ported"; continue; }
                        var child = new GameObject(e.Type);
                        child.transform.SetParent(setupGo.transform, false);
                        var pc = (ProceduralComponent)child.AddComponent(t);
                        var prm = cfg.StepParameters(e, i);
                        FieldBinder.Bind(pc, prm);
                        pc.Parameters = prm;
                        pc.PipelineIndex = i;
                        if (!pc.ShouldRun()) { sr.Status = "skipped:realm"; continue; }
                        int before = World.Serialization.world.prefabs.Count;
                        var sw = Stopwatch.StartNew();
                        var kept = KeepOthers(e.Type, cfg.OnlyPaths);
                        try { GennyMods.BeforeStep(e.Type); WgTrace.Begin(i); var unscale = TuneTerrain.Scale(pc); try { pc.Process((uint)(World.Seed + i)); } finally { unscale?.Invoke(); } WgTrace.End(); sr.Status = "ran"; }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            sr.Status = "failed"; sr.Error = ex.ToString();
                            Debug.LogError($"[steps] #{i} {e.Type} ({e.Description}) failed: {ex}");
                        }
                        finally { kept?.Invoke(); }
                        MessageCache.RunPendingStarts();
                        sr.Seconds = sw.Elapsed.TotalSeconds;
                        sr.PrefabsAdded = World.Serialization.world.prefabs.Count - before;
                    }

                    try { GennyMods.Finish(baseIndex, false); } catch (Exception ex) { Debug.LogError("[steps] MapGenny mods failed: " + ex); }
                    KeepOut.DropLeftovers(World.Serialization.world.prefabs, baseIndex);
                    // results: new prefabs, new + changed paths, maps copied back if a step replaced an array
                    var wp = World.Serialization.world.prefabs;
                    for (int i = baseIndex; i < wp.Count; i++)
                    {
                        result.AddedPrefabs.Add(wp[i]);
                        result.AddedPrefabPaths.Add(StringPool.Get(wp[i].id));
                    }
                    var p = TerrainMeta.Path;
                    foreach (var list in new[] { p.Roads, p.Rivers, p.Powerlines, p.Rails })
                        foreach (var pl in list)
                        {
                            if (initialPaths.TryGetValue(pl, out var orig))
                            {
                                var now = World.PathListToPathData(pl);
                                if (!SamePath(now, orig.data)) result.ChangedPaths.Add((orig.index, now));
                                continue;
                            }
                            result.AddedPaths.Add(World.PathListToPathData(pl));
                        }
                    CopyBack(TerrainMeta.HeightMap, maps.Height);
                    CopyBack(TerrainMeta.SplatMap, maps.Splat);
                    CopyBack(TerrainMeta.BiomeMap, biome5);
                    CopyBack(TerrainMeta.AlphaMap, maps.Alpha);
                    CopyBack(TerrainMeta.TopologyMap, maps.Topology);
                    CopyBack(TerrainMeta.WaterMap, maps.Water);
                    if (biome5 != maps.Biome && maps.Biome != null)
                        Buffer.BlockCopy(biome5, 0, maps.Biome, 0, Math.Min(maps.Biome.Length, maps.BiomeRes * maps.BiomeRes * maps.BiomeChannels));
                    result.HeightChanged = Hash(maps.Height) != hH; result.SplatChanged = Hash(maps.Splat) != hS; result.BiomeChanged = Hash(biome5) != hB;
                    result.AlphaChanged = Hash(maps.Alpha) != hA; result.TopologyChanged = Hash(maps.Topology) != hT; result.WaterChanged = Hash(maps.Water) != hW;
                    return result;
                }
                finally
                {
                    WorldGenContext.ExistingMap = false;
                    report.TotalSeconds = total.Elapsed.TotalSeconds;
                    report.Islands = IslandMap.Last;
                    report.KeepOut = KeepOut.Summary(); KeepOut.End();
                    report.EveryMonument = EveryMonumentLog.Take(); MoreMonumentsLog.Take();
                    TerrainMeta.Reset();
                    SingletonComponent<WorldSetup>.Instance = null;
                    GameManager.server = new GameManager();
                    World.Reset();
                    MessageCache.Clear();
                }
            }
        }

        internal static Dictionary<PathList, (int index, PathData data)> RegisterPaths(IReadOnlyList<PathData> paths, StepRunResult r)
        {
            var initial = new Dictionary<PathList, (int, PathData)>();
            if (paths == null) return initial;
            var p = TerrainMeta.Path;
            for (int i = 0; i < paths.Count; i++)
            {
                PathData pd = paths[i];
                if (pd?.nodes == null || pd.nodes.Length < 2 || string.IsNullOrEmpty(pd.name)) continue;
                PathList pl = World.PathDataToPathList(pd);
                string n = pd.name;
                if (n.StartsWith("Road", StringComparison.OrdinalIgnoreCase))
                {
                    // maps saved without the hierarchy field: main 10 m+, side roads, 4 m trails
                    if (pl.Hierarchy == 0 && pd.width > 0f && pd.width < 10f) pl.Hierarchy = pd.width <= 5f ? 2 : 1;
                    p.AddRoad(pl);
                    if (!skipBlocking) pl.AdjustPlacementMap(pl.Width > 10f ? 24f : 20f);
                }
                else if (n.StartsWith("River", StringComparison.OrdinalIgnoreCase)) p.Rivers.Add(pl);
                else if (n.StartsWith("Rail", StringComparison.OrdinalIgnoreCase)) { p.Rails.Add(pl); if (!skipBlocking) pl.AdjustPlacementMap(20f); }
                else if (n.StartsWith("Powerline", StringComparison.OrdinalIgnoreCase)) p.Powerlines.Add(pl);
                else continue;
                if (WorldGenContext.Config?.JoinExistingPaths == true) JoinNodes(pl);
                initial[pl] = (i, World.PathListToPathData(pl));
                r.RegisteredPaths++;
            }
            return initial;
        }

        // OnlyPaths: a road / rail step sees only the named paths of its kind; the others are put back in their old order afterwards.
        static Action KeepOthers(string type, HashSet<string> only)
        {
            if (only == null) return null;
            var p = TerrainMeta.Path;
            var list = type is "GenerateRoadTerrain" or "GenerateRoadTexture" or "PlaceRoadObjects" ? p.Roads : type is "GenerateRailTerrain" or "GenerateRailTexture" ? p.Rails : null;
            if (list == null) return null;
            var all = list.ToList();
            list.RemoveAll(q => !only.Contains(q.Name));
            PathGuard.Kept.AddRange(all.Where(q => !only.Contains(q.Name)));
            return () => { list.Clear(); list.AddRange(all); PathGuard.Kept.Clear(); };
        }

        // The layout steps join a new path to the path-finder nodes an earlier path was laid with. Paths from a map file (or drawn by
        // hand) have none: give them the cells they run through.
        static void JoinNodes(PathList pl)
        {
            var pts = pl.Path?.Points;
            if (pts == null || pts.Length < 2 || pl.ProcgenStartNode != null) return;
            int res = (int)(World.Size / 7.5f);
            PathFinder.Node first = null, last = null;
            for (int i = 0; i + 1 < pts.Length; i++)
            {
                int n = Math.Max(1, Mathf.CeilToInt((pts[i + 1] - pts[i]).magnitude / 4f));
                for (int k = 0; k <= n; k++)
                {
                    var c = PathFinder.GetPoint(Vector3.Lerp(pts[i], pts[i + 1], (float)k / n), res);
                    if (last != null && last.point == c) continue;
                    var node = new PathFinder.Node(c, 0, 0);
                    if (last == null) first = node; else last.next = node;
                    last = node;
                }
            }
            pl.ProcgenStartNode = first; pl.ProcgenEndNode = last;
        }

        static bool placementLoaded, skipBlocking;

        internal static void RegisterPrefabs(IReadOnlyList<ExistingPrefab> prefabs, StepRunResult r)
        {
            if (prefabs == null) return;
            var cache = new Dictionary<string, Prefab>(StringComparer.OrdinalIgnoreCase);
            foreach (var ep in prefabs)
            {
                string path = ep?.Path;
                if (string.IsNullOrEmpty(path)) continue;
                string lp = path.Replace('\\', '/').ToLowerInvariant();
                if (!lp.StartsWith("assets/bundled/prefabs/autospawn/", StringComparison.Ordinal)) continue;
                if (SkipRegister.Any(s => lp.Contains(s)) && !KeepRegister.Any(s => lp.Contains(s))) continue;
                if (!cache.TryGetValue(lp, out Prefab prefab))
                {
                    prefab = Prefab.Load(StringPool.Get(lp));
                    cache[lp] = prefab = prefab != null && prefab.Object ? prefab : null;
                }
                if (prefab == null) continue;
                Vector3 pos = new Vector3(ep.Position.X, ep.Position.Y, ep.Position.Z);
                Quaternion rot = Quaternion.Euler(ep.Euler.X, ep.Euler.Y, ep.Euler.Z);
                Vector3 scl = new Vector3(ep.Scale.X, ep.Scale.Y, ep.Scale.Z);
                // placement map only (TerrainPlacementBlocked of every prefab); heights/textures are already on the map
                var blocked = PrefabAttribute.server.FindAll<TerrainModifier>(prefab.ID).Where(m => m is TerrainPlacementBlocked).ToArray();
                if (blocked.Length > 0 && !skipBlocking) prefab.Object.transform.ApplyTerrainModifiers(blocked, pos, rot, scl);
                int monBefore = TerrainMeta.Path.Monuments.Count;
                try
                {
                    GameObject go = prefab.Spawn(pos, rot, scl);
                    World.TrackSpawnedPrefab(ep.Category ?? "Decor", go);
                }
                catch (Exception ex) { Debug.LogWarning($"[steps] register {lp}: {ex.Message}"); continue; }
                r.RegisteredPrefabs++;
                if (TerrainMeta.Path.Monuments.Count > monBefore) IslandMap.NoteMonument(lp);
                r.RegisteredMonuments += TerrainMeta.Path.Monuments.Count - monBefore;
            }
        }

        // Marks a placed object leaves in the topology (TerrainTopologyAdd); the rest of a rock's topology follows the terrain.
        const int PlacedMarks = TerrainTopology.DECOR | TerrainTopology.BUILDING | TerrainTopology.CLUTTER;

        static void UnmarkRemoved(IReadOnlyList<ExistingPrefab> removed, IReadOnlyList<ExistingPrefab> left)
        {
            var topo = TerrainMeta.TopologyMap;
            if (removed == null || removed.Count == 0 || topo == null) return;
            var cache = new Dictionary<string, TerrainTopologyAdd[]>(StringComparer.OrdinalIgnoreCase);
            void Each(IReadOnlyList<ExistingPrefab> l, bool add)
            {
                foreach (var ep in l)
                {
                    string lp = ep?.Path?.Replace('\\', '/').ToLowerInvariant();
                    if (lp == null || !lp.StartsWith("assets/bundled/prefabs/autospawn/decor/", StringComparison.Ordinal)) continue;
                    if (!cache.TryGetValue(lp, out var mods))
                    {
                        var p = Prefab.Load(StringPool.Get(lp));
                        cache[lp] = mods = p != null && p.Object ? PrefabAttribute.server.FindAll<TerrainModifier>(p.ID).OfType<TerrainTopologyAdd>().Where(m => ((int)m.TopologyType & PlacedMarks) != 0).ToArray() : Array.Empty<TerrainTopologyAdd>();
                    }
                    Vector3 pos = new Vector3(ep.Position.X, ep.Position.Y, ep.Position.Z), scl = new Vector3(ep.Scale.X, ep.Scale.Y, ep.Scale.Z);
                    Quaternion rot = Quaternion.Euler(ep.Euler.X, ep.Euler.Y, ep.Euler.Z);
                    foreach (var m in mods)
                    {
                        Vector3 at = pos + rot * Vector3.Scale(m.worldPosition, scl); int mask = (int)m.TopologyType & PlacedMarks;
                        if (add) topo.AddTopology(at, mask, scl.y * m.Radius, scl.y * m.Fade); else topo.RemoveTopology(at, mask, scl.y * m.Radius, scl.y * m.Fade);
                    }
                }
            }
            Each(removed, false);
            if (left != null) Each(left, true);   // the decor that stays keeps its marks
            Debug.Log($"[steps] topology marks of {removed.Count} removed prefab(s) taken back");
        }

        static bool SamePath(PathData a, PathData b)
        {
            if (a.nodes.Length != b.nodes.Length || a.width != b.width || a.splat != b.splat || a.topology != b.topology || a.start != b.start || a.end != b.end) return false;
            for (int i = 0; i < a.nodes.Length; i++)
                if (Math.Abs(a.nodes[i].x - b.nodes[i].x) > 1e-3f || Math.Abs(a.nodes[i].y - b.nodes[i].y) > 1e-3f || Math.Abs(a.nodes[i].z - b.nodes[i].z) > 1e-3f) return false;
            return true;
        }

        static void CopyBack<T>(TerrainMap<T> map, T[] dst) where T : unmanaged
        {
            if (map == null || dst == null) return;
            T[] cur = map.dst.Array ?? map.src.Array;
            if (cur != null && !ReferenceEquals(cur, dst) && cur.Length == dst.Length) Array.Copy(cur, dst, dst.Length);
        }

        static ulong Hash<T>(T[] a) where T : unmanaged
        {
            if (a == null) return 0;
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<T>(a));
            ulong h = 14695981039346656037UL;
            var longs = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(bytes);
            foreach (ulong v in longs) { h ^= v; h *= 1099511628211UL; }
            for (int i = longs.Length * 8; i < bytes.Length; i++) { h ^= bytes[i]; h *= 1099511628211UL; }
            return h;
        }

        sealed class NullSource : IPrefabSource
        {
            public IReadOnlyList<string> PrefabsInFolder(string folder) => Array.Empty<string>();
            public PrefabAsset Load(string path) => null;
            public RustWorldGen.Data.TextureData LoadTexture(object textureField) => null;
            public uint Id(string path) => 0;
            public string GuidToPath(string guid) => null;
        }
    }
}
