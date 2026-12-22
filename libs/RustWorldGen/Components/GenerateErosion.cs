using System;
using System.Threading.Tasks;
using GenerateErosionJobs;
using Unity.Collections;
using UnityEngine;

/// <summary>
/// Port of GenerateErosion (GridErosion: 512 iterations of a pipe-model hydraulic erosion on the height map).
/// The game schedules ~10 Burst jobs per iteration; jobs whose outputs are only read at the same cell are fused here
/// into three passes per iteration (data flow identical, results identical to running the jobs in order), row-pipelined
/// in bands of rows (see the loop):
///   A: [Transport+Evaporation of the previous iteration] → RefillOcean → WaterIncrementation
///   B: CalculateOutputFlux
///   C: AdjustWaterHeightByFlux → angle (TileCalculateAngleMap body) → ErosionAndDeposition
/// The height/sediment "copy" jobs become buffer swaps (every cell is rewritten each iteration).
/// </summary>
public class GenerateErosion : ProceduralComponent
{
	public struct SplatPaintingData
	{
		public bool IsValid;

		public readonly NativeArray<float> HeightMapDelta;

		public readonly NativeArray<float> AngleMap;

		public SplatPaintingData(NativeArray<float> heightMapDelta, NativeArray<float> angleMap)
		{
			IsValid = true;
			HeightMapDelta = heightMapDelta;
			AngleMap = angleMap;
		}

		public void Dispose()
		{
			IsValid = false;
		}
	}

	public static SplatPaintingData splatPaintingData;

	private const int Iterations = 512;   // the game's value; proc26: Tune "erosion.iterations"

	private const float DT = 0.06f;

	public override void Process(uint seed)
	{
		GridErosion(seed);
	}

	private static void ForRows(int res, Action<int> row)
	{
		RustWorldGen.Par.Ranges(res, (a, b) => { for (int z = a; z < b; z++) row(z); });
	}

	private void GridErosion(uint seed)
	{
		TerrainHeightMap heightMap = TerrainMeta.HeightMap;
		heightMap.Push();
		short[] src = heightMap.src.Array;
		short[] dst = heightMap.dst.Array;
		int res = heightMap.res;
		int n = src.Length;
		float oceanLevel = WaterSystem.OceanLevel;

		float[] h = new float[n];            // nativeArray2 (current float heights)
		float[] hDst = new float[n];         // nativeArray3
		float[] original = new float[n];     // copyTarget2
		float[] minH = new float[n];
		float[] water = new float[n];
		float[] flux = new float[n * 4];
		float[] velocity = new float[n * 2];
		float[] sediment = new float[n];     // nativeArray
		float[] sedimentCopy = new float[n]; // copyTarget
		float[] angle = new float[n];
		bool[] ocean = new bool[n];
		float[] sinAngle = new float[n];     // sin(max(0.01047198, angle)): recomputed only where the angle's heights changed
		bool[] dirtyPrev = new bool[n], dirtyCur = new bool[n];
		Array.Fill(sinAngle, MathF.Sin(ErosionMath.max(0.01047198f, 0f)));   // edge cells keep angle 0

		float num = TerrainMeta.Size.x / (float)res * TerrainMeta.Size.z / (float)res;
		float invGridCellSquareSize = 1f / num;
		const float pipeLength = 1f;
		const float pipeArea = 1f;

		var prepare = new PrepareMapJob { HeightMapAsShort = src, HeightMapAsFloat = h, OceanMask = ocean, OceanLevel = oceanLevel, TerrainPositionY = TerrainMeta.Position.y, TerrainSizeY = TerrainMeta.Size.y };
		ForRows(res, z => { for (int i = z * res, e = i + res; i < e; i++) prepare.Execute(i); });
		var minJob = new CalcMinHeightMapJob
		{
			TerrainHeightMap = h, MinTerrainHeightMap = minH, HeightMapRes = res,
			TopologyMap = TerrainMeta.TopologyMap.src.AsReadOnly(), TopologyMapRes = TerrainMeta.TopologyMap.res,
			OceanHeight = oceanLevel, TerrainOneOverSizeX = TerrainMeta.OneOverSize.x,
		};
		ForRows(res, z => { for (int i = z * res, e = i + res; i < e; i++) minJob.Execute(i); });
		Array.Copy(h, original, n);
		Array.Copy(h, hDst, n);

		float normY = heightMap.normY;
		int bands = Math.Max(1, Math.Min(RustWorldGen.Par.Count * 2, res / 16));   // ≥ 4 rows each (distinct edge rows)
		for (int it = 0, iters = Tune.I("erosion.iterations"); it < iters; it++)
		{
			if ((it & 15) == 0) RustWorldGen.WorldGenContext.Config?.Cancel.ThrowIfCancellationRequested();
			bool first = it == 0;
			float[] hCur = h, sedCur = sediment, sedPrev = sedimentCopy;
			var transport = new TransportSedimentJob { SedimentMap = sedCur, SedimentReadOnlyMap = sedPrev, VelocityMap = velocity, Res = res, DT = DT };
			var evaporation = new EvaporationJob { WaterMap = water, DT = DT, EvaporationRate = Tune.F("erosion.evaporation") };
			var refill = new RefillOceanJob { HeightMap = hCur, WaterMap = water, OceanLevel = oceanLevel };
			var increment = new WaterIncrementationJob { WaterMap = water, WaterFillRate = Tune.F("erosion.rain"), DT = DT };
			var fluxJob = new CalculateOutputFluxJob { TerrainHeightMapFloatVal = hCur, WaterMap = water, FluxMap = flux, Res = res, DT = DT, GridCellSquareSize = num, PipeLength = pipeLength, PipeArea = pipeArea };
			var adjust = new AdjustWaterHeightByFluxJob { WaterMap = water, VelocityMap = velocity, FluxMap = flux, Res = res, DT = DT, InvGridCellSquareSize = invGridCellSquareSize };
			var erosion = new ErosionAndDepositionJob { SedimentMap = sedCur, MinTerrainHeightMap = minH, TerrainHeightMapSrcFloat = hCur, TerrainHeightMapDstFloat = hDst, WaterMap = water, VelocityMap = velocity, AngleMap = angle, DT = DT };
			bool[] dPrev = dirtyPrev, dCur = dirtyCur;
			void RowA(int z)   // pass A
			{
				for (int x = 0, i = z * res; x < res; x++, i++)
				{
					if (!first)
					{
						transport.Execute(i, x, z);
						evaporation.Execute(i);
					}
					if (ocean[i]) refill.Execute(i);
					increment.Execute(i);
				}
			}
			void RowB(int z)   // pass B
			{
				for (int x = 0, i = z * res; x < res; x++, i++) fluxJob.Execute(i, x, z);
			}
			void RowC(int z)   // pass C
			{
				bool interiorRow = z >= 1 && z < res - 1;
				int r0 = (z - 1) * res, r2 = (z + 1) * res;
				for (int x = 0, i = z * res; x < res; x++, i++)
				{
					adjust.Execute(i, x, z);
					// the angle (and its sine) changes only when one of the three heights it reads changed last iteration
					if (interiorRow && x >= 1 && x < res - 1 && (first || dPrev[r0 + x + 1] || dPrev[r0 + x - 1] || dPrev[r2 + x - 1]))
					{
						float a = angle[i] = TileCalculateAngleMap.AngleAt(hCur, res, normY, z, x);
						sinAngle[i] = MathF.Sin(ErosionMath.max(0.01047198f, a));
					}
					dCur[i] = erosion.ExecuteSin(i, sinAngle[i]);
				}
			}
			// The passes were memory-bound: they run row-pipelined inside bands of rows, A(r), B(r−1), C(r−2), so a row is
			// still in cache for the next pass. B reads water of rows z±1 (after A, before C), C reads flux of rows z±1, so
			// B and C of a band's edge rows wait for the neighbour bands; every cell sees the inputs of three full passes.
			int Lo(int k) => (int)((long)k * res / bands);
			RustWorldGen.Par.For(0, bands, k =>
			{
				int lo = Lo(k), hi = Lo(k + 1);
				for (int r = lo; r < hi; r++)
				{
					RowA(r);
					if (r - 1 >= lo + 1 && r - 1 < hi - 1) RowB(r - 1);
					if (r - 2 >= lo + 2 && r - 2 < hi - 2) RowC(r - 2);
				}
			});
			RustWorldGen.Par.For(0, bands, k => { int lo = Lo(k), hi = Lo(k + 1); RowB(lo); RowB(hi - 1); });
			RustWorldGen.Par.For(0, bands, k => { int lo = Lo(k), hi = Lo(k + 1); RowC(lo); RowC(lo + 1); RowC(hi - 2); RowC(hi - 1); });
			float[] hDstLocal = hDst;
			// CopyArrayJob(sediment → copyTarget) + CopyArrayJob(nativeArray3 → nativeArray2): swaps
			sedimentCopy = sedCur;
			sediment = sedPrev;
			h = hDstLocal;
			hDst = hCur;
			dirtyPrev = dCur;
			dirtyCur = dPrev;
		}
		// trailing Transport/Evaporation of the last iteration do not influence any output (heights/angles)

		var copyBack = new CopyBackFloatHeightToShortHeightJob { HeightMapAsFloat = h, HeightMapAsShort = dst, TerrainOneOverSizeY = TerrainMeta.OneOverSize.y, TerrainPositionY = TerrainMeta.Position.y };
		float[] delta = new float[n];
		var populate = new PopulateDeltaHeightJob { HeightMapOriginal = original, HeightMap = h, DeltaHeightMap = delta };
		ForRows(res, z => { for (int i = z * res, e = i + res; i < e; i++) { copyBack.Execute(i); populate.Execute(i); } });
		heightMap.Pop();
		// diagnostic (not in the game): how much the step lowered the terrain
		int changed = 0;
		float maxDelta = 0f;
		double sumDelta = 0.0;
		for (int i = 0; i < n; i++)
		{
			if (delta[i] > 0f) { changed++; sumDelta += delta[i]; if (delta[i] > maxDelta) maxDelta = delta[i]; }
		}
		Debug.Log($"[GenerateErosion] {Tune.I("erosion.iterations")} iterations on {res}x{res}: lowered {changed} cells ({100.0 * changed / n:0.0}%), max {maxDelta:0.000} m, mean {(changed > 0 ? sumDelta / changed : 0.0):0.000} m");
		splatPaintingData = new SplatPaintingData(NativeArray<float>.Wrap(delta), NativeArray<float>.Wrap(angle));
	}
}
