using ProtoBuf;

namespace RustBuild.MapIO;

// Protobuf layouts of the binary blocks inside protected map data (ProtectedData.cs). Used to show them and to build test
// maps; the editor writes the blocks back as they were read unless it changed them (custom topology).
[ProtoContract] public class PdTopoLayer { [ProtoMember(1)] public string Name; [ProtoMember(2)] public string[] Layers; [ProtoMember(3)] public byte[] Data; }
[ProtoContract] public class PdTopoCollection { [ProtoMember(1)] public List<PdTopoLayer> Layers = new(); }

[ProtoContract] public class PdLootItem
{
    [ProtoMember(1)] public string Shortname; [ProtoMember(2)] public int Minimum; [ProtoMember(3)] public int Maximum; [ProtoMember(4)] public bool Blueprint;
    [ProtoMember(5)] public ulong SkinId; [ProtoMember(6, IsRequired = true)] public float Weight = 1f; [ProtoMember(7)] public string ItemName; [ProtoMember(8)] public string ItemText;
    [ProtoMember(9, IsRequired = true)] public float MinCondition = 1f; [ProtoMember(10, IsRequired = true)] public float MaxCondition = 1f;
}
[ProtoContract] public class PdLootProfile
{
    [ProtoMember(1)] public string Filename = ""; [ProtoMember(2)] public List<PdLootItem> Items = new();
    [ProtoMember(3, IsRequired = true)] public int RespawnMin = 1; [ProtoMember(4, IsRequired = true)] public int RespawnMax = 1;
    [ProtoMember(5, IsRequired = true)] public int RefreshMin = 1; [ProtoMember(6, IsRequired = true)] public int RefreshMax = 1;
    [ProtoMember(7, IsRequired = true)] public int AmountMin = 1; [ProtoMember(8, IsRequired = true)] public int AmountMax = 1;
}
[ProtoContract] public class PdLootCollection { [ProtoMember(1)] public List<PdLootProfile> Profiles = new(); }

[ProtoContract] public class PdVendItem
{
    [ProtoMember(1)] public string Sell; [ProtoMember(2, IsRequired = true)] public int SellAmount = 1; [ProtoMember(3)] public bool SellBp;
    [ProtoMember(4)] public string Currency; [ProtoMember(5, IsRequired = true)] public int CurrencyAmount = 1; [ProtoMember(6)] public bool CurrencyBp;
    [ProtoMember(7, IsRequired = true)] public int Weight = 1; [ProtoMember(8, IsRequired = true)] public int MaxStock = -1;
    [ProtoMember(9, IsRequired = true)] public int RefillAmount = 1; [ProtoMember(10, IsRequired = true)] public float RefillDelay = 10f;
    [ProtoMember(11)] public bool RandomPrice; [ProtoMember(12)] public int MinPrice; [ProtoMember(13)] public int MaxPrice;
    [ProtoMember(14)] public float LowPriceChance; [ProtoMember(15)] public int LowPriceMin; [ProtoMember(16)] public int LowPriceMax;
}
[ProtoContract] public class PdVendProfile { [ProtoMember(1)] public string Filename = ""; [ProtoMember(2)] public List<PdVendItem> Items = new(); [ProtoMember(3)] public bool NoDynamicPrice; }
[ProtoContract] public class PdVendCollection { [ProtoMember(1)] public List<PdVendProfile> Profiles = new(); }

[ProtoContract] public class PdKitItem
{
    [ProtoMember(1)] public int Slot; [ProtoMember(2)] public string Shortname; [ProtoMember(3, IsRequired = true)] public int Amount = 1; [ProtoMember(4)] public ulong SkinId;
    [ProtoMember(5)] public bool Blueprint; [ProtoMember(6, IsRequired = true)] public float Condition = 1f;
}
[ProtoContract] public class PdKitProfile { [ProtoMember(1)] public string Filename = ""; [ProtoMember(2)] public List<PdKitItem> Wear = new(); [ProtoMember(3)] public List<PdKitItem> Belt = new(); [ProtoMember(4)] public List<PdKitItem> Main = new(); }
[ProtoContract] public class PdKitCollection { [ProtoMember(1)] public List<PdKitProfile> Profiles = new(); }

[ProtoContract] public class PdKnot : Extensible { [ProtoMember(1)] public VectorData Position; [ProtoMember(2)] public VectorData TangentIn; [ProtoMember(3)] public VectorData TangentOut; [ProtoMember(5)] public int TangentMode; [ProtoMember(6)] public float Tension; }
[ProtoContract] public class PdSpline : Extensible { [ProtoMember(1)] public string Name; [ProtoMember(2)] public uint EntityId; [ProtoMember(3)] public int Index; [ProtoMember(4)] public bool Closed; [ProtoMember(5)] public List<PdKnot> Knots = new(); [ProtoMember(6)] public float Length; }
[ProtoContract] public class PdOcean { [ProtoMember(1)] public List<VectorData> Points = new(); [ProtoMember(2)] public float Spacing; }
[ProtoContract] public class PdApcNode { [ProtoMember(1)] public VectorData Position; [ProtoMember(2)] public List<int> Links = new(); }
// APC network as the server extension reads it (interest nodes: at least one, else the path is skipped; Settings: Bradleys per path)
[ProtoContract] public class PdApcInterest { [ProtoMember(1)] public VectorData Position; [ProtoMember(2)] public int NearestNode; }
[ProtoContract] public class PdApcSettings { [ProtoMember(1, IsRequired = true)] public int Count = 1; [ProtoMember(2)] public float RespawnMinutes; [ProtoMember(3, IsRequired = true)] public int Crates = -1; [ProtoMember(4, IsRequired = true)] public bool Scientists = true; [ProtoMember(5, IsRequired = true)] public bool RoadSpawned = true; }
[ProtoContract] public class PdApcNet { [ProtoMember(1)] public List<PdApcNode> Nodes = new(); [ProtoMember(2)] public List<PdApcInterest> InterestNodes = new(); [ProtoMember(4)] public PdApcSettings Settings; [ProtoMember(5)] public float Spacing; }
// MaxVelocity: -1 the ship keeps its speed, 0 the dock itself
[ProtoContract] public class PdCargoNode { [ProtoMember(1)] public VectorData Position; [ProtoMember(2, IsRequired = true)] public float MaxVelocity = -1f; }
[ProtoContract] public class PdCargoStop { [ProtoMember(1)] public List<PdCargoNode> Nodes = new(); [ProtoMember(2)] public VectorData DockPosition; [ProtoMember(3)] public float DockYaw; }
// NPC walk path (the server extension walks it: Nodes with Speed, Closed, AtEnd 0 walk back / 1 start again / 2 stop, Stops with
// WaitTime; NPC spawner entities name it by WalkPathEntity = EntityId, WalkPathSpline = Index). Speed 0 own, 1 sneak … 6 full sprint.
// Extensible: fields not listed here survive a read / write.
[ProtoContract] public class PdNpcNode : Extensible { [ProtoMember(1)] public VectorData Position; [ProtoMember(2)] public int Segment; [ProtoMember(3)] public float Distance; [ProtoMember(5)] public int Speed; }
[ProtoContract] public class PdNpcSegment : Extensible { [ProtoMember(1)] public int Segment; [ProtoMember(6)] public int Speed; [ProtoMember(3)] public float Start; [ProtoMember(4)] public float Length; [ProtoMember(5)] public List<int> Nodes = new(); }
[ProtoContract] public class PdNpcStop : Extensible { [ProtoMember(1)] public VectorData Position; [ProtoMember(2)] public VectorData StopPosition; [ProtoMember(3)] public int Node; [ProtoMember(4)] public float Distance; [ProtoMember(5)] public float WaitTime; }
[ProtoContract] public class PdNpcPath : Extensible
{
    [ProtoMember(1)] public uint EntityId; [ProtoMember(2)] public int Index; [ProtoMember(3)] public string Name; [ProtoMember(4)] public bool Closed; [ProtoMember(5)] public int AtEnd;
    [ProtoMember(6)] public float Length; [ProtoMember(7)] public float Spacing; [ProtoMember(8)] public List<PdNpcNode> Nodes = new();
    [ProtoMember(9)] public List<PdNpcSegment> Segments = new(); [ProtoMember(10)] public List<PdNpcStop> Stops = new(); [ProtoMember(11)] public PdSpline Curve;
}
[ProtoContract] public class PdServerPaths
{
    [ProtoMember(1, IsRequired = true)] public int Version = 3; [ProtoMember(2)] public List<PdOcean> Ocean = new(); [ProtoMember(3)] public List<PdApcNet> Apc = new();
    [ProtoMember(4)] public List<PdCargoStop> Cargo = new(); [ProtoMember(5)] public List<PdSpline> Splines = new(); [ProtoMember(6)] public List<PdNpcPath> Npc = new();
}

public static class PdProto
{
    public static T Read<T>(byte[] data) where T : class
    {
        if (data == null || data.Length == 0) return null;
        MapProto.Warm(); try { using var ms = new MemoryStream(data, false); return Serializer.Deserialize<T>(ms); } catch { return null; }
    }
    public static byte[] Write<T>(T v) { using var ms = new MemoryStream(); MapProto.Warm(); Serializer.Serialize(ms, v); return ms.ToArray(); }
    // Copy of a protobuf message with every top-level `field` entry replaced by `values` (each a serialized sub-message,
    // written length-delimited at the end); all other fields stay byte for byte. msg null / empty = only `head` + values.
    public static byte[] ReplaceField(byte[] msg, int field, IEnumerable<byte[]> values, byte[] head = null)
    {
        using var o = new MemoryStream();
        if (msg == null || msg.Length == 0) { if (head != null) o.Write(head, 0, head.Length); }
        else
        {
            int i = 0;
            while (i < msg.Length)
            {
                int s = i; ulong key = Varint(msg, ref i); int wt = (int)(key & 7);
                switch (wt)
                {
                    case 0: Varint(msg, ref i); break;
                    case 1: i += 8; break;
                    case 2: { int len = (int)Varint(msg, ref i); i += len; break; }
                    case 5: i += 4; break;
                    default: throw new InvalidDataException("unsupported wire type " + wt);
                }
                if (i > msg.Length) throw new InvalidDataException("truncated message");
                if ((int)(key >> 3) != field) o.Write(msg, s, i - s);
            }
        }
        foreach (var v in values)
        {
            PutVarint(o, ((ulong)field << 3) | 2); PutVarint(o, (ulong)v.Length); o.Write(v, 0, v.Length);
        }
        return o.ToArray();
    }
    // top-level `field` entries of a message as raw sub-message bytes
    public static List<byte[]> Fields(byte[] msg, int field)
    {
        var r = new List<byte[]>();
        if (msg == null) return r;
        int i = 0;
        while (i < msg.Length)
        {
            ulong key = Varint(msg, ref i); int wt = (int)(key & 7);
            if (wt == 0) Varint(msg, ref i);
            else if (wt == 1) i += 8;
            else if (wt == 5) i += 4;
            else if (wt == 2) { int len = (int)Varint(msg, ref i); if ((int)(key >> 3) == field) r.Add(msg.AsSpan(i, len).ToArray()); i += len; }
            else throw new InvalidDataException("unsupported wire type " + wt);
        }
        return r;
    }
    static ulong Varint(byte[] b, ref int i)
    {
        ulong v = 0; int sh = 0;
        while (true) { if (i >= b.Length) throw new InvalidDataException("truncated varint"); byte x = b[i++]; v |= (ulong)(x & 0x7f) << sh; if ((x & 0x80) == 0) return v; sh += 7; if (sh > 63) throw new InvalidDataException("bad varint"); }
    }
    static void PutVarint(Stream o, ulong v) { while (v >= 0x80) { o.WriteByte((byte)(v | 0x80)); v >>= 7; } o.WriteByte((byte)v); }
}
