// Ported verbatim from Assembly-CSharp; WaterLevel.RaycastWaterColliders -> RoadsWaterLevel (river mesh colliders).
using System.Linq;
using UnityEngine;

public class GenerateRailTerrain : ProceduralComponent
{
	public const int SmoothenLoops = 8;

	public const int SmoothenIterations = 8;

	public const int SmoothenY = 64;

	public const int SmoothenXZ = 32;

	public const int TransitionSteps = 8;

	private float AdjustTerrainFade(float xn, float zn)
	{
		int topology = TerrainMeta.TopologyMap.GetTopology(xn, zn);
		if ((topology & 0x4000) != 0)
		{
			return 0f;
		}
		if ((topology & 0x8000) != 0)
		{
			return 0.5f;
		}
		return 1f;
	}

	private float SmoothenFilter(PathList path, int index)
	{
		float num = (path.Start ? Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0f, 8f, index)) : 1f);
		int topology = TerrainMeta.TopologyMap.GetTopology(path.Path.Points[index]);
		if ((topology & 0x4000) != 0)
		{
			return 0.1f * num;
		}
		if ((topology & 0x8000) != 0)
		{
			return 0.3f * num;
		}
		return num;
	}

	public override void Process(uint seed)
	{
		TerrainHeightMap heightMap = TerrainMeta.HeightMap;
		TerrainTopologyMap topologyMap = TerrainMeta.TopologyMap;
		var crossings = RustWorldGen.RailCross.Find(TerrainMeta.Path.Rails);	// rails crossing away from a junction: levelled to one height (RailCross.cs)
		for (int i = 0; i < 8; i++)
		{
			foreach (PathList rail in TerrainMeta.Path.Rails.AsEnumerable().Reverse())
			{
				PathInterpolator path = rail.Path;
				Vector3[] points = path.Points;
				for (int j = 0; j < points.Length; j++)
				{
					Vector3 vector = points[j];
					float num = heightMap.GetHeight(vector);
					if ((topologyMap.GetTopology(vector) & 0xC000) != 0)
					{
						num = Mathf.Max(num, RoadsWaterLevel.RaycastWaterColliders(vector) + 2f);
					}
					if (rail.Start)
					{
						vector.y = Mathf.SmoothStep(vector.y, num, SmoothenFilter(rail, j));
					}
					else
					{
						vector.y = num;
					}
					points[j] = vector;
				}
				path.Smoothen(8, Vector3.up, (int index) => SmoothenFilter(rail, index));
				path.RecalculateTangents();
			}
			RustWorldGen.RailGrade.Limit(TerrainMeta.Path.Rails);	// rail57 (RailGrade.cs): never steeper than rail.maxgrade (the ground follows: cuttings / embankments)
			RustWorldGen.RailCross.Level(crossings, TerrainMeta.Path.Rails);
			RustWorldGen.PathGuard.Build(TerrainMeta.Path.Rails.Concat(TerrainMeta.Path.Roads));	// gen63: no rail fade over a road (or another rail)
			foreach (PathList item in TerrainMeta.Path.Rails.AsEnumerable().Reverse())
			{
				heightMap.Push();
				float intensity = 1f;
				float fademin = 0.125f;
				float fademax = Mathf.InverseLerp(8f, 0f, i);
				item.AdjustTerrainHeight((float xn, float zn) => intensity, (float xn, float zn) => Mathf.Lerp(fademin, fademax, AdjustTerrainFade(xn, zn)));
				heightMap.Pop();
			}
		}
		RustWorldGen.PathGuard.Clear();
		foreach (PathList rail2 in TerrainMeta.Path.Rails)
		{
			PathInterpolator path2 = rail2.Path;
			Vector3[] points2 = path2.Points;
			for (int num2 = 0; num2 < points2.Length; num2++)
			{
				Vector3 vector2 = points2[num2];
				float height = heightMap.GetHeight(vector2);
				if (rail2.Start)
				{
					vector2.y = Mathf.SmoothStep(vector2.y, height, SmoothenFilter(rail2, num2));
				}
				else
				{
					vector2.y = height;
				}
				points2[num2] = vector2;
			}
			path2.RecalculateTangents();
		}
		RustWorldGen.RailGrade.Limit(TerrainMeta.Path.Rails);
		if (RustWorldGen.RailGrade.LastLog.Length > 0) Debug.Log("[railgrade] " + RustWorldGen.RailGrade.LastLog);
		RustWorldGen.RailCross.Level(crossings, TerrainMeta.Path.Rails);
		RustWorldGen.RailCross.LastLog = RustWorldGen.RailCross.Note(crossings);
		if (crossings.Count > 0)
		{
			Debug.Log("[railcross] " + RustWorldGen.RailCross.LastLog);
		}
	}
}
