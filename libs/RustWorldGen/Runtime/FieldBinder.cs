using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>
    /// Fills C# fields from serialized Unity data (PrefabComponent.Fields / worldsetup.json parameters), so ported
    /// classes can keep the game's field declarations verbatim. Matches fields by name: public fields and
    /// [SerializeField] non-public ones, including inherited. Unknown keys are ignored.
    /// </summary>
    public static class FieldBinder
    {
        /// <summary>Resolves Unity object references (PPtr dictionaries) during binding.</summary>
        public interface IReferenceResolver
        {
            /// <summary>Returns a GameObject/Component/Texture2D for a reference dictionary, or null.</summary>
            object Resolve(Dictionary<string, object> pptr, Type targetType);
        }

        static readonly Dictionary<Type, Dictionary<string, FieldInfo>> fieldCache = new();

        public static Dictionary<string, FieldInfo> SerializableFields(Type t)
        {
            lock (fieldCache)
            {
                if (fieldCache.TryGetValue(t, out var d)) return d;
                d = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
                for (Type cur = t; cur != null && cur != typeof(object) && cur != typeof(UnityEngine.Object); cur = cur.BaseType)
                {
                    foreach (var f in cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (f.IsInitOnly || f.IsLiteral || f.IsNotSerialized) continue;
                        if (!f.IsPublic && f.GetCustomAttribute<SerializeField>() == null) continue;
                        if (!d.ContainsKey(f.Name)) d[f.Name] = f;
                    }
                }
                fieldCache[t] = d;
                return d;
            }
        }

        public static void Bind(object target, IDictionary<string, object> values, IReferenceResolver resolver = null)
        {
            if (target == null) return;
            if (values == null) { FillUnityDefaults(target, 0); return; }
            var fields = SerializableFields(target.GetType());
            foreach (var kv in values)
            {
                if (!fields.TryGetValue(kv.Key, out var f)) continue;
                try
                {
                    object current = f.GetValue(target);
                    object v = Convert(kv.Value, f.FieldType, resolver, current);
                    if (v != null || !f.FieldType.IsValueType) f.SetValue(target, v);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"FieldBinder: {target.GetType().Name}.{f.Name}: {e.Message}");
                }
            }
            FillUnityDefaults(target, 0);
        }

        /// <summary>
        /// Unity never leaves serialized strings, arrays, lists or [Serializable] class fields null after
        /// deserialization; mirror that so ported code (e.g. heightmap.isValid) does not hit nulls.
        /// </summary>
        public static void FillUnityDefaults(object target, int depth)
        {
            if (target == null || depth > 7) return;
            foreach (var f in SerializableFields(target.GetType()).Values)
            {
                Type t = f.FieldType;
                if (f.GetValue(target) != null) continue;
                if (t == typeof(string)) f.SetValue(target, "");
                else if (t.IsArray) f.SetValue(target, Array.CreateInstance(t.GetElementType(), 0));
                else if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>)) f.SetValue(target, Activator.CreateInstance(t));
                else if (t.IsClass && !typeof(UnityEngine.Object).IsAssignableFrom(t) && !t.IsAbstract && !typeof(Delegate).IsAssignableFrom(t)
                         && (t.IsSerializable || typeof(IResourceRefShim).IsAssignableFrom(t)) && t.GetConstructor(Type.EmptyTypes) != null)
                {
                    object inst = Activator.CreateInstance(t);
                    f.SetValue(target, inst);
                    FillUnityDefaults(inst, depth + 1);
                }
            }
        }

        public static object Convert(object v, Type t, IReferenceResolver resolver = null, object current = null)
        {
            if (v == null) return t.IsValueType ? Activator.CreateInstance(t) : null;
            if (t == typeof(object)) return v;
            if (t.IsEnum) return Enum.ToObject(t, ToLong(v));
            if (t == typeof(string)) return v as string ?? System.Convert.ToString(v, CultureInfo.InvariantCulture);
            if (t == typeof(bool)) return v is bool b ? b : ToDouble(v) != 0.0;
            if (t == typeof(float)) return (float)ToDouble(v);
            if (t == typeof(double)) return ToDouble(v);
            if (t == typeof(int)) return (int)ToLong(v);
            if (t == typeof(uint)) return (uint)ToLong(v);
            if (t == typeof(long)) return ToLong(v);
            if (t == typeof(ulong)) return (ulong)ToLong(v);
            if (t == typeof(short)) return (short)ToLong(v);
            if (t == typeof(ushort)) return (ushort)ToLong(v);
            if (t == typeof(byte)) return (byte)ToLong(v);
            if (t == typeof(sbyte)) return (sbyte)ToLong(v);

            var d = v as IDictionary<string, object>;
            if (t == typeof(Vector3) && d != null) return new Vector3(F(d, "x"), F(d, "y"), F(d, "z"));
            if (t == typeof(Vector2) && d != null) return new Vector2(F(d, "x"), F(d, "y"));
            if (t == typeof(Vector4) && d != null) return new Vector4(F(d, "x"), F(d, "y"), F(d, "z"), F(d, "w"));
            if (t == typeof(Quaternion) && d != null) return new Quaternion(F(d, "x"), F(d, "y"), F(d, "z"), F(d, "w"));
            if (t == typeof(Color) && d != null) return new Color(F(d, "r"), F(d, "g"), F(d, "b"), F(d, "a"));
            if (t == typeof(Vector2Int) && d != null) return new Vector2Int((int)F(d, "x"), (int)F(d, "y"));
            if (t == typeof(Vector3Int) && d != null) return new Vector3Int((int)F(d, "x"), (int)F(d, "y"), (int)F(d, "z"));
            if (t == typeof(Bounds) && d != null)
                return new Bounds((Vector3)Convert(Get(d, "m_Center") ?? Get(d, "center"), typeof(Vector3)), 2f * (Vector3)Convert(Get(d, "m_Extent") ?? Get(d, "extents"), typeof(Vector3)));
            if (t == typeof(LayerMask)) return (LayerMask)(int)(d != null ? ToLong(Get(d, "m_Bits") ?? 0L) : ToLong(v));
            if (t == typeof(AnimationCurve)) return d != null ? ToCurve(d) : null;

            // ResourceRef<T> / GameObjectRef / Texture2DRef: {guid, path}
            if (IsResourceRef(t))
            {
                var r = (IResourceRefShim)(current ?? Activator.CreateInstance(t, true));
                if (d != null) r.SetFromSerialized(d);
                return r;
            }

            // Unity object references
            if (typeof(UnityEngine.Object).IsAssignableFrom(t))
                return d != null && resolver != null ? resolver.Resolve(new Dictionary<string, object>(d), t) : null;

            // collections
            if (t.IsArray)
            {
                var src = v as IList;
                Type et = t.GetElementType();
                if (src == null) return Array.CreateInstance(et, 0);
                Array arr = Array.CreateInstance(et, src.Count);
                for (int i = 0; i < src.Count; i++) arr.SetValue(Convert(src[i], et, resolver), i);
                return arr;
            }
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
            {
                Type et = t.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(t);
                if (v is IList src) foreach (var e in src) list.Add(Convert(e, et, resolver));
                return list;
            }

            // nested serializable class/struct
            if (d != null && (t.IsClass || (t.IsValueType && !t.IsPrimitive)))
            {
                object inst = current ?? Activator.CreateInstance(t, true);
                Bind(inst, d, resolver);
                return inst;
            }
            if (t.IsInstanceOfType(v)) return v;
            return t.IsValueType ? Activator.CreateInstance(t) : null;
        }

        static bool IsResourceRef(Type t) => typeof(IResourceRefShim).IsAssignableFrom(t);

        static object Get(IDictionary<string, object> d, string k) => d.TryGetValue(k, out var v) ? v : null;
        static float F(IDictionary<string, object> d, string k) => d.TryGetValue(k, out var v) && v != null ? (float)ToDouble(v) : 0f;

        public static double ToDouble(object v)
        {
            switch (v)
            {
                case double d: return d;
                case float f: return f;
                case bool b: return b ? 1 : 0;
                case string s:
                    if (s == "Infinity" || s == "∞") return double.PositiveInfinity;
                    if (s == "-Infinity" || s == "-∞") return double.NegativeInfinity;
                    if (s == "NaN") return double.NaN;
                    return double.Parse(s, CultureInfo.InvariantCulture);
                default: return System.Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
        }
        public static long ToLong(object v)
        {
            switch (v)
            {
                case long l: return l;
                case int i: return i;
                case uint u: return u;
                case ulong ul: return unchecked((long)ul);
                case bool b: return b ? 1 : 0;
                case double d: return (long)d;
                case float f: return (long)f;
                case string s: return long.Parse(s, CultureInfo.InvariantCulture);
                default: return System.Convert.ToInt64(v, CultureInfo.InvariantCulture);
            }
        }

        /// <summary>AnimationCurve from Unity's serialized form {m_Curve:[{time,value,inSlope,outSlope,...}], m_PreInfinity, m_PostInfinity}.</summary>
        public static AnimationCurve ToCurve(IDictionary<string, object> d)
        {
            var keys = new List<Keyframe>();
            if (Get(d, "m_Curve") is IList list)
            {
                foreach (var o in list)
                {
                    if (o is not IDictionary<string, object> k) continue;
                    keys.Add(new Keyframe(F(k, "time"), F(k, "value"), F(k, "inSlope"), F(k, "outSlope"))
                    {
                        weightedMode = (int)ToLong(Get(k, "weightedMode") ?? 0L),
                        inWeight = F(k, "inWeight"),
                        outWeight = F(k, "outWeight"),
                    });
                }
            }
            return new AnimationCurve(keys.ToArray())
            {
                preInfinity = (int)ToLong(Get(d, "m_PreInfinity") ?? 2L),
                postInfinity = (int)ToLong(Get(d, "m_PostInfinity") ?? 2L),
            };
        }
    }
}

/// <summary>Implemented by ResourceRef&lt;T&gt; so FieldBinder can fill guid/path.</summary>
public interface IResourceRefShim
{
    void SetFromSerialized(System.Collections.Generic.IDictionary<string, object> d);
}
