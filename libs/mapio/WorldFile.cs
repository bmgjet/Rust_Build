using ProtoBuf;

namespace RustBuild.MapIO;

/// <summary>
/// Rust .map file: uint32 version (9 or 10; 8/older handled by OldSerialization path),
/// int64 unix-ms timestamp (only when version==10), then lz4net-framed LZ4 stream of protobuf-net WorldData.
/// Reference: Rust.World.dll WorldSerialization.Load/Save.
/// </summary>
public static class WorldFile
{
    public const uint CurrentVersion = 10u;
    public const uint PreviousVersion = 9u;

    public static WorldData Load(string path, out uint version, out long timestamp)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        version = br.ReadUInt32();
        timestamp = 0;
        if (version == 9)
        {
            version = 10; // v9 has no timestamp field
        }
        else if (version == 10)
        {
            timestamp = br.ReadInt64();
        }
        else
        {
            throw new InvalidDataException($"Unsupported map version {version} (expected 9 or 10)");
        }
        var temp = Path.Combine(Path.GetTempPath(), "rustbuild-map-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            using (var output = File.Create(temp))
                Lz4NetFraming.DecompressAll(fs, output);
            using var proto = File.OpenRead(temp);
            MapProto.Warm(); var w = Serializer.Deserialize<WorldData>(proto);
            BlobCrypto.FixNames(w);
            return w;
        }
        finally { try { File.Delete(temp); } catch { } }
    }

    public static void Save(string path, WorldData data, uint version = CurrentVersion, long? timestamp = null)
    {
        var temp = Path.Combine(Path.GetTempPath(), "rustbuild-map-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            MapProto.Warm();   // MapProto.cs: the first use of protobuf-net, wherever it is, is made by one thread alone
            using (var proto = File.Create(temp))
                Serializer.Serialize(proto, data);
            using var fs = File.Create(path);
            using var bw = new BinaryWriter(fs);
            bw.Write(version);
            if (version == 10)
                bw.Write(timestamp ?? DateTimeOffset.Now.ToUnixTimeMilliseconds());
            bw.Flush();
            using var input = File.OpenRead(temp);
            Lz4NetFraming.CompressAll(input, fs, highCompression: true);
        }
        finally { try { File.Delete(temp); } catch { } }
    }
}
