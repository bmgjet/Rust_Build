using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using RustBuild.MapIO;
using RustWorldGen.Data;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace RustWorldGen
{
    /// <summary>Generation settings: world size/seed plus the game's WorldConfig knobs and per-step switches.</summary>
    public sealed class WorldGenConfig
    {
        public uint Size = 4500;
        public uint Seed = 12345;
        public uint Salt = 0;

        // WorldConfig (world.configstring) knobs; defaults = the game's defaults
        public float PercentageTier0 = 0.3f, PercentageTier1 = 0.3f, PercentageTier2 = 0.4f;
        public float PercentageBiomeArid = 0.4f, PercentageBiomeTemperate = 0.15f, PercentageBiomeTundra = 0.15f, PercentageBiomeArctic = 0.3f;
        public float PercentageBiomeJungle = 0.5f;
        public bool MainRoads = true, SideRoads = true, Trails = true, Rivers = true, Powerlines = true;
        public bool AboveGroundRails = true, BelowGroundRails = true, UnderwaterLabs = true;
        public List<string> PrefabBlacklist = new();
        public List<string> PrefabWhitelist = new();

        /// <summary>
        /// Apply the game's world.configstring normalisation (percentages divided by their sums). The game only
        /// does this when a custom config is supplied; null = auto (only when a knob differs from the default).
        /// </summary>
        public bool? NormalizeLikeConfigString;

        /// <summary>Steps to skip, matched against pipeline type, description, or "#index".</summary>
        public HashSet<string> DisabledSteps = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Pipeline override (null = embedded worldsetup.json).</summary>
        public List<PipelineEntry> Pipeline;
        /// <summary>Terrain base height (TerrainMeta.Position.y). Rust's procedural terrain spans -500..500.</summary>
        public float TerrainBaseY = -500f;
        /// <summary>Tunables (TuneRegistry keys) that replace the game's hard-coded constants; missing = game default.</summary>
        public Dictionary<string, double> Tuning = new(StringComparer.Ordinal);
        /// <summary>Step parameter overrides: pipeline index -> dotted parameter path -> value (see StepParams).</summary>
        public Dictionary<int, Dictionary<string, string>> StepOverrides = new();
        /// <summary>Text settings (MapGenny ads.compound / ads.gate1 / ads.gate2 / ads.bandit advert text).</summary>
        public Dictionary<string, string> Text = new(StringComparer.Ordinal);
        /// <summary>Multi Island: monuments placed at most once on the whole map (prefab names; "harbor" = harbor_1, harbor_2 …).</summary>
        public List<string> UniqueMonuments = new(IslandMap.DefaultUnique);
        /// <summary>Replaces the generated height map after the Height Map step: res -> heights (library layout, res*res), null = keep.</summary>
        public Func<int, short[]> CustomHeight;
        /// <summary>Cancels a running generation / step run (checked between steps and inside the long ones): OperationCanceledException.</summary>
        public System.Threading.CancellationToken Cancel;
        /// <summary>procmon24: areas procedural prefabs and paths keep out of (fixed-position custom prefabs).</summary>
        public List<KeepOutArea> KeepOuts = new();
        /// <summary>StepRunner: new roads, rails and power lines may join the paths already on the map (else they only join each other).</summary>
        public bool JoinExistingPaths;
        /// <summary>StepRunner: the road and rail Terrain / Texture steps and Road Objects work on the paths with these names only (null = all).</summary>
        public HashSet<string> OnlyPaths;
        /// <summary>StepRunner: earlier generated prefabs no longer on the map; their topology marks are taken back first.</summary>
        public List<ExistingPrefab> Removed = new();

        /// <summary>The parameters step <paramref name="index"/> runs with (pipeline values + overrides).</summary>
        public Dictionary<string, object> StepParameters(PipelineEntry e, int index) =>
            StepOverrides != null && StepOverrides.TryGetValue(index, out var o) ? StepParams.Apply(e.Parameters, o) : e.Parameters;

        internal bool IsStepDisabled(PipelineEntry e, int index) =>
            DisabledSteps.Contains(e.Type) || DisabledSteps.Contains(e.Description) || DisabledSteps.Contains("#" + index);

        internal WorldConfig ToWorldConfig()
        {
            var data = new WorldConfig
            {
                PercentageTier0 = PercentageTier0, PercentageTier1 = PercentageTier1, PercentageTier2 = PercentageTier2,
                PercentageBiomeArid = PercentageBiomeArid, PercentageBiomeTemperate = PercentageBiomeTemperate,
                PercentageBiomeTundra = PercentageBiomeTundra, PercentageBiomeArctic = PercentageBiomeArctic,
                PercentageBiomeJungle = PercentageBiomeJungle,
                MainRoads = MainRoads, SideRoads = SideRoads, Trails = Trails, Rivers = Rivers, Powerlines = Powerlines,
                AboveGroundRails = AboveGroundRails, BelowGroundRails = BelowGroundRails, UnderwaterLabs = UnderwaterLabs,
                PrefabBlacklist = new List<string>(PrefabBlacklist), PrefabWhitelist = new List<string>(PrefabWhitelist),
            };
            var def = new WorldConfig();
            bool custom = NormalizeLikeConfigString ?? (
                data.PercentageTier0 != def.PercentageTier0 || data.PercentageTier1 != def.PercentageTier1 || data.PercentageTier2 != def.PercentageTier2 ||
                data.PercentageBiomeArid != def.PercentageBiomeArid || data.PercentageBiomeTemperate != def.PercentageBiomeTemperate ||
                data.PercentageBiomeTundra != def.PercentageBiomeTundra || data.PercentageBiomeArctic != def.PercentageBiomeArctic);
            if (!custom) return data;
            var cfg = new WorldConfig();
            cfg.LoadFromWorldConfig(data);
            cfg.PercentageBiomeJungle = data.PercentageBiomeJungle;
            return cfg;
        }
    }

    /// <summary>Per-step outcome of a run.</summary>
    public sealed class StepReport
    {
        public int Index;
        public string Type, Description;
        public string Status;   // "ran", "skipped:not ported", "skipped:disabled", "skipped:realm", "failed"
        public double Seconds;
        public string Error;
        public int PrefabsAdded;
    }

    public sealed class WorldGenReport
    {
        public readonly List<StepReport> Steps = new();
        /// <summary>Hierarchy of each WorldData.paths entry (same order). Not representable in RustBuild.MapIO's PathData.</summary>
        public List<int> PathHierarchies = new();
        public double TotalSeconds;
        /// <summary>Islands found by Multi Island (empty when it was off or never needed).</summary>
        public List<Island> Islands = new();
        /// <summary>procmon24: what each keep-out area kept out (empty without areas).</summary>
        public List<string> KeepOut = new();
        /// <summary>proc26: what "every monument" placed, relaxed or flattened.</summary>
        public List<string> EveryMonument = new();
    }

    /// <summary>Ambient state of the running generation (statics in the game; one generation at a time).</summary>
    public static class WorldGenContext
    {
        public static IPrefabSource Source { get; internal set; }
        public static WorldGenConfig Config { get; internal set; }
        internal static List<int> PathHierarchies = new();
        /// <summary>Steps run on a map that is already built (StepRunner).</summary>
        internal static bool ExistingMap;
        /// <summary>Which topology a ...side step spreads from. The game spreads the main bit and the side bit together, which is fine once; run
        /// again on the same map the strip would grow by its full width every time, so there only the main bit counts.</summary>
        internal static int SpreadMask(int game, int main) => ExistingMap ? main : game;
    }

    /// <summary>
    /// Runs Rust's world setup pipeline: creates the terrain, then executes every ProceduralComponent in
    /// worldsetup.json order (seed = World.Seed + index), and returns the serialized world (maps, prefabs, paths).
    /// </summary>
    public static class WorldGenerator
    {
        internal static readonly object gate = new();   // also taken by TerrainStamper (same static game state)
        static Dictionary<string, Type> componentTypes;

        public static WorldGenReport LastReport { get; private set; }

        /// <summary>All registered ProceduralComponent implementations by pipeline name.</summary>
        public static IReadOnlyDictionary<string, Type> ComponentTypes
        {
            get
            {
                if (componentTypes != null) return componentTypes;
                var d = new Dictionary<string, Type>(StringComparer.Ordinal);
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] types;
                    try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                    foreach (var t in types)
                    {
                        if (t.IsAbstract || !typeof(ProceduralComponent).IsAssignableFrom(t)) continue;
                        if (!d.ContainsKey(t.Name)) d[t.Name] = t;
                        foreach (var a in t.GetCustomAttributes<WorldGenComponentAttribute>()) d[a.Name] = t;
                    }
                }
                return componentTypes = d;
            }
        }

        public static WorldData Generate(WorldGenConfig cfg, IPrefabSource src, Action<string, float> progress = null)
        {
            lock (gate)
            {
                var report = new WorldGenReport();
                var total = Stopwatch.StartNew();
                try
                {
                    Setup(cfg, src);
                    List<PipelineEntry> pipeline = cfg.Pipeline ?? WorldSetupPipeline.LoadEmbedded();
                    var setupGo = new GameObject("World Setup");
                    var ws = setupGo.AddComponent<WorldSetup>();
                    SingletonComponent<WorldSetup>.Instance = ws;

                    // instantiate all steps first (like the prefab's components), then run them in order
                    var steps = new ProceduralComponent[pipeline.Count];
                    for (int i = 0; i < pipeline.Count; i++)
                    {
                        if (!ComponentTypes.TryGetValue(pipeline[i].Type, out Type t)) continue;
                        var child = new GameObject(pipeline[i].Type);
                        child.transform.SetParent(setupGo.transform, false);
                        var pc = (ProceduralComponent)child.AddComponent(t);
                        var prm = cfg.StepParameters(pipeline[i], i);
                        FieldBinder.Bind(pc, prm);
                        pc.Parameters = prm;
                        pc.PipelineIndex = i;
                        steps[i] = pc;
                    }

                    for (int i = 0; i < pipeline.Count; i++)
                    {
                        PipelineEntry e = pipeline[i];
                        var sr = new StepReport { Index = i, Type = e.Type, Description = e.Description };
                        report.Steps.Add(sr);
                        cfg.Cancel.ThrowIfCancellationRequested();
                        progress?.Invoke(e.Description, (float)i / pipeline.Count);
                        if (cfg.IsStepDisabled(e, i)) { sr.Status = "skipped:disabled"; continue; }
                        ProceduralComponent pc = steps[i];
                        if (pc == null) { sr.Status = "skipped:not ported"; Debug.Log($"[worldgen] skip #{i} {e.Type} ({e.Description}): not ported"); continue; }
                        if (!pc.ShouldRun()) { sr.Status = "skipped:realm"; continue; }
                        uint seed = (uint)(World.Seed + i);
                        int prefabsBefore = World.Serialization.world.prefabs.Count;
                        var sw = Stopwatch.StartNew();
                        try
                        {
                            GennyMods.BeforeStep(e.Type);
                            WgTrace.DumpBefore(i);
                            WgTrace.Begin(i);
                            var unscale = TuneTerrain.Scale(pc);   // proc26: decor / cliff density
                            try { pc.Process(seed); } finally { unscale?.Invoke(); }
                            WgTrace.End();
                            sr.Status = "ran";
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            sr.Status = "failed";
                            sr.Error = ex.ToString();
                            Debug.LogError($"[worldgen] #{i} {e.Type} ({e.Description}) failed: {ex}");
                        }
                        UnityEngine.MessageCache.RunPendingStarts();
                        sr.Seconds = sw.Elapsed.TotalSeconds;
                        sr.PrefabsAdded = World.Serialization.world.prefabs.Count - prefabsBefore;
                    }
                    try { GennyMods.Finish(0, true); } catch (Exception ex) { Debug.LogError("[worldgen] MapGenny mods failed: " + ex); }
                    KeepOut.DropLeftovers(World.Serialization.world.prefabs, 0);
                    progress?.Invoke("Saving World", 1f);

                    if (World.Serialization.GetMap("height") == null)   // proc26: a run stopped before Terrain Textures (early road tunnels) still saves its terrain
                        new GameObject("GenerateTextures").AddComponent<GenerateTextures>().Process(0u);
                    // WorldSetup "Saving World": size + paths
                    World.Serialization.world.size = World.Size;
                    World.AddPaths(TerrainMeta.Path.Roads);
                    World.AddPaths(TerrainMeta.Path.Rivers);
                    World.AddPaths(TerrainMeta.Path.Powerlines);
                    World.AddPaths(TerrainMeta.Path.Rails);
                    report.PathHierarchies = new List<int>(WorldGenContext.PathHierarchies);
                    return World.Serialization.world;
                }
                finally
                {
                    report.TotalSeconds = total.Elapsed.TotalSeconds;
                    report.Islands = IslandMap.Last;
                    report.KeepOut = KeepOut.Summary(); KeepOut.End();
                    report.EveryMonument = EveryMonumentLog.Take(); MoreMonumentsLog.Take();
                    LastReport = report;
                }
            }
        }

        /// <summary>Drops what the last generation left behind (spawned prefab clones, terrain maps, path lists): the returned WorldData stays valid.</summary>
        public static void ReleaseScene()
        {
            lock (gate)
            {
                TerrainMeta.Reset();
                SingletonComponent<WorldSetup>.Instance = null;
                GameManager.server = new GameManager();
                World.Reset();
                UnityEngine.MessageCache.Clear();
                WorldGenContext.Source = null;
                // static lists that still referenced spawned GameObjects (the whole scene graph, GBs on a 6000 m map)
                GenerateRailMeshes.RailObjects.Clear(); TrainTrackSpline.SidingSplines.Clear();
                PreventBuildingMonumentTag.ReleaseScene(); RailsStub_EnvironmentVolume.ReleaseScene();
                PrefabAttribute.server.InvalidateAll();   // attributes of the old GameManager's templates (server prefab scene); re-registered on demand
            }
            GC.Collect();
        }

        /// <summary>
        /// Land share (height above sea level) of the native height map alone (GenerateHeight + MapGenny height mods, ~30 ms).
        /// The game's ocean margin is a fixed width, so small worlds (1000–1200) are often almost all ocean for a seed —
        /// the game generates the same; this lets callers pick seeds that make an island.
        /// </summary>
        public static float HeightLandFraction(WorldGenConfig cfg)
        {
            lock (gate)
            {
                Setup(cfg, null);
                List<PipelineEntry> pipeline = cfg.Pipeline ?? WorldSetupPipeline.LoadEmbedded();
                int i = pipeline.FindIndex(e => e.Type == "GenerateHeight");
                var go = new GameObject("GenerateHeight");
                var pc = go.AddComponent<GenerateHeight>();
                pc.Process((uint)(World.Seed + Math.Max(0, i)));
                short[] h = TerrainMeta.HeightMap.dst.Array;
                int land = 0;
                for (int k = 0; k < h.Length; k++) if (h[k] * 3.051944E-05f > 0.5f) land++;
                KeepOut.End();
                return (float)land / h.Length;
            }
        }

        /// <summary>Random seeds (from <paramref name="rng"/>) until <see cref="HeightLandFraction"/> ≥ minLand; best seed found if none reaches it.</summary>
        public static (uint seed, float land, int tries) FindLandSeed(WorldGenConfig cfg, float minLand, int maxTries, System.Random rng, Func<bool> cancel = null)
        {
            uint keep = cfg.Seed, best = keep; float bestLand = -1f; int t = 0;
            try
            {
                for (t = 1; t <= maxTries && !(cancel?.Invoke() ?? false); t++)
                {
                    cfg.Seed = (uint)rng.Next(1, int.MaxValue);
                    float f = HeightLandFraction(cfg);
                    if (f > bestLand) { bestLand = f; best = cfg.Seed; }
                    if (f >= minLand) break;
                }
            }
            finally { cfg.Seed = keep; }
            return (best, bestLand, Math.Min(t, maxTries));
        }

        static void Setup(WorldGenConfig cfg, IPrefabSource src)
        {
            UnityEngine.MessageCache.Clear();
            WorldGenContext.Source = src;
            WorldGenContext.Config = cfg;
            WorldGenContext.PathHierarchies = new List<int>();
            StringPool.Clear();
            PrefabAttribute.server = new PrefabAttribute.Library(clientside: false, serverside: true);
            GameManager.server = new GameManager();
            TerrainMeta.Reset();
            World.Reset();
            World.InitSize(cfg.Size);
            World.InitSeed(cfg.Seed);
            World.InitSalt(cfg.Salt);
            World.Config = cfg.ToWorldConfig();
            KeepOut.Begin(cfg);
            EveryMonumentLog.Clear(); MoreMonumentsLog.Clear();
            TerrainMeta.CreateTerrain(cfg.TerrainBaseY);
            KeepOut.Rasterize(TerrainMeta.PlacementMap);
            IslandMap.Reset();
            GennyMods.Reset(true);
        }
    }
}
