using System;
using UnityEngine;

/// <summary>
/// Static terrain context, ported from TerrainMeta (+ TerrainGenerator.CreateTerrain). Rendering/physics members
/// are gone; maps are plain components on a hidden "Terrain" GameObject so GetComponent-style code still works.
/// </summary>
public class TerrainMeta : MonoBehaviour
{
    public static TerrainConfig Config { get; private set; }
    public static TerrainData Data { get; private set; }
    public static TerrainData TerrainData => Data;
    public static Transform Transform { get; private set; }
    public static Vector3 Position { get; private set; }
    public static Vector3 Size { get; private set; }
    public static Vector3 Center => Position + Size * 0.5f;
    public static Vector3 Max => Position + Size;
    public static Vector3 OneOverSize { get; private set; }
    public static Vector3 HighestPoint { get; set; }
    public static Vector3 LowestPoint { get; set; }
    public static float LootAxisAngle { get; private set; }
    public static float BiomeAxisAngle { get; private set; }
    public static Vector3 MarginSize => Size * 3f;

    public static TerrainPath Path { get; private set; }
    public static TerrainBiomeMap BiomeMap { get; private set; }
    public static TerrainAlphaMap AlphaMap { get; private set; }
    public static TerrainHeightMap HeightMap { get; private set; }
    public static TerrainSplatMap SplatMap { get; private set; }
    public static TerrainTopologyMap TopologyMap { get; private set; }
    public static TerrainWaterMap WaterMap { get; private set; }
    public static TerrainPlacementMap PlacementMap { get; private set; }

    // --- TerrainGenerator constants ---
    public static int GetHeightMapRes() => Mathf.Min(4096, Mathf.ClosestPowerOfTwo((int)((float)World.Size * 1f))) + 1;
    public static int GetSplatMapRes() => Mathf.Min(2048, Mathf.NextPowerOfTwo((int)((float)World.Size * 0.5f)));
    public static int GetBaseMapRes() => Mathf.Min(2048, Mathf.NextPowerOfTwo((int)((float)World.Size * 0.01f)));

    /// <summary>
    /// TerrainGenerator.CreateTerrain + TerrainMeta.Init + SetupComponents: size (World.Size, 1000, World.Size),
    /// positioned at (-size/2, -500, -size/2) (the procedural scene's TerrainGenerator sits at y = -500).
    /// </summary>
    public static GameObject CreateTerrain(float terrainBaseY = -500f)
    {
        var data = new TerrainData
        {
            baseMapResolution = GetBaseMapRes(),
            heightmapResolution = GetHeightMapRes(),
            alphamapResolution = GetSplatMapRes(),
            size = new Vector3(World.Size, 1000f, World.Size),
        };
        var go = new GameObject("Terrain");
        go.transform.position = new Vector3(0f, terrainBaseY, 0f) + new Vector3((float)(0L - (long)World.Size) * 0.5f, 0f, (float)(0L - (long)World.Size) * 0.5f);
        var meta = go.AddComponent<TerrainMeta>();
        go.AddComponent<TerrainBiomeMap>();
        go.AddComponent<TerrainAlphaMap>();
        go.AddComponent<TerrainHeightMap>();
        go.AddComponent<TerrainSplatMap>();
        go.AddComponent<TerrainTopologyMap>();
        go.AddComponent<TerrainWaterMap>();
        go.AddComponent<TerrainPlacementMap>();
        go.AddComponent<TerrainPath>();
        meta.Init(data, new TerrainConfig());
        meta.SetupComponents();
        return go;
    }

    public void Init(TerrainData terrainData, TerrainConfig config)
    {
        Data = terrainData;
        Config = config;
        Transform = transform;
        Size = terrainData.size;
        OneOverSize = Size.Inverse();
        Position = transform.position;
        Path = GetComponent<TerrainPath>();
        BiomeMap = GetComponent<TerrainBiomeMap>();
        AlphaMap = GetComponent<TerrainAlphaMap>();
        HeightMap = GetComponent<TerrainHeightMap>();
        SplatMap = GetComponent<TerrainSplatMap>();
        TopologyMap = GetComponent<TerrainTopologyMap>();
        WaterMap = GetComponent<TerrainWaterMap>();
        PlacementMap = GetComponent<TerrainPlacementMap>();
        HighestPoint = new Vector3(Position.x, Position.y + Size.y, Position.z);
        LowestPoint = new Vector3(Position.x, Position.y, Position.z);
        foreach (var ext in GetComponents<TerrainExtension>()) ext.Init(terrainData, config);
        // loot/biome axis angles derive from the world seed exactly as in the game
        uint seed = World.Seed;
        int num = SeedRandom.Range(ref seed, 0, 4) * 90;
        int num2 = SeedRandom.Range(ref seed, -45, 46);
        int num3 = SeedRandom.Sign(ref seed);
        LootAxisAngle = num;
        BiomeAxisAngle = num + num2 + num3 * 90;
        // MapGenny height.bangle / height.langle (-1 = keep the seed's angle)
        if (Tune.F("terrain.lootangle") >= 0f) LootAxisAngle = Tune.F("terrain.lootangle");
        if (Tune.F("terrain.biomeangle") >= 0f) BiomeAxisAngle = Tune.F("terrain.biomeangle");
    }

    public void SetupComponents()
    {
        foreach (var ext in GetComponents<TerrainExtension>()) { ext.Setup(); ext.isInitialized = true; }
    }
    public void PostSetupComponents()
    {
        foreach (var ext in GetComponents<TerrainExtension>()) ext.PostSetup();
    }

    /// <summary>Clears all static references (between generations).</summary>
    public static void Reset()
    {
        Path = null; BiomeMap = null; AlphaMap = null; HeightMap = null; SplatMap = null; TopologyMap = null;
        WaterMap = null; PlacementMap = null; Data = null; Config = null; Transform = null;
    }

    public static bool OutOfBounds(Vector3 worldPos)
    {
        if (worldPos.x < Position.x) return true;
        if (worldPos.z < Position.z) return true;
        if (worldPos.x > Position.x + Size.x) return true;
        if (worldPos.z > Position.z + Size.z) return true;
        return false;
    }
    public static bool OutOfMargin(Vector3 worldPos)
    {
        if (worldPos.x < Position.x - Size.x) return true;
        if (worldPos.z < Position.z - Size.z) return true;
        if (worldPos.x > Position.x + Size.x + Size.x) return true;
        if (worldPos.z > Position.z + Size.z + Size.z) return true;
        return false;
    }
    public static bool IsInBiome(Vector3 worldPos, TerrainBiome.Enum biome) =>
        ((uint)((BiomeMap == null) ? 2 : BiomeMap.GetBiomeMaxType(worldPos)) & (uint)biome) != 0;

    public static Vector3 Normalize(Vector3 worldPos)
    {
        float x = (worldPos.x - Position.x) * OneOverSize.x;
        float y = (worldPos.y - Position.y) * OneOverSize.y;
        float z = (worldPos.z - Position.z) * OneOverSize.z;
        return new Vector3(x, y, z);
    }
    public static float NormalizeX(float x) => (x - Position.x) * OneOverSize.x;
    public static float NormalizeY(float y) => (y - Position.y) * OneOverSize.y;
    public static float NormalizeZ(float z) => (z - Position.z) * OneOverSize.z;
    public static Vector3 Denormalize(Vector3 normPos)
    {
        float x = Position.x + normPos.x * Size.x;
        float y = Position.y + normPos.y * Size.y;
        float z = Position.z + normPos.z * Size.z;
        return new Vector3(x, y, z);
    }
    public static float DenormalizeX(float normX) => Position.x + normX * Size.x;
    public static float DenormalizeY(float normY) => Position.y + normY * Size.y;
    public static float DenormalizeZ(float normZ) => Position.z + normZ * Size.z;
}
