using System.Runtime.InteropServices;
using UnityEngine;

// GenerateHeight / GenerateBiome / GenerateTopology / GenerateSplat: the base maps come from RustNative.dll
// (signatures as in the decompiled components). Each writes the map's dst array (== src: no Push active).

public class GenerateHeight : ProceduralComponent
{
    [DllImport("RustNative", EntryPoint = "generate_height")]
    public unsafe static extern void Native_GenerateHeight(short* map, int res, Vector3 pos, Vector3 size, uint seed, float lootAngle, float lootTier0, float lootTier1, float lootTier2, float biomeAngle, float biomeArid, float biomeTemperate, float biomeTundra, float biomeArctic);

    public unsafe override void Process(uint seed)
    {
        fixed (short* p = TerrainMeta.HeightMap.dst.Array)
        {
            Native_GenerateHeight(p, TerrainMeta.HeightMap.res, TerrainMeta.Position, TerrainMeta.Size, seed, TerrainMeta.LootAxisAngle,
                World.Config.PercentageTier0, World.Config.PercentageTier1, World.Config.PercentageTier2, TerrainMeta.BiomeAxisAngle,
                World.Config.PercentageBiomeArid, World.Config.PercentageBiomeTemperate, World.Config.PercentageBiomeTundra, World.Config.PercentageBiomeArctic);
        }
        RustWorldGen.GennyMods.AfterHeight();
        RustWorldGen.TuneTerrain.AfterHeight();   // proc26: land scale, offset, detail noise, smoothing
    }
}

public class GenerateBiome : ProceduralComponent
{
    [DllImport("RustNative", EntryPoint = "generate_biome")]
    public unsafe static extern void Native_GenerateBiome(byte* nativeArrayPtr, int res, Vector3 pos, Vector3 size, uint seed, float lootAngle, float lootTier0, float lootTier1, float lootTier2, float biomeAngle, float biomeArid, float biomeTemperate, float biomeTundra, float biomeArctic, float biomeJungle, short* heightmap, int heightres);

    public unsafe override void Process(uint seed)
    {
        // the native code only writes the channels it blends at each texel and expects the game's zeroed map: re-run on an
        // existing map (Procedural Manager) the old weights stayed (temperate 255 + tundra 255 = a bright stripe, brighter each run)
        System.Array.Clear(TerrainMeta.BiomeMap.dst.Array);
        fixed (byte* p = TerrainMeta.BiomeMap.dst.Array)
        fixed (short* h = TerrainMeta.HeightMap.src.Array)
        {
            Native_GenerateBiome(p, TerrainMeta.BiomeMap.res, TerrainMeta.Position, TerrainMeta.Size, seed, TerrainMeta.LootAxisAngle,
                World.Config.PercentageTier0, World.Config.PercentageTier1, World.Config.PercentageTier2, TerrainMeta.BiomeAxisAngle,
                World.Config.PercentageBiomeArid, World.Config.PercentageBiomeTemperate, World.Config.PercentageBiomeTundra, World.Config.PercentageBiomeArctic,
                World.Config.PercentageBiomeJungle, h, TerrainMeta.HeightMap.res);
        }
    }
}

public class GenerateTopology : ProceduralComponent
{
    [DllImport("RustNative", EntryPoint = "generate_topology")]
    public unsafe static extern void Native_GenerateTopology(int* map, int res, Vector3 pos, Vector3 size, uint seed, float lootAngle, float lootTier0, float lootTier1, float lootTier2, float biomeAngle, float biomeArid, float biomeTemperate, float biomeTundra, float biomeArctic, short* heightmap, int heightres, byte* biomemap, int biomeres);

    // bits the native step writes (seen in its output); on an existing map these are replaced, every other bit (roads,
    // monuments, rivers, painted topology) is kept. The native code reads its own side bits back, so on an already
    // generated map Beachside / Forestside / Oceanside / Mainland / Alt grew a little with every run.
    const int NativeBits = (int)(TerrainTopology.Enum.Field | TerrainTopology.Enum.Cliff | TerrainTopology.Enum.Summit | TerrainTopology.Enum.Beachside
        | TerrainTopology.Enum.Beach | TerrainTopology.Enum.Forest | TerrainTopology.Enum.Forestside | TerrainTopology.Enum.Ocean | TerrainTopology.Enum.Oceanside
        | TerrainTopology.Enum.Offshore | TerrainTopology.Enum.Alt | TerrainTopology.Enum.Tier0 | TerrainTopology.Enum.Tier1 | TerrainTopology.Enum.Tier2
        | TerrainTopology.Enum.Mainland | TerrainTopology.Enum.Hilltop);

    public unsafe override void Process(uint seed)
    {
        int[] dst = TerrainMeta.TopologyMap.dst.Array, gen = new int[dst.Length];   // the game's zeroed map
        fixed (int* p = gen)
        fixed (short* h = TerrainMeta.HeightMap.src.Array)
        fixed (byte* b = TerrainMeta.BiomeMap.src.Array)
        {
            Native_GenerateTopology(p, TerrainMeta.TopologyMap.res, TerrainMeta.Position, TerrainMeta.Size, seed, TerrainMeta.LootAxisAngle,
                World.Config.PercentageTier0, World.Config.PercentageTier1, World.Config.PercentageTier2, TerrainMeta.BiomeAxisAngle,
                World.Config.PercentageBiomeArid, World.Config.PercentageBiomeTemperate, World.Config.PercentageBiomeTundra, World.Config.PercentageBiomeArctic,
                h, TerrainMeta.HeightMap.res, b, TerrainMeta.BiomeMap.res);
        }
        int mask = NativeBits;
        foreach (int v in gen) mask |= v;
        for (int i = 0; i < dst.Length; i++) dst[i] = (dst[i] & ~mask) | gen[i];
        if (RustWorldGen.IslandMap.Enabled) RustWorldGen.IslandTiers.Apply(Tune.B("island.tiers"));
    }
}

public class GenerateSplat : ProceduralComponent
{
    [DllImport("RustNative", EntryPoint = "generate_splat")]
    public unsafe static extern void Native_GenerateSplat(byte* map, int res, Vector3 pos, Vector3 size, uint seed, float lootAngle, float biomeAngle, short* heightmap, int heightres, byte* biomemap, int biomeres, int* topologymap, int topologyres);

    public unsafe override void Process(uint seed)
    {
        System.Array.Clear(TerrainMeta.SplatMap.dst.Array);   // as the biome: the native code expects a zeroed map
        fixed (byte* p = TerrainMeta.SplatMap.dst.Array)
        fixed (short* h = TerrainMeta.HeightMap.src.Array)
        fixed (byte* b = TerrainMeta.BiomeMap.src.Array)
        fixed (int* t = TerrainMeta.TopologyMap.src.Array)
        {
            Native_GenerateSplat(p, TerrainMeta.SplatMap.res, TerrainMeta.Position, TerrainMeta.Size, seed, TerrainMeta.LootAxisAngle, TerrainMeta.BiomeAxisAngle,
                h, TerrainMeta.HeightMap.res, b, TerrainMeta.BiomeMap.res, t, TerrainMeta.TopologyMap.res);
        }
    }
}
