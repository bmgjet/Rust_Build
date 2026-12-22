using ProtoBuf;

// Contracts mirror Rust.Data/ProtoBuf + Rust.World WorldSerialization (protobuf member IDs verified
// against Rust.Data.dll / Rust.World.dll).
namespace RustBuild.MapIO;

[Serializable, ProtoContract]
public class VectorData
{
    [ProtoMember(1)] public float x;
    [ProtoMember(2)] public float y;
    [ProtoMember(3)] public float z;

    public VectorData() { }
    public VectorData(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    public override string ToString() => $"({x:F3}, {y:F3}, {z:F3})";
}

[Serializable, ProtoContract]
public class MapData
{
    [ProtoMember(1)] public string name;
    [ProtoMember(2)] public byte[] data;
}

[Serializable, ProtoContract]
public class PrefabData
{
    [ProtoMember(1)] public string category;
    [ProtoMember(2)] public uint id;
    [ProtoMember(3)] public VectorData position;
    [ProtoMember(4)] public VectorData rotation; // stored as euler angles (Unity Quaternion.eulerAngles)
    [ProtoMember(5)] public VectorData scale;
}

[Serializable, ProtoContract]
public class PathData
{
    [ProtoMember(1)] public string name;
    [ProtoMember(2)] public bool spline;
    [ProtoMember(3)] public bool start;
    [ProtoMember(4)] public bool end;
    [ProtoMember(5)] public float width;
    [ProtoMember(6)] public float innerPadding;
    [ProtoMember(7)] public float outerPadding;
    [ProtoMember(8)] public float innerFade;
    [ProtoMember(9)] public float outerFade;
    [ProtoMember(10)] public float randomScale;
    [ProtoMember(11)] public float meshOffset;
    [ProtoMember(12)] public float terrainOffset;
    [ProtoMember(13)] public int splat;
    [ProtoMember(14)] public int topology;
    [ProtoMember(15)] public VectorData[] nodes;
    [ProtoMember(16)] public int hierarchy;   // path tier (roads: 0 main, 1 side, 2 trail; rails: ring/branch/siding)
}

[Serializable, ProtoContract]
public class WorldData
{
    [ProtoMember(1)] public uint size = 4000u;
    [ProtoMember(2)] public List<MapData> maps = new();
    [ProtoMember(3)] public List<PrefabData> prefabs = new();
    [ProtoMember(4)] public List<PathData> paths = new();
}

[Serializable, ProtoContract]
public class ExportData
{
    [ProtoMember(1)] public uint size = 4000u;
    [ProtoMember(2)] public string name;
    [ProtoMember(3)] public byte[] data;
    [ProtoMember(4)] public int res;
}
