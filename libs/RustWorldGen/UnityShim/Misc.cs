using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace UnityEngine
{
    /// <summary>UnityEngine.Random: xorshift128 with Unity's seeding and range mapping (RangedRandom).</summary>
    public static class Random
    {
        public struct State { internal uint s0, s1, s2, s3; }
        [ThreadStatic] static State _s;
        [ThreadStatic] static bool _init;

        static ref State S { get { if (!_init) { InitState(Environment.TickCount); } return ref _s; } }

        public static void InitState(int seed)
        {
            _init = true;
            uint x = (uint)seed;
            _s.s0 = x;
            _s.s1 = _s.s0 * 1812433253u + 1u;
            _s.s2 = _s.s1 * 1812433253u + 1u;
            _s.s3 = _s.s2 * 1812433253u + 1u;
        }
        public static State state { get => S; set { _s = value; _init = true; } }

        static uint Next()
        {
            ref State s = ref S;
            uint t = s.s0 ^ (s.s0 << 11);
            s.s0 = s.s1; s.s1 = s.s2; s.s2 = s.s3;
            return s.s3 = (s.s3 ^ (s.s3 >> 19)) ^ (t ^ (t >> 8));
        }
        static float NextFloat() => (Next() & 0x007FFFFFu) * (1f / 8388607f);   // [0,1] inclusive like Unity

        public static float value => NextFloat();
        public static float Range(float min, float max) { float t = NextFloat(); return min * t + (1f - t) * max; }
        public static int Range(int min, int max)
        {
            if (min < max) return (int)(Next() % (uint)(max - min)) + min;
            if (min > max) return min - (int)(Next() % (uint)(min - max));
            return min;
        }
        public static Vector2 insideUnitCircle
        {
            get
            {
                float a = Range(0f, (float)Math.PI * 2f);
                var v = new Vector2((float)Math.Cos(a), (float)Math.Sin(a));
                return v * (float)Math.Pow(Range(0f, 1f), 0.5f);
            }
        }
        public static Vector3 onUnitSphere
        {
            get
            {
                float z = Range(-1f, 1f), a = Range(0f, (float)Math.PI * 2f);
                float r = (float)Math.Sqrt(1f - z * z);
                return new Vector3(r * (float)Math.Cos(a), r * (float)Math.Sin(a), z);
            }
        }
        public static Vector3 insideUnitSphere => onUnitSphere * (float)Math.Pow(Range(0f, 1f), 1f / 3f);
        public static Quaternion rotation => Quaternion.Euler(Range(0f, 360f), Range(0f, 360f), Range(0f, 360f));
    }

    /// <summary>Console-backed Debug. Generator code logs through here; hosts may redirect via LogHandler.</summary>
    public static class Debug
    {
        public static Action<string, string> LogHandler = (level, msg) => Console.WriteLine(level == "info" ? msg : $"[{level}] {msg}");
        public static void Log(object m) => LogHandler("info", m?.ToString());
        public static void Log(object m, Object ctx) => Log(m);
        public static void LogWarning(object m) => LogHandler("warn", m?.ToString());
        public static void LogWarning(object m, Object ctx) => LogWarning(m);
        public static void LogError(object m) => LogHandler("error", m?.ToString());
        public static void LogError(object m, Object ctx) => LogError(m);
        public static void LogException(Exception e) => LogHandler("error", e.ToString());
        public static void LogFormat(string f, params object[] a) => Log(string.Format(f, a));
        public static void LogWarningFormat(string f, params object[] a) => LogWarning(string.Format(f, a));
        public static void LogErrorFormat(string f, params object[] a) => LogError(string.Format(f, a));
        [Conditional("UNITY_ASSERTIONS")] public static void Assert(bool c) { }
        [Conditional("UNITY_ASSERTIONS")] public static void Assert(bool c, object m) { }
        public static void DrawLine(Vector3 a, Vector3 b, Color c = default, float d = 0f) { }
        public static void DrawRay(Vector3 a, Vector3 b, Color c = default, float d = 0f) { }
    }

    public static class Time
    {
        static readonly Stopwatch sw = Stopwatch.StartNew();
        public static float realtimeSinceStartup => (float)sw.Elapsed.TotalSeconds;
        public static double realtimeSinceStartupAsDouble => sw.Elapsed.TotalSeconds;
        public static float time => realtimeSinceStartup;
        public static float deltaTime => 0.02f;
        public static int frameCount => 0;
    }

    public static class Application
    {
        public static bool isPlaying => true;
        public static bool isEditor => false;
        public static string loadedLevelName => "proceduralmap";
    }

    public static class SystemInfo { public static string deviceUniqueIdentifier => "worldgen"; public static int processorCount => Environment.ProcessorCount; }

    [Serializable]
    public struct Keyframe
    {
        public float time, value, inTangent, outTangent, inWeight, outWeight;
        public int weightedMode;
        public Keyframe(float time, float value) { this.time = time; this.value = value; inTangent = outTangent = 0f; inWeight = outWeight = 1f / 3f; weightedMode = 0; }
        public Keyframe(float time, float value, float inTangent, float outTangent) : this(time, value) { this.inTangent = inTangent; this.outTangent = outTangent; }
    }

    public enum WrapMode { Once = 1, Loop = 2, PingPong = 4, Default = 0, ClampForever = 8, Clamp = 1 }

    /// <summary>AnimationCurve.Evaluate: Unity's cubic Hermite between keys (non-weighted), clamp/loop/pingpong outside.</summary>
    [Serializable]
    public class AnimationCurve
    {
        public Keyframe[] keys = Array.Empty<Keyframe>();
        // serialized m_PreInfinity/m_PostInfinity: 0 = PingPong, 1 = Repeat(Loop), 2 = Clamp
        public int preInfinity = 2, postInfinity = 2;
        public AnimationCurve() { }
        public AnimationCurve(params Keyframe[] keys) { this.keys = keys ?? Array.Empty<Keyframe>(); }
        public int length => keys.Length;
        public Keyframe this[int i] => keys[i];

        public float Evaluate(float t)
        {
            int n = keys.Length;
            if (n == 0) return 0f;
            if (n == 1) return keys[0].value;
            float t0 = keys[0].time, t1 = keys[n - 1].time;
            if (t < t0) t = Wrap(t, t0, t1, preInfinity);
            else if (t > t1) t = Wrap(t, t0, t1, postInfinity);
            if (t <= t0) return keys[0].value;
            if (t >= t1) return keys[n - 1].value;
            int i = 0;
            while (i < n - 2 && t >= keys[i + 1].time) i++;
            Keyframe l = keys[i], r = keys[i + 1];
            float dx = r.time - l.time;
            float u = dx != 0f ? (t - l.time) / dx : 0f;
            if (float.IsInfinity(l.outTangent) || float.IsInfinity(r.inTangent)) return l.value;
            float m0 = l.outTangent * dx, m1 = r.inTangent * dx;
            float u2 = u * u, u3 = u2 * u;
            float a = 2f * u3 - 3f * u2 + 1f, b = u3 - 2f * u2 + u, c = u3 - u2, d = -2f * u3 + 3f * u2;
            return a * l.value + b * m0 + c * m1 + d * r.value;
        }

        static float Wrap(float t, float t0, float t1, int mode)
        {
            float len = t1 - t0;
            if (len <= 0f) return t0;
            switch (mode)
            {
                case 1: return t0 + Mathf.Repeat(t - t0, len);
                case 0: return t0 + Mathf.PingPong(t - t0, len);
                default: return Mathf.Clamp(t, t0, t1);
            }
        }
    }

    public struct LayerMask
    {
        public int value;
        public static implicit operator int(LayerMask m) => m.value;
        public static implicit operator LayerMask(int v) => new LayerMask { value = v };
        public static int GetMask(params string[] names) => 0;
        public static int NameToLayer(string name) => 0;
    }

    /// <summary>Physics queries are not simulated (no scene colliders); they report no hit.</summary>
    public static class Physics
    {
        public static bool Raycast(Vector3 origin, Vector3 dir, out RaycastHit hit, float maxDistance = float.PositiveInfinity, int layerMask = -1) { hit = default; return false; }
        public static bool Raycast(Ray ray, out RaycastHit hit, float maxDistance = float.PositiveInfinity, int layerMask = -1) { hit = default; return false; }
        public static bool Raycast(Vector3 origin, Vector3 dir, float maxDistance = float.PositiveInfinity, int layerMask = -1) => false;
        public static bool CheckSphere(Vector3 p, float r, int layerMask = -1) => false;
        public static bool CheckBox(Vector3 c, Vector3 he, Quaternion q = default, int layerMask = -1) => false;
        public static bool CheckCapsule(Vector3 a, Vector3 b, float r, int layerMask = -1) => false;
        public static Collider[] OverlapSphere(Vector3 p, float r, int layerMask = -1) => Array.Empty<Collider>();
    }

    public static class Gizmos
    {
        public static Color color { get; set; }
        public static Matrix4x4 matrix { get; set; }
        public static void DrawLine(Vector3 a, Vector3 b) { }
        public static void DrawWireSphere(Vector3 c, float r) { }
        public static void DrawSphere(Vector3 c, float r) { }
        public static void DrawWireCube(Vector3 c, Vector3 s) { }
        public static void DrawCube(Vector3 c, Vector3 s) { }
    }

    // ---- inspector / serialization attributes (no behaviour) -------------------------------------------------
    [AttributeUsage(AttributeTargets.Field)] public sealed class SerializeField : Attribute { }
    [AttributeUsage(AttributeTargets.Field)] public sealed class HideInInspector : Attribute { }
    [AttributeUsage(AttributeTargets.Field, AllowMultiple = true)] public sealed class HeaderAttribute : Attribute { public HeaderAttribute(string h) { } }
    [AttributeUsage(AttributeTargets.Field, AllowMultiple = true)] public sealed class SpaceAttribute : Attribute { public SpaceAttribute() { } public SpaceAttribute(float h) { } }
    [AttributeUsage(AttributeTargets.Field)] public sealed class TooltipAttribute : Attribute { public TooltipAttribute(string t) { } }
    [AttributeUsage(AttributeTargets.Field)] public sealed class RangeAttribute : Attribute { public RangeAttribute(float a, float b) { } }
    [AttributeUsage(AttributeTargets.Field)] public sealed class MinAttribute : Attribute { public MinAttribute(float a) { } }
    [AttributeUsage(AttributeTargets.Field)] public sealed class TextAreaAttribute : Attribute { public TextAreaAttribute() { } public TextAreaAttribute(int a, int b) { } }
    [AttributeUsage(AttributeTargets.Field)] public sealed class MultilineAttribute : Attribute { public MultilineAttribute() { } }
    [AttributeUsage(AttributeTargets.Class)] public sealed class ExecuteInEditMode : Attribute { }
    [AttributeUsage(AttributeTargets.Class)] public sealed class DisallowMultipleComponent : Attribute { }
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)] public sealed class RequireComponent : Attribute { public RequireComponent(Type t) { } }
    [AttributeUsage(AttributeTargets.Field)] public sealed class FormerlySerializedAsAttribute : Attribute { public FormerlySerializedAsAttribute(string s) { } }
}

namespace UnityEngine.Serialization
{
    [AttributeUsage(AttributeTargets.Field, AllowMultiple = true)] public sealed class FormerlySerializedAsAttribute : Attribute { public FormerlySerializedAsAttribute(string s) { } }
}

// Rust's own inspector attributes
[AttributeUsage(AttributeTargets.Field)] public sealed class InspectorFlagsAttribute : Attribute { }
[AttributeUsage(AttributeTargets.Field)] public sealed class ReadOnlyAttribute : Attribute { }
[AttributeUsage(AttributeTargets.Class)] public sealed class ResetStaticFields : Attribute { }
