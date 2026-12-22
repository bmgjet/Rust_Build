using ProtoBuf;

namespace RustBuild.MapIO;

/// <summary>
/// Custom .prefab brush-file container (PrefabSerialization.PrefabData). Only members 3 (prefab list) + 11 (checksum) are modeled —
/// protobuf-net skips unknown members on read, so other editors' files (which may also carry
/// options/textures/paths/ioData/npc/vehicle/block lists) still load their prefab list fine.
/// Written files carry ONLY member 3 (missing members are tolerated; CopyPasteParser itself
/// writes just prefabs/serializedBlocks).
/// </summary>
[Serializable, ProtoContract]
public class PrefabBrushFile
{
    [ProtoMember(1)] public PBOptions options;   // selection circle (diameter, fade) + layer masks: other editors stamp the sidecar textures with these
    [ProtoMember(3)] public List<PrefabData> prefabs = new();
    [ProtoMember(4)] public List<PathData> paths = new();   // custom prefabs may carry roads/rivers/rails (relative to the origin)
    [ProtoMember(5)] public PBIOData ioData = new();          // wired IO entities (positions relative to the origin)
    [ProtoMember(10)] public PBBlockList serializedBlocks = new();   // building blocks with their grade (the standard format puts bases here, not in prefabs)
    [ProtoMember(11)] public string checksum = string.Empty;

    // Terrain region: a square grid of
    // terrSide×terrSide samples centred on the brush origin, world span terrMeters. terrHeight =
    // terrSide² little-endian int16 in the SAME encoding as the .map height blob (worldY = -500 +
    // s/32766*1000); terrSplat = 8 planar byte layers (terrSide² each) in the .map splat order
    // (Dirt,Snow,Sand,Rock,Grass,Forest,Stones,Gravel). terrSide==0 => no terrain captured.
    // Members 20+ are port-only (the shared format uses 1-11; protobuf-net skips them).
    [ProtoMember(20)] public int terrSide;
    [ProtoMember(21)] public float terrMeters;
    [ProtoMember(22)] public byte[] terrHeight = System.Array.Empty<byte>();
    [ProtoMember(23)] public byte[] terrSplat = System.Array.Empty<byte>();

    // Extra terrain layers captured on the SAME terrSide×terrSide grid (same world footprint as
    // height/splat, sampled at height spacing). terrBiome = terrBiomeChannels planar byte layers
    // (terrSide² each, .map biome order; channel count may be 4 or 5 depending on the source map);
    // terrAlpha = single byte plane (terrSide²); terrTopo = terrSide² little-endian int32 topology
    // bitmasks. Each is optional — a brush may carry height+splat only. Members 24+ are port-only.
    [ProtoMember(24)] public int terrBiomeChannels;
    [ProtoMember(25)] public byte[] terrBiome = System.Array.Empty<byte>();
    [ProtoMember(26)] public byte[] terrAlpha = System.Array.Empty<byte>();
    [ProtoMember(27)] public byte[] terrTopo = System.Array.Empty<byte>();

    // Exact terrain capture at each map layer's own resolution (members 28+, port-only). Unity space relative to the origin:
    // texel (row r, col c) sits at local (x0 + c*spacing, z0 + r*spacing); kind 0 = height (int16 LE, raw .map units relative
    // to the origin's ground), 1 = splat (8 planes), 2 = biome (channels planes), 3 = alpha (1 plane), 4 = topology (int32 LE).
    // region = closed polygon (x,z pairs, Unity local); texels outside it are not applied. regionFade = suggested blend width.
    // Files from other editors keep their layers in sidecar PNGs (<file>.heights/.splat0/.splat1/.biome/.alpha/.topology);
    // the editor reads those into these fields after loading.
    [ProtoMember(28)] public List<PBTerrLayer> terrLayers = new();
    [ProtoMember(29, IsPacked = true)] public float[] region = System.Array.Empty<float>();
    [ProtoMember(30)] public float regionFade;

    [ProtoIgnore] public uint Version { get; set; } = Version_;
    internal const uint Version_ = 1u;

    [ProtoIgnore] public bool HasTerrain => (terrSide > 0 && terrHeight != null && terrHeight.Length == terrSide * terrSide * 2) || HasLayers;
    [ProtoIgnore] public bool HasLayers => terrLayers != null && terrLayers.Count > 0;
    [ProtoIgnore] public bool HasBiome => terrSide > 0 && terrBiomeChannels > 0 && terrBiome != null && terrBiome.Length == terrSide * terrSide * terrBiomeChannels;
    [ProtoIgnore] public bool HasAlpha => terrSide > 0 && terrAlpha != null && terrAlpha.Length == terrSide * terrSide;
    [ProtoIgnore] public bool HasTopo => terrSide > 0 && terrTopo != null && terrTopo.Length == terrSide * terrSide * 4;
}

/// <summary>
/// .prefab file IO: uint32 version prefix (1) + lz4net LZ4Stream-framed protobuf PrefabBrushFile.
/// Mirrors PrefabSerialization write variants (version 1 + LZ4 Writing/Compressed,
/// blockSize -54 => 1 MiB default framing identical to .map blobs).
/// </summary>
public static class PrefabFile
{
    public const uint Version = 1u;

    public static PrefabBrushFile Load(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        uint version = br.ReadUInt32();
        if (version > 2)
            throw new InvalidDataException($"unexpected .prefab version {version}");
        byte[] plain = Lz4NetFraming.DecompressAll(fs);
        using var ms = new MemoryStream(plain);
        MapProto.Warm(); var data = Serializer.Deserialize<PrefabBrushFile>(ms);
        data.Version = version;
        return data;
    }

    public static void Save(string path, PrefabBrushFile data, uint version = Version)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write(version);
        using var ms = new MemoryStream();
        MapProto.Warm(); Serializer.Serialize(ms, data);
        ms.Position = 0;
        Lz4NetFraming.CompressAll(ms, fs);
    }
}

/// <summary>ProtoBuf.SerializedIOData / SerializedIOEntity / SerializedConnectionData (custom prefab member 5).
/// Inputs/outputs are slot-indexed; protobuf-net cannot carry null elements, so unconnected slots are
/// written as an entry with an empty fullPath and read back as null.</summary>
[Serializable, ProtoContract]
public class PBIOData
{
    [ProtoMember(1)] public List<PBIOEntity> entities = new();
}

[Serializable, ProtoContract]
public class PBIOEntity
{
    [ProtoMember(1)] public string fullPath;
    [ProtoMember(2)] public VectorData position;
    [ProtoMember(3)] public PBConnection[] inputs;
    [ProtoMember(4)] public PBConnection[] outputs;
    [ProtoMember(5)] public int accessLevel;
    [ProtoMember(6)] public int doorEffect;
    [ProtoMember(7)] public float timerLength;
    [ProtoMember(8)] public int frequency;
    [ProtoMember(9)] public bool unlimitedAmmo;
    [ProtoMember(10)] public bool peaceKeeper;
    [ProtoMember(11)] public string autoTurretWeapon;
    [ProtoMember(12)] public int branchAmount;
    [ProtoMember(13)] public int targetCounterNumber;
    [ProtoMember(14)] public string rcIdentifier;
    [ProtoMember(15)] public bool counterPassthrough;
    [ProtoMember(16)] public int floors = 1;
    [ProtoMember(17)] public string phoneName;
}

[Serializable, ProtoContract]
public class PBConnection
{
    [ProtoMember(1)] public string fullPath;
    [ProtoMember(2)] public VectorData position;
    [ProtoMember(3)] public bool input;
    [ProtoMember(4)] public int connectedTo;
    [ProtoMember(5)] public int type;
}

/// <summary>ProtoBuf.SerializedBlockList (custom prefab member 10): building blocks + grade (0 twig .. 4 top tier).</summary>
[Serializable, ProtoContract]
public class PBBlockList
{
    [ProtoMember(1)] public List<PBBlockData> list = new();
}

[Serializable, ProtoContract]
public class PBBlockData
{
    [ProtoMember(1)] public PrefabData prefabData;
    [ProtoMember(2)] public int grade;
    // port-only (the shared format uses 1-2; protobuf-net skips them): building skin, container colour, wallpaper skin + 1 per side (0 = none)
    [ProtoMember(20)] public ulong rbSkin;
    [ProtoMember(21)] public uint rbColour;
    [ProtoMember(22)] public ulong rbWall0;
    [ProtoMember(23)] public ulong rbWall1;
}

/// <summary>PrefabSerialization.Options (custom prefab member 1): Radius = selection circle DIAMETER in metres, Fade = blend
/// width, masks = which splat / biome / topology channels the sidecar textures apply.</summary>
[Serializable, ProtoContract]
public class PBOptions
{
    [ProtoMember(1)] public int Radius;
    [ProtoMember(2)] public int Fade;
    [ProtoMember(3)] public int SplatMask;
    [ProtoMember(4)] public int BiomeMask;
    [ProtoMember(5)] public int TopologyMask;
}

/// <summary>One exactly captured terrain layer of a custom prefab (see PrefabBrushFile.terrLayers).</summary>
[Serializable, ProtoContract]
public class PBTerrLayer
{
    [ProtoMember(1)] public int kind;
    [ProtoMember(2)] public int w;
    [ProtoMember(3)] public int h;
    [ProtoMember(4)] public int channels = 1;
    [ProtoMember(5)] public float x0;
    [ProtoMember(6)] public float z0;
    [ProtoMember(7)] public float spacing;
    [ProtoMember(8)] public byte[] data = System.Array.Empty<byte>();
}
