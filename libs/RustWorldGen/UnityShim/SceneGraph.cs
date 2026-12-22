using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace UnityEngine
{
    /// <summary>
    /// Minimal Unity object model for SPAWNED prefab instances and prefab templates. Unity's "fake null" is
    /// reproduced: a destroyed object compares equal to null and converts to false.
    /// </summary>
    public class Object
    {
        static int _nextId = 1;
        internal bool m_Destroyed;
        int m_Id = System.Threading.Interlocked.Increment(ref _nextId);
        internal void NewInstanceId() => m_Id = System.Threading.Interlocked.Increment(ref _nextId);
        string m_Name;

        public virtual string name { get => m_Name; set => m_Name = value; }
        public int GetInstanceID() => m_Id;
        public HideFlags hideFlags { get; set; }

        static bool IsAlive(Object o) => (object)o != null && !o.m_Destroyed;
        public static implicit operator bool(Object o) => IsAlive(o);
        public static bool operator ==(Object a, Object b)
        {
            bool an = !IsAlive(a), bn = !IsAlive(b);
            if (an && bn) return true;
            if (an || bn) return false;
            return ReferenceEquals(a, b);
        }
        public static bool operator !=(Object a, Object b) => !(a == b);
        public override bool Equals(object o) => o is Object other ? this == other : (o == null && !IsAlive(this));
        public override int GetHashCode() => m_Id;
        public override string ToString() => name ?? GetType().Name;

        public static void Destroy(Object o) => DestroyImmediate(o);
        public static void Destroy(Object o, float t) => DestroyImmediate(o);
        public static void DestroyImmediate(Object o)
        {
            if (!IsAlive(o)) return;
            if (o is GameObject go) go.DestroyRecursive();
            else if (o is Component c && !(c is Transform)) { c.m_Destroyed = true; c.gameObject?.RemoveComponentInternal(c); }
            else o.m_Destroyed = true;
        }

        public static T Instantiate<T>(T original) where T : Object => (T)InstantiateInternal(original, null, null, null);
        public static GameObject Instantiate(GameObject original, Vector3 pos, Quaternion rot) => (GameObject)InstantiateInternal(original, pos, rot, null);
        public static GameObject Instantiate(GameObject original, Vector3 pos, Quaternion rot, Transform parent) => (GameObject)InstantiateInternal(original, pos, rot, parent);
        public static GameObject Instantiate(GameObject original, Transform parent) => (GameObject)InstantiateInternal(original, null, null, parent);

        static Object InstantiateInternal(Object original, Vector3? pos, Quaternion? rot, Transform parent)
        {
            if (original is GameObject go)
            {
                GameObject clone = SceneCloner.Clone(go, parent, pos, rot);
                return clone;
            }
            if (original is Component comp)
            {
                GameObject clone = SceneCloner.Clone(comp.gameObject, parent, pos, rot);
                return clone.GetComponent(comp.GetType());
            }
            throw new NotSupportedException("Instantiate " + original?.GetType().Name);
        }

        public static T FindObjectOfType<T>() where T : Object => null;
        public static T[] FindObjectsOfType<T>() where T : Object => Array.Empty<T>();
    }

    [Flags] public enum HideFlags { None = 0, HideInHierarchy = 1, HideInInspector = 2, DontSaveInEditor = 4, NotEditable = 8, DontSaveInBuild = 16, DontUnloadUnusedAsset = 32, DontSave = 52, HideAndDontSave = 61 }

    public sealed class GameObject : Object
    {
        internal readonly List<Component> m_Components = new();
        bool m_ActiveSelf = true;
        public int layer;
        public string tag = "Untagged";
        /// <summary>Asset path of the prefab this object was spawned from (root only), or null.</summary>
        public string prefabPath;

        public GameObject() : this("New Game Object") { }
        public GameObject(string name)
        {
            this.name = name;
            var t = new Transform();
            t.m_GameObject = this;
            m_Components.Add(t);
        }
        public GameObject(string name, params Type[] components) : this(name)
        {
            foreach (var c in components) AddComponent(c);
        }

        public Transform transform => (Transform)m_Components[0];
        public GameObject gameObject => this;
        public bool activeSelf => m_ActiveSelf;
        public bool activeInHierarchy => m_ActiveSelf && (transform.parent == null || transform.parent.gameObject.activeInHierarchy);
        public bool CompareTag(string t) => tag == t;
        public Scene scene => default;

        internal void SetActiveRaw(bool value) => m_ActiveSelf = value;
        public void SetActive(bool value)
        {
            if (m_ActiveSelf == value) return;
            m_ActiveSelf = value;
            if (value && activeInHierarchy) SceneCloner.AwakeHierarchy(this);
        }

        public T AddComponent<T>() where T : Component => (T)AddComponent(typeof(T));
        public Component AddComponent(Type t)
        {
            var c = (Component)Activator.CreateInstance(t, true);
            AttachComponent(c);
            if (activeInHierarchy) MessageCache.Awake(c);
            return c;
        }
        /// <summary>Attach an already-created component (no Awake). Used by prefab template building.</summary>
        public void AttachComponent(Component c)
        {
            c.m_GameObject = this;
            m_Components.Add(c);
        }
        internal void RemoveComponentInternal(Component c) => m_Components.Remove(c);
        internal void DestroyRecursive()
        {
            m_Destroyed = true;
            foreach (var c in m_Components) c.m_Destroyed = true;
            foreach (var ch in transform.m_Children.ToArray()) ch.gameObject.DestroyRecursive();
            transform.SetParent(null, false);
        }

        public T GetComponent<T>() => (T)(object)GetComponent(typeof(T));
        public Component GetComponent(Type t)
        {
            foreach (var c in m_Components) if (!c.m_Destroyed && t.IsInstanceOfType(c)) return c;
            return null;
        }
        public bool TryGetComponent<T>(out T c) { c = GetComponent<T>(); return c != null && !(c is Object o && !o); }
        public T[] GetComponents<T>()
        {
            var l = new List<T>();
            foreach (var c in m_Components) if (!c.m_Destroyed && c is T tc) l.Add(tc);
            return l.ToArray();
        }
        public void GetComponents<T>(List<T> results) { results.Clear(); results.AddRange(GetComponents<T>()); }
        public T GetComponentInChildren<T>(bool includeInactive = false)
        {
            if (!includeInactive && !activeInHierarchy) return default;
            T own = GetComponent<T>();
            if (own != null) return own;
            foreach (var ch in transform.m_Children)
            {
                T r = ch.gameObject.GetComponentInChildren<T>(includeInactive);
                if (r != null) return r;
            }
            return default;
        }
        public T[] GetComponentsInChildren<T>(bool includeInactive = false)
        {
            var l = new List<T>();
            CollectInChildren(l, includeInactive);
            return l.ToArray();
        }
        public void GetComponentsInChildren<T>(bool includeInactive, List<T> results) { results.Clear(); CollectInChildren(results, includeInactive); }
        public void GetComponentsInChildren<T>(List<T> results) => GetComponentsInChildren(false, results);
        void CollectInChildren<T>(List<T> l, bool includeInactive)
        {
            if (!includeInactive && !activeInHierarchy) return;
            foreach (var c in m_Components) if (!c.m_Destroyed && c is T tc) l.Add(tc);
            foreach (var ch in transform.m_Children) ch.gameObject.CollectInChildren(l, includeInactive);
        }
        public T GetComponentInParent<T>()
        {
            for (Transform t = transform; t != null; t = t.parent)
            {
                T c = t.gameObject.GetComponent<T>();
                if (c != null) return c;
            }
            return default;
        }
        public T[] GetComponentsInParent<T>(bool includeInactive = false)
        {
            var l = new List<T>();
            for (Transform t = transform; t != null; t = t.parent) l.AddRange(t.gameObject.GetComponents<T>());
            return l.ToArray();
        }
        public void SendMessage(string method, object value = null, SendMessageOptions opts = SendMessageOptions.RequireReceiver) { }
        public void BroadcastMessage(string method, object value = null, SendMessageOptions opts = SendMessageOptions.RequireReceiver) { }
    }

    public enum SendMessageOptions { RequireReceiver, DontRequireReceiver }
    public struct Scene { public bool IsValid() => false; public string name => ""; }

    public class Component : Object
    {
        internal GameObject m_GameObject;
        internal bool m_Awoken;
        public GameObject gameObject => m_GameObject;
        /// <summary>Shallow copy with a fresh identity (collections are re-cloned by ComponentFields.RemapReferences).</summary>
        internal Component CloneShallow() { var c = (Component)MemberwiseClone(); c.NewInstanceId(); c.m_GameObject = null; return c; }
        public Transform transform => m_GameObject?.transform;
        public string tag { get => m_GameObject?.tag; set { if (m_GameObject != null) m_GameObject.tag = value; } }
        public override string name { get => m_GameObject != null ? m_GameObject.name : base.name; set { if (m_GameObject != null) m_GameObject.name = value; else base.name = value; } }
        public bool CompareTag(string t) => m_GameObject != null && m_GameObject.tag == t;

        public T GetComponent<T>() => m_GameObject != null ? m_GameObject.GetComponent<T>() : default;
        public Component GetComponent(Type t) => m_GameObject?.GetComponent(t);
        public bool TryGetComponent<T>(out T c) { c = default; return m_GameObject != null && m_GameObject.TryGetComponent(out c); }
        public T[] GetComponents<T>() => m_GameObject != null ? m_GameObject.GetComponents<T>() : Array.Empty<T>();
        public void GetComponents<T>(List<T> r) => m_GameObject?.GetComponents(r);
        public T GetComponentInChildren<T>(bool includeInactive = false) => m_GameObject != null ? m_GameObject.GetComponentInChildren<T>(includeInactive) : default;
        public T[] GetComponentsInChildren<T>(bool includeInactive = false) => m_GameObject != null ? m_GameObject.GetComponentsInChildren<T>(includeInactive) : Array.Empty<T>();
        public void GetComponentsInChildren<T>(bool includeInactive, List<T> r) => m_GameObject?.GetComponentsInChildren(includeInactive, r);
        public void GetComponentsInChildren<T>(List<T> r) => m_GameObject?.GetComponentsInChildren(r);
        public T GetComponentInParent<T>() => m_GameObject != null ? m_GameObject.GetComponentInParent<T>() : default;
        public T[] GetComponentsInParent<T>(bool includeInactive = false) => m_GameObject != null ? m_GameObject.GetComponentsInParent<T>(includeInactive) : Array.Empty<T>();
        public void SendMessage(string m, object v = null, SendMessageOptions o = SendMessageOptions.RequireReceiver) { }
    }

    public class Behaviour : Component
    {
        public bool enabled { get; set; } = true;
        public bool isActiveAndEnabled => enabled && gameObject != null && gameObject.activeInHierarchy;
    }

    public class MonoBehaviour : Behaviour
    {
        public static void print(object m) => Debug.Log(m);
        public Coroutine StartCoroutine(IEnumerator routine) { while (routine != null && routine.MoveNext()) { } return null; }
        public void StopAllCoroutines() { }
        public void Invoke(string m, float t) { }
        public void CancelInvoke() { }
    }
    public sealed class Coroutine { }

    public sealed class Transform : Component, IEnumerable
    {
        internal Transform m_Parent;
        internal readonly List<Transform> m_Children = new();
        Vector3 m_LocalPosition = Vector3.zero;
        Quaternion m_LocalRotation = Quaternion.identity;
        Vector3 m_LocalScale = Vector3.one;

        public Transform parent { get => m_Parent; set => SetParent(value, true); }
        public Transform root { get { var t = this; while (t.m_Parent != null) t = t.m_Parent; return t; } }
        public int childCount => m_Children.Count;
        public Transform GetChild(int i) => m_Children[i];
        public int GetSiblingIndex() => m_Parent != null ? m_Parent.m_Children.IndexOf(this) : 0;
        public IEnumerator GetEnumerator() => m_Children.ToArray().GetEnumerator();
        public Transform Find(string n)
        {
            // supports "a/b/c" paths relative to this transform
            Transform cur = this;
            foreach (var part in n.Split('/'))
            {
                Transform next = null;
                foreach (var c in cur.m_Children) if (c.name == part) { next = c; break; }
                if (next == null) return null;
                cur = next;
            }
            return cur;
        }
        public bool IsChildOf(Transform p) { for (var t = this; t != null; t = t.m_Parent) if (t == p) return true; return false; }

        public void SetParent(Transform p) => SetParent(p, true);
        public void SetParent(Transform p, bool worldPositionStays)
        {
            Vector3 wp = default; Quaternion wr = default; Vector3 ws = default;
            if (worldPositionStays) { wp = position; wr = rotation; ws = lossyScale; }
            m_Parent?.m_Children.Remove(this);
            m_Parent = p;
            p?.m_Children.Add(this);
            if (worldPositionStays)
            {
                position = wp; rotation = wr;
                Vector3 ps = p != null ? p.lossyScale : Vector3.one;
                m_LocalScale = new Vector3(ps.x != 0f ? ws.x / ps.x : 0f, ps.y != 0f ? ws.y / ps.y : 0f, ps.z != 0f ? ws.z / ps.z : 0f);
            }
        }

        public Vector3 localPosition { get => m_LocalPosition; set => m_LocalPosition = value; }
        public Quaternion localRotation { get => m_LocalRotation; set => m_LocalRotation = value; }
        public Vector3 localScale { get => m_LocalScale; set => m_LocalScale = value; }
        public Vector3 localEulerAngles { get => m_LocalRotation.eulerAngles; set => m_LocalRotation = Quaternion.Euler(value); }

        public Vector3 position
        {
            get => m_Parent == null ? m_LocalPosition : m_Parent.localToWorldMatrix.MultiplyPoint3x4(m_LocalPosition);
            set => m_LocalPosition = m_Parent == null ? value : m_Parent.worldToLocalMatrix.MultiplyPoint3x4(value);
        }
        public Quaternion rotation
        {
            get => m_Parent == null ? m_LocalRotation : m_Parent.rotation * m_LocalRotation;
            set => m_LocalRotation = m_Parent == null ? value : Quaternion.Inverse(m_Parent.rotation) * value;
        }
        public Vector3 eulerAngles { get => rotation.eulerAngles; set => rotation = Quaternion.Euler(value); }
        public Vector3 lossyScale => m_Parent == null ? m_LocalScale : Vector3.Scale(m_Parent.lossyScale, m_LocalScale);

        public Matrix4x4 localToWorldMatrix
        {
            get
            {
                Matrix4x4 local = Matrix4x4.TRS(m_LocalPosition, m_LocalRotation, m_LocalScale);
                return m_Parent == null ? local : m_Parent.localToWorldMatrix * local;
            }
        }
        public Matrix4x4 worldToLocalMatrix => localToWorldMatrix.inverse;

        public Vector3 forward { get => rotation * Vector3.forward; set => rotation = Quaternion.LookRotation(value); }
        public Vector3 up { get => rotation * Vector3.up; set => rotation = Quaternion.FromToRotation(Vector3.up, value); }
        public Vector3 right { get => rotation * Vector3.right; set => rotation = Quaternion.FromToRotation(Vector3.right, value); }

        public void SetPositionAndRotation(Vector3 p, Quaternion r) { position = p; rotation = r; }
        public void GetPositionAndRotation(out Vector3 p, out Quaternion r) { p = position; r = rotation; }
        public void SetLocalPositionAndRotation(Vector3 p, Quaternion r) { m_LocalPosition = p; m_LocalRotation = r; }
        public Vector3 TransformPoint(Vector3 p) => localToWorldMatrix.MultiplyPoint3x4(p);
        public Vector3 InverseTransformPoint(Vector3 p) => worldToLocalMatrix.MultiplyPoint3x4(p);
        public Vector3 TransformDirection(Vector3 d) => rotation * d;
        public Vector3 InverseTransformDirection(Vector3 d) => Quaternion.Inverse(rotation) * d;
        public Vector3 TransformVector(Vector3 v) => localToWorldMatrix.MultiplyVector(v);
        public Vector3 InverseTransformVector(Vector3 v) => worldToLocalMatrix.MultiplyVector(v);
        public void Translate(Vector3 d) => position += rotation * d;
        public void Rotate(Vector3 euler) => localRotation = localRotation * Quaternion.Euler(euler);
        public void LookAt(Vector3 target) => rotation = Quaternion.LookRotation(target - position);
        public bool hasChanged { get; set; }
    }

    /// <summary>Invokes Unity-style "Awake" messages (private/protected methods found by reflection, cached per type).</summary>
    internal static class MessageCache
    {
        static readonly Dictionary<(Type, string), MethodInfo> methods = new();
        static readonly List<Component> pendingStart = new();

        static MethodInfo Find(Type type, string name)
        {
            lock (methods)
            {
                if (methods.TryGetValue((type, name), out var mi)) return mi;
                for (Type t = type; t != null && t != typeof(Component); t = t.BaseType)
                {
                    mi = t.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (mi != null) break;
                }
                methods[(type, name)] = mi;
                return mi;
            }
        }

        public static void Awake(Component c)
        {
            if (c is Transform || c.m_Awoken) return;
            c.m_Awoken = true;
            Find(c.GetType(), "Awake")?.Invoke(c, null);
            if (Find(c.GetType(), "Start") != null) lock (pendingStart) pendingStart.Add(c);
        }

        /// <summary>
        /// Unity calls Start() before the next frame; the game yields frames between generation steps, so the
        /// generator flushes pending Start() calls after every step.
        /// </summary>
        public static void RunPendingStarts()
        {
            while (true)
            {
                Component[] batch;
                lock (pendingStart) { if (pendingStart.Count == 0) return; batch = pendingStart.ToArray(); pendingStart.Clear(); }
                foreach (var c in batch)
                    if (c && c.gameObject != null && c.gameObject.activeInHierarchy) Find(c.GetType(), "Start")?.Invoke(c, null);
            }
        }
        public static void Clear() { lock (pendingStart) pendingStart.Clear(); }
    }

    /// <summary>Deep-clones a GameObject hierarchy like Object.Instantiate, remapping internal references.</summary>
    internal static class SceneCloner
    {
        public static GameObject Clone(GameObject src, Transform parent, Vector3? pos, Quaternion? rot)
        {
            var map = new Dictionary<Object, Object>();
            GameObject root = CloneNode(src, map);
            // remap references to objects inside the cloned hierarchy (Unity does this for serialized fields)
            foreach (var kv in map)
                if (kv.Value is Component c && !(c is Transform)) ComponentFields.RemapReferences(c, map);
            if (parent != null) root.transform.SetParent(parent, false);
            if (pos.HasValue) root.transform.position = pos.Value;
            if (rot.HasValue) root.transform.rotation = rot.Value;
            if (root.activeInHierarchy) AwakeHierarchy(root);
            return root;
        }

        static GameObject CloneNode(GameObject src, Dictionary<Object, Object> map)
        {
            var dst = new GameObject(src.name) { layer = src.layer, tag = src.tag, prefabPath = src.prefabPath };
            map[src] = dst;
            map[src.transform] = dst.transform;
            dst.transform.localPosition = src.transform.localPosition;
            dst.transform.localRotation = src.transform.localRotation;
            dst.transform.localScale = src.transform.localScale;
            for (int i = 1; i < src.m_Components.Count; i++)
            {
                Component sc = src.m_Components[i];
                if (sc.m_Destroyed || sc is ITemplateOnly) continue;
                Component dc = sc.CloneShallow();
                dc.m_Awoken = false;
                dst.AttachComponent(dc);
                map[sc] = dc;
            }
            if (!src.activeSelf) dst.SetActiveRaw(false);
            foreach (var ch in src.transform.m_Children)
            {
                GameObject cc = CloneNode(ch.gameObject, map);
                cc.transform.m_Parent = dst.transform;
                dst.transform.m_Children.Add(cc.transform);
            }
            return dst;
        }

        public static void AwakeHierarchy(GameObject go)
        {
            if (!go.activeSelf) return;
            foreach (var c in go.m_Components.ToArray()) if (!c.m_Destroyed) MessageCache.Awake(c);
            foreach (var ch in go.transform.m_Children.ToArray()) AwakeHierarchy(ch.gameObject);
        }
    }

    /// <summary>Marker for components that exist on prefab templates only and are never copied to spawned instances.</summary>
    public interface ITemplateOnly { }
}

namespace UnityEngine
{
    /// <summary>Post-clone fix-up: copies serialized collections and remaps references into the cloned hierarchy.</summary>
    internal static class ComponentFields
    {
        public static void RemapReferences(Component c, System.Collections.Generic.Dictionary<Object, Object> map)
        {
            foreach (var f in RustWorldGen.FieldBinder.SerializableFields(c.GetType()).Values)
            {
                object v = f.GetValue(c);
                switch (v)
                {
                    case null: break;
                    case Object o:
                        if (map.TryGetValue(o, out var n)) f.SetValue(c, n);
                        break;
                    case System.Array arr:
                    {
                        var copy = (System.Array)arr.Clone();
                        for (int i = 0; i < copy.Length; i++)
                            if (copy.GetValue(i) is Object eo && map.TryGetValue(eo, out var en)) copy.SetValue(en, i);
                        f.SetValue(c, copy);
                        break;
                    }
                    case System.Collections.IList list when v.GetType().IsGenericType:
                    {
                        var copy = (System.Collections.IList)System.Activator.CreateInstance(v.GetType());
                        foreach (var e in list) copy.Add(e is Object eo && map.TryGetValue(eo, out var en) ? en : e);
                        f.SetValue(c, copy);
                        break;
                    }
                }
            }
        }
    }
}
