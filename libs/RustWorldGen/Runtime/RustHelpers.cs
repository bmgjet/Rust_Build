using System;
using System.Collections.Generic;
using UnityEngine;

// Small Facepunch / Rust helper types the ported code uses (from Facepunch.System, Facepunch.UnityEngine, etc.).

/// <summary>Facepunch.System BitUtility (decompiled): fixed-point conversions used by every terrain map.</summary>
public class BitUtility
{
    private const float float2byte = 255f;
    private const float byte2float = 0.003921569f;
    private const float float2short = 32766f;
    private const float short2float = 3.051944E-05f;
    private const float float2ushort = 65534f;
    private const float ushort2float = 1.5259255E-05f;

    // the game zeroes the low mantissa byte (Union32.b1 = 0) before scaling
    public static byte Float2Byte(float f)
    {
        int bits = BitConverter.SingleToInt32Bits(f) & ~0xFF;
        return (byte)(BitConverter.Int32BitsToSingle(bits) * 255f + 0.5f);
    }
    public static float Byte2Float(int b) => (float)b * 0.003921569f;
    public static short Float2Short(float f) => (short)(f * 32766f + 0.5f);
    public static float Short2Float(int b) => (float)b * 3.051944E-05f;
    public static ushort Float2UShort(float f) => (ushort)(f * 65534f + 0.5f);
    public static float UShort2Float(ushort s) => (float)(int)s * 1.5259255E-05f;

    public static Color32 EncodeFloat(float f) { var b = BitConverter.GetBytes(f); return new Color32(b[0], b[1], b[2], b[3]); }
    public static float DecodeFloat(Color32 c) => BitConverter.ToSingle(new[] { c.r, c.g, c.b, c.a }, 0);
    public static Color32 EncodeInt(int i) { var b = BitConverter.GetBytes(i); return new Color32(b[0], b[1], b[2], b[3]); }
    public static int DecodeInt(Color32 c) => c.r | (c.g << 8) | (c.b << 16) | (c.a << 24);
    public static Color32 EncodeShort(short i) => new Color32((byte)(i & 0xFF), 0, (byte)((i >> 8) & 0xFF), 1);
    public static short DecodeShort(Color32 c) => (short)(c.r | (c.b << 8));
    public static ushort DecodeUShort(Color32 c) => (ushort)(c.r | (c.b << 8));
    public static Color EncodeNormal(Vector3 n) { n = (n + Vector3.one) * 0.5f; return new Color(n.z, n.z, n.z, n.x); }
    public static Vector3 DecodeNormal(Color c)
    {
        float num = c.a * 2f - 1f, num2 = c.g * 2f - 1f;
        float y = Mathf.Sqrt(1f - Mathf.Clamp01(num * num + num2 * num2));
        return new Vector3(num, y, num2);
    }
    public static Color32 EncodeVector(Vector4 v) => new Color32(Float2Byte(v.x), Float2Byte(v.y), Float2Byte(v.z), Float2Byte(v.w));
    public static Vector4 DecodeVector(Color32 c) => new Vector4(Byte2Float(c.r), Byte2Float(c.g), Byte2Float(c.b), Byte2Float(c.a));
}

/// <summary>Facepunch Vector2i (integer 2D vector with component-wise operators).</summary>
[Serializable]
public struct Vector2i : IEquatable<Vector2i>
{
    public int x, y;
    public Vector2i(int x, int y) { this.x = x; this.y = y; }
    public static Vector2i zero => new Vector2i(0, 0);
    public static Vector2i one => new Vector2i(1, 1);
    public static Vector2i operator +(Vector2i a, Vector2i b) => new Vector2i(a.x + b.x, a.y + b.y);
    public static Vector2i operator -(Vector2i a, Vector2i b) => new Vector2i(a.x - b.x, a.y - b.y);
    public static Vector2i operator *(Vector2i a, int i) => new Vector2i(a.x * i, a.y * i);
    public static Vector2i operator /(Vector2i a, int i) => new Vector2i(a.x / i, a.y / i);
    public static Vector2i operator -(Vector2i a) => new Vector2i(-a.x, -a.y);
    public static bool operator ==(Vector2i a, Vector2i b) => a.x == b.x && a.y == b.y;
    public static bool operator !=(Vector2i a, Vector2i b) => !(a == b);
    public static implicit operator Vector2(Vector2i v) => new Vector2(v.x, v.y);
    public bool Equals(Vector2i o) => x == o.x && y == o.y;
    public override bool Equals(object o) => o is Vector2i v && Equals(v);
    public override int GetHashCode() => x.GetHashCode() ^ (y.GetHashCode() << 2);
    public override string ToString() => $"({x}, {y})";
}

namespace Facepunch
{
    /// <summary>Facepunch.Pool: plain allocation (pooling is a perf detail).</summary>
    public static class Pool
    {
        public static T Get<T>() where T : class, new() => new T();
        public static List<T> GetList<T>() => new List<T>();
        public static void Free<T>(ref T obj) where T : class { obj = null; }
        public static void FreeUnmanaged<T>(ref List<T> list) { list = null; }
        public static void FreeUnmanaged<T>(ref T obj) where T : class { obj = null; }
        public static void FreeList<T>(ref List<T> list) { list = null; }
        public static void FreeUnsafe<T>(ref T obj) where T : class { obj = null; }
    }

    public interface IPooled { void EnterPool(); void LeavePool(); }
}

/// <summary>TimeWarning profiling scopes: no-op.</summary>
public struct TimeWarning : IDisposable
{
    public static TimeWarning New(string name, int maxMilliseconds = 0) => default;
    public static TimeWarning New(string name, long maxMilliseconds) => default;
    public void Dispose() { }
}

/// <summary>Facepunch ParallelEx.Call. Runs as a single "thread" so map writes stay deterministic.</summary>
public static class ParallelEx
{
    // the game runs the bands on all cores (TerrainMap.ForEachParallel: monument / mountain stamps, each cell written by one band)
    public static void Call(Action<int, int> action) { int n = RustWorldGen.Par.On ? RustWorldGen.Par.Count : 1; if (n == 1) action(0, 1); else RustWorldGen.Par.For(0, n, t => action(t, n)); }
    public static void For(int fromInclusive, int toExclusive, Action<int> body) { for (int i = fromInclusive; i < toExclusive; i++) body(i); }
}

/// <summary>Simplified WaterSystem: static ocean at y = 0, no waves.</summary>
public static class WaterSystem
{
    public static float OceanLevel { get; set; } = 0f;
    public static object Instance => null;
}

/// <summary>WaterLevel.GetWaterInfo without waves/volumes (ported logic for the generator's needs).</summary>
public static class WaterLevel
{
    public struct WaterInfo { public bool isValid; public float currentDepth, overallDepth, surfaceLevel, terrainHeight; }

    public static float GetWaterLevel(Vector3 pos, bool waves = false)
    {
        float normX = TerrainMeta.NormalizeX(pos.x);
        float normZ = TerrainMeta.NormalizeZ(pos.z);
        float num = TerrainMeta.WaterMap ? TerrainMeta.WaterMap.GetHeight(pos) : TerrainMeta.Position.y;
        float num2 = WaterSystem.OceanLevel;
        if (num < num2 && (!TerrainMeta.TopologyMap || TerrainMeta.TopologyMap.GetTopology(normX, normZ, 384)))
            return Mathf.Max(num, WaterSystem.OceanLevel);
        return num;
    }

    public static WaterInfo GetWaterInfo(Vector3 pos, bool waves, bool volumes)
    {
        WaterInfo result = default;
        float num = GetWaterLevel(pos, waves);
        float num2 = TerrainMeta.HeightMap ? TerrainMeta.HeightMap.GetHeight(pos) : 0f;
        result.isValid = true;
        if (pos.y > num) result.isValid = false;
        else if (pos.y < num2 - 1f) result.isValid = false;
        result.currentDepth = Mathf.Max(0f, num - pos.y);
        result.overallDepth = Mathf.Max(0f, num - num2);
        result.surfaceLevel = num;
        result.terrainHeight = num2;
        return result;
    }
    public static float GetWaterSurface(Vector3 pos, bool waves, bool volumes) => GetWaterInfo(pos, waves, volumes).surfaceLevel;
    public static float GetWaterOrTerrainSurface(Vector3 pos, bool waves, bool volumes)
    {
        WaterInfo w = GetWaterInfo(pos, waves, volumes);
        return Mathf.Max(w.surfaceLevel, w.terrainHeight);
    }
    public static float GetWaterDepth(Vector3 pos, bool waves, bool volumes) => GetWaterInfo(pos, waves, volumes).currentDepth;
    public static float GetOverallWaterDepth(Vector3 pos, bool waves, bool volumes) => GetWaterInfo(pos, waves, volumes).overallDepth;
    public static bool Test(Vector3 pos, bool waves, bool volumes) => GetWaterInfo(pos, waves, volumes).isValid;
}

/// <summary>SingletonComponent&lt;T&gt;.Instance as used by the ported code (WorldSetup.ProceduralObjects).</summary>
public class SingletonComponent<T> : MonoBehaviour where T : class
{
    public static T Instance { get; set; }
}

/// <summary>Facepunch GenericsUtil (Swap only).</summary>
public static class GenericsUtil
{
    public static void Swap<T>(ref T a, ref T b) { T v = a; a = b; b = v; }
}

/// <summary>Facepunch MaxQueue: sliding-window maximum (monotonic deque), used by ImageProcessing dilate.</summary>
public class MaxQueue
{
    private readonly LinkedList<int> data = new LinkedList<int>();
    private readonly LinkedList<int> max = new LinkedList<int>();
    public int Max => max.First.Value;
    public MaxQueue(int capacity = 8) { }
    public void Push(int value)
    {
        data.AddLast(value);
        while (max.Count > 0 && max.Last.Value < value) max.RemoveLast();
        max.AddLast(value);
    }
    public int Pop()
    {
        if (max.First.Value == data.First.Value) max.RemoveFirst();
        int v = data.First.Value;
        data.RemoveFirst();
        return v;
    }
}

/// <summary>Facepunch Union32 (explicit layout float/int/bytes view).</summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
public struct Union32
{
    [System.Runtime.InteropServices.FieldOffset(0)] public int i;
    [System.Runtime.InteropServices.FieldOffset(0)] public uint u;
    [System.Runtime.InteropServices.FieldOffset(0)] public float f;
    [System.Runtime.InteropServices.FieldOffset(0)] public byte b1;
    [System.Runtime.InteropServices.FieldOffset(1)] public byte b2;
    [System.Runtime.InteropServices.FieldOffset(2)] public byte b3;
    [System.Runtime.InteropServices.FieldOffset(3)] public byte b4;
}

/// <summary>Deep sea is a runtime area outside the generated map: never active during generation.</summary>
public static class DeepSeaManager
{
    public static float SeaFloorDepth => -50f;
    public static bool IsInsideDeepSea(Vector3 pos) => false;
    public static Bounds DeepSeaBounds => default;
    public static float NormalizeX(float x) => 0f;
    public static float NormalizeZ(float z) => 0f;
}

/// <summary>Editor gizmo helpers: no-op.</summary>
public static class GizmosUtil
{
    public static void DrawWireCircleY(Vector3 pos, float radius) { }
    public static void DrawCircleY(Vector3 pos, float radius) { }
    public static void DrawWirePath(Vector3 a, Vector3 b, float thickness) { }
    public static void DrawSemiCircle(float radius) { }
}
