using System;
using System.Collections.Generic;
using TerrainTopologyMapJobs;
using Unity.Collections;
using UnityEngine;

// Port of the GenerateErosionJobs namespace (Burst jobs used by GenerateErosion / GenerateErosionSplat).
// Unity.Mathematics is not shimmed, so float2/float4 maps are stored interleaved in float[] (stride 2 / 4) and the
// math.* helpers are reproduced with Unity.Mathematics' exact definitions (min/max NaN handling, csum order,
// normalize = rsqrt(dot) * x, smoothstep). Every job keeps its Execute(index) semantics; GenerateErosion fuses
// per-cell jobs into a few passes where the data flow allows it (see GenerateErosion.GridErosion).
namespace GenerateErosionJobs
{
	internal static class ErosionMath
	{
		// Unity.Mathematics.math.min / max (float)
		public static float min(float x, float y) => float.IsNaN(y) || x < y ? x : y;
		public static float max(float x, float y) => float.IsNaN(y) || x > y ? x : y;
		public static float saturate(float x) => min(max(x, 0f), 1f);
		public static int clamp(int x, int a, int b) => Math.Max(a, Math.Min(b, x));
		public static float clamp(float x, float a, float b) => max(a, min(b, x));
		public static float smoothstep(float xMin, float xMax, float x)
		{
			float t = saturate((x - xMin) / (xMax - xMin));
			return t * t * (3f - 2f * t);
		}
	}

	/// <summary>PrepareMapJob: short heights → world-space float heights; collects ocean indices.</summary>
	internal struct PrepareMapJob
	{
		public short[] HeightMapAsShort;
		public float[] HeightMapAsFloat;
		public bool[] OceanMask;   // stands in for the NativeList of ocean indices (order is irrelevant)
		public float TerrainPositionY;
		public float TerrainSizeY;
		public float OceanLevel;

		public void Execute(int i)
		{
			float num = (HeightMapAsFloat[i] = TerrainPositionY + BitUtility.Short2Float(HeightMapAsShort[i]) * TerrainSizeY);
			OceanMask[i] = num <= OceanLevel;
		}
	}

	internal struct CalcMinHeightMapJob
	{
		public float[] TerrainHeightMap;
		public int HeightMapRes;
		public float[] MinTerrainHeightMap;
		public NativeArray<int>.ReadOnly TopologyMap;
		public int TopologyMapRes;
		public float OceanHeight;
		public float TerrainOneOverSizeX;

		public void Execute(int index)
		{
			float num = TerrainHeightMap[index];
			if (!(num < OceanHeight))
			{
				int num2 = index % HeightMapRes;
				int num3 = index / HeightMapRes;
				float normX = ((float)num2 - 0.5f) / (float)HeightMapRes;
				float normZ = ((float)num3 - 0.5f) / (float)HeightMapRes;
				bool flag = (TerrainTopologyMapJobUtil.GetTopologyRadius(TopologyMap, TopologyMapRes, TerrainOneOverSizeX, 0f, normX, normZ) & 0x14080) != 0;
				float x = 8f;
				float num4 = 8f;
				while (num4 > 0f && !flag && (TerrainTopologyMapJobUtil.GetTopologyRadius(TopologyMap, TopologyMapRes, TerrainOneOverSizeX, num4, normX, normZ) & 0x3C198) != 0)
				{
					x = num4;
					num4 -= 0.25f;
				}
				float num5 = (flag ? 0f : ((x - 0f) / (8f - 0f)));   // math.unlerp(0, 8, x)
				num = ErosionMath.max(OceanHeight, num - 1f * num5);
			}
			MinTerrainHeightMap[index] = num;
		}
	}

	internal struct RefillOceanJob
	{
		public float[] HeightMap;
		public float[] WaterMap;
		public float OceanLevel;

		public void Execute(int index2)
		{
			float num = HeightMap[index2];
			WaterMap[index2] = OceanLevel - num;
		}
	}

	internal struct WaterIncrementationJob
	{
		public float[] WaterMap;
		public float WaterFillRate;
		public float DT;

		public void Execute(int index)
		{
			WaterMap[index] += WaterFillRate * DT;
		}
	}

	/// <summary>CalculateOutputFluxJob (FluxMap: float4 per cell, interleaved x,y,z,w = left,right,up,down).</summary>
	internal struct CalculateOutputFluxJob
	{
		public float[] TerrainHeightMapFloatVal;
		public float[] WaterMap;
		public float[] FluxMap;
		public int Res;
		public float DT;
		public float GridCellSquareSize;
		public float PipeLength;
		public float PipeArea;

		public void Execute(int index) => Execute(index, index % Res, index / Res);

		public void Execute(int index, int num, int num2)
		{
			int f = index * 4;
			if (num == 0 || num2 == 0 || num == Res - 1 || num2 == Res - 1)
			{
				FluxMap[f] = 0f; FluxMap[f + 1] = 0f; FluxMap[f + 2] = 0f; FluxMap[f + 3] = 0f;
				return;
			}
			float[] H = TerrainHeightMapFloatVal, W = WaterMap;
			float num3 = H[index];
			float num4 = W[index];
			float num5 = num3 + num4;
			int l = index - 1, r = index + 1, u = index + Res, d = index - Res;
			float nx = H[l] + W[l];
			float ny = H[r] + W[r];
			float nz = H[u] + W[u];
			float nw = H[d] + W[d];
			float t = DT * PipeArea;
			float fx = ErosionMath.max(0f, FluxMap[f] + t * (10f * (num5 - nx) / PipeLength));
			float fy = ErosionMath.max(0f, FluxMap[f + 1] + t * (10f * (num5 - ny) / PipeLength));
			float fz = ErosionMath.max(0f, FluxMap[f + 2] + t * (10f * (num5 - nz) / PipeLength));
			float fw = ErosionMath.max(0f, FluxMap[f + 3] + t * (10f * (num5 - nw) / PipeLength));
			float num6 = ErosionMath.min(1f, num4 * GridCellSquareSize / (((fx + fy) + (fz + fw)) * DT));
			FluxMap[f] = fx * num6;
			FluxMap[f + 1] = fy * num6;
			FluxMap[f + 2] = fz * num6;
			FluxMap[f + 3] = fw * num6;
		}
	}

	internal struct AdjustWaterHeightByFluxJob
	{
		public float[] WaterMap;
		public float[] VelocityMap;   // float2 interleaved
		public float[] FluxMap;
		public int Res;
		public float DT;
		public float InvGridCellSquareSize;

		public void Execute(int index) => Execute(index, index % Res, index / Res);

		public void Execute(int index, int num, int num2)
		{
			int v = index * 2;
			if (num == 0 || num2 == 0 || num == Res - 1 || num2 == Res - 1)
			{
				VelocityMap[v] = 0f;
				VelocityMap[v + 1] = 0f;
				return;
			}
			float[] F = FluxMap;
			int f = index * 4;
			float xx = F[f], xy = F[f + 1], xz = F[f + 2], xw = F[f + 3];
			float num3 = (xx + xy) + (xz + xw);
			float y = F[(index - 1) * 4 + 1];
			float x2 = F[(index + 1) * 4];
			float w = F[(index + Res) * 4 + 3];
			float z = F[(index - Res) * 4 + 2];
			float num4 = y + x2 + w + z;
			float num5 = DT * (num4 - num3);
			WaterMap[index] += num5 * InvGridCellSquareSize;
			float vx = (y - xx + xy - x2) * 0.5f;
			float vy = (w - xz + xw - z) * 0.5f;
			VelocityMap[v] += vx * DT;
			VelocityMap[v + 1] += vy * DT;
		}
	}

	/// <summary>TileCalculateAngleMap: per-tile loop; <see cref="AngleAt"/> is the per-cell body (used by the fused pass).</summary>
	internal struct TileCalculateAngleMap
	{
		public float[] AngleMap;
		public float[] TerrainHeightMapSrcFloat;
		public float NormY;
		public int Res;
		public int NumXTiles;
		public int TileSizeX;
		public int TileSizeZ;

		public void Execute(int index)
		{
			int num = index % NumXTiles;
			int num2 = index / NumXTiles;
			int num3 = Math.Max(num * TileSizeX, 1);
			int num4 = Math.Max(num2 * TileSizeZ, 1);
			int num5 = Math.Min(num3 + TileSizeX, Res - 1);
			int num6 = Math.Min(num4 + TileSizeZ, Res - 1);
			for (int i = num4; i < num6; i++)
				for (int j = num3; j < num5; j++)
					AngleMap[i * Res + j] = AngleAt(TerrainHeightMapSrcFloat, Res, NormY, i, j);
		}

		// note the game's index pattern: x-gradient sampled on row i-1, z-gradient on column j-1 (kept as is)
		public static float AngleAt(float[] h, int res, float normY, int i, int j)
		{
			int r0 = (i - 1) * res;
			int r2 = (i + 1) * res;
			float dx = (h[r0 + j + 1] - h[r0 + j - 1]) * -0.5f;
			float dz = (h[r2 + j - 1] - h[r0 + j - 1]) * -0.5f;
			// float6 = math.normalize(float3(dx, NormY, dz)) = rsqrt(dot) * v
			float inv = 1f / MathF.Sqrt(dx * dx + normY * normY + dz * dz);
			float nx = inv * dx, ny = inv * normY, nz = inv * dz;
			float num7 = nx * nx + ny * ny + nz * nz;
			// dot(up, normalize(float6))
			float inv2 = 1f / MathF.Sqrt(num7);
			float upDot = inv2 * ny;
			return MathF.Acos(ErosionMath.clamp(upDot / num7, -1f, 1f));
		}
	}

	internal struct ErosionAndDepositionJob
	{
		public float[] SedimentMap;
		public float[] MinTerrainHeightMap;
		public float[] TerrainHeightMapSrcFloat;
		public float[] TerrainHeightMapDstFloat;
		public float[] WaterMap;
		public float[] VelocityMap;
		public float[] AngleMap;
		public float DT;

		public void Execute(int index)
		{
			float x = ErosionMath.max(0.01047198f, AngleMap[index]);
			float vx = VelocityMap[index * 2], vy = VelocityMap[index * 2 + 1];
			float num = 0.0015f * MathF.Sin(x) * MathF.Sqrt(vx * vx + vy * vy);
			ref float reference = ref WaterMap[index];
			float num2 = 1f - ErosionMath.smoothstep(0f, 10f, reference);
			ref float reference2 = ref SedimentMap[index];
			float num3 = DT * 0.15f * (num - reference2) * num2;
			float x3 = ((num > reference2) ? 1f : (-1f)) * num3;
			x3 = ErosionMath.max(x3, 0f);
			float num4 = TerrainHeightMapSrcFloat[index];
			float x4 = num4 - x3;
			x4 = ErosionMath.max(x4, MinTerrainHeightMap[index]);
			x3 = x4 - (num4 - x3);
			TerrainHeightMapDstFloat[index] = x4;
			reference2 += x3;
			reference += x3;
		}

		/// <summary>Execute with sin(max(0.01047198, angle)) from the caller (cached while the angle's inputs are unchanged); true = height changed.</summary>
		public bool ExecuteSin(int index, float sinX)
		{
			float vx = VelocityMap[index * 2], vy = VelocityMap[index * 2 + 1];
			float num = 0.0015f * sinX * MathF.Sqrt(vx * vx + vy * vy);
			ref float reference = ref WaterMap[index];
			float num2 = 1f - ErosionMath.smoothstep(0f, 10f, reference);
			ref float reference2 = ref SedimentMap[index];
			float num3 = DT * 0.15f * (num - reference2) * num2;
			float x3 = ((num > reference2) ? 1f : (-1f)) * num3;
			x3 = ErosionMath.max(x3, 0f);
			float num4 = TerrainHeightMapSrcFloat[index];
			float x4 = num4 - x3;
			x4 = ErosionMath.max(x4, MinTerrainHeightMap[index]);
			x3 = x4 - (num4 - x3);
			TerrainHeightMapDstFloat[index] = x4;
			reference2 += x3;
			reference += x3;
			return BitConverter.SingleToInt32Bits(x4) != BitConverter.SingleToInt32Bits(num4);
		}
	}

	internal struct TransportSedimentJob
	{
		public float[] SedimentMap;
		public float[] SedimentReadOnlyMap;
		public float[] VelocityMap;
		public int Res;
		public float DT;

		public void Execute(int index) => Execute(index, index % Res, index / Res);

		public void Execute(int index, int num, int num2)
		{
			float vx = VelocityMap[index * 2], vy = VelocityMap[index * 2 + 1];
			int valueToClamp = (int)((float)num - DT * vx);
			int valueToClamp2 = (int)((float)num2 - DT * vy);
			valueToClamp = ErosionMath.clamp(valueToClamp, 0, Res - 1);
			valueToClamp2 = ErosionMath.clamp(valueToClamp2, 0, Res - 1);
			SedimentMap[index] = SedimentReadOnlyMap[valueToClamp2 * Res + valueToClamp];
		}
	}

	internal struct EvaporationJob
	{
		public float[] WaterMap;
		public float DT;
		public float EvaporationRate;

		public void Execute(int index)
		{
			WaterMap[index] *= 1f - EvaporationRate * DT;
		}
	}

	internal struct CopyBackFloatHeightToShortHeightJob
	{
		public float[] HeightMapAsFloat;
		public short[] HeightMapAsShort;
		public float TerrainOneOverSizeY;
		public float TerrainPositionY;

		public void Execute(int index)
		{
			HeightMapAsShort[index] = BitUtility.Float2Short(TerrainOneOverSizeY * (HeightMapAsFloat[index] - TerrainPositionY));
		}
	}

	internal struct PopulateDeltaHeightJob
	{
		public float[] HeightMapOriginal;
		public float[] HeightMap;
		public float[] DeltaHeightMap;

		public void Execute(int index)
		{
			DeltaHeightMap[index] = HeightMapOriginal[index] - HeightMap[index];
		}
	}

	/// <summary>PaintSplatJob (IJobFor scheduled single-threaded in the game: must run in index order).</summary>
	internal struct PaintSplatJob
	{
		public float[] HeightMapDelta;
		public int HeightMapRes;
		public float[] AngleMapDeg;
		public NativeArray<int>.ReadOnly TopologyMap;
		public int TopologyMapRes;
		public byte[] SplatMap;
		public int SplatMapRes;
		public int SplatNum;
		public int[] SplatType2Index;   // NativeHashMap<int,int> type → index, as a direct lookup table (type ≤ 128)
		public float TerrainOneOverSizeX;

		public void Execute(int index)
		{
			int num = index % HeightMapRes;
			int num2 = index / HeightMapRes;
			float num3 = ((float)num - 0.5f) / (float)HeightMapRes;
			float num4 = ((float)num2 - 0.5f) / (float)HeightMapRes;
			if ((TerrainTopologyMapJobUtil.GetTopologyRadius(TopologyMap, TopologyMapRes, TerrainOneOverSizeX, 0f, num3, num4) & 0xB4990) != 0 || (TerrainTopologyMapJobUtil.GetTopologyRadius(TopologyMap, TopologyMapRes, TerrainOneOverSizeX, 8f, num3, num4) & 2) != 0 || AngleMapDeg[num2 * HeightMapRes + num] < 3f)
			{
				return;
			}
			float num5 = ConcavityFactor(HeightMapDelta, HeightMapRes, num, num2, out var grad);
			if (!(num5 < 3.5762787E-07f))
			{
				int x = Index(num3, SplatMapRes);
				int z = Index(num4, SplatMapRes);
				float splat = GetSplat(SplatMap, SplatMapRes, SplatNum, SplatType2Index, num3, num4, 2);
				float splat2 = GetSplat(SplatMap, SplatMapRes, SplatNum, SplatType2Index, num3, num4, 4);
				if (splat > 0.25f || splat2 > 0.25f)
				{
					num5 = ErosionMath.saturate(num5 * 3f);
					grad = MathF.Pow(grad, 2f);
					AddSplat(SplatMap, SplatMapRes, SplatNum, SplatType2Index, x, z, 64, MathF.Pow(num5, 0.8f) * grad);
					AddSplat(SplatMap, SplatMapRes, SplatNum, SplatType2Index, x, z, 128, MathF.Pow(num5, 1.5f) * grad);
				}
				else
				{
					num5 = ErosionMath.saturate(num5 * 3f);
					AddSplat(SplatMap, SplatMapRes, SplatNum, SplatType2Index, x, z, 1, MathF.Pow(num5, 4f) * MathF.Pow(grad, 1.5f));
					grad = MathF.Pow(grad, 2f);
					AddSplat(SplatMap, SplatMapRes, SplatNum, SplatType2Index, x, z, 64, MathF.Pow(num5, 0.8f) * grad);
					AddSplat(SplatMap, SplatMapRes, SplatNum, SplatType2Index, x, z, 128, MathF.Pow(num5, 1.4f) * grad);
				}
			}
			static int Index(float normalized, int res)
			{
				int num6 = (int)(normalized * (float)res);
				if (num6 >= 0)
				{
					if (num6 <= res - 1)
					{
						return num6;
					}
					return res - 1;
				}
				return 0;
			}
		}

		private static void AddSplat(byte[] src, int res, int splatNum, int[] type2Index, int x, int z, int id, float d)
		{
			float splat = GetSplat(src, res, splatNum, type2Index, x, z, id);
			float num = ErosionMath.saturate(splat + d);
			int num2 = type2Index[id];
			if (splat >= 1f)
			{
				return;
			}
			float num3 = (1f - num) / (1f - splat);
			for (int i = 0; i < splatNum; i++)
			{
				if (i == num2)
				{
					src[(i * res + z) * res + x] = BitUtility.Float2Byte(num);
				}
				else
				{
					src[(i * res + z) * res + x] = BitUtility.Float2Byte(num3 * BitUtility.Byte2Float(src[(i * res + z) * res + x]));
				}
			}
		}

		private static float GetSplat(byte[] src, int res, int splatNum, int[] type2Index, float xn, float zn, int mask)
		{
			int num = res - 1;
			float num2 = xn * (float)num;
			float num3 = zn * (float)num;
			int num4 = Mathf.Clamp((int)num2, 0, num);
			int num5 = Mathf.Clamp((int)num3, 0, num);
			int x = Mathf.Min(num4 + 1, num);
			int z = Mathf.Min(num5 + 1, num);
			float a = Mathf.Lerp(GetSplat(src, res, splatNum, type2Index, num4, num5, mask), GetSplat(src, res, splatNum, type2Index, x, num5, mask), num2 - (float)num4);
			float b = Mathf.Lerp(GetSplat(src, res, splatNum, type2Index, num4, z, mask), GetSplat(src, res, splatNum, type2Index, x, z, mask), num2 - (float)num4);
			return Mathf.Lerp(a, b, num3 - (float)num5);
		}

		private static float GetSplat(byte[] src, int res, int splatNum, int[] type2Index, int x, int z, int mask)
		{
			if (Mathf.IsPowerOfTwo(mask))
			{
				return BitUtility.Byte2Float(src[(type2Index[mask] * res + z) * res + x]);
			}
			int num = 0;
			for (int i = 0; i < splatNum; i++)
			{
				if ((TerrainSplat.IndexToType(i) & mask) != 0)
				{
					num += src[(i * res + z) * res + x];
				}
			}
			return Mathf.Clamp01(BitUtility.Byte2Float(num));
		}

		private static float ConcavityFactor(float[] data, int res, int x, int z, out float grad)
		{
			int num = x - 1;
			int num2 = x + 1;
			int num3 = z - 1;
			int num4 = z + 1;
			float num5 = data[z * res + x];
			float num6 = data[z * res + num];
			float num7 = data[z * res + num2];
			float num8 = data[num4 * res + x];
			float num9 = data[num3 * res + x];
			float num10 = num6 + num7 + num8 + num9;
			float num11 = data[num3 * res + num] + data[num3 * res + num2] + data[num4 * res + num] + data[num4 * res + num2];
			float num12 = num7 - num6;
			float num13 = num8 - num9;
			grad = MathF.Sqrt(num12 * num12 + num13 * num13);
			return ErosionMath.max(num10 / 4f + num11 / 4f - num5, 0f);
		}

		/// <summary>TerrainSplat.GetType2IndexDic as a lookup table indexed by splat type id.</summary>
		public static int[] BuildType2Index()
		{
			var table = new int[256];
			for (int i = 0; i < table.Length; i++) table[i] = -1;
			foreach (KeyValuePair<int, int> kv in TerrainSplat.GetType2IndexDic()) table[kv.Key] = kv.Value;
			return table;
		}
	}
}
