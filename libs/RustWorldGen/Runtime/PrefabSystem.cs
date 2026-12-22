using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RustWorldGen;
using RustWorldGen.Data;
using DataTexture = RustWorldGen.Data.TextureData;
using UnityEngine;

// Prefab plumbing the ported code expects (StringPool, GameManager, GameManifest, ResourceRef/GameObjectRef/
// Texture2DRef), implemented over IPrefabSource. Prefabs become "template" GameObjects (Rust's Prefab.Object):
// known C# component types are instantiated and their serialized fields bound; PrefabAttribute-derived ones are
// pre-processed into PrefabAttribute.server exactly like PrefabAttribute.PreProcess does in the game.

/// <summary>Path ↔ id lookup (the game's StringPool), backed by IPrefabSource.Id.</summary>
public static class StringPool
{
    static readonly Dictionary<string, uint> toId = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<uint, string> toPath = new();

    public static uint Get(string path)
    {
        if (string.IsNullOrEmpty(path)) return 0;
        lock (toId)
        {
            if (toId.TryGetValue(path, out uint id)) return id;
            id = WorldGenContext.Source?.Id(path) ?? 0;
            if (id == 0) id = Fallback(path);
            toId[path] = id;
            toPath[id] = path;
            return id;
        }
    }
    public static string Get(uint id)
    {
        lock (toId) return toPath.TryGetValue(id, out var p) ? p : null;
    }
    // unknown pool entries still need distinct ids for attribute lookups: use a stable hash with the top bit set
    static uint Fallback(string path)
    {
        uint h = 2166136261;
        foreach (char c in path.ToLowerInvariant()) { h ^= c; h *= 16777619; }
        return h | 0x80000000u;
    }
    internal static void Clear() { lock (toId) { toId.Clear(); toPath.Clear(); } }
}

/// <summary>GUID → asset path/object (GameManifest), backed by IPrefabSource.</summary>
public static class GameManifest
{
    public static string GUIDToPath(string guid) => string.IsNullOrEmpty(guid) ? null : WorldGenContext.Source?.GuidToPath(guid);
    public static UnityEngine.Object GUIDToObject(string guid)
    {
        string path = GUIDToPath(guid);
        return path != null && path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ? GameManager.server.FindPrefab(path) : null;
    }
}

[Serializable]
public class ResourceRef<T> : IResourceRefShim where T : UnityEngine.Object
{
    public string guid;
    /// <summary>Asset path as resolved by the prefab source (serialized "path"), may be null.</summary>
    public string path;
    protected T _cachedObject;
    /// <summary>The raw serialized dictionary (passed to IPrefabSource.LoadTexture).</summary>
    [NonSerialized] public IDictionary<string, object> serialized;

    public bool isValid => !string.IsNullOrEmpty(guid);
    public string resourcePath => path ?? GameManifest.GUIDToPath(guid);
    public uint resourceID => StringPool.Get(resourcePath);

    public virtual T Get()
    {
        if (_cachedObject == null) _cachedObject = Load();
        return _cachedObject;
    }
    protected virtual T Load() => GameManifest.GUIDToObject(guid) as T;

    public void SetFromSerialized(IDictionary<string, object> d)
    {
        serialized = d;
        guid = d.TryGetValue("guid", out var g) ? g as string : null;
        path = d.TryGetValue("path", out var p) ? p as string : null;
    }
}

[Serializable]
public class GameObjectRef : ResourceRef<GameObject>
{
    protected override GameObject Load() => resourcePath != null ? GameManager.server.FindPrefab(resourcePath) : null;
    public GameObject Instantiate(Transform parent = null) => UnityEngine.Object.Instantiate(Get(), parent);
}

[Serializable]
public class Texture2DRef : ResourceRef<Texture2D>
{
    protected override Texture2D Load()
    {
        DataTexture td = WorldGenContext.Source?.LoadTexture(serialized ?? new Dictionary<string, object> { ["guid"] = guid, ["path"] = path });
        return td != null ? new Texture2D(td) { name = path } : null;
    }
}

/// <summary>A component on a template whose C# type is not ported: keeps the raw data for inspection.</summary>
public sealed class SerializedComponent : Component, ITemplateOnly
{
    public string Type;
    public Dictionary<string, object> Fields;
}

/// <summary>Maps serialized script/class names to C# component types (global namespace classes deriving Component).</summary>
public static class ComponentRegistry
{
    static readonly Dictionary<string, Type> types = new(StringComparer.Ordinal);
    static bool scanned;

    /// <summary>Register an extra type under a script name (e.g. a class with a different C# name).</summary>
    public static void Register(string scriptName, Type t) { lock (types) { Scan(); types[scriptName] = t; } }

    public static Type Resolve(string scriptName)
    {
        if (string.IsNullOrEmpty(scriptName)) return null;
        lock (types) { Scan(); return types.TryGetValue(scriptName, out var t) ? t : null; }
    }

    static void Scan()
    {
        if (scanned) return;
        scanned = true;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] all;
            try { all = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { all = e.Types.Where(t => t != null).ToArray(); }
            foreach (var t in all)
            {
                if (t.IsAbstract || !typeof(Component).IsAssignableFrom(t)) continue;
                if (t == typeof(Transform) || t == typeof(SerializedComponent)) continue;
                // Rust scripts live in the global namespace; UnityEngine built-ins (BoxCollider, ...) too
                if (t.Namespace == null || t.Namespace == "UnityEngine")
                    if (!types.ContainsKey(t.Name)) types[t.Name] = t;
            }
        }
    }
}

/// <summary>
/// Rust's GameManager (server side): prefab lookup (templates) and instantiation of spawned prefabs.
/// </summary>
public class GameManager
{
    public static GameManager server = new GameManager();

    readonly Dictionary<string, GameObject> templates = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> missing = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<GameObject, bool> live = new();

    /// <summary>Spawned instance roots (for inspection by later steps / hosts).</summary>
    public readonly List<GameObject> Spawned = new();

    public GameObject FindPrefab(uint id) => FindPrefab(StringPool.Get(id));

    public GameObject FindPrefab(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        lock (templates)
        {
            if (templates.TryGetValue(path, out var go)) return go;
            if (missing.Contains(path)) return null;
            PrefabAsset asset = WorldGenContext.Source?.Load(path);
            if (asset?.Root == null) { missing.Add(path); return null; }
            go = PrefabTemplateBuilder.Build(asset, out bool hasLive);
            templates[path] = go;
            live[go] = hasLive;
            return go;
        }
    }

    public GameObject CreatePrefab(string name, Vector3 pos, Quaternion rot, Vector3 scale, bool active = true)
    {
        GameObject go = Instance(name, false);   // game: Instantiate at pos/rot, set scale, then Awake (MonumentInfo caches its OBB there)
        if (go == null) return null;
        go.transform.position = pos;
        go.transform.rotation = rot;
        go.transform.localScale = scale;
        if (active) go.SetActive(true);
        return go;
    }
    public GameObject CreatePrefab(string name, Vector3 pos, Quaternion rot, bool active = true)
    {
        GameObject go = Instance(name, false);
        if (go == null) return null;
        go.transform.position = pos;
        go.transform.rotation = rot;
        if (active) go.SetActive(true);
        return go;
    }
    public GameObject CreatePrefab(string name, Transform parent, bool active = true)
    {
        GameObject go = Instance(name, false);
        if (go != null && parent != null) go.transform.SetParent(parent, false);
        if (go != null && active) go.SetActive(true);
        return go;
    }
    public GameObject CreatePrefab(string name, bool active = true) => Instance(name, active);

    // Full clones only for prefabs carrying live (ported, non-attribute) components; everything else gets a
    // lightweight root so huge decor counts stay cheap.
    GameObject Instance(string name, bool active)
    {
        GameObject template = FindPrefab(name);
        if (template == null) return null;
        GameObject go;
        bool full;
        lock (templates) full = live.TryGetValue(template, out bool l) && l;
        if (full)
        {
            template.SetActiveRaw(false);                 // clone inactive, position, then activate (Awake)
            go = UnityEngine.Object.Instantiate(template);
            template.SetActiveRaw(true);
        }
        else
        {
            go = new GameObject(template.name) { layer = template.layer, tag = template.tag };
            go.SetActiveRaw(false);
        }
        go.prefabPath = template.prefabPath;
        go.transform.localScale = template.transform.localScale;
        Spawned.Add(go);
        if (active) go.SetActive(true);
        return go;
    }

    public static void Destroy(GameObject go) => UnityEngine.Object.Destroy(go);
    public static void Destroy(Component c) => UnityEngine.Object.Destroy(c);

    internal void Clear() { lock (templates) { templates.Clear(); missing.Clear(); live.Clear(); } Spawned.Clear(); }
}

/// <summary>Builds template GameObjects from PrefabAsset data and pre-processes their PrefabAttributes.</summary>
public static class PrefabTemplateBuilder
{
    // rendering components are kept as raw data only (no instances, never cloned onto spawned prefabs)
    static readonly HashSet<string> rawOnlyTypes = new() { "MeshRenderer", "MeshFilter", "LODGroup", "SkinnedMeshRenderer", "ParticleSystem", "ParticleSystemRenderer", "Light", "ReflectionProbe", "LineRenderer" };
    static readonly HashSet<string> passiveTypes = new() { "BoxCollider", "SphereCollider", "CapsuleCollider", "MeshCollider", "TerrainCollider", "MeshRenderer", "MeshFilter", "Renderer", "LODGroup", "Rigidbody" };

    sealed class Resolver : FieldBinder.IReferenceResolver
    {
        public GameObject Root;
        public Dictionary<(string, int), Component> Components;
        public object Resolve(Dictionary<string, object> pptr, Type targetType)
        {
            if (pptr.TryGetValue("texture", out var tex) && tex != null && typeof(Texture).IsAssignableFrom(targetType))
            {
                DataTexture td = WorldGenContext.Source?.LoadTexture(pptr);
                return td != null ? new Texture2D(td) { name = tex as string } : null;
            }
            if (!pptr.TryGetValue("node", out var nodeObj) || nodeObj is not string nodePath) return null;
            GameObject go = FindNode(Root, nodePath);
            if (go == null) return null;
            if (pptr.TryGetValue("component", out var ci) && ci != null && Components.TryGetValue((nodePath, (int)FieldBinder.ToLong(ci)), out var comp) && targetType.IsInstanceOfType(comp))
                return comp;
            if (targetType == typeof(GameObject)) return go;
            if (targetType == typeof(Transform)) return go.transform;
            if (typeof(Component).IsAssignableFrom(targetType)) return go.GetComponent(targetType);
            return null;
        }
    }

    public static GameObject FindNode(GameObject root, string path)
    {
        if (string.IsNullOrEmpty(path)) return root;
        Transform t = root.transform;
        foreach (var part in path.Split('/'))
        {
            if (!int.TryParse(part, out int i) || i < 0 || i >= t.childCount) return null;
            t = t.GetChild(i);
        }
        return t.gameObject;
    }

    public static GameObject Build(PrefabAsset asset, out bool hasLive)
    {
        var comps = new Dictionary<(string, int), Component>();
        var pending = new List<(Component c, PrefabComponent data)>();
        bool live = false;
        GameObject root = BuildNode(asset.Root, "", comps, pending, ref live);
        root.prefabPath = asset.Path;

        var resolver = new Resolver { Root = root, Components = comps };
        foreach (var (c, data) in pending) BindBuiltin(c, data, resolver);

        // PrefabPreProcess.ProcessObject: every IPrefabPreProcess in hierarchy order (includeInactive);
        // PrefabAttributes register themselves in PrefabAttribute.server and are removed from the template
        var processor = new Processor();
        foreach (var pp in root.GetComponentsInChildren<IPrefabPreProcess>(true))
            pp.PreProcess(processor, root, asset.Path, serverside: true, clientside: false, bundling: false);
        foreach (var c in processor.Removed) c.gameObject?.RemoveComponentInternal(c);
        hasLive = live;
        return root;
    }

    sealed class Processor : IPrefabProcessor
    {
        public readonly List<Component> Removed = new();
        public void RemoveComponent(Component component) { if (component != null) Removed.Add(component); }
        public void NominateForDeletion(GameObject obj) { }   // empty GameObjects are kept (harmless)
        public void DeleteGameObject(GameObject obj) { }
        public void MarkPropertiesDirty(UnityEngine.Object obj) { }
    }

    static GameObject BuildNode(PrefabNode n, string path, Dictionary<(string, int), Component> comps, List<(Component, PrefabComponent)> pending, ref bool live)
    {
        var go = new GameObject(n.Name ?? "") { layer = n.Layer, tag = n.Tag ?? "Untagged" };
        if (!n.Active) go.SetActiveRaw(false);
        go.transform.localPosition = V3(n.LocalPosition, 0f);
        go.transform.localRotation = n.LocalRotation != null && n.LocalRotation.Length == 4 ? new Quaternion(n.LocalRotation[0], n.LocalRotation[1], n.LocalRotation[2], n.LocalRotation[3]) : Quaternion.identity;
        go.transform.localScale = V3(n.LocalScale, 1f);
        for (int i = 0; i < n.Components.Count; i++)
        {
            PrefabComponent pc = n.Components[i];
            Type t = rawOnlyTypes.Contains(pc.Type) ? null : ComponentRegistry.Resolve(pc.Type);
            Component c;
            if (t == null) c = new SerializedComponent { Type = pc.Type, Fields = pc.Fields };
            else
            {
                c = (Component)Activator.CreateInstance(t, true);
                if (!(c is PrefabAttribute) && !passiveTypes.Contains(pc.Type)) live = true;
                pending.Add((c, pc));
            }
            go.AttachComponent(c);
            comps[(path, i)] = c;
        }
        for (int i = 0; i < n.Children.Count; i++)
        {
            GameObject ch = BuildNode(n.Children[i], path.Length == 0 ? i.ToString() : path + "/" + i, comps, pending, ref live);
            ch.transform.m_Parent = go.transform;
            go.transform.m_Children.Add(ch.transform);
        }
        return go;
    }

    // built-in colliders use simplified field names (see PrefabModel); scripts bind by field name
    static void BindBuiltin(Component c, PrefabComponent pc, FieldBinder.IReferenceResolver resolver)
    {
        var f = pc.Fields ?? new Dictionary<string, object>();
        switch (c)
        {
            case Collider col:
                col.isTrigger = f.TryGetValue("isTrigger", out var trig) && FieldBinder.ToDouble(trig ?? 0) != 0;
                if (col is BoxCollider box)
                {
                    if (f.TryGetValue("center", out var ce)) box.center = (Vector3)FieldBinder.Convert(ce, typeof(Vector3));
                    if (f.TryGetValue("size", out var sz)) box.size = (Vector3)FieldBinder.Convert(sz, typeof(Vector3));
                }
                else if (col is SphereCollider sph)
                {
                    if (f.TryGetValue("center", out var ce)) sph.center = (Vector3)FieldBinder.Convert(ce, typeof(Vector3));
                    if (f.TryGetValue("radius", out var r)) sph.radius = (float)FieldBinder.ToDouble(r);
                }
                else if (col is CapsuleCollider cap)
                {
                    if (f.TryGetValue("center", out var ce)) cap.center = (Vector3)FieldBinder.Convert(ce, typeof(Vector3));
                    if (f.TryGetValue("radius", out var r)) cap.radius = (float)FieldBinder.ToDouble(r);
                    if (f.TryGetValue("height", out var h)) cap.height = (float)FieldBinder.ToDouble(h);
                    if (f.TryGetValue("direction", out var d)) cap.direction = (int)FieldBinder.ToLong(d);
                }
                else if (col is MeshCollider mc && (f.TryGetValue("bounds", out var b) && b is IDictionary<string, object> || f.ContainsKey("builtin")))
                {
                    mc.builtin = f.TryGetValue("builtin", out var bi) ? bi as string : null;
                    var bd = (b as IDictionary<string, object>) ?? RustWorldGen.Data.ServerPrefabSource.BuiltinBounds(mc.builtin);
                    if (bd == null) break;
                    Vector3 center = (Vector3)FieldBinder.Convert(bd.TryGetValue("center", out var bc) ? bc : null, typeof(Vector3));
                    Vector3 ext = (Vector3)FieldBinder.Convert(bd.TryGetValue("extents", out var be) ? be : null, typeof(Vector3));
                    mc.localBounds = new Bounds(center, ext * 2f);
                }
                break;
            default:
                FieldBinder.Bind(c, f, resolver);
                break;
        }
    }

    static Vector3 V3(float[] a, float def) => a != null && a.Length >= 3 ? new Vector3(a[0], a[1], a[2]) : new Vector3(def, def, def);
}
