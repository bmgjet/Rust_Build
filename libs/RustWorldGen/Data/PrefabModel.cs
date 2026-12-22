using System.Collections.Generic;

namespace RustWorldGen.Data;

// Contract between the prefab data source (reads Rust's server bundles) and the generator (ported game code).
// Everything is plain data so it can be cached to disk and unit-tested without the bundles.

/// <summary>One GameObject of a prefab hierarchy. Transforms are Unity-space (left-handed, y up).</summary>
public sealed class PrefabNode
{
    public string Name;
    public int Layer;
    public string Tag;
    public bool Active = true;
    public float[] LocalPosition = { 0, 0, 0 };
    public float[] LocalRotation = { 0, 0, 0, 1 };   // quaternion x, y, z, w
    public float[] LocalScale = { 1, 1, 1 };
    public List<PrefabComponent> Components = new();
    public List<PrefabNode> Children = new();
}

/// <summary>
/// A component on a node. Type = MonoBehaviour script class name ("TerrainPlacement", "MonumentInfo", …) or the
/// Unity class for built-ins ("BoxCollider", "SphereCollider", "CapsuleCollider", "MeshCollider", "MeshRenderer").
/// Fields = the serialized fields as read with TypeTree ToType(): numbers (int/long/float/double/bool as stored),
/// string, List&lt;object&gt;, Dictionary&lt;string, object&gt; (structs, Vector3 {x,y,z}, Color {r,g,b,a},
/// AnimationCurve, …). References are rewritten to something usable:
///   • GameObjectRef / ResourceRef / Texture2DRef {guid}: Dictionary gets an extra "path" (asset path, or null);
///   • PPtr to an object inside the same prefab: {"m_FileID","m_PathID"} plus "node" = the referenced
///     node's index path (e.g. "0/3/1", child indices from the prefab root) when it is a GameObject/Transform;
///   • PPtr to a Texture2D: {"texture" = asset key usable with IPrefabSource.LoadTexture}.
/// Built-in colliders use Fields keys: center {x,y,z}, size {x,y,z} (Box), radius (Sphere/Capsule), height,
/// direction (Capsule), isTrigger (bool); MeshCollider: bounds {center, extents} of its mesh.
/// </summary>
public sealed class PrefabComponent
{
    public string Type;
    public Dictionary<string, object> Fields = new();
}

/// <summary>A prefab: root node + identity.</summary>
public sealed class PrefabAsset
{
    public string Path;      // full asset path, e.g. "assets/bundled/prefabs/autospawn/monument/large/excavator_1.prefab"
    public uint Id;          // string pool id (0 if unknown)
    public PrefabNode Root;
}

/// <summary>Decoded texture pixels, row 0 = bottom (Unity order). Channels as float 0..1 (R16 heightmaps keep 16-bit precision).</summary>
public sealed class TextureData
{
    public int Width, Height, Channels;   // Channels 1 (R8/R16/Alpha8), 3 or 4
    public float[] Pixels;                // Width*Height*Channels
}

/// <summary>Where the generator gets prefabs from (implemented over the Rust server bundles).</summary>
public interface IPrefabSource
{
    /// <summary>All prefab asset paths under "assets/bundled/prefabs/autospawn/" + folder (Rust's Prefab.Load
    /// convention; folder may be a comma-separated list), sorted ordinally like the game.</summary>
    IReadOnlyList<string> PrefabsInFolder(string folder);
    /// <summary>Loads (and caches) a prefab, or null if unknown.</summary>
    PrefabAsset Load(string path);
    /// <summary>Texture pixels for a component field holding a texture reference (see PrefabComponent), or null.</summary>
    TextureData LoadTexture(object textureField);
    /// <summary>String pool id of an asset path (0 if unknown).</summary>
    uint Id(string path);
    /// <summary>Asset path for a guid (GameObjectRef etc.), or null.</summary>
    string GuidToPath(string guid);
}
