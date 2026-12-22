namespace RustWorldGen.Data;

// usings inside the namespace: they take precedence over global-namespace types of the ported game code (e.g. its Enum, StringPool)
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

// Disk caches (all keyed by a signature of the source bundle files; stale entries are ignored / removed):
//   client_manifest.bin        guid → path map + string pool (client content.bundle signature)
//   server_prefab_index.bin    prefab path → (scene file, root pathID)
//   prefabs_<sig>\<hash>.bin   converted PrefabAsset trees
//   textures_<sig>\<hash>.bin  decoded TextureData
public sealed partial class ServerPrefabSource
{
    const uint Magic = 0x46525057;   // "WPRF"

    // ------------------------------------------------------------------------------------------------ guid map

    bool TryReadGuidCache(string file)
    {
        try
        {
            if (!File.Exists(file)) return false;
            using var br = new BinaryReader(new BufferedStream(File.OpenRead(file), 1 << 16), Encoding.UTF8);
            if (br.ReadUInt32() != Magic || br.ReadString() != _clientSig) return false;
            int n = br.ReadInt32();
            var guids = new Dictionary<string, string>(n, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < n; i++) guids[br.ReadString()] = br.ReadString();
            int m = br.ReadInt32();
            var idToPath = new Dictionary<uint, string>(m);
            var pathToId = new Dictionary<string, uint>(m, StringComparer.Ordinal);
            for (int i = 0; i < m; i++)
            {
                uint id = br.ReadUInt32();
                string p = br.ReadString();
                idToPath[id] = p;
                pathToId[p.ToLowerInvariant()] = id;
            }
            _guidToPath = guids; _idToPath = idToPath; _pathToId = pathToId;
            return true;
        }
        catch (Exception ex) { _log($"[prefabs] guid cache unreadable: {ex.Message}"); return false; }
    }

    void TryWriteGuidCache(string file)
    {
        try
        {
            WriteAtomic(file, bw =>
            {
                bw.Write(Magic); bw.Write(_clientSig);
                bw.Write(_guidToPath.Count);
                foreach (var kv in _guidToPath) { bw.Write(kv.Key); bw.Write(kv.Value); }
                bw.Write(_idToPath.Count);
                foreach (var kv in _idToPath) { bw.Write(kv.Key); bw.Write(kv.Value); }
            });
        }
        catch (Exception ex) { _log($"[prefabs] could not write {file}: {ex.Message}"); }
    }

    // ------------------------------------------------------------------------------------------------ index

    bool TryReadIndexCache(string file)
    {
        try
        {
            if (!File.Exists(file)) return false;
            using var br = new BinaryReader(new BufferedStream(File.OpenRead(file), 1 << 16), Encoding.UTF8);
            if (br.ReadUInt32() != Magic || br.ReadString() != _serverSig) return false;
            int nf = br.ReadInt32();
            var files = new string[nf];
            for (int i = 0; i < nf; i++) files[i] = br.ReadString();
            int n = br.ReadInt32();
            var index = new Dictionary<string, (string, long)>(n, StringComparer.Ordinal);
            for (int i = 0; i < n; i++)
            {
                string p = br.ReadString();
                int fi = br.ReadInt32();
                long pid = br.ReadInt64();
                index[p] = (files[fi], pid);
            }
            SetIndex(index);
            return true;
        }
        catch (Exception ex) { _log($"[prefabs] index cache unreadable: {ex.Message}"); return false; }
    }

    void TryWriteIndexCache(string file)
    {
        try
        {
            var fileIds = new Dictionary<string, int>(StringComparer.Ordinal);
            var files = new List<string>();
            foreach (var v in _index.Values)
                if (!fileIds.ContainsKey(v.file)) { fileIds[v.file] = files.Count; files.Add(v.file); }
            WriteAtomic(file, bw =>
            {
                bw.Write(Magic); bw.Write(_serverSig);
                bw.Write(files.Count);
                foreach (var f in files) bw.Write(f);
                bw.Write(_index.Count);
                foreach (var p in _sortedPaths)
                {
                    var v = _index[p];
                    bw.Write(p); bw.Write(fileIds[v.file]); bw.Write(v.pathID);
                }
            });
        }
        catch (Exception ex) { _log($"[prefabs] could not write {file}: {ex.Message}"); }
    }

    // ------------------------------------------------------------------------------------------------ prefabs

    string _prefabDir, _textureDir;

    string CacheSubdir(ref string field, string prefix)
    {
        if (field != null) return field;
        field = Path.Combine(_cacheDir, prefix + _serverSig);
        try
        {
            if (!Directory.Exists(field))
            {
                foreach (var old in Directory.EnumerateDirectories(_cacheDir, prefix + "*"))
                    try { Directory.Delete(old, true); } catch { }
                Directory.CreateDirectory(field);
            }
        }
        catch { }
        return field;
    }

    static string HashName(string key)
    {
        ulong h = 14695981039346656037UL;   // FNV-1a 64
        foreach (char c in key) { h ^= c; h *= 1099511628211UL; }
        return h.ToString("x16") + ".bin";
    }

    PrefabAsset TryReadPrefabCache(string key)
    {
        string file = Path.Combine(CacheSubdir(ref _prefabDir, "prefabs_"), HashName(key));
        try
        {
            if (!File.Exists(file)) return null;
            using var br = new BinaryReader(OpenCompressed(file), Encoding.UTF8);
            if (br.ReadUInt32() != Magic || br.ReadString() != key) return null;
            var asset = new PrefabAsset { Path = key, Id = br.ReadUInt32() };
            asset.Root = ReadNode(br);
            return asset;
        }
        catch { return null; }
    }

    void TryWritePrefabCache(string key, PrefabAsset asset)
    {
        string file = Path.Combine(CacheSubdir(ref _prefabDir, "prefabs_"), HashName(key));
        try
        {
            WriteAtomic(file, compress: true, write: bw =>
            {
                bw.Write(Magic); bw.Write(key); bw.Write(asset.Id);
                WriteNode(bw, asset.Root);
            });
        }
        catch (Exception ex) { _log($"[prefabs] could not cache {key}: {ex.Message}"); }
    }

    static void WriteNode(BinaryWriter bw, PrefabNode n)
    {
        bw.Write(n.Name ?? ""); bw.Write(n.Layer); bw.Write(n.Tag ?? ""); bw.Write(n.Active);
        foreach (var v in n.LocalPosition) bw.Write(v);
        foreach (var v in n.LocalRotation) bw.Write(v);
        foreach (var v in n.LocalScale) bw.Write(v);
        bw.Write(n.Components.Count);
        foreach (var c in n.Components)
        {
            bw.Write(c.Type ?? "");
            WriteValue(bw, c.Fields);
        }
        bw.Write(n.Children.Count);
        foreach (var c in n.Children) WriteNode(bw, c);
    }

    static PrefabNode ReadNode(BinaryReader br)
    {
        var n = new PrefabNode { Name = br.ReadString(), Layer = br.ReadInt32(), Tag = br.ReadString(), Active = br.ReadBoolean() };
        n.LocalPosition = new[] { br.ReadSingle(), br.ReadSingle(), br.ReadSingle() };
        n.LocalRotation = new[] { br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle() };
        n.LocalScale = new[] { br.ReadSingle(), br.ReadSingle(), br.ReadSingle() };
        int nc = br.ReadInt32();
        n.Components = new List<PrefabComponent>(nc);
        for (int i = 0; i < nc; i++)
            n.Components.Add(new PrefabComponent { Type = br.ReadString(), Fields = (Dictionary<string, object>)ReadValue(br) ?? new() });
        int nch = br.ReadInt32();
        n.Children = new List<PrefabNode>(nch);
        for (int i = 0; i < nch; i++) n.Children.Add(ReadNode(br));
        return n;
    }

    enum Tag : byte { Null, Bool, Byte, SByte, Short, UShort, Int, UInt, Long, ULong, Float, Double, String, List, Dict, Bytes, Char }

    static void WriteValue(BinaryWriter bw, object v)
    {
        switch (v)
        {
            case null: bw.Write((byte)Tag.Null); break;
            case bool b: bw.Write((byte)Tag.Bool); bw.Write(b); break;
            case byte b: bw.Write((byte)Tag.Byte); bw.Write(b); break;
            case sbyte b: bw.Write((byte)Tag.SByte); bw.Write(b); break;
            case short s: bw.Write((byte)Tag.Short); bw.Write(s); break;
            case ushort s: bw.Write((byte)Tag.UShort); bw.Write(s); break;
            case int i: bw.Write((byte)Tag.Int); bw.Write(i); break;
            case uint i: bw.Write((byte)Tag.UInt); bw.Write(i); break;
            case long l: bw.Write((byte)Tag.Long); bw.Write(l); break;
            case ulong l: bw.Write((byte)Tag.ULong); bw.Write(l); break;
            case float f: bw.Write((byte)Tag.Float); bw.Write(f); break;
            case double d: bw.Write((byte)Tag.Double); bw.Write(d); break;
            case string s: bw.Write((byte)Tag.String); bw.Write(s); break;
            case char c: bw.Write((byte)Tag.Char); bw.Write((ushort)c); break;
            case byte[] bytes: bw.Write((byte)Tag.Bytes); bw.Write(bytes.Length); bw.Write(bytes); break;
            case Dictionary<string, object> d:
                bw.Write((byte)Tag.Dict); bw.Write(d.Count);
                foreach (var kv in d) { bw.Write(kv.Key); WriteValue(bw, kv.Value); }
                break;
            case List<object> l:
                bw.Write((byte)Tag.List); bw.Write(l.Count);
                foreach (var e in l) WriteValue(bw, e);
                break;
            default: throw new InvalidDataException("unserializable field value " + v.GetType());
        }
    }

    static object ReadValue(BinaryReader br)
    {
        switch ((Tag)br.ReadByte())
        {
            case Tag.Null: return null;
            case Tag.Bool: return br.ReadBoolean();
            case Tag.Byte: return br.ReadByte();
            case Tag.SByte: return br.ReadSByte();
            case Tag.Short: return br.ReadInt16();
            case Tag.UShort: return br.ReadUInt16();
            case Tag.Int: return br.ReadInt32();
            case Tag.UInt: return br.ReadUInt32();
            case Tag.Long: return br.ReadInt64();
            case Tag.ULong: return br.ReadUInt64();
            case Tag.Float: return br.ReadSingle();
            case Tag.Double: return br.ReadDouble();
            case Tag.String: return br.ReadString();
            case Tag.Char: return (char)br.ReadUInt16();
            case Tag.Bytes: return br.ReadBytes(br.ReadInt32());
            case Tag.Dict:
                {
                    int n = br.ReadInt32();
                    var d = new Dictionary<string, object>(n, StringComparer.Ordinal);
                    for (int i = 0; i < n; i++) { string k = br.ReadString(); d[k] = ReadValue(br); }
                    return d;
                }
            case Tag.List:
                {
                    int n = br.ReadInt32();
                    var l = new List<object>(n);
                    for (int i = 0; i < n; i++) l.Add(ReadValue(br));
                    return l;
                }
            default: throw new InvalidDataException("bad cache tag");
        }
    }

    // ------------------------------------------------------------------------------------------------ textures

    // textures the server bundles do not contain (Texture2DRef.Get() returns null in the game too)
    bool TextureKnownMissing(string key) =>
        File.Exists(Path.Combine(CacheSubdir(ref _textureDir, "textures_"), Path.ChangeExtension(HashName(key), ".none")));

    void MarkTextureMissing(string key)
    {
        try { File.WriteAllText(Path.Combine(CacheSubdir(ref _textureDir, "textures_"), Path.ChangeExtension(HashName(key), ".none")), key); }
        catch { }
    }

    static readonly float[] Unorm8 = BuildUnorm8();
    static float[] BuildUnorm8() { var l = new float[256]; for (int i = 0; i < 256; i++) l[i] = i / 255f; return l; }

    TextureData TryReadTextureCache(string key)
    {
        string file = Path.Combine(CacheSubdir(ref _textureDir, "textures_"), HashName(key));
        try
        {
            if (!File.Exists(file)) return null;
            using var br = new BinaryReader(OpenCompressed(file), Encoding.UTF8);
            if (br.ReadUInt32() != Magic || br.ReadString() != key) return null;
            var t = new TextureData { Width = br.ReadInt32(), Height = br.ReadInt32(), Channels = br.ReadInt32() };
            int bits = br.ReadByte();
            int n = br.ReadInt32();
            t.Pixels = new float[n];
            switch (bits)
            {
                case 8: { var b = br.ReadBytes(n); var lut = Unorm8; for (int i = 0; i < n; i++) t.Pixels[i] = lut[b[i]]; break; }
                case 16:
                    {
                        var b = br.ReadBytes(n * 2);
                        var u = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(b);
                        for (int i = 0; i < n; i++) t.Pixels[i] = u[i] / 65535f;
                        break;
                    }
                default: { var b = br.ReadBytes(n * 4); Buffer.BlockCopy(b, 0, t.Pixels, 0, n * 4); break; }
            }
            return t;
        }
        catch { return null; }
    }

    void TryWriteTextureCache(string key, TextureData t)
    {
        string file = Path.Combine(CacheSubdir(ref _textureDir, "textures_"), HashName(key));
        try
        {
            // store at the smallest precision that round-trips exactly (8-bit / 16-bit unorm, else float)
            int bits = 8;
            foreach (var v in t.Pixels)
            {
                if (bits == 8 && MathF.Round(v * 255f) / 255f != v) bits = 16;
                if (bits == 16 && MathF.Round(v * 65535f) / 65535f != v) { bits = 32; break; }
            }
            WriteAtomic(file, compress: true, write: bw =>
            {
                bw.Write(Magic); bw.Write(key);
                bw.Write(t.Width); bw.Write(t.Height); bw.Write(t.Channels);
                bw.Write((byte)bits);
                bw.Write(t.Pixels.Length);
                if (bits == 8) { var b = new byte[t.Pixels.Length]; for (int i = 0; i < b.Length; i++) b[i] = (byte)MathF.Round(t.Pixels[i] * 255f); bw.Write(b); }
                else if (bits == 16) foreach (var v in t.Pixels) bw.Write((ushort)MathF.Round(v * 65535f));
                else { var b = new byte[t.Pixels.Length * 4]; Buffer.BlockCopy(t.Pixels, 0, b, 0, b.Length); bw.Write(b); }
            });
        }
        catch (Exception ex) { _log($"[prefabs] could not cache texture {key}: {ex.Message}"); }
    }

    static void WriteAtomic(string file, Action<BinaryWriter> write, bool compress = false)
    {
        string tmp = file + "." + Environment.ProcessId + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        using (Stream s = compress ? new ZLibStream(fs, CompressionLevel.Fastest) : fs)
        using (var bw = new BinaryWriter(new BufferedStream(s, 1 << 16), Encoding.UTF8))
            write(bw);
        File.Move(tmp, file, true);
    }

    static Stream OpenCompressed(string file) =>
        new BufferedStream(new ZLibStream(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16), CompressionMode.Decompress), 1 << 16);
}
