using ProtoBuf;

namespace RustBuild.MapIO;

/// <summary>
/// Custom topology layers. A map may carry N user-defined topology bitmask layers,
/// stored as MapData blobs:
///   "custom_topology_&lt;name&gt;"  → raw int32[res*res] bitmask (identical layout to the built-in "topology" blob)
///   "topology_layer_lookup"     → protobuf-net List&lt;LayerLookup&gt; (name + the 31 per-bit layer names)
/// (grid = NativeArray&lt;int&gt;.Reinterpret&lt;byte&gt;().ToArray() → raw int32, no header).
/// </summary>
[ProtoContract]
public class LayerLookup
{
    [ProtoMember(1)] public string name;
    [ProtoMember(2)] public string[] layers;
}

public static class CustomTopologyIO
{
    public const string DataPrefix = "custom_topology_";
    public const string LookupName = "topology_layer_lookup";

    /// <summary>Serialize the layer-name lookup (one entry per custom topology layer).</summary>
    public static byte[] SerializeLookup(List<LayerLookup> layers)
    {
        using var ms = new MemoryStream();
        MapProto.Warm(); Serializer.Serialize(ms, layers ?? new List<LayerLookup>());
        return ms.ToArray();
    }

    /// <summary>Deserialize the lookup; returns null on failure (caller treats as "no metadata").</summary>
    public static List<LayerLookup> DeserializeLookup(byte[] data)
    {
        if (data == null || data.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(data);
            MapProto.Warm(); return Serializer.Deserialize<List<LayerLookup>>(ms);
        }
        catch { return null; }
    }
}
