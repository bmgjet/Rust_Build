using System;
using Unity.Collections;
using UnityEngine;

// Terrain data maps, ported from Assembly-CSharp (TerrainHeightMap, TerrainSplatMap, TerrainBiomeMap,
// TerrainTopologyMap, TerrainAlphaMap, TerrainWaterMap, TerrainPlacementMap). Logic is verbatim; removed:
// GPU textures, Burst jobs, deep-sea (never active during generation). Arrays live in TerrainMap<T>.src/dst.
// Layout (= the .map blob byte layout via ToByteArray): row-major [z * res + x], channel planes for splat/biome
// [(channel * res + z) * res + x].

public abstract class TerrainExtension : MonoBehaviour
{
    [NonSerialized] public bool isInitialized;
    internal TerrainData terrainData;
    internal TerrainConfig config;

    public void Init(TerrainData terrainData, TerrainConfig config)
    {
        this.terrainData = terrainData;
        this.config = config;
    }
    public virtual void Setup() { }
    public virtual void PostSetup() { }
}

/// <summary>Stand-in for the TerrainConfig asset: only the splat count is used by generation.</summary>
public class TerrainConfig
{
    public SplatType[] Splats = new SplatType[8];
    public class SplatType { }
}

public class TerrainHeightMap : TerrainMap<short>
{
    public float normY;

    public override void Setup()
    {
        res = terrainData.heightmapResolution;
        InitArrays(res * res);
        normY = TerrainMeta.Size.x / TerrainMeta.Size.y / (float)res;
    }

    public void ApplyToTerrain() { }   // rendering only

    public float GetHeight(Vector3 worldPos)
    {
        float normX = TerrainMeta.NormalizeX(worldPos.x);
        float normZ = TerrainMeta.NormalizeZ(worldPos.z);
        float r = GetHeight(normX, normZ);
        if (RustWorldGen.WgTrace.D != null) RustWorldGen.WgTrace.Deep("H " + RustWorldGen.WgTrace.X(worldPos) + " " + RustWorldGen.WgTrace.X(r));
        return r;
    }
    public float GetHeight(float normX, float normZ) => TerrainMeta.Position.y + GetHeight01(normX, normZ) * TerrainMeta.Size.y;
    public float GetHeight(Vector2 uv) => TerrainMeta.Position.y + GetHeight01(uv.x, uv.y) * TerrainMeta.Size.y;
    public float GetHeight(int x, int z) => TerrainMeta.Position.y + GetHeight01(x, z) * TerrainMeta.Size.y;

    public float GetHeight01(float normX, float normZ)
    {
        short[] data = src.Array;
        int num = res - 1;
        float num2 = normX * (float)num;
        float num3 = normZ * (float)num;
        int num4 = (int)num2;
        int num5 = (int)num3;
        float num6 = Mathf.Clamp01(num2 - (float)num4);
        float num7 = Mathf.Clamp01(num3 - (float)num5);
        num4 = ((num4 >= 0) ? num4 : 0);
        num5 = ((num5 >= 0) ? num5 : 0);
        num4 = ((num4 <= num) ? num4 : num);
        num5 = ((num5 <= num) ? num5 : num);
        int num8 = ((num2 < (float)num) ? 1 : 0);
        int num9 = ((num3 < (float)num) ? res : 0);
        int num10 = num5 * res + num4;
        int index = num10 + num8;
        int num11 = num10 + num9;
        int index2 = num11 + num8;
        float height = BitUtility.Short2Float(data[num10]);
        float height2 = BitUtility.Short2Float(data[index]);
        float height3 = BitUtility.Short2Float(data[num11]);
        float height4 = BitUtility.Short2Float(data[index2]);
        float num12 = (height2 - height) * num6 + height;
        return ((height4 - height3) * num6 + height3 - num12) * num7 + num12;
    }
    public float GetHeight01(int x, int z) => BitUtility.Short2Float(src[z * res + x]);
    private float GetSrcHeight01(int x, int z) => BitUtility.Short2Float(src[z * res + x]);
    private float GetDstHeight01(int x, int z) => BitUtility.Short2Float(dst[z * res + x]);

    public Vector3 GetNormal(Vector3 worldPos)
    {
        Vector3 r = GetNormal(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z));
        if (RustWorldGen.WgTrace.D != null) RustWorldGen.WgTrace.Deep("N " + RustWorldGen.WgTrace.X(worldPos) + " " + RustWorldGen.WgTrace.X(r));
        return r;
    }
    public Vector3 GetNormal(float normX, float normZ)
    {
        int num = res - 1;
        float num2 = normX * (float)num;
        float num3 = normZ * (float)num;
        int num4 = Mathf.Clamp((int)num2, 0, num);
        int num5 = Mathf.Clamp((int)num3, 0, num);
        int x = Mathf.Min(num4 + 1, num);
        int z = Mathf.Min(num5 + 1, num);
        Vector3 normal = GetNormal(num4, num5);
        Vector3 normal2 = GetNormal(x, num5);
        Vector3 normal3 = GetNormal(num4, z);
        Vector3 normal4 = GetNormal(x, z);
        float t = num2 - (float)num4;
        float t2 = num3 - (float)num5;
        Vector3 a = Vector3.Slerp(normal, normal2, t);
        Vector3 b = Vector3.Slerp(normal3, normal4, t);
        return Vector3.Slerp(a, b, t2).normalized;
    }
    public Vector3 GetNormal(int x, int z)
    {
        int max = res - 1;
        int x2 = Mathf.Clamp(x - 1, 0, max);
        int z2 = Mathf.Clamp(z - 1, 0, max);
        int x3 = Mathf.Clamp(x + 1, 0, max);
        int z3 = Mathf.Clamp(z + 1, 0, max);
        float height = GetHeight01(x2, z2);
        float height2 = GetHeight01(x3, z2);
        float height3 = GetHeight01(x2, z3);
        float num = (height2 - height) * 0.5f;
        float num2 = (height3 - height) * 0.5f;
        return new Vector3(0f - num, normY, 0f - num2).normalized;
    }

    public float GetSlope(Vector3 worldPos) => Vector3.Angle(Vector3.up, GetNormal(worldPos));
    public float GetSlope(float normX, float normZ) => Vector3.Angle(Vector3.up, GetNormal(normX, normZ));
    public float GetSlope(int x, int z) => Vector3.Angle(Vector3.up, GetNormal(x, z));
    public float GetSlope01(Vector3 worldPos) => GetSlope(worldPos) * (1f / 90f);
    public float GetSlope01(float normX, float normZ) => GetSlope(normX, normZ) * (1f / 90f);
    public float GetSlope01(int x, int z) => GetSlope(x, z) * (1f / 90f);

    public void SetHeight(Vector3 worldPos, float height) => SetHeight(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), height);
    public void SetHeight(float normX, float normZ, float height) => SetHeight(Index(normX), Index(normZ), height);
    public void SetHeight(int x, int z, float height) { dst[z * res + x] = BitUtility.Float2Short(height); }
    public void SetHeight(Vector3 worldPos, float height, float opacity) => SetHeight(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), height, opacity);
    public void SetHeight(float normX, float normZ, float height, float opacity) => SetHeight(Index(normX), Index(normZ), height, opacity);
    public void SetHeight(int x, int z, float height, float opacity)
    {
        float height2 = Mathf.SmoothStep(GetSrcHeight01(x, z), height, opacity);
        SetHeight(x, z, height2);
    }
    public void AddHeight(Vector3 worldPos, float delta) => AddHeight(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), delta);
    public void AddHeight(float normX, float normZ, float delta) => AddHeight(Index(normX), Index(normZ), delta);
    public void AddHeight(int x, int z, float delta)
    {
        float height = Mathf.Clamp01(GetDstHeight01(x, z) + delta);
        SetHeight(x, z, height);
    }
    public float GetAddHeight(int x, int z, float delta)
    {
        float num = Mathf.Clamp01(GetDstHeight01(x, z) + delta);
        SetHeight(x, z, num);
        return num;
    }
    public void LowerHeight(Vector3 worldPos, float height, float opacity) => LowerHeight(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), height, opacity);
    public void LowerHeight(float normX, float normZ, float height, float opacity) => LowerHeight(Index(normX), Index(normZ), height, opacity);
    public void LowerHeight(int x, int z, float height, float opacity)
    {
        float height2 = Mathf.Min(GetDstHeight01(x, z), Mathf.SmoothStep(GetSrcHeight01(x, z), height, opacity));
        SetHeight(x, z, height2);
    }
    public void RaiseHeight(Vector3 worldPos, float height, float opacity) => RaiseHeight(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), height, opacity);
    public void RaiseHeight(float normX, float normZ, float height, float opacity) => RaiseHeight(Index(normX), Index(normZ), height, opacity);
    public void RaiseHeight(int x, int z, float height, float opacity)
    {
        float height2 = Mathf.Max(GetDstHeight01(x, z), Mathf.SmoothStep(GetSrcHeight01(x, z), height, opacity));
        SetHeight(x, z, height2);
    }

    // radius variants: worldPos.y is the target height
    public void SetHeight(Vector3 worldPos, float opacity, float radius, float fade = 0f) =>
        SetHeight(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), TerrainMeta.NormalizeY(worldPos.y), opacity, radius, fade);
    public void SetHeight(float normX, float normZ, float height, float opacity, float radius, float fade = 0f) =>
        ApplyFilter(normX, normZ, radius, fade, (x, z, lerp) => { if (lerp > 0f) SetHeight(x, z, height, lerp * opacity); });
    public void LowerHeight(Vector3 worldPos, float opacity, float radius, float fade = 0f) =>
        LowerHeight(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), TerrainMeta.NormalizeY(worldPos.y), opacity, radius, fade);
    public void LowerHeight(float normX, float normZ, float height, float opacity, float radius, float fade = 0f) =>
        ApplyFilter(normX, normZ, radius, fade, (x, z, lerp) => { if (lerp > 0f) LowerHeight(x, z, height, lerp * opacity); });
    public void RaiseHeight(Vector3 worldPos, float opacity, float radius, float fade = 0f) =>
        RaiseHeight(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), TerrainMeta.NormalizeY(worldPos.y), opacity, radius, fade);
    public void RaiseHeight(float normX, float normZ, float height, float opacity, float radius, float fade = 0f) =>
        ApplyFilter(normX, normZ, radius, fade, (x, z, lerp) => { if (lerp > 0f) RaiseHeight(x, z, height, lerp * opacity); });
    public void AddHeight(Vector3 worldPos, float delta, float radius, float fade = 0f) =>
        AddHeight(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), delta, radius, fade);
    public void AddHeight(float normX, float normZ, float delta, float radius, float fade = 0f) =>
        ApplyFilter(normX, normZ, radius, fade, (x, z, lerp) => { if (lerp > 0f) AddHeight(x, z, lerp * delta); });

    /// <summary>Physics-based collider sampling is not simulated (always false; see AddToHeightMap).</summary>
    public bool TrySampleColliderHeight01(int layerMask, Vector3 terrainPos, Vector3 terrainSize, float normX, float normZ, out float height01, Collider filterCollider = null)
    {
        height01 = 1f;
        return false;
    }
}

public class TerrainSplatMap : TerrainMap<byte>
{
    internal int num;

    public override void Setup()
    {
        res = terrainData.alphamapResolution;
        num = config.Splats.Length;
        InitArrays(num * res * res);
    }

    public float GetSplatMax(Vector3 worldPos, int mask = -1) => GetSplatMax(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask);
    public float GetSplatMax(float normX, float normZ, int mask = -1) => GetSplatMax(Index(normX), Index(normZ), mask);
    public float GetSplatMax(int x, int z, int mask = -1)
    {
        byte b = 0;
        for (int i = 0; i < num; i++)
        {
            if ((TerrainSplat.IndexToType(i) & mask) != 0)
            {
                byte b2 = src[(i * res + z) * res + x];
                if (b2 >= b) b = b2;
            }
        }
        return BitUtility.Byte2Float(b);
    }
    public int GetSplatMaxIndex(Vector3 worldPos, int mask = -1) => GetSplatMaxIndex(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask);
    public int GetSplatMaxIndex(float normX, float normZ, int mask = -1) => GetSplatMaxIndex(Index(normX), Index(normZ), mask);
    public int GetSplatMaxIndex(int x, int z, int mask = -1)
    {
        byte b = 0;
        int result = 0;
        for (int i = 0; i < num; i++)
        {
            if ((TerrainSplat.IndexToType(i) & mask) != 0)
            {
                byte b2 = src[(i * res + z) * res + x];
                if (b2 >= b) { b = b2; result = i; }
            }
        }
        return result;
    }
    public int GetSplatMaxType(Vector3 worldPos, int mask = -1) => TerrainSplat.IndexToType(GetSplatMaxIndex(worldPos, mask));
    public int GetSplatMaxType(float normX, float normZ, int mask = -1) => TerrainSplat.IndexToType(GetSplatMaxIndex(normX, normZ, mask));
    public int GetSplatMaxType(int x, int z, int mask = -1) => TerrainSplat.IndexToType(GetSplatMaxIndex(x, z, mask));

    public float GetSplat(Vector3 worldPos, int mask) => GetSplat(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask);
    public float GetSplat(float normX, float normZ, int mask)
    {
        int num = res - 1;
        float num2 = normX * (float)num;
        float num3 = normZ * (float)num;
        int num4 = Mathf.Clamp((int)num2, 0, num);
        int num5 = Mathf.Clamp((int)num3, 0, num);
        int x = Mathf.Min(num4 + 1, num);
        int z = Mathf.Min(num5 + 1, num);
        float a = Mathf.Lerp(GetSplat(num4, num5, mask), GetSplat(x, num5, mask), num2 - (float)num4);
        float b = Mathf.Lerp(GetSplat(num4, z, mask), GetSplat(x, z, mask), num2 - (float)num4);
        return Mathf.Lerp(a, b, num3 - (float)num5);
    }
    public float GetSplat(int x, int z, int mask)
    {
        if (Mathf.IsPowerOfTwo(mask))
            return BitUtility.Byte2Float(src[(TerrainSplat.TypeToIndex(mask) * res + z) * res + x]);
        int sum = 0;
        for (int i = 0; i < num; i++)
            if ((TerrainSplat.IndexToType(i) & mask) != 0) sum += src[(i * res + z) * res + x];
        return Mathf.Clamp01(BitUtility.Byte2Float(sum));
    }

    public void SetSplat(Vector3 worldPos, int id) => SetSplat(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), id);
    public void SetSplat(float normX, float normZ, int id) => SetSplat(Index(normX), Index(normZ), id);
    public void SetSplat(int x, int z, int id)
    {
        int idx = TerrainSplat.TypeToIndex(id);
        for (int i = 0; i < num; i++) dst[(i * res + z) * res + x] = (byte)(i == idx ? 255 : 0);
    }
    public void SetSplat(Vector3 worldPos, int id, float v) => SetSplat(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), id, v);
    public void SetSplat(float normX, float normZ, int id, float v) => SetSplat(Index(normX), Index(normZ), id, v);
    public void SetSplat(int x, int z, int id, float v) => SetSplat(x, z, id, GetSplat(x, z, id), v);

    public void SetSplatRaw(int x, int z, Vector4 v1, Vector4 v2, float opacity)
    {
        if (opacity == 0f) return;
        float sum = Mathf.Clamp01(v1.x + v1.y + v1.z + v1.w + v2.x + v2.y + v2.z + v2.w);
        if (sum == 0f) return;
        float keep = 1f - opacity * sum;
        float[] v = { v1.x, v1.y, v1.z, v1.w, v2.x, v2.y, v2.z, v2.w };
        if (keep == 0f && opacity == 1f)
        {
            for (int i = 0; i < 8; i++) dst[(i * res + z) * res + x] = BitUtility.Float2Byte(v[i]);
        }
        else
        {
            for (int i = 0; i < 8; i++)
                dst[(i * res + z) * res + x] = BitUtility.Float2Byte(BitUtility.Byte2Float(src[(i * res + z) * res + x]) * keep + v[i] * opacity);
        }
    }

    public void AddSplat(Vector3 worldPos, int id, float d) => AddSplat(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), id, d);
    public void AddSplat(float normX, float normZ, int id, float d) => AddSplat(Index(normX), Index(normZ), id, d);
    public void AddSplat(int x, int z, int id, float d)
    {
        float splat = GetSplat(x, z, id);
        SetSplat(x, z, id, splat, Mathf.Clamp01(splat + d));
    }

    public void SetSplat(Vector3 worldPos, int id, float opacity, float radius, float fade = 0f) =>
        SetSplat(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), id, opacity, radius, fade);
    public void SetSplat(float normX, float normZ, int id, float opacity, float radius, float fade = 0f)
    {
        int idx = TerrainSplat.TypeToIndex(id);
        ApplyFilter(normX, normZ, radius, fade, (x, z, lerp) =>
        {
            if (lerp > 0f)
            {
                float old = BitUtility.Byte2Float(dst[(idx * res + z) * res + x]);
                float nv = Mathf.Lerp(old, 1f, lerp * opacity);
                SetSplat(x, z, id, old, nv);
            }
        });
    }
    public void AddSplat(Vector3 worldPos, int id, float delta, float radius, float fade = 0f) =>
        AddSplat(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), id, delta, radius, fade);
    public void AddSplat(float normX, float normZ, int id, float delta, float radius, float fade = 0f)
    {
        int idx = TerrainSplat.TypeToIndex(id);
        ApplyFilter(normX, normZ, radius, fade, (x, z, lerp) =>
        {
            if (lerp > 0f)
            {
                float old = BitUtility.Byte2Float(dst[(idx * res + z) * res + x]);
                float nv = Mathf.Clamp01(old + lerp * delta);
                SetSplat(x, z, id, old, nv);
            }
        });
    }
    public void RemoveSplat(Vector3 worldPos, int id, float opacity, float radius, float fade = 0f) =>
        RemoveSplat(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), id, opacity, radius, fade);
    public void RemoveSplat(float normX, float normZ, int id, float opacity, float radius, float fade = 0f)
    {
        int a_idx = TerrainSplat.TypeToIndex(id);
        int b_idx = 0;
        switch (TerrainMeta.BiomeMap.GetBiomeMaxType(normX, normZ))
        {
            case 1: b_idx = TerrainSplat.TypeToIndex(4); break;
            case 2: b_idx = TerrainSplat.TypeToIndex(16); break;
            case 4: b_idx = TerrainSplat.TypeToIndex(16); break;
            case 8: b_idx = TerrainSplat.TypeToIndex(2); break;
        }
        ApplyFilter(normX, normZ, radius, fade, (x, z, lerp) =>
        {
            if (lerp > 0f)
            {
                int index = (a_idx * res + z) * res + x;
                int index2 = (b_idx * res + z) * res + x;
                float a = BitUtility.Byte2Float(dst[index]);
                float b = BitUtility.Byte2Float(dst[index2]);
                float d = lerp * opacity * a;
                dst[index] = BitUtility.Float2Byte(Mathf.Clamp01(a - d));
                dst[index2] = BitUtility.Float2Byte(Mathf.Clamp01(b + d));
            }
        });
    }

    private void SetSplat(int x, int z, int id, float old_val, float new_val)
    {
        int idx = TerrainSplat.TypeToIndex(id);
        if (old_val >= 1f) return;
        float scale = (1f - new_val) / (1f - old_val);
        for (int i = 0; i < num; i++)
        {
            if (i == idx) dst[(i * res + z) * res + x] = BitUtility.Float2Byte(new_val);
            else dst[(i * res + z) * res + x] = BitUtility.Float2Byte(scale * BitUtility.Byte2Float(dst[(i * res + z) * res + x]));
        }
    }
}

public class TerrainBiomeMap : TerrainMap<byte>
{
    internal int num;

    public override void Setup()
    {
        res = terrainData.alphamapResolution;
        num = 5;
        InitArrays(num * res * res);
    }

    public float GetBiomeMax(Vector3 worldPos, int mask = -1) => GetBiomeMax(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask);
    public float GetBiomeMax(float normX, float normZ, int mask = -1) => GetBiomeMax(Index(normX), Index(normZ), mask);
    public float GetBiomeMax(int x, int z, int mask = -1)
    {
        byte b = 0;
        for (int i = 0; i < num; i++)
            if ((TerrainBiome.IndexToType(i) & mask) != 0) { byte b2 = src[(i * res + z) * res + x]; if (b2 >= b) b = b2; }
        return (int)b;   // sic: the game returns the raw byte here
    }
    public int GetBiomeMaxIndex(Vector3 worldPos, int mask = -1) => GetBiomeMaxIndex(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask);
    public int GetBiomeMaxIndex(float normX, float normZ, int mask = -1) => GetBiomeMaxIndex(Index(normX), Index(normZ), mask);
    public int GetBiomeMaxIndex(int x, int z, int mask = -1)
    {
        byte b = 0;
        int result = 0;
        for (int i = 0; i < num; i++)
            if ((TerrainBiome.IndexToType(i) & mask) != 0) { byte b2 = src[(i * res + z) * res + x]; if (b2 >= b) { b = b2; result = i; } }
        return result;
    }
    public int GetBiomeMaxType(Vector3 worldPos, int mask = -1) => TerrainBiome.IndexToType(GetBiomeMaxIndex(worldPos, mask));
    public int GetBiomeMaxType(float normX, float normZ, int mask = -1) => TerrainBiome.IndexToType(GetBiomeMaxIndex(normX, normZ, mask));
    public int GetBiomeMaxType(int x, int z, int mask = -1) => TerrainBiome.IndexToType(GetBiomeMaxIndex(x, z, mask));

    public float GetBiome(Vector3 worldPos, int mask) => GetBiome(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask);
    public float GetBiome(float normX, float normZ, int mask) => GetBiome(Index(normX), Index(normZ), mask);
    public float GetBiome(int x, int z, int mask)
    {
        if (Mathf.IsPowerOfTwo(mask))
        {
            if (mask == 32) return 0f;
            return BitUtility.Byte2Float(src[(TerrainBiome.TypeToIndex(mask) * res + z) * res + x]);
        }
        int sum = 0;
        for (int i = 0; i < num; i++)
            if ((TerrainBiome.IndexToType(i) & mask) != 0) sum += src[(i * res + z) * res + x];
        return Mathf.Clamp01(BitUtility.Byte2Float(sum));
    }

    public void SetBiome(Vector3 worldPos, int id) => SetBiome(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), id);
    public void SetBiome(float normX, float normZ, int id) => SetBiome(Index(normX), Index(normZ), id);
    public void SetBiome(int x, int z, int id)
    {
        int idx = TerrainBiome.TypeToIndex(id);
        for (int i = 0; i < num; i++) dst[(i * res + z) * res + x] = (byte)(i == idx ? 255 : 0);
    }
    public void SetBiome(Vector3 worldPos, int id, float v) => SetBiome(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), id, v);
    public void SetBiome(float normX, float normZ, int id, float v) => SetBiome(Index(normX), Index(normZ), id, v);
    public void SetBiome(int x, int z, int id, float v) => SetBiome(x, z, id, GetBiome(x, z, id), v);

    public void SetBiomeRaw(int x, int z, float biome0, float biome1, float biome2, float biome3, float biome4, float opacity)
    {
        if (opacity == 0f) return;
        float sum = Mathf.Clamp01(biome0 + biome1 + biome2 + biome3 + biome4);
        if (sum == 0f) return;
        float keep = 1f - opacity * sum;
        float[] v = { biome0, biome1, biome2, biome3, biome4 };
        if (keep == 0f && opacity == 1f)
        {
            for (int i = 0; i < 5; i++) dst[(i * res + z) * res + x] = BitUtility.Float2Byte(v[i]);
        }
        else
        {
            for (int i = 0; i < 5; i++)
                dst[(i * res + z) * res + x] = BitUtility.Float2Byte(BitUtility.Byte2Float(src[(i * res + z) * res + x]) * keep + v[i] * opacity);
        }
    }

    private void SetBiome(int x, int z, int id, float old_val, float new_val)
    {
        int idx = TerrainBiome.TypeToIndex(id);
        if (old_val >= 1f) return;
        float scale = (1f - new_val) / (1f - old_val);
        for (int i = 0; i < num; i++)
        {
            if (i == idx) dst[(i * res + z) * res + x] = BitUtility.Float2Byte(new_val);
            else dst[(i * res + z) * res + x] = BitUtility.Float2Byte(scale * BitUtility.Byte2Float(dst[(i * res + z) * res + x]));
        }
    }
}

public class TerrainTopologyMap : TerrainMap<int>
{
    public override void Setup()
    {
        res = terrainData.alphamapResolution;
        InitArrays(res * res);
    }

    public bool GetTopology(Vector3 worldPos, int mask) => GetTopology(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask);
    public bool GetTopology(float normX, float normZ, int mask) => GetTopology(Index(normX), Index(normZ), mask);
    public bool GetTopology(int x, int z, int mask) => (src[z * res + x] & mask) != 0;
    public int GetTopology(Vector3 worldPos)
    {
        int r = GetTopology(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z));
        if (RustWorldGen.WgTrace.D != null) RustWorldGen.WgTrace.Deep("T " + RustWorldGen.WgTrace.X(worldPos) + " " + r);
        return r;
    }
    public int GetTopology(float normX, float normZ) => GetTopology(Index(normX), Index(normZ));
    public int GetTopology(int x, int z) => src[z * res + x];
    public int GetTopologyFast(Vector2 uv)
    {
        int num = res - 1;
        int x = (int)(uv.x * (float)res), z = (int)(uv.y * (float)res);
        x = x >= 0 ? x : 0; z = z >= 0 ? z : 0;
        x = x <= num ? x : num; z = z <= num ? z : num;
        return src[z * res + x];
    }

    /// <summary>OR of all topology bits within a radius (metres), as GetTopologyRadiusJob.</summary>
    public int GetTopology(Vector3 worldPos, float radius)
    {
        int r = GetTopology(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), radius);
        if (RustWorldGen.WgTrace.D != null) RustWorldGen.WgTrace.Deep("TR " + RustWorldGen.WgTrace.X(worldPos) + " " + RustWorldGen.WgTrace.X(radius) + " " + r);
        return r;
    }
    public int GetTopology(float normX, float normZ, float radius)
    {
        float num = TerrainMeta.OneOverSize.x * radius;
        int x_mid = Index(normX), z_mid = Index(normZ);
        int x_min = Index(normX - num), x_max = Index(normX + num);
        int z_min = Index(normZ - num), z_max = Index(normZ + num);
        return TerrainTopologyMapJobs.TerrainTopologyMapJobUtil.GetTopologyRadius(src.AsReadOnly(), res, radius, x_min, x_mid, x_max, z_min, z_mid, z_max);
    }

    public void SetTopology(Vector3 worldPos, int mask) => SetTopology(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask);
    public void SetTopology(float normX, float normZ, int mask) => SetTopology(Index(normX), Index(normZ), mask);
    public void SetTopology(int x, int z, int mask) { dst[z * res + x] = mask; }
    public void AddTopology(Vector3 worldPos, int mask) => AddTopology(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask);
    public void AddTopology(float normX, float normZ, int mask) => AddTopology(Index(normX), Index(normZ), mask);
    public void AddTopology(int x, int z, int mask) { dst[z * res + x] |= mask; }
    public void RemoveTopology(Vector3 worldPos, int mask) => RemoveTopology(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask);
    public void RemoveTopology(float normX, float normZ, int mask) => RemoveTopology(Index(normX), Index(normZ), mask);
    public void RemoveTopology(int x, int z, int mask) { dst[z * res + x] &= ~mask; }

    public void SetTopology(Vector3 worldPos, int mask, float radius, float fade = 0f) =>
        SetTopology(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask, radius, fade);
    public void SetTopology(float normX, float normZ, int mask, float radius, float fade = 0f) =>
        ApplyFilter(normX, normZ, radius, fade, (x, z, lerp) => { if ((double)lerp > 0.5) dst[z * res + x] = mask; });
    public void AddTopology(Vector3 worldPos, int mask, float radius, float fade = 0f) =>
        AddTopology(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), mask, radius, fade);
    public void AddTopology(float normX, float normZ, int mask, float radius, float fade = 0f) =>
        ApplyFilter(normX, normZ, radius, fade, (x, z, lerp) => { if ((double)lerp > 0.5) dst[z * res + x] |= mask; });
    public void RemoveTopology(Vector3 worldPos, int mask, float radius, float fade = 0f) =>
        ApplyFilter(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), radius, fade, (x, z, lerp) => { if ((double)lerp > 0.5) dst[z * res + x] &= ~mask; });
}

public class TerrainAlphaMap : TerrainMap<byte>
{
    public override void Setup()
    {
        res = terrainData.alphamapResolution;
        InitArrays(res * res);
        for (int i = 0; i < res; i++)
            for (int j = 0; j < res; j++)
                dst[i * res + j] = byte.MaxValue;
    }

    public float GetAlpha(Vector3 worldPos) => GetAlpha(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z));
    public float GetAlpha(float normX, float normZ)
    {
        int num = res - 1;
        float num2 = normX * (float)num;
        float num3 = normZ * (float)num;
        int num4 = Mathf.Clamp((int)num2, 0, num);
        int num5 = Mathf.Clamp((int)num3, 0, num);
        int x = Mathf.Min(num4 + 1, num);
        int z = Mathf.Min(num5 + 1, num);
        float a = Mathf.Lerp(GetAlpha(num4, num5), GetAlpha(x, num5), num2 - (float)num4);
        float b = Mathf.Lerp(GetAlpha(num4, z), GetAlpha(x, z), num2 - (float)num4);
        return Mathf.Lerp(a, b, num3 - (float)num5);
    }
    public float GetAlpha(int x, int z) => BitUtility.Byte2Float(src[z * res + x]);
    public void SetAlpha(Vector3 worldPos, float a) => SetAlpha(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), a);
    public void SetAlpha(float normX, float normZ, float a) => SetAlpha(Index(normX), Index(normZ), a);
    public void SetAlpha(int x, int z, float a) { dst[z * res + x] = BitUtility.Float2Byte(a); }
    public void SetAlpha(int x, int z, float a, float opacity) => SetAlpha(x, z, Mathf.Lerp(GetAlpha(x, z), a, opacity));
    public void SetAlpha(Vector3 worldPos, float a, float opacity, float radius, float fade = 0f) =>
        SetAlpha(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), a, opacity, radius, fade);
    public void SetAlpha(float normX, float normZ, float a, float opacity, float radius, float fade = 0f) =>
        ApplyFilter(normX, normZ, radius, fade, (x, z, lerp) => { lerp *= opacity; if (lerp > 0f) SetAlpha(x, z, a, lerp); });
}

public class TerrainWaterMap : TerrainMap<short>
{
    private float normY;

    public override void Setup()
    {
        res = terrainData.heightmapResolution;
        InitArrays(res * res);
        normY = TerrainMeta.Size.x / TerrainMeta.Size.y / (float)res;
    }

    public float GetHeight(Vector3 worldPos) => TerrainMeta.Position.y + GetHeight01(worldPos) * TerrainMeta.Size.y;
    public float GetHeight(float normX, float normZ) => TerrainMeta.Position.y + GetHeight01(normX, normZ) * TerrainMeta.Size.y;
    public float GetHeight(int x, int z) => TerrainMeta.Position.y + GetHeight01(x, z) * TerrainMeta.Size.y;
    public float GetHeight01(Vector3 worldPos) => GetHeight01(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z));
    public float GetHeight01(float normX, float normZ)
    {
        int num = res - 1;
        float num2 = normX * (float)num;
        float num3 = normZ * (float)num;
        int num4 = Mathf.Clamp((int)num2, 0, num);
        int num5 = Mathf.Clamp((int)num3, 0, num);
        int x = Mathf.Min(num4 + 1, num);
        int z = Mathf.Min(num5 + 1, num);
        float a = Mathf.Lerp(GetHeight01(num4, num5), GetHeight01(x, num5), num2 - (float)num4);
        float b = Mathf.Lerp(GetHeight01(num4, z), GetHeight01(x, z), num2 - (float)num4);
        return Mathf.Lerp(a, b, num3 - (float)num5);
    }
    public float GetHeight01(int x, int z) => BitUtility.Short2Float(src[z * res + x]);

    public Vector3 GetNormal(Vector3 worldPos) => GetNormal(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z));
    public Vector3 GetNormal(float normX, float normZ)
    {
        int num = res - 1;
        float num2 = normX * (float)num;
        float num3 = normZ * (float)num;
        int num4 = Mathf.Clamp((int)num2, 0, num);
        int num5 = Mathf.Clamp((int)num3, 0, num);
        int x = Mathf.Min(num4 + 1, num);
        int z = Mathf.Min(num5 + 1, num);
        float num6 = GetHeight01(x, num5) - GetHeight01(num4, num5);
        return new Vector3(0f - num6, normY, 0f - (GetHeight01(num4, z) - GetHeight01(num4, num5))).normalized;
    }
    public Vector3 GetNormal(int x, int z)
    {
        int max = res - 1;
        int x2 = Mathf.Clamp(x - 1, 0, max), z2 = Mathf.Clamp(z - 1, 0, max);
        int x3 = Mathf.Clamp(x + 1, 0, max), z3 = Mathf.Clamp(z + 1, 0, max);
        float num = (GetHeight01(x3, z2) - GetHeight01(x2, z2)) * 0.5f;
        return new Vector3(0f - num, normY, 0f - (GetHeight01(x2, z3) - GetHeight01(x2, z2)) * 0.5f).normalized;
    }
    public float GetSlope(Vector3 worldPos) => Vector3.Angle(Vector3.up, GetNormal(worldPos));
    public float GetSlope(float normX, float normZ) => Vector3.Angle(Vector3.up, GetNormal(normX, normZ));
    public float GetSlope(int x, int z) => Vector3.Angle(Vector3.up, GetNormal(x, z));
    public float GetDepth(Vector3 worldPos) => GetHeight(worldPos) - TerrainMeta.HeightMap.GetHeight(worldPos);
    public float GetDepth(float normX, float normZ) => GetHeight(normX, normZ) - TerrainMeta.HeightMap.GetHeight(normX, normZ);
    public void SetHeight(Vector3 worldPos, float height) => SetHeight(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), height);
    public void SetHeight(float normX, float normZ, float height) => SetHeight(Index(normX), Index(normZ), height);
    public void SetHeight(int x, int z, float height) { dst[z * res + x] = BitUtility.Float2Short(height); }
}

public class TerrainPlacementMap : TerrainMap<bool>
{
    private bool isEnabled;
    public bool[] keep;   // procmon24: keep-out areas (RustWorldGen.KeepOut), survive Reset

    public override void Setup()
    {
        res = terrainData.alphamapResolution;
        InitArrays(res * res);
        Enable();
    }
    public override void PostSetup()
    {
        res = 0;
        src = default;
        dst = default;
        Disable();
    }
    public void Enable() { isEnabled = true; }
    public void Disable() { isEnabled = false; }
    public void Reset()
    {
        for (int i = 0; i < res; i++)
            for (int j = 0; j < res; j++)
                dst[i * res + j] = false;
    }
    public bool GetBlocked(Vector3 worldPos) => GetBlocked(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z));
    public bool GetBlocked(float normX, float normZ) => GetBlocked(Index(normX), Index(normZ));
    public bool GetBlocked(int x, int z)
    {
        if (!isEnabled || res <= 0) return false;
        return src[z * res + x] || (keep != null && keep[z * res + x]);
    }
    public void SetBlocked(Vector3 worldPos) => SetBlocked(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z));
    public void SetBlocked(float normX, float normZ) => SetBlocked(Index(normX), Index(normZ));
    public void SetBlocked(int x, int z) { dst[z * res + x] = true; }
    public bool GetBlocked(Vector3 worldPos, float radius) => GetBlocked(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), radius);
    public bool GetBlocked(float normX, float normZ, float radius)
    {
        float num = TerrainMeta.OneOverSize.x * radius;
        int num2 = Index(normX - num), num3 = Index(normX + num);
        int num4 = Index(normZ - num), num5 = Index(normZ + num);
        for (int i = num4; i <= num5; i++)
            for (int j = num2; j <= num3; j++)
                if (src[i * res + j] || (keep != null && keep[i * res + j])) return true;
        return false;
    }
    public void SetBlocked(Vector3 worldPos, float radius, float fade = 0f) =>
        SetBlocked(TerrainMeta.NormalizeX(worldPos.x), TerrainMeta.NormalizeZ(worldPos.z), radius, fade);
    public void SetBlocked(float normX, float normZ, float radius, float fade = 0f) =>
        ApplyFilter(normX, normZ, radius, fade, (x, z, lerp) => { if ((double)lerp > 0.5) dst[z * res + x] = true; });
}
