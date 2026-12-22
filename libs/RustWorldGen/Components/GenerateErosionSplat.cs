using System.Threading.Tasks;
using GenerateErosionJobs;
using UnityEngine;

/// <summary>
/// Port of GenerateErosionSplat: paints dirt/stones/gravel where GenerateErosion carved concave channels.
/// PaintSplatJob is an IJobFor scheduled (not ScheduleParallel) in the game, i.e. single-threaded in index order;
/// it is run the same way here because neighbouring height cells write the same splat texels.
/// </summary>
public class GenerateErosionSplat : ProceduralComponent
{
	public override void Process(uint seed)
	{
		if (!GenerateErosion.splatPaintingData.IsValid)
		{
			Debug.LogWarning("GenerateErosion.splatPaintingData is not populated, GenerateErosion likely missing from WorldSetup");
			return;
		}
		PaintSplat();
	}

	private void PaintSplat()
	{
		TerrainSplatMap splatMap = TerrainMeta.SplatMap;
		float[] heightMapDelta = GenerateErosion.splatPaintingData.HeightMapDelta.Array;
		float[] angleMap = GenerateErosion.splatPaintingData.AngleMap.Array;
		int res = TerrainMeta.HeightMap.res;
		Parallel.For(1, res - 1, delegate(int z)
		{
			for (int i = 1; i < res - 1; i++)
			{
				angleMap[z * res + i] = TerrainMeta.HeightMap.GetSlope(i, z);
			}
		});
		splatMap.Push();
		PaintSplatJob jobData = new PaintSplatJob
		{
			HeightMapDelta = heightMapDelta,
			HeightMapRes = res,
			AngleMapDeg = angleMap,
			TopologyMap = TerrainMeta.TopologyMap.src.AsReadOnly(),
			TopologyMapRes = TerrainMeta.TopologyMap.res,
			SplatMap = splatMap.dst.Array,
			SplatMapRes = splatMap.res,
			SplatNum = splatMap.num,
			SplatType2Index = PaintSplatJob.BuildType2Index(),
			TerrainOneOverSizeX = TerrainMeta.OneOverSize.x
		};
		for (int i = 0; i < heightMapDelta.Length; i++)
		{
			jobData.Execute(i);
		}
		GenerateErosion.splatPaintingData.Dispose();
		splatMap.Pop();
	}
}
