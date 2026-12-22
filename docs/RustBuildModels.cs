// RustBuildModels.cs: read the 3D models Rust Build stores in a Rust .map file (data entry "rustbuild.models").
// Format: RustBuild_3D_Models_Format.md. Needs .NET (System.Text.Json, System.IO.Compression) and an LZ4 block decoder:
// NuGet package K4os.Compression.LZ4. No protobuf library needed.
//
//   var scene = RustBuildModels.ReadMap("mymap.map");
//   foreach (var inst in scene.Instances) { var glb = scene.Models[inst.Model].Glb; /* load glb, place at inst */ }
//
// In Unity: RustBuildModels.UnityPlace(...) creates the root at the instance transform with the child rotation the
// common glTF importers (glTFast, UnityGLTF) need; load the GLB under the returned child.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

public static class RustBuildModels
{
    public const string EntryName = "rustbuild.models";

    public sealed class Model { public string Id, Name, Source; public byte[] Glb; public float[] BoundsMin, BoundsMax; }
    public sealed class Instance
    {
        public string Model;
        public float[] Position;            // Rust / Unity world space, metres
        public float[] Rotation;            // Unity Euler degrees (Z, X, Y order)
        public float[] RotationQuaternion;  // Unity quaternion x, y, z, w
        public float[] Scale;
    }
    public sealed class Scene { public uint MapSize; public Dictionary<string, Model> Models = new(); public List<Instance> Instances = new(); }

    // ------------------------------------------------------------------ .map → entries
    public static Scene ReadMap(string mapFile)
    {
        var world = ReadWorldBytes(mapFile);
        var scene = new Scene();
        foreach (var (field, value, bytes) in Fields(world, 0, world.Length))
        {
            if (field == 1) scene.MapSize = (uint)value;
            if (field != 2 || bytes == null) continue;              // MapData
            string name = null; byte[] data = null;
            foreach (var (f2, _, b2) in Fields(bytes, 0, bytes.Length))
            {
                if (f2 == 1 && b2 != null) name = System.Text.Encoding.UTF8.GetString(b2);
                else if (f2 == 2 && b2 != null) data = b2;
            }
            if (name == EntryName && data != null) ReadEntry(data, scene);
        }
        return scene;
    }

    // Just the rustbuild.models entry's bytes (a ZIP), when you already have them.
    public static void ReadEntry(byte[] zipBytes, Scene scene)
    {
        using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        using var doc = JsonDocument.Parse(new StreamReader(zip.GetEntry("manifest.json").Open()).ReadToEnd());
        var root = doc.RootElement;
        if (root.GetProperty("format").GetString() != "rustbuild-models") throw new InvalidDataException("not a rustbuild-models entry");
        foreach (var m in root.GetProperty("models").EnumerateArray())
        {
            var id = m.GetProperty("id").GetString();
            var file = m.TryGetProperty("file", out var f) ? f.GetString() : $"models/{id}.glb";
            using var ms = new MemoryStream();
            using (var s = zip.GetEntry(file).Open()) s.CopyTo(ms);
            scene.Models[id] = new Model
            {
                Id = id, Name = m.GetProperty("name").GetString(), Source = m.TryGetProperty("source", out var so) ? so.GetString() : "",
                Glb = ms.ToArray(), BoundsMin = Floats(m, "boundsMin"), BoundsMax = Floats(m, "boundsMax"),
            };
        }
        foreach (var i in root.GetProperty("instances").EnumerateArray())
            scene.Instances.Add(new Instance
            {
                Model = i.GetProperty("model").GetString(), Position = Floats(i, "position"), Rotation = Floats(i, "rotation"),
                RotationQuaternion = Floats(i, "rotationQuaternion"), Scale = Floats(i, "scale"),
            });
    }

    static float[] Floats(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Array) return null;
        var r = new float[a.GetArrayLength()]; int k = 0;
        foreach (var v in a.EnumerateArray()) r[k++] = v.GetSingle();
        return r;
    }

    // version (uint32), timestamp (int64, version 10 only), then lz4net-framed LZ4 → protobuf WorldData bytes
    static byte[] ReadWorldBytes(string file)
    {
        using var fs = File.OpenRead(file);
        var br = new BinaryReader(fs);
        uint version = br.ReadUInt32();
        if (version == 10) br.ReadInt64();
        else if (version != 9) throw new InvalidDataException($"map version {version} (expected 9 or 10)");
        using var output = new MemoryStream();
        while (TryVarint(fs, out ulong flags))
        {
            int raw = (int)Varint(fs);
            int len = (flags & 1) != 0 ? (int)Varint(fs) : raw;
            var payload = new byte[len];
            int read = 0; while (read < len) { int n = fs.Read(payload, read, len - read); if (n <= 0) throw new EndOfStreamException(); read += n; }
            if ((flags & 1) == 0) { output.Write(payload, 0, len); continue; }
            var block = new byte[raw];
            int got = K4os.Compression.LZ4.LZ4Codec.Decode(payload, 0, len, block, 0, raw);
            if (got != raw) throw new InvalidDataException("LZ4 block");
            output.Write(block, 0, raw);
        }
        return output.ToArray();
    }

    static bool TryVarint(Stream s, out ulong v) { v = 0; int b = s.ReadByte(); if (b < 0) return false; s.Position--; v = Varint(s); return true; }
    static ulong Varint(Stream s) { ulong v = 0; int shift = 0; while (true) { int b = s.ReadByte(); if (b < 0) throw new EndOfStreamException(); v |= (ulong)(b & 0x7F) << shift; if ((b & 0x80) == 0) return v; shift += 7; } }

    // Minimal protobuf reader: (field number, varint value, length-delimited bytes) for each top-level field.
    static IEnumerable<(int field, ulong value, byte[] bytes)> Fields(byte[] d, int start, int end)
    {
        int p = start;
        ulong V() { ulong v = 0; int sh = 0; while (true) { byte b = d[p++]; v |= (ulong)(b & 0x7F) << sh; if ((b & 0x80) == 0) return v; sh += 7; } }
        while (p < end)
        {
            ulong key = V(); int field = (int)(key >> 3), wire = (int)(key & 7);
            switch (wire)
            {
                case 0: yield return (field, V(), null); break;
                case 1: p += 8; break;
                case 2: { int len = (int)V(); var b = new byte[len]; Buffer.BlockCopy(d, p, b, 0, len); p += len; yield return (field, 0, b); break; }
                case 5: p += 4; break;
                default: throw new InvalidDataException($"protobuf wire type {wire}");
            }
        }
    }

#if UNITY_5_3_OR_NEWER
    // Unity: the instance's root at its transform, and the child to load the GLB under (glTFast / UnityGLTF negate X when
    // they import glTF, Rust Build negates Z: the child turns the model 180° round Y so both agree).
    public static UnityEngine.Transform UnityPlace(Instance i, string name, UnityEngine.Transform parent = null)
    {
        var root = new UnityEngine.GameObject(name).transform;
        root.SetParent(parent, false);
        root.position = new UnityEngine.Vector3(i.Position[0], i.Position[1], i.Position[2]);
        var q = i.RotationQuaternion;
        root.rotation = q != null ? new UnityEngine.Quaternion(q[0], q[1], q[2], q[3]) : UnityEngine.Quaternion.Euler(i.Rotation[0], i.Rotation[1], i.Rotation[2]);
        root.localScale = new UnityEngine.Vector3(i.Scale[0], i.Scale[1], i.Scale[2]);
        var body = new UnityEngine.GameObject("model").transform;
        body.SetParent(root, false);
        body.localRotation = UnityEngine.Quaternion.Euler(0f, 180f, 0f);
        return body;   // e.g. glTFast: await new GLTFast.GltfImport().Load(glb) then InstantiateMainSceneAsync(body)
    }
#endif
}
