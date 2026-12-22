using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

/// <summary>
/// Port of PrefabAttribute: per-prefab attribute library (PrefabAttribute.server). Attributes are created from
/// prefab data by PrefabTemplateBuilder and pre-processed here with the same world* / local* transform values the
/// game bakes (template root keeps its stored transform, like PrefabPreProcess's Instantiate copy).
/// </summary>
public abstract class PrefabAttribute : MonoBehaviour, IPrefabPreProcess, ITemplateOnly
{
    public class AttributeCollection
    {
        private Dictionary<Type, List<PrefabAttribute>> attributes = new Dictionary<Type, List<PrefabAttribute>>();
        private Dictionary<Type, object> cache = new Dictionary<Type, object>();

        internal List<PrefabAttribute> Find(Type t)
        {
            if (attributes.TryGetValue(t, out var value)) return value;
            value = new List<PrefabAttribute>();
            attributes.Add(t, value);
            return value;
        }

        public T[] Find<T>()
        {
            if (cache == null) cache = new Dictionary<Type, object>();
            if (cache.TryGetValue(typeof(T), out var value)) return (T[])value;
            value = Find(typeof(T)).Cast<T>().ToArray();
            cache.Add(typeof(T), value);
            return (T[])value;
        }

        /// <summary>All attributes of this prefab (shim helper for inspection), grouped by indexed type.</summary>
        public IEnumerable<PrefabAttribute> All() => attributes.Values.SelectMany(l => l);

        public void Add(PrefabAttribute attribute)
        {
            List<PrefabAttribute> list = Find(attribute.GetIndexedType());
            list.Add(attribute);
            cache = null;
        }
    }

    public class Library
    {
        public bool clientside;
        public bool serverside;
        private Dictionary<uint, AttributeCollection> prefabs = new Dictionary<uint, AttributeCollection>();

        public Library(bool clientside, bool serverside) { this.clientside = clientside; this.serverside = serverside; }

        public AttributeCollection Find(uint prefabID, bool warmup = true)
        {
            if (prefabs.TryGetValue(prefabID, out var value)) return value;
            value = new AttributeCollection();
            prefabs.Add(prefabID, value);
            if (warmup && serverside) GameManager.server.FindPrefab(prefabID);   // building the template registers its attributes
            return value;
        }

        public T Find<T>(uint prefabID) where T : PrefabAttribute
        {
            T[] array = Find(prefabID).Find<T>();
            return array.Length == 0 ? null : array[0];
        }

        public bool Find<T>(uint prefabID, out T result) where T : PrefabAttribute
        {
            result = Find<T>(prefabID);
            return (object)result != null;
        }

        public T[] FindAll<T>(uint prefabID) where T : PrefabAttribute => Find(prefabID).Find<T>();

        public void Add(uint prefabID, PrefabAttribute attribute) => Find(prefabID, warmup: false).Add(attribute);
        public void Invalidate(uint prefabID) => prefabs.Remove(prefabID);
        public void InvalidateAll() => prefabs.Clear();
    }

    [NonSerialized] public Vector3 worldPosition;
    [NonSerialized] public Quaternion worldRotation;
    [NonSerialized] public Vector3 worldForward;
    [NonSerialized] public Vector3 localPosition;
    [NonSerialized] public Vector3 localScale;
    [NonSerialized] public Quaternion localRotation;
    [NonSerialized] public string fullName;
    [NonSerialized] public string hierachyName;
    [NonSerialized] public string localName;
    [NonSerialized] public uint prefabID;
    [NonSerialized] public int instanceID;
    [NonSerialized] public Library prefabAttribute;
    [NonSerialized] public GameManager gameManager;
    [NonSerialized] public bool isServer;

    public static Library server = new Library(clientside: false, serverside: true);

    public bool isClient => !isServer;

    bool IPrefabPreProcess.CanRunDuringBundling => true;

    /// <summary>PrefabAttribute.PreProcess (called by PrefabTemplateBuilder with serverside=true, bundling=false).</summary>
    public virtual void PreProcess(IPrefabProcessor preProcess, GameObject rootObj, string name, bool serverside, bool clientside, bool bundling)
    {
        fullName = name;
        hierachyName = GetRecursiveName(transform);
        localName = gameObject.name;
        prefabID = StringPool.Get(name);
        instanceID = GetInstanceID();
        worldPosition = transform.position;
        worldRotation = transform.rotation;
        worldForward = transform.forward;
        localPosition = transform.localPosition;
        localScale = transform.localScale;
        localRotation = transform.localRotation;
        prefabAttribute = server;
        gameManager = GameManager.server;
        isServer = true;
        AttributeSetup(rootObj, name, serverside, clientside, bundling);
        if (!bundling)
        {
            server.Add(prefabID, this);
            preProcess.RemoveComponent(this);
            preProcess.NominateForDeletion(gameObject);
        }
    }

    static string GetRecursiveName(Transform t)
    {
        string s = t.name;
        for (Transform p = t.parent; p != null; p = p.parent) s = p.name + "/" + s;
        return s;
    }

    protected virtual void AttributeSetup(GameObject rootObj, string name, bool serverside, bool clientside, bool bundling) { }

    protected abstract Type GetIndexedType();

    // Rust compares attributes by instance id and treats them as alive even after removal from the template
    public static bool operator ==(PrefabAttribute x, PrefabAttribute y) => ComparePrefabAttribute(x, y);
    public static bool operator !=(PrefabAttribute x, PrefabAttribute y) => !ComparePrefabAttribute(x, y);
    public override bool Equals(object o) => o is PrefabAttribute y && ComparePrefabAttribute(this, y);
    public override int GetHashCode() => hierachyName == null ? base.GetHashCode() : hierachyName.GetHashCode();
    public static implicit operator bool(PrefabAttribute exists) => (object)exists != null;

    internal static bool ComparePrefabAttribute(PrefabAttribute x, PrefabAttribute y)
    {
        bool flag = (object)x == null, flag2 = (object)y == null;
        if (flag & flag2) return true;
        if (flag | flag2) return false;
        return x.instanceID == y.instanceID;
    }

    public override string ToString() => hierachyName;
}
