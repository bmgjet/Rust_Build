using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;
using GameObject = AssetStudio.GameObject;

namespace RustBuild;

// Imported 3D models (Prefab Library ▸ 3D Models ▸ Import 3D Model…): glTF / GLB, FBX, OBJ (+MTL), STL, PLY, and through
// Blender (when it is installed) .blend, Collada, USD, Alembic, X3D… Every model is normalised to one GLB (meshes, materials
// and textures in one file, textures capped to a size and stored as PNG or WebP) and gets a prefab path of its own,
// "rustbuild/models/<name>__<id>.prefab", that resolves to a stand-in GameObject (BundleIndex.Virtual), so it is placed,
// moved, rotated, scaled, copied, pasted, deleted and undone exactly like a game prefab.
// It never goes in the map's prefab list (a Rust server could not spawn it): on save every live model instance and the GLB
// of every model in use are written to ONE map data entry, "rustbuild.models": a ZIP (Deflate, smallest) holding
// manifest.json (models + instances in Rust / Unity world space, like the prefab list) and models/<id>.glb. The map
// stays a normal Rust map (the server and client ignore data entries they do not know); another program reads the entry
// (docs/RustBuild_3D_Models_Format.md). Models also go in RustBuildData/models so the library lists them for every map.
public partial class Main
{
    const string CmPrefix = "rustbuild/models/";
    public const string CmBlobName = "rustbuild.models";
    public const string CmPartPrefix = "rustbuild.models.p";
    const int CmFormatVersion = 2;
    public const string CmKeptName = "rustbuild.models.unreadable";   // an entry (or part of one) this version could not read, saved back untouched
    const string CmExternalRootKey = "externalRoot";
    string _cmExternalRoot;   // absolute external model library root from rustbuild.models (version 2)
    byte[] _cmKept;

    sealed class CmModel
    {
        public string Id, Name, Source, SourceAsset, Category; public byte[] Glb, Deflated; public uint Crc; public Node3D Template; public Aabb Box; public int Tris, Textures;
        public GameObject Go; public string Path; public bool External; public string ExternalFile; public int ByteCount;
    }
    readonly Dictionary<string, CmModel> _cmModels = new();
    readonly Dictionary<string, (string Name, string Path, string Tip)> _cmLib = new();   // cached models listed without loading them
    bool _cmDirScanned;
    long _cmGoIds = -1000000;

    static string CmDir => System.IO.Path.Combine(UserDataDir, "models");
    static bool CmIsPath(string p) => p != null && p.StartsWith(CmPrefix, StringComparison.OrdinalIgnoreCase);
    static string CmIdOf(string p)
    {
        if (!CmIsPath(p)) return null;
        string f = System.IO.Path.GetFileNameWithoutExtension(p);
        int k = f.LastIndexOf("__", StringComparison.Ordinal);
        return k >= 0 ? f.Substring(k + 2) : f;
    }
    static string CmSafe(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in (s ?? "model").ToLowerInvariant()) sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
        var r = sb.ToString().Trim('_');
        return r.Length == 0 ? "model" : r.Length > 40 ? r.Substring(0, 40) : r;
    }

    void CmHook()
    {
        if (bundles != null && bundles.Virtual == null) bundles.Virtual = p => CmIsPath(p) && CmGet(CmIdOf(p)) is { } m ? m.Go : null;
    }

    CmModel CmGet(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (_cmModels.TryGetValue(id, out var m))
        {
            if (m.External && m.Template == null) return CmLoadExternal(m);
            return m;
        }
        var f = System.IO.Path.Combine(CmDir, id + ".glb");
        if (!File.Exists(f))
        {
            if (!string.IsNullOrEmpty(_cmExternalRoot))
            {
                var ext = System.IO.Path.Combine(_cmExternalRoot, "models", id + ".glb");
                if (File.Exists(ext))
                {
                    var fresh = new CmModel { Id = id, Name = id, External = true, ExternalFile = $"models/{id}.glb" };
                    _cmModels[id] = fresh;
                    return CmLoadExternal(fresh);
                }
            }
            return null;
        }
        string name = id, src = "";
        try { var meta = JsonNode.Parse(File.ReadAllText(System.IO.Path.Combine(CmDir, id + ".json"))); name = (string)meta?["name"] ?? id; src = (string)meta?["source"] ?? ""; } catch { }
        try { return CmRegister(File.ReadAllBytes(f), name, src, false, id); } catch (Exception ex) { GD.Print($"[models] cannot read {f}: {ex.Message}"); return null; }
    }

    CmModel CmLoadExternal(CmModel m)
    {
        if (m == null || string.IsNullOrEmpty(_cmExternalRoot) || string.IsNullOrEmpty(m.ExternalFile)) return null;
        var f = System.IO.Path.Combine(_cmExternalRoot, m.ExternalFile.Replace('/', System.IO.Path.DirectorySeparatorChar));
        if (!File.Exists(f))
        {
            GD.Print($"[models] external model missing: {f}");
            return null;
        }
        try
        {
            var glb = File.ReadAllBytes(f);
            m.ByteCount = glb.Length;
            Node3D scene;
            if (CmGlbIsFast(glb))
            {
                var raw = CmGlbRead(glb, null);
                CmFlip(raw.Surfs, null);
                var b = new CmBuilder(raw.Surfs, m.Name, CmMaterialMaker(raw));
                while (b.Step()) { }
                scene = b.Root;
            }
            else scene = CmSceneFromGlb(glb) ?? throw new Exception("the GLB could not be read");
            m.Template = scene;
            m.Box = CmBounds(scene, out int tris);
            m.Tris = tris;
            m.Textures = CmCountTextures(scene);
            m.Path ??= CmPrefix + CmSafe(m.Name) + "__" + m.Id + ".prefab";
            m.Go ??= new GameObject(m.Path, _cmGoIds--);
        }
        catch (Exception ex) { GD.Print($"[models] external model {f}: {ex.Message}"); return null; }
        GD.Print($"[models] external loaded {m.Id} {System.IO.Path.GetFileName(f)} {m.ByteCount / 1024:N0} KB");
        return m;
    }

    void CmScanDir()
    {
        if (_cmDirScanned) return;
        _cmDirScanned = true;
        try
        {
            if (!Directory.Exists(CmDir)) return;
            foreach (var f in Directory.GetFiles(CmDir, "*.glb"))   // only the facts: a model is loaded when it is first used
            {
                string id = System.IO.Path.GetFileNameWithoutExtension(f), name = id, src = "", tip = "";
                try
                {
                    var meta = JsonNode.Parse(File.ReadAllText(System.IO.Path.Combine(CmDir, id + ".json")));
                    name = (string)meta?["name"] ?? id; src = (string)meta?["source"] ?? "";
                    if (meta?["tris"] != null) tip = $"{(int)meta["tris"]:N0} triangles, {(int)meta["textures"]} texture(s), ";
                    if (meta?["size"] is JsonArray sz && sz.Count == 3) tip += $"{(float)sz[0]:0.##} × {(float)sz[1]:0.##} × {(float)sz[2]:0.##} m, ";
                }
                catch (Exception) { }
                _cmLib[id] = (name, CmPrefix + CmSafe(name) + "__" + id + ".prefab", $"{name}\n{tip}{new FileInfo(f).Length / 1024:N0} KB\nfrom {src}");
            }
        }
        catch (Exception ex) { GD.Print("[models] " + ex.Message); }
    }

    // A model from its GLB: template scene (never in the tree; instances are duplicates), stats, stand-in GameObject.
    CmModel CmRegister(byte[] glb, string name, string source, bool cache, string id = null, bool external = false, string externalFile = null, string sourceAsset = null, string category = null)
    {
        id ??= CmHash(glb);
        if (_cmModels.TryGetValue(id, out var have)) return have;
        Node3D scene;
        if (CmGlbIsFast(glb))
        {
            var raw = CmGlbRead(glb, null);
            CmFlip(raw.Surfs, null);
            var b = new CmBuilder(raw.Surfs, name, CmMaterialMaker(raw));
            while (b.Step()) { }
            scene = b.Root;
        }
        else scene = CmSceneFromGlb(glb) ?? throw new Exception("the GLB could not be read");
        return CmAdd(glb, scene, name, source, cache, id, external, externalFile, sourceAsset, category);
    }

    CmModel CmAdd(byte[] glb, Node3D scene, string name, string source, bool cache, string id, bool external = false, string externalFile = null, string sourceAsset = null, string category = null, bool useExternalRoot = false)
    {
        var m = new CmModel { Id = id, Name = string.IsNullOrWhiteSpace(name) ? id : name, Source = source ?? "", Glb = glb, Template = scene, External = external, ExternalFile = externalFile, SourceAsset = sourceAsset, Category = category };
        m.Box = CmBounds(scene, out m.Tris);
        m.Textures = CmCountTextures(scene);
        m.Path = CmPrefix + CmSafe(m.Name) + "__" + id + ".prefab";
        m.Go = new GameObject(m.Path, _cmGoIds--);
        _cmModels[id] = m;
        CmHook();
        if (cache)
        {
            try
            {
                Directory.CreateDirectory(CmDir);
                File.WriteAllBytes(System.IO.Path.Combine(CmDir, id + ".glb"), glb);
                File.WriteAllText(System.IO.Path.Combine(CmDir, id + ".json"), new JsonObject { ["name"] = m.Name, ["source"] = m.Source, ["tris"] = m.Tris, ["textures"] = m.Textures, ["size"] = new JsonArray(m.Box.Size.X, m.Box.Size.Y, m.Box.Size.Z) }.ToJsonString());
            }
            catch (Exception ex) { GD.Print("[models] cache: " + ex.Message); }
        }
        return m;
    }

    static string CmHash(byte[] d)
    {
        var h = System.Security.Cryptography.SHA256.HashData(d);
        return Convert.ToHexString(h, 0, 6).ToLowerInvariant();
    }

    static Node3D CmSceneFromGlb(byte[] glb)
    {
        var doc = new GltfDocument(); var st = new GltfState();
        if (doc.AppendFromBuffer(glb, "", st) != Error.Ok) return null;
        return doc.GenerateScene(st) as Node3D;
    }

    // Bounds of every mesh in the scene's own space (not in the tree: transforms multiplied by hand), and triangles.
    static Aabb CmBounds(Node3D root, out int tris)
    {
        Aabb box = default; bool any = false; int t = 0;
        void Walk(Node n, Transform3D xf)
        {
            var x = n is Node3D n3 && n != root ? xf * n3.Transform : xf;
            if (n is MeshInstance3D mi && mi.Mesh != null)
            {
                var b = x * mi.Mesh.GetAabb();
                box = any ? box.Merge(b) : b; any = true;
                for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
                {
                    if (mi.Mesh is ArrayMesh am)   // no copy of the arrays: they can be hundreds of megabytes
                    {
                        int il = am.SurfaceGetArrayIndexLen(s);
                        t += (il > 0 ? il : am.SurfaceGetArrayLen(s)) / 3;
                        continue;
                    }
                    var arr = MeshArrays(mi.Mesh, s);
                    if (arr.Count < (int)Godot.Mesh.ArrayType.Max) continue;   // GPU refused buffers (Vram.cs MeshArrays)
                    var idx = arr[(int)Godot.Mesh.ArrayType.Index];
                    t += idx.VariantType != Variant.Type.Nil ? idx.AsInt32Array().Length / 3 : arr[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array().Length / 3;
                }
            }
            foreach (var c in n.GetChildren()) Walk(c, x);
        }
        Walk(root, Transform3D.Identity);
        tris = t;
        return any ? box : new Aabb(Vector3.Zero, Vector3.One);
    }

    static IEnumerable<BaseMaterial3D> CmMaterials(Node root)
    {
        var seen = new HashSet<ulong>();
        var stack = new Stack<Node>(); stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            foreach (var c in n.GetChildren()) stack.Push(c);
            if (n is not MeshInstance3D mi || mi.Mesh == null) continue;
            for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
            {
                var mat = mi.GetSurfaceOverrideMaterial(s) ?? mi.Mesh.SurfaceGetMaterial(s);
                if (mat is BaseMaterial3D bm && seen.Add(bm.GetInstanceId())) yield return bm;
            }
        }
    }
    static readonly BaseMaterial3D.TextureParam[] CmTexParams = (BaseMaterial3D.TextureParam[])Enum.GetValues(typeof(BaseMaterial3D.TextureParam));
    static int CmCountTextures(Node root)
    {
        var seen = new HashSet<ulong>();
        foreach (var m in CmMaterials(root)) foreach (var p in CmTexParams) { if (p == BaseMaterial3D.TextureParam.Max) continue; var t = m.GetTexture(p); if (t != null) seen.Add(t.GetInstanceId()); }
        return seen.Count;
    }

    // ------------------------------------------------------------------ placement (Hook: PlacePrefab / PlacePrefabXf / BuildInstance)
    Node3D CmBuildNode(string path, Transform3D xf)
    {
        var m = CmGet(CmIdOf(path));
        if (m == null) return null;
        var root = new Node3D { Name = CmSafe(m.Name), Transform = xf };
        var body = (Node3D)m.Template.Duplicate();
        body.Name = "Model";
        root.AddChild(body);
        root.SetMeta("rb_model", m.Id);
        return root;
    }

    // ------------------------------------------------------------------ save (Hook: SaveTo)
    bool CmSkipSave(Inst ins) => CmIsPath(InstPath(ins));

    List<MapData> CmWriteBlob(List<MapData> maps)
    {
        if (maps.Any(m => m?.name?.StartsWith(CmPartPrefix, System.StringComparison.OrdinalIgnoreCase) == true))
        {
            GD.Print("[models] chunked embedded model layers preserved (model edits require rechunked save)");
            return maps;
        }
        maps = maps.Where(m => m?.name != CmBlobName).ToList();
        var live = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && CmIsPath(InstPath(i))).ToList();
        if (_cmKept != null)
        {
            // what could not be read when the map was opened is not lost by saving: with nothing else to write it stays the
            // entry itself, otherwise it is kept next to the new one
            maps = maps.Where(m => m?.name != CmKeptName).ToList();
            maps.Add(new MapData { name = live.Count == 0 ? CmBlobName : CmKeptName, data = _cmKept });
        }
        if (live.Count == 0) return maps;
        var data = CmPack(live, out string info);
        if (data != null) { maps.Add(new MapData { name = CmBlobName, data = data }); GD.Print("[models] saved " + info); }
        return maps;
    }

    byte[] CmPack(List<Inst> live, out string info, CmJob job = null)
    {
        var (used, inst) = CmPackCollect(live);
        return CmPackUsed(used, inst, out info, job);
    }

    (List<CmModel> used, JsonArray inst) CmPackCollect(List<Inst> live)
    {
        var used = new List<CmModel>(); var inst = new JsonArray();
        static JsonArray A(params float[] v) { var a = new JsonArray(); foreach (var f in v) a.Add(JsonValue.Create(MathF.Round(f, 5) + 0f)); return a; }
        foreach (var i in live)
        {
            var m = CmGet(CmIdOf(InstPath(i)));
            if (m == null) continue;
            if (!used.Contains(m)) used.Add(m);
            var gt = i.Node.GlobalTransform;
            UnityRotScale(gt.Basis, out var e, out var gs);   // the same rotation / scale the prefab list gets
            var q = gt.Basis.Orthonormalized().GetRotationQuaternion();
            inst.Add(new JsonObject
            {
                ["model"] = m.Id,
                ["position"] = A(gt.Origin.X, gt.Origin.Y, -gt.Origin.Z),
                ["rotation"] = A(e.X, e.Y, e.Z),
                ["rotationQuaternion"] = A(-q.X, -q.Y, q.Z, q.W),
                ["scale"] = A(gs.X, gs.Y, gs.Z),
            });
        }
        return (used, inst);
    }

    byte[] CmPackUsed(List<CmModel> used, JsonArray inst, out string info, CmJob job = null)
    {
        var models = new JsonArray();
        static JsonArray A(params float[] v) { var a = new JsonArray(); foreach (var f in v) a.Add(JsonValue.Create(MathF.Round(f, 5) + 0f)); return a; }
        bool externalMode = !string.IsNullOrEmpty(_cmExternalRoot) && used.All(m => m.External);
        foreach (var m in used)
            models.Add(new JsonObject
            {
                ["id"] = m.Id, ["name"] = m.Name, ["file"] = m.ExternalFile ?? $"models/{m.Id}.glb", ["source"] = m.Source,
                ["sourceAsset"] = m.SourceAsset ?? "", ["category"] = m.Category ?? "",
                ["external"] = externalMode,
                ["boundsMin"] = A(m.Box.Position.X, m.Box.Position.Y, m.Box.Position.Z), ["boundsMax"] = A(m.Box.End.X, m.Box.End.Y, m.Box.End.Z),
                ["triangles"] = m.Tris, ["textures"] = m.Textures, ["bytes"] = m.Glb?.Length ?? m.ByteCount,
            });
        var manifest = new JsonObject
        {
            ["format"] = "rustbuild-models", ["version"] = CmFormatVersion,
            ["generator"] = AppTitle,
            ["space"] = externalMode
                ? "Version 2 external library: instances carry Godot-space position/quaternion (exact UE axes) and Unity-space fields for compatibility. Models are game-accurate GLBs outside the map."
                : "Instances: Rust / Unity world space like the map's prefab list (metres, Y up, left-handed; rotation = Unity Euler degrees, applied Z, X, Y). Models: glTF 2.0 (right-handed, Y up); model-local point (x, y, z) in glTF = (x, y, -z) in Unity local space.",
            ["models"] = models, ["instances"] = inst,
        };
        if (externalMode) manifest[CmExternalRootKey] = _cmExternalRoot;
        var mb = System.Text.Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var files = new List<(string, byte[], uint, long)> { ("manifest.json", CmDeflate(mb, job, 0f, 0.05f), CmCrc(mb), mb.Length) };
        if (!externalMode)
            foreach (var m in used)
            {
                CmEnsureGlb(m);
                if (m.Glb == null) throw new Exception($"the GLB of model {m.Name} ({m.Id}) could not be found");
                if (m.Deflated == null) { m.Deflated = CmDeflate(m.Glb, job, 0.1f, 0.95f); m.Crc = CmCrc(m.Glb); }
                files.Add(($"models/{m.Id}.glb", m.Deflated, m.Crc, m.Glb.Length));
            }
        var bytes = CmZip(files);
        long raw = externalMode ? 0 : used.Sum(m => (long)(m.Glb?.Length ?? m.ByteCount));
        int placements = inst?.Count ?? 0;
        info = externalMode
            ? $"{placements} instance(s) of {used.Count} external model(s): {bytes.Length / 1024} KB of manifest in \"{CmBlobName}\" (game-accurate GLBs stay on disk)"
            : $"{placements} instance(s) of {used.Count} model(s): {raw / 1024} KB of GLB → {bytes.Length / 1024} KB in \"{CmBlobName}\"";
        return bytes;
    }

    void CmEnsureGlb(CmModel m)
    {
        if (m == null || m.Glb != null) return;
        var f = System.IO.Path.Combine(CmDir, m.Id + ".glb");
        if (File.Exists(f)) { m.Glb = File.ReadAllBytes(f); return; }
        if (m.External && !string.IsNullOrEmpty(m.ExternalFile) && !string.IsNullOrEmpty(_cmExternalRoot))
        {
            var ext = System.IO.Path.Combine(_cmExternalRoot, m.ExternalFile.Replace('/', System.IO.Path.DirectorySeparatorChar));
            if (File.Exists(ext)) m.Glb = File.ReadAllBytes(ext);
        }
    }

    static int CmModelPartIndex(string name)
    {
        if (name == CmBlobName) return 0;
        if (name != null && name.StartsWith(CmPartPrefix, System.StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(name.AsSpan(CmPartPrefix.Length), out int n)) return n;
        return int.MaxValue;
    }

    static List<MapData> CmModelLayers(WorldData w) =>
        (w?.maps ?? new List<MapData>())
            .Where(m => m != null && (m.name == CmBlobName || (m.name != null && m.name.StartsWith(CmPartPrefix, System.StringComparison.OrdinalIgnoreCase))))
            .OrderBy(m => CmModelPartIndex(m.name))
            .ToList();

    static ZipArchive CmOpenModelZip(List<MapData> layers)
    {
        var parts = new List<byte[]>();
        foreach (var layer in layers) if (layer?.data != null) parts.Add(layer.data);
        return new ZipArchive(new CmConcatStream(parts), ZipArchiveMode.Read);
    }

    static JsonNode CmModelManifest(ZipArchive zip) =>
        zip.GetEntry("manifest.json") is { } mf ? JsonNode.Parse(new StreamReader(mf.Open()).ReadToEnd()) : null;

    // ------------------------------------------------------------------ load (Hook: map load, after the building blocks)
    int CmLoadFromWorld(WorldData w)
    {
        CmHook();
        _cmKept = w?.maps?.FirstOrDefault(m => m?.name == CmKeptName)?.data;
        var layers = CmModelLayers(w);
        if (layers.Count == 0) return 0;
        int n = 0;
        try
        {
            using var zip = CmOpenModelZip(layers);
            var (models, list) = CmUnpack(zip, out int failed);
            if (failed > 0)
            {
                _cmKept = layers[0].data;
                Notify($"{failed} imported 3D model(s) in this map could not be read and are not shown. Their data is kept in the map when you save.", LogWarn);
            }
            var usedPositions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (id, xf0) in list)
            {
                if (!models.TryGetValue(id, out var m)) continue;
                var origin = xf0.Origin;
                var xf = xf0;
                float shift = 0f;
                for (int attempt = 0; attempt < 100000; attempt++)
                {
                    var sx = origin.X + shift; var sy = origin.Y + shift; var sz = origin.Z + shift;
                    var pkey = sx.ToString("F5", System.Globalization.CultureInfo.InvariantCulture) + "|" +
                               sy.ToString("F5", System.Globalization.CultureInfo.InvariantCulture) + "|" +
                               sz.ToString("F5", System.Globalization.CultureInfo.InvariantCulture);
                    if (usedPositions.Add(pkey)) break;
                    shift += 0.01f;
                }
                if (shift > 0f)
                    xf = new Transform3D(xf.Basis, new Vector3(origin.X + shift, origin.Y + shift, origin.Z + shift));
                var node = CmBuildNode(m.Path, xf);
                if (node == null) continue;
                world.AddChild(node);
                instances.Add(new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = m.Path, Modified = true });
                n++;
            }
            GD.Print($"[models] {n} model instance(s) of {models.Count} model(s) from \"{CmBlobName}\"");
        }
        catch (Exception ex)
        {
            _cmKept = layers[0].data;
            GD.Print($"[models] \"{CmBlobName}\" unreadable: {ex.Message}");
            Notify("The imported 3D models in this map could not be read and are not shown. Their data is kept in the map when you save.", LogWarn);
        }
        return n;
    }

    // failed: models that are placed but could not be loaded (missing from the archive, or a GLB that does not read)
    (Dictionary<string, CmModel> models, List<(string id, Transform3D xf)> inst) CmUnpack(ZipArchive zip, out int failed)
    {
        failed = 0;
        var models = new Dictionary<string, CmModel>(); var list = new List<(string, Transform3D)>();
        var man = CmModelManifest(zip);

        // Version 2 extension: an external high-quality model library keeps map files small. The ZIP holds only
        // manifest.json; each model is a game-accurate GLB on disk. Relative roots are resolved against the map.
        var extRootNode = man[CmExternalRootKey];
        _cmExternalRoot = null;
        if (extRootNode != null)
        {
            var extRoot = (string)extRootNode;
            if (!string.IsNullOrEmpty(extRoot) && !System.IO.Path.IsPathRooted(extRoot))
            {
                var mapDir = System.IO.Path.GetDirectoryName(MapFile);
                if (!string.IsNullOrEmpty(mapDir)) extRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(mapDir, extRoot));
            }
            _cmExternalRoot = extRoot;
            GD.Print($"[models] external library: {_cmExternalRoot}");
        }
        foreach (var mj in man["models"].AsArray())
        {
            string id = (string)mj["id"];
            string file = (string)mj["file"];
            if (string.IsNullOrEmpty(file)) file = $"models/{id}.glb";
            var ze = zip.GetEntry(file);
            if (ze == null && !string.IsNullOrEmpty(_cmExternalRoot))
            {
                var ext = System.IO.Path.Combine(_cmExternalRoot, file.Replace('/', System.IO.Path.DirectorySeparatorChar));
                if (File.Exists(ext))
                {
                    var m = new CmModel
                    {
                        Id = id,
                        Name = (string)mj["name"] ?? id,
                        Source = (string)mj["source"] ?? "",
                        External = true,
                        ExternalFile = file,
                        SourceAsset = (string)mj["sourceAsset"],
                        Category = (string)mj["category"],
                        ByteCount = (int?)mj["bytes"] ?? 0
                    };
                    m.Path = CmPrefix + CmSafe(m.Name) + "__" + id + ".prefab";
                    _cmModels[id] = m;
                    models[id] = m;
                    continue;
                }
            }
            byte[] bytes = null;
            try
            {
                if (ze != null)
                {
                    using var ms = new MemoryStream(); using (var s = ze.Open()) s.CopyTo(ms);
                    bytes = ms.ToArray();
                }
                else
                {
                    var external = !string.IsNullOrEmpty(_cmExternalRoot)
                        ? System.IO.Path.Combine(_cmExternalRoot, file.Replace('/', System.IO.Path.DirectorySeparatorChar))
                        : null;
                    if (external != null && File.Exists(external)) bytes = File.ReadAllBytes(external);
                }
                if (bytes == null) { failed++; GD.Print($"[models] {id}: {file} is not in the entry or the external library"); continue; }
                bool externalModel = ze == null;
                var loaded = CmRegister(bytes, (string)mj["name"], (string)mj["source"], !externalModel, id,
                    externalModel, file, (string)mj["sourceAsset"], (string)mj["category"]);
                loaded.ByteCount = bytes.Length;
                if (!externalModel) loaded.Glb = null;
                models[id] = loaded;
            }
            catch (Exception ex) { failed++; GD.Print($"[models] {id}: {ex.Message}"); }
        }
        foreach (var ij in man["instances"].AsArray())
        {
            list.Add(((string)ij["model"], CmInstanceTransform(ij)));
        }
        // Version-2 instances carry Godot-space values; older instances carry Unity-space fields.
        return (models, list);
    }

    // Version 2 instances can carry Godot-space position / quaternion directly (exact UE axes conversion);
    // older instances keep the documented Unity-space fields. Scale is applied in local model axes.
    static float CmF(JsonNode a, int i, float d) => a is JsonArray arr && arr.Count > i ? (float)arr[i] : d;

    static Transform3D CmInstanceTransform(JsonNode ij)
    {
        var s = ij["scale"];
        float sx = CmF(s, 0, 1), sy = CmF(s, 1, 1), sz = CmF(s, 2, 1);
        var gpos = ij["godotPosition"];
        var gquat = ij["godotQuaternion"];
        if (gpos != null || gquat != null)
        {
            var pos = gpos != null
                ? new Vector3(CmF(gpos, 0, 0), CmF(gpos, 1, 0), CmF(gpos, 2, 0))
                : new Vector3(CmF(ij["position"], 0, 0), CmF(ij["position"], 1, 0), -CmF(ij["position"], 2, 0));
            var q = gquat != null
                ? new Quaternion(CmF(gquat, 0, 0), CmF(gquat, 1, 0), CmF(gquat, 2, 0), CmF(gquat, 3, 1))
                : Quaternion.Identity;
            var basis = new Basis(q);
            var scl = new Vector3(sx, sy, sz);
            if (scl != Vector3.One) basis = basis.ScaledLocal(scl);
            return new Transform3D(basis, pos);
        }
        var p = ij["position"]; var r = ij["rotation"];
        var pd = new PrefabData { position = new VectorData(CmF(p, 0, 0), CmF(p, 1, 0), CmF(p, 2, 0)), rotation = new VectorData(CmF(r, 0, 0), CmF(r, 1, 0), CmF(r, 2, 0)), scale = new VectorData(sx, sy, sz) };
        return MapTransform(pd);
    }

    // ------------------------------------------------------------------ library (Hook: RebuildPrefabTree)
    void CmAddLibraryNode(TreeItem root, string filter)
    {
        CmScanDir();
        var node = root.CreateChild(0);   // at the top of the library, above the asset folders: easy to find
        node.SetText(0, "3D Models");
        node.SetSelectable(0, false);
        node.Collapsed = false;
        var imp = node.CreateChild();
        imp.SetText(0, "Import 3D Model…");
        imp.SetMetadata(0, "cm:import");
        imp.SetTooltipText(0, "Import a 3D model (glTF / GLB, FBX, OBJ, STL, PLY; .blend, Collada, USD and more through Blender) to place on the map like a prefab. It is saved in the map's data, not its prefab list.");
        imp.SetCustomColor(0, new Color(0.55f, 0.85f, 1f));
        var edit = node.CreateChild();
        edit.SetText(0, "OBJ Editor…");
        edit.SetMetadata(0, "cm:objedit");
        edit.SetTooltipText(0, "Give an OBJ its missing material file, colours and textures, then import it. No Blender needed.");
        edit.SetCustomColor(0, new Color(0.55f, 0.85f, 1f));
        var rows = _cmModels.Values.Select(m => (m.Id, m.Name, m.Path, Tip: $"{m.Name}\n{m.Tris:N0} triangles, {m.Textures} texture(s), {(m.Glb?.Length ?? m.ByteCount) / 1024:N0} KB\nsize {m.Box.Size.X:0.##} × {m.Box.Size.Y:0.##} × {m.Box.Size.Z:0.##} m\nfrom {m.Source}")).ToList();
        rows.AddRange(_cmLib.Where(kv => !_cmModels.ContainsKey(kv.Key)).Select(kv => (Id: kv.Key, kv.Value.Name, kv.Value.Path, kv.Value.Tip)));
        foreach (var m in rows.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (filter.Length > 0 && !m.Name.ToLowerInvariant().Contains(filter) && !m.Path.Contains(filter)) continue;
            var leaf = node.CreateChild();
            leaf.SetText(0, m.Name);
            leaf.SetMetadata(0, m.Path);
            leaf.SetTooltipText(0, m.Tip);
        }
    }



}
public partial class Main
{
    // Map Data window: the models and their placements stored in the rustbuild.models entry.
    MdView CmMdView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Model / placement", "Count / position", "Size" } };
        var layers = (b.Maps != null && b.Maps.Count > 0 ? b.Maps : new List<MapData> { b.Map }).OrderBy(m => CmModelPartIndex(m.name)).ToList();
        using var zip = CmOpenModelZip(layers);
        var man = CmModelManifest(zip);
        var inst = man["instances"].AsArray();
        var extRoot = (string)man[CmExternalRootKey] ?? "";
        if (!string.IsNullOrEmpty(extRoot) && !System.IO.Path.IsPathRooted(extRoot) && !string.IsNullOrEmpty(MapFile))
        {
            var mapDir = System.IO.Path.GetDirectoryName(MapFile);
            if (!string.IsNullOrEmpty(mapDir)) extRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(mapDir, extRoot));
        }
        var grouped = inst.GroupBy(i => (string)i["model"]).ToDictionary(g => g.Key ?? "", g => g.ToList());
        long glb = 0, extBytes = 0, zipBytes = 0;
        int extModels = 0, zipModels = 0, missing = 0;
        foreach (var mj in man["models"].AsArray())
        {
            string id = (string)mj["id"];
            string file = (string)mj["file"] ?? $"models/{id}.glb";
            var e = zip.GetEntry(file);
            long bytes = e?.Length ?? 0;
            bool external = false;
            if (e == null && !string.IsNullOrEmpty(extRoot))
            {
                var fp = System.IO.Path.Combine(extRoot, file.Replace('/', System.IO.Path.DirectorySeparatorChar));
                if (File.Exists(fp)) { bytes = new FileInfo(fp).Length; external = true; extBytes += bytes; extModels++; }
                else { bytes = (long)((int?)mj["bytes"] ?? 0); missing++; }
            }
            else
            {
                zipBytes += bytes; zipModels++;
            }
            glb += bytes;
            var mine = grouped.TryGetValue(id ?? "", out var lst) ? lst : new List<JsonNode>();
            var row = new MdRow
            {
                Cells = new[]
                {
                    (string)mj["name"],
                    $"{mine.Count:N0}",
                    external ? $"{bytes / 1024:N0} KB (external library)" : e != null ? $"{(bytes / 1024):N0} KB ({(e.CompressedLength / 1024):N0} KB packed)" : $"{bytes / 1024:N0} KB (missing external file)"
                },
                Tip = $"{(string)mj["source"]}, {(int?)mj["triangles"] ?? 0:N0} triangles",
                Kids = new()
            };
            foreach (var i in mine)
            {
                var p = i["position"].AsArray();
                float x = (float)p[0], y = (float)p[1], z = (float)p[2];
                var ins = instances.FirstOrDefault(k => InstAlive(k) && CmIdOf(InstPath(k)) == id && k.Node.GlobalPosition.DistanceTo(new Vector3(x, y, -z)) < 0.05f);
                row.Kids.Add(new MdRow { Cells = new[] { (string)mj["name"], MdPos(x, y, z), "" }, Go = ins == null ? null : () => { Select(ins); FocusEntity(ins.Node.GlobalPosition, 20f); } });
            }
            v.Rows.Add(row);
        }
        string where = extModels > 0 ? $" ({extModels} external library file(s) in {extRoot})" : "";
        v.Summary = $"{v.Rows.Count} model(s), {inst.Count:N0} placement(s); {glb / 1024:N0} KB of models{where}, {zipBytes / 1024:N0} KB stored in the ZIP{(missing > 0 ? $" — {missing} external file(s) missing" : "")}.";
        return v;
    }
}
public partial class Main
{
}

internal sealed class CmConcatStream : Stream
{
    readonly List<byte[]> _parts;
    readonly long[] _starts;
    long _pos, _len;

    public CmConcatStream(IEnumerable<byte[]> parts)
    {
        _parts = parts.Where(p => p != null && p.Length > 0).ToList();
        _starts = new long[_parts.Count];
        long at = 0;
        for (int i = 0; i < _parts.Count; i++) { _starts[i] = at; at += _parts[i].Length; }
        _len = at;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _len;
    public override long Position { get => _pos; set => _pos = value; }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset + count > buffer.Length) throw new ArgumentOutOfRangeException();
        int total = 0;
        while (count > 0 && _pos < _len)
        {
            int part = PartAt(_pos);
            int within = (int)(_pos - _starts[part]);
            int n = Math.Min(count, _parts[part].Length - within);
            Buffer.BlockCopy(_parts[part], within, buffer, offset, n);
            _pos += n; offset += n; count -= n; total += n;
        }
        return total;
    }

    int PartAt(long pos)
    {
        int i = Array.BinarySearch(_starts, pos);
        if (i < 0) i = ~i - 1;
        return Math.Max(0, i);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long next = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _pos + offset,
            SeekOrigin.End => _len + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (next < 0) throw new IOException("Cannot seek before the start of the stream.");
        _pos = next;
        return _pos;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
