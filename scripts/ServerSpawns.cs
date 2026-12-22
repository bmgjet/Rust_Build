extern alias wg;
using Godot;
using AssetStudio;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RustBuild.MapIO;
using WGen = wg::RustWorldGen;
using ASM = AssetStudio.Mesh;
using GameObject = AssetStudio.GameObject;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Material = Godot.Material;
using Quaternion = Godot.Quaternion;
using NVec3 = System.Numerics.Vector3;
using NMat = System.Numerics.Matrix4x4;

namespace RustBuild;

// View ▸ Overlays ▸ Server Spawns: what a Rust server would spawn on this map — trees, bushes, ore nodes, collectables,
// logs, loot barrels / junk piles, animals and vehicles — drawn as a VIEW layer only (never saved, not selectable).
// Populations: the procedural map's SpawnHandler list (dumped from the server scene) with each population's data read
// from the client's spawnpopulation assets (density, cluster size, splat/biome/topology filter, prefab folder/list);
// convar populations (animals, vehicles) use the convar's default density. The fill itself is SpawnHandler's initial
// spawn ported in RustWorldGen.SpawnRunner (background thread, cancellable, seeded → deterministic).
// Rendering: one RenderingServer MultiMesh per (prefab part, LOD) per 64 m cell near the camera and per 256 m block
// further away (far LOD only), streamed by distance with a per-frame time budget; draw distance, LOD distances and the
// total count are capped by the graphics preset (Very Low = 25k objects, 350 m). Clear frees every RS object, mesh copy
// and array at once (also on New Map / Open).
public partial class Main
{
    static readonly string[] SpCatNames = { "Trees", "Bushes", "Ore nodes", "Collectables", "Logs & driftwood", "Loot & junk piles", "Animals", "Vehicles" };
    const int SpCats = 8, SpCatTrees = 0, SpCatBushes = 1, SpCatOres = 2, SpCatCollect = 3, SpCatLogs = 4, SpCatLoot = 5, SpCatAnimals = 6, SpCatVehicles = 7;
    static readonly float[] SpCatDist = { 1f, 0.55f, 0.7f, 0.25f, 0.5f, 0.45f, 0.5f, 0.7f };   // × preset draw distance
    static readonly Color[] SpCatMarker = { new(0.2f, 0.8f, 0.2f), new(0.4f, 0.9f, 0.3f), new(0.7f, 0.7f, 0.7f), new(0.9f, 0.8f, 0.2f), new(0.6f, 0.4f, 0.2f), new(0.2f, 0.6f, 1f), new(1f, 0.5f, 0.1f), new(0.2f, 0.9f, 0.9f) };

    // SpawnHandler.SpawnPopulations + ConvarSpawnPopulations of the procedural map scene (custom maps load that scene).
    static readonly string[] SpProcPopulations =
    {
        "loot", "ores", "collectable-food-mushroom", "collectable-resource-hemp", "collectable-resource-stone", "plant-corn", "plant-pumpkin", "plant-berry-yellow",
        "plant-berry-white", "plant-berry-red", "plant-berry-green", "plant-berry-blue", "plant-potato", "divesites", "collectable-resource-wood", "swamp-trees",
        "junkpiles_water", "junkpiles", "driftwood", "logs_dry", "logs_snow", "logs_wet", "ores_snow", "ores_sand", "procmap_v3_arctic_forest_snow",
        "procmap_v3_arctic_forest", "procmap_v3_arid_palms_dense", "procmap_v3_arid_palm_beach", "procmap_v3_arid_palms_light", "procmap_v3_arid_palms_superdense",
        "procmap_v3_arid_cactus", "procmap_v3_tundra_forest", "procmap_v3_tundra_forest_small", "procmap_v3_temp_beachforest_small", "procmap_v3_temp_field_large",
        "procmap_v3_temp_field_small", "procmap_v3_temp_forest_deciduous", "procmap_v3_temp_forest_small_deciduous", "procmap_v3_temp_forest", "procmap_v3_temp_forest_small",
        "procmap_v3_arctic_forest_saplings", "procmap_v3_tundra_forest_saplings", "procmap_v3_bushes_temp_field", "procmap_v3_bushes_temp_forest",
        "procmap_v3_bushes_temp_forestside", "procmap_v3_bushes_temp_waterside", "procmap_v3_bushes_tundra_field", "procmap_v3_tundra_field_pines",
        "procmap_v3_tundra_field", "procmap_v3_bushes_arid_desert", "procmap_v3_bushes_arid_dry", "procmap_v3_bushes_arid_grass", "procmap_v3_bushes_arid_ocotillo",
        "procmap_v3_bushes_arctic_field", "procmap_v3_bushes_arctic_forest", "procmap_v3_bushes_arctic_forestside", "procmap_v3_bushes_arctic_railside",
        "procmap_v3_bushes_arid_dry_railside", "procmap_v3_bushes_temp_railside", "procmap_v3_bushes_tundra_railside", "procmap_v3_jungle_forest",
        "procmap_v3_jungle_forest_saplings", "wood_log_pile", "plant-rose", "v3_ores_jungle", "plant-orchid", "plant-sunflower", "plant-wheat",
        "jungle-collectable-resource-hemp", "jungle-plant-berry-blue", "jungle-plant-berry-green", "jungle-plant-berry-red", "jungle-plant-berry-white",
        "jungle-plant-berry-yellow", "shore_crate", "collectable-resource-hqm", "ore_hqm", "ore_hqm_jungle",
        "PedalBikes_World.Population", "RHIB.Population", "Rowboat.Population", "RidableHorse.Population", "Minicopter.Population", "ModularCar.Population",
        "ScrapTransportHelicopter.Population", "HAB.Population", "Murderer.Population", "Scarecrow.Population", "Bear.Population", "PolarBear.Population",
        "Boar.Population", "Chicken.Population", "Cow.Population", "Crabs.Population", "Crocodile.Population", "Frog.Population", "Jellyfish.Population",
        "Panther.Population", "Rabbit.Population", "SeaTurtle.Population", "Sheep.Population", "Snake.Population", "Squirrel.Population", "Stag.Population",
        "Tiger.Population", "Wolf.Population", "Zombie.Population",
    };
    // Convar defaults (server code): the density a ConvarControlledSpawnPopulation uses on a default server.
    static readonly Dictionary<string, float> SpConvarDefaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bear.population"] = 2f, ["polarbear.population"] = 1f, ["boar.population"] = 5f, ["chicken.population"] = 3f, ["cow.population"] = 2f,
        ["seaturtle.population"] = 2f, ["crocodile.population"] = 1f, ["frog.population"] = 2f, ["jellyfish.population"] = 2f, ["panther.population"] = 0.5f,
        ["rabbit.population"] = 2f, ["sheep.population"] = 2f, ["snakehazard.population"] = 5f, ["squirrel.population"] = 2f, ["stag.population"] = 3f,
        ["tiger.population"] = 0.5f, ["wolf2.population"] = 2f, ["zombie.population"] = 0f, ["ridablehorse.population"] = 2f, ["motorrowboat.population"] = 1f,
        ["modularcar.population"] = 3f, ["hotairballoon.population"] = 1f, ["minicopter.population"] = 0f, ["scraptransporthelicopter.population"] = 0f,
        ["rhib.rhibpopulation"] = 0f, ["bike.pedalroadsidepopulation"] = 1f, ["halloween.murdererpopulation"] = 0f, ["halloween.scarecrowpopulation"] = 0f,
    };

    static int SpCategoryOf(string name, string folder)
    {
        string n = name.ToLowerInvariant();
        if (n.EndsWith(".population"))
            return n is "pedalbikes_world.population" or "rhib.population" or "rowboat.population" or "ridablehorse.population" or "minicopter.population"
                or "modularcar.population" or "scraptransporthelicopter.population" or "hab.population" ? SpCatVehicles : SpCatAnimals;
        if (n.Contains("bushes")) return SpCatBushes;
        if (n == "ores" || n.StartsWith("ores_") || n.StartsWith("ore_") || n.Contains("_ores")) return SpCatOres;
        if (n.StartsWith("collectable") || n.Contains("plant-") || n.StartsWith("jungle-collectable")) return SpCatCollect;
        if (n.StartsWith("logs_") || n == "driftwood" || n == "wood_log_pile") return SpCatLogs;
        if (n is "loot" or "junkpiles" or "junkpiles_water" or "divesites" or "shore_crate") return SpCatLoot;
        return SpCatTrees;
    }

    // ------------------------------------------------------------------ state
    struct SpInst { public Transform3D Xf; public int Prefab, Tpl; public byte Cat, Biome; }
    sealed class SpPart { public Rid Mesh, Override; public Transform3D Local; public bool Shadow; public int Verts; public ArrayMesh Am; public Material[] Mats; }   // Am / Mats: for the web view export
    sealed class SpTpl { public readonly List<SpPart>[] Lod = { new(), new(), new() }; public bool BiomeDep, Marker; public bool Empty => Lod[0].Count == 0 && Lod[1].Count == 0 && Lod[2].Count == 0; }
    sealed class SpBuilt { public readonly List<Rid> Rids = new(); public int Lod = -2, Mask, Objects; public long Verts; public Vector3 Cam; }   // Lod -1 = per instance

    List<WGen.SpawnPopulationDef> _spPops; int[] _spPopCat;
    SpInst[] _spInst; string[] _spPrefabs; List<int>[] _spByPrefab;
    readonly List<SpTpl> _spTpls = new();
    readonly Queue<int> _spTplQueue = new();
    int _spTplTotal;
    int[][] _spCell; int _spSide;          // per 64 m cell: instance indices sorted by template
    readonly Dictionary<int, SpBuilt> _spBuiltCells = new(), _spBuiltBlocks = new();
    readonly Dictionary<(ulong, string), Rid> _spMeshRids = new();
    readonly List<Rid> _spCopiedMeshes = new();
    readonly List<GodotObject> _spKeep = new();      // owned meshes / materials referenced by RIDs
    readonly HashSet<ulong> _spFresh = new(), _spClaimed = new();
    readonly Dictionary<(object, long), ArrayMesh> _spAmCache = new();   // meshes built for this layer only (not in meshCache)
    readonly int[] _spCatCount = new int[SpCats];
    readonly bool[] _spCatOn = { true, true, true, true, true, true, true, true };
    int _spGenCats; float _spDensity = 1f; int _spSeed = 1234; bool _spShow = true;
    bool _spBusy, _spReady, _spDirty; int _spToken; CancellationTokenSource _spCts;
    bool _spQueued;   // Generate pressed while a map loads: runs once the load has finished (cancelled by Clear / teardown)
    // Map load / teardown in progress: LoadWarm worker threads fill the AssetStudio object tables (concurrent mode), the
    // world is half built, or a ProgressUI worker owns the caches. Nothing here may touch bundles or the world meanwhile.
    bool SpMapBusy => AssetsManager.Concurrent || _busyExclusive || (_loadLayer != null && _loadLayer.Visible) || world == null || !IsInstanceValid(world);
    Vector3 _spLastCam = new(float.NaN, 0, 0);
    int _spRidLive; string _spLastMsg = ""; double _spGenSecs; WGen.SpawnRunResult _spLastRun;
    ServerSpawnsTicker _spTicker;
    bool _spOwnsGenSource; double _spUiTimer;
    HashSet<(SerializedFile, long)> _spMatBefore, _spTexBefore, _spNrmBefore; HashSet<(StandardMaterial3D, int)> _spBioBefore;
    Dictionary<SerializedFile, HashSet<long>> _spObjBefore;   // AssetStudio objects loaded before the models were built
    readonly List<(SerializedFile, long)> _spAddedMats = new(), _spAddedTex = new(), _spAddedNrm = new(); readonly List<(StandardMaterial3D, int)> _spAddedBio = new();
    const float SpCellSize = 64f; const int SpBlockCells = 4;

    // ------------------------------------------------------------------ preset limits
    int SpPreset => _gfx.Preset is >= 0 and <= 4 ? _gfx.Preset : 2;
    int SpMaxTotal => new[] { 25000, 60000, 150000, 300000, 600000 }[SpPreset];
    float SpPresetDist => new[] { 350f, 650f, 1100f, 1800f, 3000f }[SpPreset];
    float _spDrawOverride;   // Draw distance slider (0 = the preset's)
    float SpDrawDist => _spDrawOverride > 0f ? _spDrawOverride : PerfSpDrawCap(SpPresetDist);   // PerfModes.cs: vegetation max distance
    // per-instance LOD distances (Rust trees: TreeLOD 25 / 50 m, impostor from 100 m; we keep the last mesh LOD instead)
    float SpLod0 => new[] { 20f, 25f, 35f, 50f, 80f }[SpPreset] * PerfSpLodScale;   // × Graphics ▸ LOD distance (PerfModes.cs)
    float SpLod1 => new[] { 45f, 60f, 90f, 130f, 200f }[SpPreset] * PerfSpLodScale;
    bool SpShadows => _gfx.Shadows > 0 && SpPreset >= 1;

    // ------------------------------------------------------------------ populations (client spawnpopulation assets)
    List<WGen.SpawnPopulationDef> SpPopulations(out string err)
    {
        err = null;
        if (_spPops != null) return _spPops;
        var bySuffix = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in bundles.AllKeys)
        {
            if (!k.Contains("spawnpopulation/") && !k.EndsWith(".population")) continue;
            int sl = k.LastIndexOf('/');
            bySuffix.TryAdd(k[(sl + 1)..], k);
        }
        var pops = new List<WGen.SpawnPopulationDef>(); var cats = new List<int>(); var missing = new List<string>();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var name in SpProcPopulations)
        {
            if (!bySuffix.TryGetValue(name.ToLowerInvariant(), out var key) || !bundles.TryResolve(key + ".asset", out var sf, out var pid)
                || sf.TryInstantiate(pid) is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) { missing.Add(name); continue; }
            string cls = ms.m_ClassName;
            if (cls != "DensitySpawnPopulation" && cls != "ConvarControlledSpawnPopulation") continue;
            System.Collections.IDictionary t;
            try { t = mb.ToType(); } catch { missing.Add(name); continue; }
            float F(System.Collections.IDictionary d, string k) => d != null && d.Contains(k) && d[k] != null ? Convert.ToSingle(d[k], inv) : 0f;
            int I(System.Collections.IDictionary d, string k, int def = 0) => d != null && d.Contains(k) && d[k] != null ? Convert.ToInt32(d[k], inv) : def;
            var f = t["Filter"] as System.Collections.IDictionary;
            var def = new WGen.SpawnPopulationDef
            {
                Name = name, ResourceFolder = t["ResourceFolder"] as string ?? "", TargetDensity = F(t, "_targetDensity"),
                ClusterSizeMin = I(t, "ClusterSizeMin", 1), ClusterSizeMax = I(t, "ClusterSizeMax", 1), ClusterDithering = I(t, "ClusterDithering"),
                SpawnAttemptsInitial = I(t, "SpawnAttemptsInitial", 20), ScaleWithLargeMaps = I(t, "ScaleWithLargeMaps", 1) != 0,
                ScaleWithSpawnFilter = I(t, "ScaleWithSpawnFilter", 1) != 0, AlignToNormal = I(t, "AlignToNormal") != 0,
                SplatType = I(f, "SplatType", -1), BiomeType = I(f, "BiomeType", -1), TopologyAny = I(f, "TopologyAny", -1), TopologyAll = I(f, "TopologyAll"), TopologyNot = I(f, "TopologyNot"),
                FilterCutoff = F(t, "FilterCutoff"), FilterRadius = F(t, "FilterRadius"), MaxDistanceFromWater = F(t, "MaxDistanceFromWater"),
                FilterOutMonuments = t["FilterOutMonuments"] is System.Collections.IList fm ? fm.Cast<object>().Select(o => Convert.ToInt32(o, inv)).ToArray() : null,
            };
            if (t["ResourceList"] is System.Collections.IList rl && rl.Count > 0)
                def.ResourceList = rl.Cast<object>().Select(o => o is System.Collections.IDictionary g && g["guid"] is string gs && bundles.GuidToPath != null && bundles.GuidToPath.TryGetValue(gs, out var p) ? p : null)
                    .Where(p => p != null).ToArray();
            if (cls == "ConvarControlledSpawnPopulation")
                def.TargetDensity = SpConvarDefaults.TryGetValue(t["PopulationConvar"] as string ?? "", out float cd) ? cd : 0f;
            pops.Add(def); cats.Add(SpCategoryOf(name, def.ResourceFolder));
        }
        if (pops.Count == 0) { err = "no spawn populations found in the client bundles"; return null; }
        if (missing.Count > 0) GD.Print($"[spawns] {missing.Count} populations not in the client bundles: {string.Join(", ", missing)}");
        _spPops = pops; _spPopCat = cats.ToArray();
        return pops;
    }

    // Boxes of every mesh already on the map (Unity world space) for the placement-ray approximation.
    List<WGen.SpawnObstacle> SpObstacles()
    {
        var res = new List<WGen.SpawnObstacle>();
        var vol = new HashSet<Node3D>(_volumeNodes);
        var stack = new Stack<Node>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins);
            if (p != null && (p.Contains("/autospawn/resource/") || p.Contains("/autospawn/collectable/") || p.Contains("/clutter/"))) continue;
            stack.Push(ins.Node);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n is MeshInstance3D mi && mi.Mesh != null && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly && !vol.Contains(mi))
                {
                    var bb = mi.GetAabb(); var g = mi.GlobalTransform; var b = g.Basis;
                    if (bb.Size.X > 0.05f || bb.Size.Z > 0.05f)
                        res.Add(new WGen.SpawnObstacle
                        {
                            LocalToWorld = new NMat(b.X.X, b.X.Y, -b.X.Z, 0, b.Y.X, b.Y.Y, -b.Y.Z, 0, b.Z.X, b.Z.Y, -b.Z.Z, 0, g.Origin.X, g.Origin.Y, -g.Origin.Z, 1),
                            Min = new NVec3(bb.Position.X, bb.Position.Y, bb.Position.Z), Max = new NVec3(bb.End.X, bb.End.Y, bb.End.Z),
                        });
                }
                foreach (var c in n.GetChildren()) stack.Push(c);
            }
            if (res.Count > 400000) break;
        }
        return res;
    }

    // ------------------------------------------------------------------ generate
    public async Task<string> SpGenerateAsync()
    {
        if (CoopSpawnGenGate(out var coopMsg)) return coopMsg;   // CoopSpawnSync.cs: the co-op host's spawns are the session's
        if (_spBusy) return SpMsg("already generating — Cancel first");
        if (SpMapBusy)
        {
            _spQueued = true; SpEnsureTicker(); SpRefreshUi();
            return SpMsg("waiting for the map to finish loading…");
        }
        _spQueued = false;
        if (_heightRaw == null || _world == null) return SpMsg("no map loaded");
        if (!GenSourceValid) return SpMsg("set the Rust client folder first (Edit ▸ Preferences ▸ Folders)");
        string native = GenNativeDll(null, ClientRoot);
        var pops = SpPopulations(out string perr);
        if (pops == null) return SpMsg(perr);
        int mask = 0; for (int c = 0; c < SpCats; c++) if (_spCatOn[c]) mask |= 1 << c;
        if (mask == 0) return SpMsg("no category selected");
        SpFreeAll(keepUi: true);
        var only = new HashSet<string>(pops.Where((p, i) => (mask & (1 << _spPopCat[i])) != 0).Select(p => p.Name));
        if (_genValues.Count == 0) LoadGenSettings();
        var cfg = BuildGenConfig((uint)Math.Round((double)_heightSize), (uint)Math.Max(1, _spSeed));
        var lib = PftToLibrary(out _, out _);
        var existing = PmExistingPrefabs();
        var paths = new List<PathData>(_world.paths);
        var obstacles = SpObstacles();
        if (_genSource == null) _spOwnsGenSource = true;
        string clientRoot = ClientRoot, cacheDir = GenCacheDir;
        _spCts = new CancellationTokenSource();
        var ct = _spCts.Token; int token = ++_spToken;
        var opt = new WGen.SpawnRunOptions { DensityScale = _spDensity, MaxTotal = SpMaxTotal, Seed = _spSeed, Obstacles = obstacles, OnlyPopulations = only, Cancel = ct };
        _spBusy = true; SpRefreshUi();
        SpMsg($"generating ({only.Count} populations, {obstacles.Count} map meshes as obstacles)…");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        WGen.SpawnRunResult r = null;
        try
        {
            r = await Task.Run(() =>
            {
                if (native != null) WGen.RustNativeLoader.DllPath = native;
                var src = GenSource(clientRoot, cacheDir, "spawns");
                return WGen.SpawnRunner.Run(cfg, src, lib, existing, paths, pops, opt, (s, f) =>
                    Callable.From(() => { if (_spBusy && token == _spToken) { SpMsg($"{(int)(f * 100)}%  {s}"); if (_spProgress != null) _spProgress.Value = f * 80; } }).CallDeferred());
            });
        }
        catch (Exception ex) { GD.PrintErr("[spawns] " + ex); SpMsg("failed: " + ex.Message); }
        finally { if (token == _spToken) { _spBusy = false; _spCts = null; } }
        if (token != _spToken) return _spLastMsg;   // cleared / map changed meanwhile
        if (r == null) { SpRefreshUi(); return _spLastMsg; }
        if (r.Cancelled) { SpRefreshUi(); return SpMsg("cancelled"); }
        if (SpMapBusy) { _spQueued = true; SpEnsureTicker(); SpRefreshUi(); return SpMsg("map busy — generating again once it is ready…"); }
        _spGenSecs = sw.Elapsed.TotalSeconds; _spLastRun = r; _spGenCats = mask;
        SpAccept(r);
        return _spLastMsg;
    }

    void SpAccept(WGen.SpawnRunResult r)
    {
        _spPrefabs = r.Prefabs.ToArray();
        _spInst = new SpInst[r.Spawned.Count];
        _spByPrefab = new List<int>[_spPrefabs.Length];
        Array.Clear(_spCatCount);
        for (int i = 0; i < r.Spawned.Count; i++)
        {
            var e = r.Spawned[i];
            var q = new Quaternion(-e.Rotation.X, -e.Rotation.Y, e.Rotation.Z, e.Rotation.W).Normalized();
            var basis = new Basis(q).ScaledLocal(new Vector3(e.Scale.X, e.Scale.Y, e.Scale.Z));
            var pos = new Vector3(e.Position.X, e.Position.Y, -e.Position.Z);
            // boats: the spawner drops them from 2 m above the sea and the game's physics settles them; drawn at the spawn
            // point they hovered. Afloat (their origin is the waterline), or with the keel on the ground where that is higher.
            if (_spPrefabs[e.Prefab].Contains("/boats/", StringComparison.OrdinalIgnoreCase))
                pos.Y = Math.Max(SampleTerrain(pos.X, pos.Z) + 0.35f, 0f);
            byte cat = (byte)_spPopCat[e.Population];
            _spInst[i] = new SpInst { Xf = new Transform3D(basis, pos), Prefab = e.Prefab, Tpl = -1, Cat = cat, Biome = (byte)BiomeAt(pos.X, pos.Z) };
            (_spByPrefab[e.Prefab] ??= new List<int>()).Add(i);
            _spCatCount[cat]++;
        }
        _spTplQueue.Clear();
        for (int p = 0; p < _spPrefabs.Length; p++) if (_spByPrefab[p] != null) _spTplQueue.Enqueue(p);
        _spTplTotal = _spTplQueue.Count;
        _spObjBefore = bundles.Manager.assetsFileList.ToDictionary(f => f, f => new HashSet<long>(f.ObjectsDic.Keys));
        _spMatBefore = new(matCache.Keys); _spTexBefore = new(godotTexCache.Keys); _spNrmBefore = new(normalTexCache.Keys); _spBioBefore = new(_biomeMatCache.Keys);
        SpEnsureTicker();
        SpMsg($"{_spInst.Length} spawns in {_spGenSecs:F1} s — building {_spTplTotal} models…");
        SpRefreshUi();
    }

    void SpEnsureTicker()
    {
        if (_spTicker != null && IsInstanceValid(_spTicker)) return;
        _spTicker = new ServerSpawnsTicker { Name = "ServerSpawnsTicker", OnTick = SpTick, OnExit = () => SpFreeAll(keepUi: true) };
        AddChild(_spTicker);
    }

    // ------------------------------------------------------------------ per-frame: models, then cell streaming
    void SpTick(double dt)
    {
        if (SpMapBusy) return;   // load / teardown running: no bundle reads, no asset eviction, no streaming
        if (_spQueued && !_spBusy) { _spQueued = false; _ = SpGenerateAsync(); return; }
        if (_spInst == null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double budget = SpPreset <= 1 ? 6 : 10;
        if (_spTplQueue.Count > 0)
        {
            while (_spTplQueue.Count > 0 && sw.Elapsed.TotalMilliseconds < budget * 3)
                SpBuildPrefabTemplates(_spTplQueue.Dequeue());
            if (_spProgress != null) _spProgress.Value = 80 + 20.0 * (_spTplTotal - _spTplQueue.Count) / Math.Max(1, _spTplTotal);
            if (_spTplQueue.Count > 0) { if (_spStatus != null) _spStatus.Text = $"building models {_spTplTotal - _spTplQueue.Count}/{_spTplTotal}…"; return; }
            SpIndexCells();
            // what the models added to the shared material / texture caches is freed again by Clear
            _spAddedMats.AddRange(matCache.Keys.Where(k => !_spMatBefore.Contains(k))); _spAddedTex.AddRange(godotTexCache.Keys.Where(k => !_spTexBefore.Contains(k)));
            _spAddedNrm.AddRange(normalTexCache.Keys.Where(k => !_spNrmBefore.Contains(k))); _spAddedBio.AddRange(_biomeMatCache.Keys.Where(k => !_spBioBefore.Contains(k)));
            _spMatBefore = _spTexBefore = _spNrmBefore = null; _spBioBefore = null;
            SpEvictAssetObjects();
            _spReady = true; _spDirty = true;
            if (_spProgress != null) _spProgress.Value = 0;
            SpMsg($"Finished: {_spInst.Length} spawns ({string.Join(", ", Enumerable.Range(0, SpCats).Where(c => _spCatCount[c] > 0).Select(c => $"{_spCatCount[c]} {SpCatNames[c].ToLowerInvariant()}"))}) in {_spGenSecs:F1} s; {_spTpls.Count} models ({_spTpls.Count(t => t.Marker)} without one, shown as markers)");
            SpFinishedNotice();   // CoopProtocol.cs: pop-up + status line
            SpRefreshUi();
        }
        if ((_spUiTimer += dt) > 0.5 && _spPanel != null && _spPanel.Visible) { _spUiTimer = 0; SpRefreshUi(); }
        if (!_spReady || _cam == null) return;
        if (!_spShow) { if (_spBuiltCells.Count + _spBuiltBlocks.Count > 0) SpFreeBuilt(); return; }
        var cp = _cam.GlobalPosition;
        if (!_spDirty && cp.DistanceTo(_spLastCam) < 4f) return;
        _spLastCam = cp;
        _spDirty = !SpStream(cp, sw, budget);
    }

    // One prefab: harvest its model for the most common biome; biome-dependent models get one template per biome.
    void SpBuildPrefabTemplates(int p)
    {
        var list = _spByPrefab[p];
        if (list == null || list.Count == 0) return;
        var biomes = list.GroupBy(i => _spInst[i].Biome).OrderByDescending(g => g.Count()).Select(g => (int)g.Key).ToList();
        int cat = _spInst[list[0]].Cat;
        var first = SpHarvest(_spPrefabs[p], biomes[0], cat);
        int t0 = _spTpls.Count; _spTpls.Add(first);
        if (!first.BiomeDep) { foreach (int i in list) _spInst[i].Tpl = t0; return; }
        var byBiome = new Dictionary<int, int> { [biomes[0]] = t0 };
        foreach (int b in biomes.Skip(1)) { byBiome[b] = _spTpls.Count; _spTpls.Add(SpHarvest(_spPrefabs[p], b, cat)); }
        foreach (int i in list) _spInst[i].Tpl = byBiome[_spInst[i].Biome];
    }

    SpTpl SpHarvest(string path, int biome, int cat)
    {
        var tpl = new SpTpl();
        int keepBiome = _curBiome;
        try
        {
            var go = ResolveDataGo(path);
            if (go != null)
            {
                SpHarvestInto(go, tpl, biome);
                if (tpl.Empty && VisualProxyPath(go, path) is string proxy && ResolveDataGo(proxy) is GameObject pgo) SpHarvestInto(pgo, tpl, biome);
            }
        }
        catch (Exception ex) { GD.Print($"[spawns] model {path}: {ex.Message}"); }
        finally { _curBiome = keepBiome; _biomeVisSkip.Clear(); _biomeVisKeep.Clear(); }
        if (tpl.Empty) SpSwarmInto(path, tpl);   // PlayModeDoorsBarricades.cs: crab / jellyfish swarms
        if (tpl.Empty) { SpMarker(tpl, cat); GD.Print($"[spawns] no model for {path}: shown as a marker"); }
        return tpl;
    }

    struct SpRaw { public ArrayMesh Am; public Material[] Mats; public Transform3D Xf; public int Level; public bool Shadow; }

    void SpHarvestInto(GameObject root, SpTpl tpl, int biome)
    {
        _curBiome = biome; _biomeVisSkip.Clear(); _biomeVisKeep.Clear();
        var raw = new List<SpRaw>();
        bool dep = false; int budget = 4000;
        if (FShimPrefabPathOf(root) is string fpath) SpWalkFerrite(fpath, raw, ref dep);   // Ferrite: the shim has no meshes
        else SpWalk(root, Transform3D.Identity, true, -1, false, raw, ref dep, ref budget, new HashSet<long>());
        tpl.BiomeDep |= dep;
        // DedupeOverlaps: state variants stacked as identical meshes at the same spot draw once
        static long Q(float v) => (long)Math.Round(v * 100f);
        var seen = new HashSet<(ulong, int, long, long, long, long, long)>();
        raw.RemoveAll(rp => !seen.Add((rp.Am.GetInstanceId(), rp.Level, Q(rp.Xf.Origin.X), Q(rp.Xf.Origin.Y), Q(rp.Xf.Origin.Z), Q(rp.Xf.Basis.X.X + rp.Xf.Basis.Y.Y * 3f), Q(rp.Xf.Basis.Z.X - rp.Xf.Basis.X.Z))));
        var levels = raw.Where(r => r.Level >= 0).Select(r => r.Level).Distinct().OrderBy(x => x).ToList();
        int n = levels.Count;
        int[] pick = n == 0 ? new[] { -1, -1, -1 } : new[] { levels[0], levels[Math.Min(1, n - 1)], levels[n - 1] };
        for (int r = 0; r < 3; r++)
            foreach (var rp in raw)
                if (rp.Level < 0 || rp.Level == pick[r])
                {
                    var mr = SpMeshRid(rp);
                    int verts = 0; for (int si = 0; si < rp.Am.GetSurfaceCount(); si++) verts += rp.Am.SurfaceGetArrayLen(si);
                    tpl.Lod[r].Add(new SpPart { Mesh = mr.mesh, Override = mr.over, Local = rp.Xf, Shadow = rp.Shadow, Verts = verts, Am = rp.Am, Mats = rp.Mats });
                }
    }

    static readonly System.Text.RegularExpressions.Regex SpLodRx = new(@"(?:^|[_\s.\-])lod(\d)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    // Recurse()'s rules (inactive / disabled / LOD-master / blur proxies, BiomeVisuals, biome variant siblings, decor without
    // materials, shadow proxies) but keeping every LOD level: TreeLOD / RendererLOD / LODGroup children by their _LODn name,
    // MeshLOD states as alternative meshes of one renderer. Impostor billboards are skipped (they need Rust's impostor shader).
    void SpWalk(GameObject go, Transform3D xf, bool isRoot, int level, bool lodCtx, List<SpRaw> raw, ref bool dep, ref int budget, HashSet<long> visited)
    {
        if (budget-- <= 0 || go == null) return;
        go.EnsureLinks();
        var ut = go.m_Transform;
        if (ut == null || !visited.Add(ut.m_PathID)) return;
        if (_biomeVisSkip.Contains(go.m_PathID)) return;
        if (!isRoot && !go.m_IsActive && !_biomeVisKeep.Contains(go.m_PathID)) return;
        if (!isRoot && (IsLodProxy(go) || IsMotionBlurProxy(go))) return;
        bool hasBiomeVis = ApplyBiomeVisuals(go);
        dep |= hasBiomeVis;
        if (!isRoot) xf = xf * LocalTransform(ut);
        string nm = go.m_Name ?? "";
        var lm = SpLodRx.Match(nm);
        if (lm.Success) level = lm.Groups[1].Value[0] - '0';
        bool lodComp = false, impostor = false; System.Collections.IList meshLod = null; MonoBehaviour meshLodMb = null;
        foreach (var cp in go.m_Components)
        {
            if (!cp.TryGet<AssetStudio.Object>(out var c)) continue;
            if (c.type == ClassIDType.LODGroup) { lodComp = true; continue; }
            if (c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
            switch (ms.m_ClassName)
            {
                case "Impostor": impostor = true; break;
                case "TreeLOD": case "RendererLOD": lodComp = true; break;
                case "MeshLOD":
                    try { if (mb.ToType()["States"] is System.Collections.IList st && st.Count > 0) { meshLod = st; meshLodMb = mb; } } catch { }
                    break;
            }
        }
        if (impostor) return;
        bool shadowProxy = nm.Replace("_", "").Contains("shadowproxy", StringComparison.OrdinalIgnoreCase);
        MeshFilter mf = go.m_MeshFilter;
        Renderer mr = go.m_MeshRenderer;
        PPtr<ASM> meshRef = mf?.m_Mesh;
        var smr = (mf == null || mr == null) ? go.m_SkinnedMeshRenderer : null;
        if (smr != null) { mr = smr; meshRef = smr.m_Mesh; }
        if (mr != null && !mr.m_Enabled && !(lodCtx && level >= 1)) mr = null;
        if (mr != null && !shadowProxy && mr.m_CastShadows != 3 && meshRef != null && mr.m_Materials != null && mr.m_Materials.Length > 0
            && !Array.TrueForAll(mr.m_Materials, p => p.m_FileID == 0 && p.m_PathID == 0) && !Array.TrueForAll(mr.m_Materials, p => IsDistanceFlare(MatName(p))))
        {
            foreach (var mp in mr.m_Materials) if (GetMaterial(mp)?.HasMeta("biome_splat") == true) dep = true;
            if (meshLod != null)
            {
                for (int k = 0; k < meshLod.Count; k++)
                {
                    if (meshLod[k] is not System.Collections.IDictionary sd || sd["mesh"] is not System.Collections.IDictionary pp) continue;
                    long pid = Convert.ToInt64(pp["m_PathID"]); int fid = Convert.ToInt32(pp["m_FileID"]);
                    if (pid == 0 || !new PPtr<ASM>(fid, pid, meshLodMb.assetsFile).TryGet(out var lm2)) continue;
                    SpAddRaw(raw, lm2, null, mr, ut, xf, k);
                }
            }
            else if (meshRef.TryGet(out ASM mesh)) SpAddRaw(raw, mesh, smr, mr, ut, xf, level);
            else if (BuiltinMesh(meshRef, go) is ArrayMesh bi) SpAddRawMesh(raw, bi, mr, null, 0, xf, level);
        }
        var kids = new List<GameObject>(ut.m_Children.Length);
        foreach (var childRef in ut.m_Children)
            if (childRef.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo)) kids.Add(cgo);
        var biomeSkip = kids.Count > 1 && !hasBiomeVis ? BiomeVariantSkips(kids) : null;
        if (biomeSkip != null) dep = true;
        foreach (var cgo in kids)
        {
            if (_biomeVisSkip.Contains(cgo.m_PathID) || (biomeSkip != null && biomeSkip.Contains(cgo))) continue;
            SpWalk(cgo, xf, false, level, lodCtx || lodComp, raw, ref dep, ref budget, visited);
        }
    }

    // Ferrite prefab: build it once with the Ferrite builder (biome visuals for _curBiome, LOD states as "lodr" ranges)
    // and take its visible meshes. LOD level = rank of the state's range start (no range = every level).
    void SpWalkFerrite(string path, List<SpRaw> raw, ref bool dep)
    {
        var root = new Node3D();
        try
        {
            int budget = 4000;
            _ferriteBiomeChose = false;
            FerriteRecurseAt(path, root, true, ref budget);
            dep |= _ferriteBiomeChose;   // a biome variant was picked: one template per biome (snowy forests drew the temperate trees)
            var found = new List<(MeshInstance3D mi, Transform3D xf, float begin)>();
            void Walk(Node n, Transform3D xf)
            {
                foreach (var c in n.GetChildren())
                {
                    if (c is not Node3D c3) continue;
                    if (!c3.Visible && !c3.HasMeta("lodr")) continue;   // (a lower LOD is hidden by its range: it is one of the template's levels)
                    var cx = xf * c3.Transform;
                    // shadow-only proxies (the plain white 'shadows' material under logs, driftwood, junk, boats …) are not
                    // drawn: the Unity walk skips them (m_CastShadows 3 / "shadowproxy"); here they rendered as white shapes
                    if (c3 is MeshInstance3D mi && mi.Mesh is ArrayMesh && mi.Mesh.GetSurfaceCount() > 0 && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly)
                        found.Add((mi, cx, mi.HasMeta("lodr") ? ((Vector2)mi.GetMeta("lodr")).X : -1f));
                    Walk(c3, cx);
                }
            }
            Walk(root, Transform3D.Identity);
            var begins = found.Where(f => f.begin >= 0f).Select(f => f.begin).Distinct().OrderBy(x => x).ToList();
            foreach (var (mi, xf, begin) in found)
            {
                var am = (ArrayMesh)mi.Mesh;
                int n = am.GetSurfaceCount();
                var mats = new Material[n];
                for (int i = 0; i < n; i++)
                {
                    mats[i] = mi.GetSurfaceOverrideMaterial(i) ?? mi.MaterialOverride ?? am.SurfaceGetMaterial(i) ?? debugMat;
                    if (mats[i].HasMeta("biome_splat")) dep = true;
                }
                raw.Add(new SpRaw { Am = am, Mats = mats, Xf = xf, Level = begin < 0f ? -1 : begins.IndexOf(begin), Shadow = mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.Off });
            }
        }
        catch (Exception ex) { GD.Print($"[spawns] ferrite model {path}: {ex.Message}"); }
        finally { root.Free(); }
    }

    void SpAddRaw(List<SpRaw> raw, ASM mesh, AssetStudio.SkinnedMeshRenderer smr, Renderer mr, AssetStudio.Transform ut, Transform3D xf, int level)
    {
        var mkey = (mesh.assetsFile, mesh.m_PathID);
        var skey = smr != null ? ((object)smr.assetsFile, smr.m_PathID) : default;
        var ownKey = smr != null ? skey : ((object)mesh.assetsFile, mesh.m_PathID);
        if (!_spAmCache.TryGetValue(ownKey, out var am))
        {
            bool fresh = !_savHarvesting && !meshCache.ContainsKey(mkey) && (smr == null || !_skinnedCache.ContainsKey(skey));
            am = smr != null ? GetSkinnedPose(mesh, smr, ut) : GetArrayMesh(mesh);
            if (fresh)
            {
                meshCache.Remove(mkey); if (smr != null) _skinnedCache.Remove(skey);   // ours alone: materials go on its surfaces
                if (am != null) { _spAmCache[ownKey] = am; _spFresh.Add(am.GetInstanceId()); }
            }
        }
        SpAddRawMesh(raw, am, mr, mesh.assetsFile, mesh.m_PathID, xf, level);
    }

    void SpAddRawMesh(List<SpRaw> raw, ArrayMesh am, Renderer mr, SerializedFile sf, long pid, Transform3D xf, int level)
    {
        if (am == null || am.GetSurfaceCount() == 0) return;
        var mi = new MeshInstance3D { Mesh = am };
        try
        {
            ApplyMaterials(mi, mr, sf, pid);
            FixMaterialOrder(mi);
            if (mi.Mesh == null) return;   // additive glow sprite
            int n = am.GetSurfaceCount();
            var mats = new Material[n];
            for (int i = 0; i < n; i++) mats[i] = mi.GetSurfaceOverrideMaterial(i) ?? mi.MaterialOverride ?? debugMat;
            raw.Add(new SpRaw { Am = mi.Mesh as ArrayMesh ?? am, Mats = mats, Xf = xf, Level = level, Shadow = mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.Off });   // MaterialsFoliageWater.cs: foliage mesh with bent normals
        }
        finally { mi.Free(); }
    }

    // RS mesh with the part's materials on its surfaces (MultiMesh has no per-instance surface overrides). A mesh only
    // this layer uses gets the materials directly; a single-surface mesh shared with placed prefabs (or needed with another
    // material, e.g. a biome tint) keeps its RID and gets an instance material override; only multi-surface ones are copied.
    (Rid mesh, Rid over) SpMeshRid(SpRaw r)
    {
        var key = (r.Am.GetInstanceId(), string.Join(",", r.Mats.Select(m => m.GetInstanceId())));
        _spKeep.Add(r.Am); foreach (var m in r.Mats) _spKeep.Add(m);
        if (r.Mats.Length == 1 && (!_spFresh.Contains(r.Am.GetInstanceId()) || _spClaimed.Contains(r.Am.GetInstanceId())))
            return (r.Am.GetRid(), r.Mats[0].GetRid());
        if (_spMeshRids.TryGetValue(key, out var rid)) return (rid, default);
        ulong id = r.Am.GetInstanceId();
        if (_spFresh.Contains(id) && _spClaimed.Add(id))
        {
            for (int i = 0; i < r.Mats.Length; i++) r.Am.SurfaceSetMaterial(i, r.Mats[i]);
            rid = r.Am.GetRid();
        }
        else
        {
            rid = RenderingServer.MeshCreate();
            for (int i = 0; i < r.Mats.Length; i++)
            {
                RenderingServer.MeshAddSurface(rid, RenderingServer.MeshGetSurface(r.Am.GetRid(), i));
                RenderingServer.MeshSurfaceSetMaterial(rid, i, r.Mats[i].GetRid());
            }
            _spCopiedMeshes.Add(rid);
        }
        _spMeshRids[key] = rid;
        return (rid, default);
    }

    // Nothing renderable (server-only entity, empty client prefab): a small coloured marker.
    void SpMarker(SpTpl tpl, int cat)
    {
        tpl.Marker = true;
        var key = ((ulong)cat, "marker");
        if (!_spMeshRids.TryGetValue(key, out var rid))
        {
            var mat = new StandardMaterial3D { AlbedoColor = SpCatMarker[cat], ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded };
            var cm = new CapsuleMesh { Radius = 0.45f, Height = 1.6f, RadialSegments = 8, Rings = 2, Material = mat };
            _spKeep.Add(cm); _spKeep.Add(mat);
            rid = _spMeshRids[key] = cm.GetRid();
        }
        var part = new SpPart { Mesh = rid, Local = new Transform3D(Basis.Identity, new Vector3(0, 0.8f, 0)), Shadow = false };
        for (int r = 0; r < 3; r++) tpl.Lod[r].Add(part);
    }

    // The models are on the GPU now: drop the AssetStudio mesh / MonoBehaviour objects reading them pulled in (vertex
    // arrays, type trees) like PurgeMapAssetCaches does on New Map — they are re-read on demand if a prefab needs them.
    void SpEvictAssetObjects()
    {
        if (_spObjBefore == null || _gfx.KeepCaches) { _spObjBefore = null; return; }
        int n = 0;
        foreach (var sf in bundles.Manager.assetsFileList)
        {
            _spObjBefore.TryGetValue(sf, out var before);
            n += sf.EvictObjects(o => (before == null || !before.Contains(o.m_PathID)) && (o is ASM || o is MonoBehaviour || o.GetType() == typeof(AssetStudio.Object)));
        }
        _spObjBefore = null;
        if (n > 0) GD.Print($"[spawns] released {n} asset objects read for the models");
    }

    void SpIndexCells()
    {
        float size = _heightSize;
        _spSide = Math.Max(1, (int)Math.Ceiling(size / SpCellSize));
        var lists = new List<int>[_spSide * _spSide];
        float half = size * 0.5f;
        for (int i = 0; i < _spInst.Length; i++)
        {
            if (_spInst[i].Tpl < 0) continue;
            var o = _spInst[i].Xf.Origin;
            int cx = Math.Clamp((int)((o.X + half) / SpCellSize), 0, _spSide - 1), cz = Math.Clamp((int)((o.Z + half) / SpCellSize), 0, _spSide - 1);
            (lists[cz * _spSide + cx] ??= new List<int>()).Add(i);
        }
        _spCell = new int[lists.Length][];
        for (int c = 0; c < lists.Length; c++)
            _spCell[c] = lists[c] == null ? Array.Empty<int>() : lists[c].OrderBy(i => _spInst[i].Tpl).ToArray();
    }

    // Distance from the camera to an XZ rectangle (camera height above the ground counts).
    float SpRectDist(Vector3 cp, float dy, float x0, float z0, float s)
    {
        float dx = Math.Max(0f, Math.Max(x0 - cp.X, cp.X - (x0 + s))), dz = Math.Max(0f, Math.Max(z0 - cp.Z, cp.Z - (z0 + s)));
        return Mathf.Sqrt(dx * dx + dz * dz + dy * dy);
    }

    // Returns true when every cell / block reached its wanted state within the time budget.
    bool SpStream(Vector3 cp, System.Diagnostics.Stopwatch sw, double budget)
    {
        float half = _heightSize * 0.5f, maxD = SpDrawDist, l0 = SpLod0, l1 = SpLod1, nearR = l1 + SpCellSize;
        float dy = Math.Max(0f, cp.Y - SampleTerrain(cp.X, cp.Z));
        int enabled = 0; for (int c = 0; c < SpCats; c++) if (_spCatOn[c]) enabled |= 1 << c;
        int bSide = (_spSide + SpBlockCells - 1) / SpBlockCells;
        float bSize = SpCellSize * SpBlockCells;
        var want = new List<(float d, bool block, int key, int lod, int mask)>();
        var wantCells = new HashSet<int>(); var wantBlocks = new HashSet<int>();
        int Mask(float d) { int m = 0; for (int c = 0; c < SpCats; c++) if ((enabled & (1 << c)) != 0 && d < SpCatDist[c] * maxD) m |= 1 << c; return m; }
        for (int bz = 0; bz < bSide; bz++)
            for (int bx = 0; bx < bSide; bx++)
            {
                float x0 = -half + bx * bSize, z0 = -half + bz * bSize;
                float d = SpRectDist(cp, dy, x0, z0, bSize);
                if (d > maxD) continue;
                if (d > nearR)
                {
                    int m = Mask(d);
                    if (m == 0) continue;
                    int key = bz * bSide + bx;
                    wantBlocks.Add(key);
                    if (!_spBuiltBlocks.TryGetValue(key, out var bb) || bb.Mask != m) want.Add((d, true, key, 2, m));
                    continue;
                }
                for (int cz = bz * SpBlockCells; cz < Math.Min(_spSide, (bz + 1) * SpBlockCells); cz++)
                    for (int cx = bx * SpBlockCells; cx < Math.Min(_spSide, (bx + 1) * SpBlockCells); cx++)
                    {
                        int key = cz * _spSide + cx;
                        if (_spCell[key].Length == 0) continue;
                        float dc = SpRectDist(cp, dy, -half + cx * SpCellSize, -half + cz * SpCellSize, SpCellSize);
                        int m = Mask(dc);
                        if (dc > maxD || m == 0) continue;
                        // cells reaching into the LOD0/LOD1 rings pick each instance's LOD (rebuilt as the camera moves);
                        // cells entirely beyond them are all far LOD
                        int lod = dc < l1 ? -1 : 2;
                        wantCells.Add(key);
                        if (!_spBuiltCells.TryGetValue(key, out var bc) || bc.Lod != lod || bc.Mask != m || (lod == -1 && bc.Cam.DistanceTo(cp) > 5f)) want.Add((dc, false, key, lod, m));
                    }
            }
        // drop what is no longer wanted first (frees memory before building)
        foreach (var k in _spBuiltCells.Keys.Where(k => !wantCells.Contains(k)).ToList()) { SpFreeBuiltEntry(_spBuiltCells[k]); _spBuiltCells.Remove(k); }
        foreach (var k in _spBuiltBlocks.Keys.Where(k => !wantBlocks.Contains(k)).ToList()) { SpFreeBuiltEntry(_spBuiltBlocks[k]); _spBuiltBlocks.Remove(k); }
        want.Sort((a, b) => a.d.CompareTo(b.d));
        var scenario = GetWorld3D().Scenario;
        bool shadows = SpShadows;
        foreach (var w in want)
        {
            if (sw.Elapsed.TotalMilliseconds > budget) return false;
            IEnumerable<int> idx;
            if (w.block)
            {
                int bx = w.key % bSide, bz = w.key / bSide;
                var l = new List<int>();
                for (int cz = bz * SpBlockCells; cz < Math.Min(_spSide, (bz + 1) * SpBlockCells); cz++)
                    for (int cx = bx * SpBlockCells; cx < Math.Min(_spSide, (bx + 1) * SpBlockCells); cx++) l.AddRange(_spCell[cz * _spSide + cx]);
                idx = l;
            }
            else idx = _spCell[w.key];
            var dict = w.block ? _spBuiltBlocks : _spBuiltCells;
            if (dict.TryGetValue(w.key, out var old)) SpFreeBuiltEntry(old);
            var built = new SpBuilt { Lod = w.lod, Mask = w.mask, Cam = cp };
            SpBuildMultimeshes(idx, w.lod, w.mask, scenario, shadows, built, cp, l0, l1);
            dict[w.key] = built;
        }
        return true;
    }

    void SpBuildMultimeshes(IEnumerable<int> idx, int lod, int mask, Rid scenario, bool shadows, SpBuilt built, Vector3 cp, float l0, float l1)
    {
        int InstLod(int i) { if (lod >= 0) return lod; float d = _spInst[i].Xf.Origin.DistanceTo(cp); return d < l0 ? 0 : d < l1 ? 1 : 2; }
        foreach (var grp in idx.Where(i => (mask & (1 << _spInst[i].Cat)) != 0 && !SpHiddenInst(i)).GroupBy(i => (_spInst[i].Tpl, InstLod(i))))
        {
            var tpl = _spTpls[grp.Key.Item1];
            int lv = grp.Key.Item2;
            bool sh = shadows && (lv == 0 || (lv == 1 && SpPreset >= 3));
            var ids = grp.ToArray();
            built.Objects += ids.Length;
            foreach (var part in tpl.Lod[lv])
            {
                var buf = new float[ids.Length * 12];
                for (int k = 0; k < ids.Length; k++)
                {
                    var t = _spInst[ids[k]].Xf * part.Local;
                    var b = t.Basis; int o = k * 12;
                    buf[o] = b.Row0.X; buf[o + 1] = b.Row0.Y; buf[o + 2] = b.Row0.Z; buf[o + 3] = t.Origin.X;
                    buf[o + 4] = b.Row1.X; buf[o + 5] = b.Row1.Y; buf[o + 6] = b.Row1.Z; buf[o + 7] = t.Origin.Y;
                    buf[o + 8] = b.Row2.X; buf[o + 9] = b.Row2.Y; buf[o + 10] = b.Row2.Z; buf[o + 11] = t.Origin.Z;
                }
                var mm = RenderingServer.MultimeshCreate();
                RenderingServer.MultimeshAllocateData(mm, ids.Length, RenderingServer.MultimeshTransformFormat.Transform3D);
                RenderingServer.MultimeshSetMesh(mm, part.Mesh);
                RenderingServer.MultimeshSetBuffer(mm, buf);
                var inst = RenderingServer.InstanceCreate2(mm, scenario);
                RenderingServer.InstanceGeometrySetCastShadowsSetting(inst, sh && part.Shadow ? RenderingServer.ShadowCastingSetting.On : RenderingServer.ShadowCastingSetting.Off);
                if (part.Override.IsValid) RenderingServer.InstanceGeometrySetMaterialOverride(inst, part.Override);
                built.Rids.Add(inst); built.Rids.Add(mm); built.Verts += (long)part.Verts * ids.Length;
                _spRidLive += 2;
            }
        }
    }

    void SpFreeBuiltEntry(SpBuilt b)
    {
        // instance before its multimesh (added in that order). Hidden now, freed a few frames later (DeferredFree.cs): a
        // multimesh freed while a queued frame still draws it takes its uniform set with it (a c0000005 crash)
        for (int i = 0; i < b.Rids.Count; i++) { if ((i & 1) == 0) RenderingServer.InstanceSetVisible(b.Rids[i], false); DeferredFree.FreeRid(b.Rids[i]); }
        _spRidLive -= b.Rids.Count;
        b.Rids.Clear();
    }

    void SpFreeBuilt()
    {
        foreach (var b in _spBuiltCells.Values) SpFreeBuiltEntry(b);
        foreach (var b in _spBuiltBlocks.Values) SpFreeBuiltEntry(b);
        _spBuiltCells.Clear(); _spBuiltBlocks.Clear();
        _spLastCam = new Vector3(float.NaN, 0, 0);
    }

    // Everything: running job, RS objects, mesh copies, owned meshes, arrays. keepUi: the window stays as it is.
    void SpFreeAll(bool keepUi = false)
    {
        _spCts?.Cancel(); _spCts = null; _spBusy = false; _spToken++; _spQueued = false;
        PsReset();   // PlaySpawns.cs
        SpFreeBuilt();
        foreach (var r in _spCopiedMeshes) DeferredFree.FreeRid(r);   // after the multimeshes that draw them (queued above, same delay, in order)
        _spCopiedMeshes.Clear();
        foreach (var am in _spAmCache.Values) if (IsInstanceValid(am)) DeferredFree.Keep(am);   // built for this layer only (released with the multimeshes above)
        DeferredFree.Hold(_spKeep.ToArray());   // the meshes / materials those multimeshes draw stay referenced as long
        _spAmCache.Clear(); _spKeep.Clear(); _spMeshRids.Clear(); _spFresh.Clear(); _spClaimed.Clear();
        _spTpls.Clear(); _spTplQueue.Clear(); _spTplTotal = 0;
        _spInst = null; _spPrefabs = null; _spByPrefab = null; _spCell = null; _spReady = false; _spDirty = false;
        Array.Clear(_spCatCount); _spGenCats = 0; _spLastRun = null;
        foreach (var k in _spAddedMats) matCache.Remove(k);
        foreach (var k in _spAddedTex) godotTexCache.Remove(k);
        foreach (var k in _spAddedNrm) normalTexCache.Remove(k);
        foreach (var k in _spAddedBio) _biomeMatCache.Remove(k);
        _spAddedMats.Clear(); _spAddedTex.Clear(); _spAddedNrm.Clear(); _spAddedBio.Clear(); _spMatBefore = _spTexBefore = _spNrmBefore = null; _spBioBefore = null; _spObjBefore = null;
        if (_spTicker != null && IsInstanceValid(_spTicker)) { _spTicker.OnExit = null; _spTicker.OnTick = null; _spTicker.QueueFree(); }
        _spTicker = null;
        if (!keepUi) { if (_spProgress != null) _spProgress.Value = 0; SpRefreshUi(); }
    }

    // Clear button / menu / New Map: free immediately and give the memory back.
    public string SpClearAll()
    {
        bool had = _spInst != null || _spBusy || _spQueued;
        SpFreeAll();
        // the prefab source this layer opened (client bundles, ~0.5-1 GB) goes too, unless a generator job uses it
        if (_spOwnsGenSource && !_genRunning && !_pmBusy && !_pftBusy) { lock (_genSourceLock) _genSource = null; _spOwnsGenSource = false; }
        if (!_tdDefer) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }   // LoadAsync.cs: TeardownMapAsync collects off the main thread
        return had ? SpMsg("cleared — all server spawns freed") : SpMsg("nothing to clear");
    }

    // ------------------------------------------------------------------ UI
    HSlider _spDistSlider; Label _spDistLbl;
    PanelContainer _spPanel; Label _spStatus, _spInfo; ProgressBar _spProgress; Button _spGen, _spCancel, _spClear; HSlider _spDensSlider; Label _spDensLbl;
    readonly CheckBox[] _spChecks = new CheckBox[SpCats]; CheckBox _spShowCb; SpinBox _spSeedBox;

    string SpMsg(string s) { _spLastMsg = s; if (_spStatus != null) _spStatus.Text = s; GD.Print("[spawns] " + s); return s; }

    public void ShowServerSpawns()
    {
        if (_spPanel == null || !IsInstanceValid(_spPanel)) BuildServerSpawnsPanel();
        _spPanel.Visible = true;
        _spPanel.MoveToFront();
        SpRefreshUi();
    }

    void BuildServerSpawnsPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _spPanel = new PanelContainer { Name = "ServerSpawnsPanel", Position = new Vector2(vs.X - 400, 90), Size = new Vector2(380, 520) };
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 5);
        box.AddChild(new Label { Text = "Shows what a Rust server would spawn on this map (its own spawn rules). View only — never saved.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) });
        var grid = new GridContainer { Columns = 2 };
        for (int c = 0; c < SpCats; c++)
        {
            int cc = c;
            var cb = new CheckBox { Text = SpCatNames[c], ButtonPressed = _spCatOn[c], SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            cb.Toggled += on => { _spCatOn[cc] = on; _spDirty = true; SpRefreshUi(); };
            _spChecks[c] = cb; grid.AddChild(cb);
        }
        box.AddChild(grid);
        var dh = new HBoxContainer();
        dh.AddChild(new Label { Text = "Density" });
        _spDensSlider = new HSlider { MinValue = 5, MaxValue = 100, Step = 5, Value = _spDensity * 100, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "100 % = a default server (spawn.max_density 1). Lower for weak PCs." };
        _spDensLbl = new Label { Text = $"{_spDensity * 100:0}%", CustomMinimumSize = new Vector2(44, 0) };
        _spDensSlider.ValueChanged += v => { _spDensity = (float)v / 100f; _spDensLbl.Text = $"{v:0}%"; };
        _spDensSlider.DragEnded += changed => { if (changed && _spInst != null && !_spBusy) _ = SpGenerateAsync(); };
        dh.AddChild(_spDensSlider); dh.AddChild(_spDensLbl);
        box.AddChild(dh);
        var ddh = new HBoxContainer();
        ddh.AddChild(new Label { Text = "Draw distance" });
        _spDistSlider = new HSlider { MinValue = 100, MaxValue = 3000, Step = 50, Value = SpDrawDist, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "How far spawns are drawn (lower = faster). Defaults to the graphics preset." };
        _spDistLbl = new Label { Text = $"{SpDrawDist:0} m", CustomMinimumSize = new Vector2(60, 0) };
        _spDistSlider.ValueChanged += v => { _spDrawOverride = Math.Abs((float)v - SpPresetDist) < 1f ? 0f : (float)v; _spDistLbl.Text = $"{v:0} m"; _spDirty = true; };
        ddh.AddChild(_spDistSlider); ddh.AddChild(_spDistLbl);
        box.AddChild(ddh);
        var sh = new HBoxContainer();
        sh.AddChild(new Label { Text = "Seed" });
        _spSeedBox = new SpinBox { MinValue = 1, MaxValue = 2147483647, Step = 1, Value = _spSeed, CustomMinimumSize = new Vector2(120, 0) };
        _spSeedBox.ValueChanged += v => _spSeed = (int)v;
        sh.AddChild(_spSeedBox);
        _spShowCb = new CheckBox { Text = "Show", ButtonPressed = _spShow, TooltipText = "Hide without clearing" };
        _spShowCb.Toggled += on => { _spShow = on; _spDirty = true; };
        sh.AddChild(_spShowCb);
        box.AddChild(sh);
        CoopSpawnUiRow(box);   // CoopSpawnSync.cs
        var bh = new HBoxContainer();
        _spGen = new Button { Text = "Generate", CustomMinimumSize = new Vector2(110, 34) };
        _spGen.Pressed += () => _ = SpGenerateAsync();
        _spCancel = new Button { Text = "Cancel", CustomMinimumSize = new Vector2(80, 34) };
        _spCancel.Pressed += () => { if (_spQueued && !_spBusy) { _spQueued = false; SpMsg("cancelled"); SpRefreshUi(); } else if (_spBusy) { _spCts?.Cancel(); SpMsg("cancelling…"); } else if (_spTplQueue.Count > 0) SpClearAll(); };
        bh.AddChild(_spGen); bh.AddChild(_spCancel);
        box.AddChild(bh);
        _spClear = new Button { Text = "CLEAR  (free all spawns now)", CustomMinimumSize = new Vector2(360, 44), TooltipText = "Removes every spawned object and frees its memory immediately" };
        _spClear.AddThemeColorOverride("font_color", new Color(1f, 0.75f, 0.6f));
        _spClear.Pressed += () => SpClearAll();
        box.AddChild(_spClear);
        _spProgress = new ProgressBar { MinValue = 0, MaxValue = 100, CustomMinimumSize = new Vector2(360, 14) };
        box.AddChild(_spProgress);
        _spStatus = new Label { Text = _spLastMsg, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        box.AddChild(_spStatus);
        _spInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0), Modulate = new Color(0.75f, 0.8f, 0.9f) };
        box.AddChild(_spInfo);
        _spPanel.AddChild(box);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_spPanel);
        MakeFloating(_spPanel, "Server Spawns", 380, 520);
    }

    void SpRefreshUi()
    {
        if (_spPanel == null || !IsInstanceValid(_spPanel)) return;
        for (int c = 0; c < SpCats; c++)
            if (_spChecks[c] != null)
            {
                bool missing = _spInst != null && _spCatOn[c] && (_spGenCats & (1 << c)) == 0;
                _spChecks[c].SetPressedNoSignal(_spCatOn[c]);
                _spChecks[c].Text = SpCatNames[c] + (_spInst != null && (_spGenCats & (1 << c)) != 0 ? $"  ({_spCatCount[c]})" : missing ? "  (Generate)" : "");
            }
        if (_spGen != null) { _spGen.Disabled = _spBusy; _spGen.Text = _spInst == null ? "Generate" : "Regenerate"; }
        if (_spCancel != null) _spCancel.Disabled = !_spBusy && !_spQueued && _spTplQueue.Count == 0;
        if (_spDistSlider != null && !_spDistSlider.HasFocus()) { _spDistSlider.SetValueNoSignal(SpDrawDist); _spDistLbl.Text = $"{SpDrawDist:0} m"; }
        if (_spInfo != null)
            _spInfo.Text = $"Graphics preset {GfxPresetNames[SpPreset]}: up to {SpMaxTotal / 1000}k objects, drawn within {SpDrawDist:0} m (LOD {SpLod0:0}/{SpLod1:0} m)."
                + (_spInst != null ? $"\nNow: {_spInst.Length} objects, {_spBuiltCells.Count + _spBuiltBlocks.Count} cells drawn, {_spRidLive / 2} batches." : "");
    }

    bool SpAnyInRange()
    {
        if (_cam == null || _spCell == null) return false;
        var cp = _cam.GlobalPosition; float half = _heightSize * 0.5f, dy = Math.Max(0f, cp.Y - SampleTerrain(cp.X, cp.Z));
        for (int k = 0; k < _spCell.Length; k++)
            if (_spCell[k].Length > 0 && SpRectDist(cp, dy, -half + (k % _spSide) * SpCellSize, -half + (k / _spSide) * SpCellSize, SpCellSize) < SpDrawDist * SpCatDist[SpCatCollect]) return true;
        return false;
    }

}
