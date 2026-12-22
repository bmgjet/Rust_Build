namespace RustWorldGen.Data;

// usings inside the namespace: they take precedence over global-namespace types of the ported game code (e.g. its Enum, StringPool)
using System;
using System.Collections.Generic;
using AssetStudio;

// GameObject tree → PrefabNode / PrefabComponent (see PrefabModel.cs for the contract).
// Node index paths: "" = prefab root, "0/3/1" = root.Children[0].Children[3].Children[1].
public sealed partial class ServerPrefabSource
{
    /// <summary>Objects of the prefab being converted (all live in one scene file; PPtrs to them have m_FileID 0).</summary>
    sealed class ConvertContext
    {
        public SerializedFile File;
        public readonly Dictionary<long, string> GameObjects = new();
        public readonly Dictionary<long, string> Transforms = new();
        public readonly Dictionary<long, (string node, int index)> Components = new();
    }

    sealed class PendingNode
    {
        public PrefabNode Node;
        public string Path;
        public List<ObjectInfo> Components;
    }

    readonly Dictionary<(string file, long pathID), string> _scriptNames = new();
    readonly Dictionary<(string file, long pathID), Dictionary<string, object>> _meshBounds = new();
    readonly HashSet<string> _mismatchLogged = new(StringComparer.Ordinal);

    const int ClassGameObject = 1, ClassTransform = 4, ClassRectTransform = 224, ClassMonoBehaviour = 114,
              ClassMeshCollider = 64, ClassBoxCollider = 65, ClassSphereCollider = 135, ClassCapsuleCollider = 136,
              ClassMeshRenderer = 23, ClassTexture2D = 28, ClassMesh = 43;

    PrefabAsset ConvertPrefab(string path, string file, long pathID)
    {
        if (!_fileByName.TryGetValue(file, out var sf)) { _log($"[prefabs] {path}: file {file} not loaded"); return null; }
        if (sf.TryInstantiate(pathID) is not GameObject root) { _log($"[prefabs] {path}: root object missing"); return null; }
        var ctx = new ConvertContext { File = sf };
        var pending = new List<PendingNode>();
        var visited = new HashSet<long>();
        var rootNode = BuildNode(root, "", ctx, pending, visited);
        foreach (var p in pending)
            foreach (var info in p.Components)
                p.Node.Components.Add(ConvertComponent(sf, info, ctx, path));
        return new PrefabAsset { Path = path, Id = Id(path), Root = rootNode };
    }

    PrefabNode BuildNode(GameObject go, string nodePath, ConvertContext ctx, List<PendingNode> pending, HashSet<long> visited)
    {
        var sf = ctx.File;
        var node = new PrefabNode { Name = go.m_Name, Layer = go.m_Layer };
        ReadTagActive(sf, go.m_PathID, out int tag, out bool active);
        node.Tag = TagName(tag);
        node.Active = active;
        ctx.GameObjects[go.m_PathID] = nodePath;

        Transform tr = null;
        var comps = new List<ObjectInfo>();
        foreach (var c in go.m_Components)
        {
            if (c.m_FileID != 0 || !sf.m_ObjectsDic.TryGetValue(c.m_PathID, out var ci)) continue;
            if (ci.classID == ClassTransform || ci.classID == ClassRectTransform)
            {
                if (tr == null) tr = sf.TryInstantiate(c.m_PathID) as Transform;
                continue;
            }
            ctx.Components[c.m_PathID] = (nodePath, comps.Count);
            comps.Add(ci);
        }
        pending.Add(new PendingNode { Node = node, Path = nodePath, Components = comps });
        if (tr == null) return node;
        ctx.Transforms[tr.m_PathID] = nodePath;
        node.LocalPosition = new[] { tr.m_LocalPosition.X, tr.m_LocalPosition.Y, tr.m_LocalPosition.Z };
        node.LocalRotation = new[] { tr.m_LocalRotation.X, tr.m_LocalRotation.Y, tr.m_LocalRotation.Z, tr.m_LocalRotation.W };
        node.LocalScale = new[] { tr.m_LocalScale.X, tr.m_LocalScale.Y, tr.m_LocalScale.Z };
        if (!visited.Add(tr.m_PathID)) return node;
        foreach (var cp in tr.m_Children)
        {
            if (cp.m_FileID != 0 || sf.TryInstantiate(cp.m_PathID) is not Transform ct) continue;
            if (ct.m_GameObject.m_FileID != 0 || sf.TryInstantiate(ct.m_GameObject.m_PathID) is not GameObject cgo) continue;
            string childPath = nodePath.Length == 0 ? node.Children.Count.ToString() : nodePath + "/" + node.Children.Count;
            node.Children.Add(BuildNode(cgo, childPath, ctx, pending, visited));
        }
        return node;
    }

    /// <summary>GameObject m_Tag / m_IsActive (after m_Name; AssetStudio's GameObject stops at the name).</summary>
    static void ReadTagActive(SerializedFile sf, long pathID, out int tag, out bool active)
    {
        tag = 0; active = true;
        try
        {
            var r = new ObjectReader(sf.reader, sf, sf.m_ObjectsDic[pathID]);
            r.Reset();
            int n = r.ReadInt32();
            r.Position += n * 12L + 4;
            r.ReadAlignedString();
            tag = r.ReadUInt16();
            active = r.ReadBoolean();
        }
        catch { }
    }

    PrefabComponent ConvertComponent(SerializedFile sf, ObjectInfo info, ConvertContext ctx, string prefabPath)
    {
        var tt = info.serializedType?.m_Type;
        string unityClass = Enum.IsDefined(typeof(ClassIDType), info.classID) ? ((ClassIDType)info.classID).ToString() : "Class" + info.classID;
        var comp = new PrefabComponent { Type = unityClass };
        if (tt == null || tt.m_Nodes == null || tt.m_Nodes.Count == 0) return comp;
        try
        {
            switch (info.classID)
            {
                case ClassMonoBehaviour:
                    {
                        var fr = new FieldReader(this, sf, info, ctx);
                        var raw = fr.ReadRoot(tt);
                        comp.Type = ScriptName(sf, raw.TryGetValue("m_Script", out var s) ? s as Dictionary<string, object> : null) ?? "MonoBehaviour";
                        raw.Remove("m_GameObject");
                        raw.Remove("m_Script");
                        raw.Remove("m_Name");
                        comp.Fields = raw;
                        if (fr.Mismatch && _mismatchLogged.Add(comp.Type))
                            _log($"[prefabs] {comp.Type} ({prefabPath}): TypeTree read did not consume the object exactly");
                        break;
                    }
                case ClassBoxCollider:
                case ClassSphereCollider:
                case ClassCapsuleCollider:
                case ClassMeshCollider:
                    comp.Fields = ColliderFields(sf, info, tt, ctx);
                    break;
                case ClassMeshRenderer:
                    {
                        var raw = new FieldReader(this, sf, info, ctx).ReadRoot(tt, n => n == "m_Enabled", "m_Enabled");
                        comp.Fields["enabled"] = ToBool(raw.GetValueOrDefault("m_Enabled"));
                        break;
                    }
            }
        }
        catch (Exception ex)
        {
            if (_mismatchLogged.Add("ex:" + comp.Type)) _log($"[prefabs] {comp.Type} ({prefabPath}): {ex.Message}");
        }
        return comp;
    }

    Dictionary<string, object> ColliderFields(SerializedFile sf, ObjectInfo info, TypeTree tt, ConvertContext ctx)
    {
        var raw = new FieldReader(this, sf, info, ctx).ReadRoot(tt);
        var f = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["enabled"] = ToBool(raw.GetValueOrDefault("m_Enabled")),
            ["isTrigger"] = ToBool(raw.GetValueOrDefault("m_IsTrigger")),
        };
        if (raw.TryGetValue("m_Center", out var center)) f["center"] = center;
        switch (info.classID)
        {
            case ClassBoxCollider:
                f["size"] = raw.GetValueOrDefault("m_Size");
                break;
            case ClassSphereCollider:
                f["radius"] = raw.GetValueOrDefault("m_Radius");
                break;
            case ClassCapsuleCollider:
                f["radius"] = raw.GetValueOrDefault("m_Radius");
                f["height"] = raw.GetValueOrDefault("m_Height");
                f["direction"] = raw.GetValueOrDefault("m_Direction");
                break;
            case ClassMeshCollider:
                f["convex"] = ToBool(raw.GetValueOrDefault("m_Convex"));
                if (raw.GetValueOrDefault("m_Mesh") is Dictionary<string, object> mp)
                {
                    var (name, bounds) = MeshBounds(sf, mp);
                    f["mesh"] = name;
                    f["bounds"] = bounds;
                    string builtin = BuiltinMesh(sf, mp);
                    if (builtin != null) f["builtin"] = builtin;
                }
                break;
        }
        if (raw.GetValueOrDefault("m_Material") is Dictionary<string, object> mat && ToLong(mat.GetValueOrDefault("m_PathID")) != 0)
            f["material"] = mat;
        return f;
    }

    // Unity's built-in primitives ("unity default resources" is part of the player, not of the bundles): the
    // lake / oasis / swamp WaterBody colliders are scaled built-in cylinders and planes.
    static readonly Dictionary<long, (string name, float[] ext)> BuiltinMeshes = new()
    {
        [10202] = ("Cube", new[] { 0.5f, 0.5f, 0.5f }),
        [10206] = ("Cylinder", new[] { 0.5f, 1f, 0.5f }),
        [10207] = ("Sphere", new[] { 0.5f, 0.5f, 0.5f }),
        [10208] = ("Capsule", new[] { 0.5f, 1f, 0.5f }),
        [10209] = ("Plane", new[] { 5f, 0f, 5f }),
        [10210] = ("Quad", new[] { 0.5f, 0.5f, 0f }),
    };

    string BuiltinMesh(SerializedFile sf, Dictionary<string, object> pptr)
    {
        int fileID = (int)ToLong(pptr.GetValueOrDefault("m_FileID"));
        if (fileID < 1 || sf.m_Externals == null || fileID > sf.m_Externals.Count) return null;
        string ext = sf.m_Externals[fileID - 1].fileName ?? "";
        if (!ext.Contains("unity default resources", StringComparison.OrdinalIgnoreCase)
            && !ext.Contains("unity_builtin_extra", StringComparison.OrdinalIgnoreCase)) return null;
        return BuiltinMeshes.TryGetValue(ToLong(pptr.GetValueOrDefault("m_PathID")), out var b) ? b.name : null;
    }

    /// <summary>Local bounds {center, extents} of a built-in primitive (see BuiltinMeshes), or null.</summary>
    public static Dictionary<string, object> BuiltinBounds(string name)
    {
        foreach (var b in BuiltinMeshes.Values)
            if (b.name == name)
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["center"] = new Dictionary<string, object> { ["x"] = 0f, ["y"] = 0f, ["z"] = 0f },
                    ["extents"] = new Dictionary<string, object> { ["x"] = b.ext[0], ["y"] = b.ext[1], ["z"] = b.ext[2] },
                };
        return null;
    }

    /// <summary>Mesh name + m_LocalAABB as {center {x,y,z}, extents {x,y,z}} (only the header fields are read).</summary>
    (string name, Dictionary<string, object> bounds) MeshBounds(SerializedFile sf, Dictionary<string, object> pptr)
    {
        long pid = ToLong(pptr.GetValueOrDefault("m_PathID"));
        var mf = pid == 0 ? null : ResolveFile(sf, (int)ToLong(pptr.GetValueOrDefault("m_FileID")));
        if (mf == null || !mf.m_ObjectsDic.TryGetValue(pid, out var mi) || mi.classID != ClassMesh || mi.serializedType?.m_Type == null) return (null, null);
        if (_meshBounds.TryGetValue((mf.fileName, pid), out var cached))
            return (cached.GetValueOrDefault("$name") as string, cached.GetValueOrDefault("$bounds") as Dictionary<string, object>);
        var raw = new FieldReader(this, mf, mi, null).ReadRoot(mi.serializedType.m_Type, n => n == "m_Name" || n == "m_LocalAABB", "m_LocalAABB");
        Dictionary<string, object> bounds = null;
        if (raw.GetValueOrDefault("m_LocalAABB") is Dictionary<string, object> aabb)
            bounds = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["center"] = aabb.GetValueOrDefault("m_Center"),
                ["extents"] = aabb.GetValueOrDefault("m_Extent"),
            };
        string name = raw.GetValueOrDefault("m_Name") as string;
        _meshBounds[(mf.fileName, pid)] = new Dictionary<string, object> { ["$name"] = name, ["$bounds"] = bounds };
        return (name, bounds);
    }

    string ScriptName(SerializedFile sf, Dictionary<string, object> scriptPPtr)
    {
        if (scriptPPtr == null) return null;
        long pid = ToLong(scriptPPtr.GetValueOrDefault("m_PathID"));
        if (pid == 0) return null;
        var f = ResolveFile(sf, (int)ToLong(scriptPPtr.GetValueOrDefault("m_FileID")));
        if (f == null) return null;
        if (_scriptNames.TryGetValue((f.fileName, pid), out var n)) return n;
        n = f.TryInstantiate(pid) is MonoScript ms ? ms.m_ClassName : null;
        _scriptNames[(f.fileName, pid)] = n;
        return n;
    }

    /// <summary>PPtr post-processing: same-prefab targets get "node" (+ "component"), textures get "texture".</summary>
    void RewritePPtr(SerializedFile sf, ConvertContext ctx, Dictionary<string, object> pptr)
    {
        int fileID = (int)ToLong(pptr.GetValueOrDefault("m_FileID"));
        long pathID = ToLong(pptr.GetValueOrDefault("m_PathID"));
        if (pathID == 0) return;
        if (fileID == 0 && ctx != null && ReferenceEquals(sf, ctx.File))
        {
            if (ctx.GameObjects.TryGetValue(pathID, out var gp)) { pptr["node"] = gp; return; }
            if (ctx.Transforms.TryGetValue(pathID, out var tp)) { pptr["node"] = tp; return; }
            if (ctx.Components.TryGetValue(pathID, out var cp)) { pptr["node"] = cp.node; pptr["component"] = cp.index; return; }
        }
        var tf = ResolveFile(sf, fileID);
        if (tf != null && tf.m_ObjectsDic.TryGetValue(pathID, out var oi) && oi.classID == ClassTexture2D)
            pptr["texture"] = _containerPathOf != null && _containerPathOf.TryGetValue((tf.fileName, pathID), out var cpath)
                ? cpath : tf.fileName + ":" + pathID;
    }

    static bool ToBool(object o) => o switch
    {
        bool b => b,
        byte b => b != 0,
        sbyte b => b != 0,
        int i => i != 0,
        _ => false,
    };

    static long ToLong(object o) => o switch
    {
        long l => l,
        int i => i,
        uint u => u,
        ulong ul => (long)ul,
        short s => s,
        ushort us => us,
        byte b => b,
        sbyte sb => sb,
        _ => 0,
    };
}
