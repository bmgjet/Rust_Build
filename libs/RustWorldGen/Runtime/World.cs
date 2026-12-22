using System;
using System.Collections.Generic;
using System.Linq;
using RustBuild.MapIO;
using UnityEngine;

/// <summary>
/// Port of the static World class (generation subset). Serialization collects maps/prefabs/paths into a
/// RustBuild.MapIO.WorldData exactly like WorldSerialization; AddPrefab also spawns + applies terrain
/// placements/modifiers the way World.SpawnPrefab does when not cached.
/// </summary>
public static class World
{
    public static readonly Dictionary<string, HashSet<GameObject>> SpawnedPrefabs = new(StringComparer.OrdinalIgnoreCase);

    public static uint Seed { get; set; }
    public static uint Salt { get; set; }
    public static uint Size { get; set; }
    public static string Checksum { get; set; }
    public static long Timestamp { get; set; }
    public static string Url { get; set; }
    public static bool Procedural { get; set; } = true;
    public static bool Cached { get; set; }
    public static bool Networked { get; set; }
    public static bool Nexus => false;
    public static int SpawnIndex { get; set; }
    public static WorldSerialization Serialization { get; set; }
    public static WorldConfig Config { get; set; }
    public static string Name => "proceduralmap";

    public static void InitSeed(uint seed)
    {
        if (seed == 0) seed = 123456u;   // the game hashes a device id; a generator must be deterministic
        Seed = seed;
        RustWorldGen.RailExits.Reset();   // a new generation
    }
    public static void InitSalt(uint salt)
    {
        if (salt == 0) salt = 654321u;
        Salt = salt;
    }
    public static void InitSize(uint size)
    {
        if (size == 0) size = 4500u;
        if (size < 1000) size = 1000u;
        if (size > 6000) size = 6000u;
        Size = size;
    }

    public static byte[] GetMap(string name) => Serialization.GetMap(name)?.data;
    public static void AddMap(string name, byte[] data) => Serialization.AddMap(name, data);

    public static void AddPrefab(string category, Prefab prefab, Vector3 position, Quaternion rotation, Vector3 scale)
    {
        if (RustWorldGen.RoadGuard.Blocks(category, prefab, position, rotation, scale)) return;   // gen28: roads / rails kept clear
        Serialization.AddPrefab(category, prefab.ID, position, rotation, scale);
        if (RustWorldGen.WgTrace.W != null) RustWorldGen.WgTrace.L("ADD", prefab.Name, position, RustWorldGen.WgTrace.F(position.y));
        if (category == "Monument") { RustWorldGen.IslandMap.NoteMonument(prefab.Name); RustWorldGen.RailExits.Register(prefab, position, rotation, scale); }
        if (!Cached)
        {
            // the saved rotation is euler angles; re-deriving it keeps runtime spawn identical to a cached load
            rotation = Quaternion.Euler(rotation.eulerAngles);
            SpawnPrefab(category, prefab, position, rotation, scale);
        }
    }

    public static PathData PathListToPathData(PathList src) => new PathData
    {
        name = src.Name,
        spline = src.Spline,
        start = src.Start,
        end = src.End,
        width = src.Width,
        innerPadding = src.InnerPadding,
        outerPadding = src.OuterPadding,
        innerFade = src.InnerFade,
        outerFade = src.OuterFade,
        randomScale = src.RandomScale,
        meshOffset = src.MeshOffset,
        terrainOffset = src.TerrainOffset,
        splat = src.Splat,
        topology = src.Topology,
        hierarchy = src.Hierarchy,
        nodes = src.Path.Points.Select(v => new VectorData(v.x, v.y, v.z)).ToArray(),
    };

    public static PathList PathDataToPathList(PathData src)
    {
        PathList pathList = new PathList(src.name, (src.nodes ?? Array.Empty<VectorData>()).Select(v => new Vector3(v.x, v.y, v.z)).ToArray());
        pathList.Spline = src.spline;
        pathList.Start = src.start;
        pathList.End = src.end;
        pathList.Width = src.width;
        pathList.InnerPadding = src.innerPadding;
        pathList.OuterPadding = src.outerPadding;
        pathList.InnerFade = src.innerFade;
        pathList.OuterFade = src.outerFade;
        pathList.RandomScale = src.randomScale;
        pathList.MeshOffset = src.meshOffset;
        pathList.TerrainOffset = src.terrainOffset;
        pathList.Splat = src.splat;
        pathList.Topology = src.topology; pathList.Hierarchy = src.hierarchy;
        pathList.Path.RecalculateTangents();
        return pathList;
    }

    public static IEnumerable<PathList> GetPaths(string name) => Serialization.GetPaths(name).Select(PathDataToPathList);
    public static void AddPaths(IEnumerable<PathList> paths) { foreach (PathList p in paths) AddPath(p); }
    public static void AddPath(PathList path)
    {
        Serialization.AddPath(PathListToPathData(path));
        RustWorldGen.WorldGenContext.PathHierarchies.Add(path.Hierarchy);
    }

    static void SpawnPrefab(string category, Prefab prefab, Vector3 position, Quaternion rotation, Vector3 scale)
    {
        if (prefab != null && (bool)prefab.Object)
        {
            if (!Cached)
            {
                prefab.ApplyTerrainPlacements(position, rotation, scale);
                prefab.ApplyTerrainModifiers(position, rotation, scale);
            }
            GameObject instance = prefab.Spawn(position, rotation, scale);
            TrackSpawnedPrefab(category, instance);
        }
    }

    public static void TrackSpawnedPrefab(string category, GameObject instance)
    {
        if (string.IsNullOrEmpty(category) || instance == null) return;
        if (!SpawnedPrefabs.TryGetValue(category, out var set)) SpawnedPrefabs[category] = set = new HashSet<GameObject>();
        set.Add(instance);
    }

    internal static void Reset()
    {
        SpawnedPrefabs.Clear();
        Serialization = new WorldSerialization();
        Cached = false;
        Procedural = true;
        SpawnIndex = 0;
        Checksum = null;
    }
}

/// <summary>WorldSerialization (Rust.World) over RustBuild.MapIO.WorldData.</summary>
public class WorldSerialization
{
    public const uint CurrentVersion = 10u;
    public WorldData world = new WorldData { size = 4000u };

    public MapData GetMap(string name) => world.maps.FirstOrDefault(m => m.name == name);
    public void AddMap(string name, byte[] data) => world.maps.Add(new MapData { name = name, data = data });
    public IEnumerable<PrefabData> GetPrefabs(string category) => world.prefabs.Where(p => p.category == category);

    public void AddPrefab(string category, uint id, Vector3 position, Quaternion rotation, Vector3 scale)
    {
        Vector3 e = rotation.eulerAngles;   // VectorData implicit from Quaternion = eulerAngles
        world.prefabs.Add(new PrefabData
        {
            category = category,
            id = id,
            position = new VectorData(position.x, position.y, position.z),
            rotation = new VectorData(e.x, e.y, e.z),
            scale = new VectorData(scale.x, scale.y, scale.z),
        });
    }

    public IEnumerable<PathData> GetPaths(string name) => world.paths.Where(p => p.name.Contains(name));
    public PathData GetPath(string name) => world.paths.FirstOrDefault(p => p.name == name);
    public void AddPath(PathData path) => world.paths.Add(path);
    public void Clear() { world.maps.Clear(); world.prefabs.Clear(); world.paths.Clear(); }
}

/// <summary>Port of WorldConfig (tier/biome percentages, path toggles, prefab black/whitelist).</summary>
public class WorldConfig
{
    public float PercentageTier0 = 0.3f;
    public float PercentageTier1 = 0.3f;
    public float PercentageTier2 = 0.4f;
    public float PercentageBiomeArid = 0.4f;
    public float PercentageBiomeTemperate = 0.15f;
    public float PercentageBiomeTundra = 0.15f;
    public float PercentageBiomeArctic = 0.3f;
    public float PercentageBiomeJungle = 0.5f;
    public bool MainRoads = true;
    public bool SideRoads = true;
    public bool Trails = true;
    public bool Rivers = true;
    public bool Powerlines = true;
    public bool AboveGroundRails = true;
    public bool BelowGroundRails = true;
    public bool UnderwaterLabs = true;
    public List<string> PrefabBlacklist = new List<string>();
    public List<string> PrefabWhitelist = new List<string>();

    public bool IsPrefabAllowed(string name)
    {
        if (PrefabBlacklist.Count > 0)
            foreach (string item in PrefabBlacklist)
                if (name.Contains(item)) return false;
        if (PrefabWhitelist.Count > 0)
        {
            foreach (string item2 in PrefabWhitelist)
                if (name.Contains(item2)) return true;
            return false;
        }
        return true;
    }

    /// <summary>LoadFromWorldConfig: what the game does for a custom world.configstring (normalises percentages).</summary>
    public void LoadFromWorldConfig(WorldConfig data)
    {
        float num = data.PercentageTier0 + data.PercentageTier1 + data.PercentageTier2;
        if (num > 0f)
        {
            PercentageTier0 = data.PercentageTier0 / num;
            PercentageTier1 = data.PercentageTier1 / num;
            PercentageTier2 = data.PercentageTier2 / num;
        }
        else
        {
            PercentageTier0 = 0f; PercentageTier1 = 1f; PercentageTier2 = 0f;
        }
        float num2 = data.PercentageBiomeArid + data.PercentageBiomeTemperate + data.PercentageBiomeTundra + data.PercentageBiomeArctic;
        if (num2 > 0f)
        {
            PercentageBiomeArid = data.PercentageBiomeArid / num2;
            PercentageBiomeTemperate = data.PercentageBiomeTemperate / num2;
            PercentageBiomeTundra = data.PercentageBiomeTundra / num2;
            PercentageBiomeArctic = data.PercentageBiomeArctic / num2;
        }
        else
        {
            PercentageBiomeArid = 0f; PercentageBiomeTemperate = 1f; PercentageBiomeTundra = 0f; PercentageBiomeArctic = 0f;
        }
        // note: the game does not copy PercentageBiomeJungle here (it keeps its default 0.5)
        MainRoads = data.MainRoads;
        SideRoads = data.SideRoads;
        Trails = data.Trails;
        Rivers = data.Rivers;
        Powerlines = data.Powerlines;
        AboveGroundRails = data.AboveGroundRails;
        BelowGroundRails = data.BelowGroundRails;
        UnderwaterLabs = data.UnderwaterLabs;
        PrefabBlacklist.Clear();
        if (data.PrefabBlacklist != null && data.PrefabBlacklist.Count > 0) PrefabBlacklist.AddRange(data.PrefabBlacklist);
        PrefabWhitelist.Clear();
        if (data.PrefabWhitelist != null && data.PrefabWhitelist.Count > 0) PrefabWhitelist.AddRange(data.PrefabWhitelist);
    }
}
