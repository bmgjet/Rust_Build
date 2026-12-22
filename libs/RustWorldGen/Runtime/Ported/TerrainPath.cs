using System;
using System.Collections.Generic;
using RustWorldGen;
using UnityEngine;

public class TerrainPath : TerrainExtension
{
	public List<PathList> Roads = new List<PathList>();

	public List<PathList> MainRoads = new List<PathList>();

	public List<PathList> SideRoads = new List<PathList>();

	public List<PathList> TrailRoads = new List<PathList>();

	public List<PathList> Rails = new List<PathList>();

	public List<PathList> Rivers = new List<PathList>();

	public List<PathList> Powerlines = new List<PathList>();

	public List<LandmarkInfo> Landmarks = new List<LandmarkInfo>();

	public List<MonumentInfo> Monuments = new List<MonumentInfo>();

	public List<RiverInfo> RiverObjs = new List<RiverInfo>();

	public List<LakeInfo> LakeObjs = new List<LakeInfo>();

	public List<DungeonGridInfo> DungeonGridEntrances = new List<DungeonGridInfo>();

	public List<DungeonGridCell> DungeonGridCells = new List<DungeonGridCell>();

	public List<DungeonBaseInfo> DungeonBaseEntrances = new List<DungeonBaseInfo>();

	public List<DungeonBaseLink> DungeonBaseLinks = new List<DungeonBaseLink>();

	public List<Vector3> OceanPatrolClose = new List<Vector3>();

	public List<Vector3> OceanPatrolFar = new List<Vector3>();

	private Dictionary<string, List<PowerlineNode>> wires = new Dictionary<string, List<PowerlineNode>>();

	public override void PostSetup()
	{
		foreach (PathList road in Roads)
		{
			road.ProcgenStartNode = null;
			road.ProcgenEndNode = null;
		}
		foreach (PathList rail in Rails)
		{
			rail.ProcgenStartNode = null;
			rail.ProcgenEndNode = null;
		}
		foreach (PathList river in Rivers)
		{
			river.ProcgenStartNode = null;
			river.ProcgenEndNode = null;
		}
		foreach (PathList powerline in Powerlines)
		{
			powerline.ProcgenStartNode = null;
			powerline.ProcgenEndNode = null;
		}
	}

	public void Clear()
	{
		Roads.Clear();
		Rails.Clear();
		Rivers.Clear();
		Powerlines.Clear();
	}

	public T FindClosest<T>(List<T> list, Vector3 pos) where T : MonoBehaviour
	{
		T result = null;
		float num = float.MaxValue;
		foreach (T item in list)
		{
			if (!(item == null))
			{
				float num2 = Vector3Ex.Distance2D(item.transform.position, pos);
				if (!(num2 >= num))
				{
					result = item;
					num = num2;
				}
			}
		}
		return result;
	}

	public static int[,] CreatePowerlineCostmap(ref uint seed)
	{
		float radius = 5f;
		int num = (int)((float)World.Size / 7.5f);
		TerrainPlacementMap placementMap = TerrainMeta.PlacementMap;
		TerrainHeightMap heightMap = TerrainMeta.HeightMap;
		TerrainTopologyMap topologyMap = TerrainMeta.TopologyMap;
		int costBlocked = Tune.I("power.cost.blocked"), costRoad = Tune.I("power.cost.road");
		float slopeWeight = Tune.F("power.cost.slopeweight");
		int[,] array = new int[num, num];
		Par.For(0, num, i =>
		{
			float normZ = ((float)i + 0.5f) / (float)num;
			for (int j = 0; j < num; j++)
			{
				float normX = ((float)j + 0.5f) / (float)num;
				float slope = heightMap.GetSlope(normX, normZ);
				int topology = topologyMap.GetTopology(normX, normZ, radius);
				int num2 = 10683780;
				int num3 = 1628160;
				int num4 = 514;
				if ((topology & num2) != 0)
				{
					array[j, i] = int.MaxValue;
				}
				else if ((topology & num3) != 0 || placementMap.GetBlocked(normX, normZ, radius))
				{
					array[j, i] = costBlocked;
				}
				else if ((topology & num4) != 0)
				{
					array[j, i] = costRoad;
				}
				else
				{
					array[j, i] = SafeCost(1L + Sat(slope * slope * slopeWeight));
				}
			}
		});
		RustWorldGen.KeepOut.BlockCostmap(array, 6f);	// procmon24: keep-out areas are impassable
		return array;
	}

	public static int[,] CreateRoadCostmap(ref uint seed, bool trail = false)
	{
		float radius = 5f;
		float radius2 = 15f;
		int num = (int)((float)World.Size / 7.5f);
		TerrainPlacementMap placementMap = TerrainMeta.PlacementMap;
		TerrainHeightMap heightMap = TerrainMeta.HeightMap;
		TerrainTopologyMap topologyMap = TerrainMeta.TopologyMap;
		float maxSlope = Tune.F("road.cost.maxslope"), slopeWeight = Tune.F("road.cost.slopeweight");
		int riverCost = Tune.I("road.cost.river"), costBlocked = Tune.I("road.cost.blocked"), randMin = Tune.I("road.cost.randmin"), randMax = Mathf.Max(randMin + 1, Tune.I("road.cost.randmax"));
		int[,] array = new int[num, num];
		int[] rnd = new int[num * num];   // the random costs in the game's order; the rest of each cell is computed on worker threads
		for (int i = 0; i < num; i++) for (int j = 0; j < num; j++) rnd[i * num + j] = SeedRandom.Range(ref seed, randMin, randMax);
		Par.For(0, num, i =>
		{
			float normZ = ((float)i + 0.5f) / (float)num;
			for (int j = 0; j < num; j++)
			{
				float normX = ((float)j + 0.5f) / (float)num;
				int num2 = rnd[i * num + j];
				float slope = heightMap.GetSlope(normX, normZ);
				int topology = topologyMap.GetTopology(normX, normZ, radius);
				int topology2 = topologyMap.GetTopology(normX, normZ, radius2);
				int num3 = 196996;
				int num4 = 10487296;
				int num5 = 2;
				int num6 = 49152;
				if (slope > maxSlope || (topology & num3) != 0 || (topology2 & num4) != 0)
				{
					array[j, i] = int.MaxValue;
				}
				else if (riverCost > 0 && (topologyMap.GetTopology(normX, normZ, 8f) & 16384) != 0)	// paths51: cross rivers, don't run in them
				{
					array[j, i] = (trail ? int.MaxValue : riverCost);
				}
				else if ((topology & num6) != 0)
				{
					array[j, i] = (trail ? int.MaxValue : costBlocked);
				}
				else if ((topology & num5) != 0 || placementMap.GetBlocked(normX, normZ, radius))
				{
					array[j, i] = costBlocked;
				}
				else
				{
					array[j, i] = SafeCost(1L + Sat(slope * slope * slopeWeight) + num2);
				}
			}
		});
		RustWorldGen.KeepOut.BlockCostmap(array, 10f);	// procmon24: keep-out areas are impassable
		return array;
	}

	public static int[,] CreateRailCostmap(ref uint seed)
	{
		float radius = 5f;
		float radius2 = 25f;
		int num = (int)((float)World.Size / 7.5f);
		TerrainPlacementMap placementMap = TerrainMeta.PlacementMap;
		TerrainHeightMap heightMap = TerrainMeta.HeightMap;
		TerrainTopologyMap topologyMap = TerrainMeta.TopologyMap;
		float maxSlope = Tune.F("rail.cost.maxslope"), steepSlope = Tune.F("rail.cost.steepslope"), medSlope = Tune.F("rail.cost.medslope");
		int riverCost = Tune.I("rail.cost.river"), costSteep = Tune.I("rail.cost.steep"), costMed = Tune.I("rail.cost.med"), costBase = Tune.I("rail.cost.base");
		int[,] array = new int[num, num];
		Par.For(0, num, i =>
		{
			float normZ = ((float)i + 0.5f) / (float)num;
			for (int j = 0; j < num; j++)
			{
				float normX = ((float)j + 0.5f) / (float)num;
				float slope = heightMap.GetSlope(normX, normZ);
				int topology = topologyMap.GetTopology(normX, normZ, radius);
				int topology2 = topologyMap.GetTopology(normX, normZ, radius2);
				int num2 = 196996;
				int num3 = 10487296;
				int num4 = 2;
				int num5 = 49152;
				if (slope > maxSlope || (topology & num2) != 0 || (topology2 & num3) != 0)
				{
					array[j, i] = int.MaxValue;
				}
				else if (riverCost > 0 && (topologyMap.GetTopology(normX, normZ, 8f) & 16384) != 0)	// paths51: cross rivers, don't run in them
				{
					array[j, i] = riverCost;
				}
				else if ((topology & num5) != 0)
				{
					array[j, i] = costSteep;
				}
				else if (slope > steepSlope || (topology & num4) != 0 || placementMap.GetBlocked(normX, normZ, radius))
				{
					array[j, i] = costSteep;
				}
				else if (slope > medSlope)
				{
					array[j, i] = costMed;
				}
				else
				{
					array[j, i] = costBase;
				}
			}
		});
		RustWorldGen.KeepOut.BlockCostmap(array, 10f);	// procmon24: keep-out areas are impassable
		return array;
	}

	/// <summary>Tunable costs may be huge: keep them below int.MaxValue (= impassable).</summary>
	private static int SafeCost(long c) => c >= int.MaxValue - 1 ? int.MaxValue - 1 : (int)c;
	private static long Sat(float f) => f >= 2e9f ? 2_000_000_000L : (int)f;

	public static int[,] CreateBoatCostmap(float depth)
	{
		int num = (int)((float)World.Size / 7.5f);
		int[,] array = new int[num, num];
		Par.For(0, num, i =>
		{
			float normZ = ((float)i + 0.5f) / (float)num;
			for (int j = 0; j < num; j++)
			{
				float normX = ((float)j + 0.5f) / (float)num;
				if (WaterLevel.GetOverallWaterDepth(new Vector3(TerrainMeta.DenormalizeX(normX), 0f, TerrainMeta.DenormalizeZ(normZ)), waves: false, volumes: false) < depth)
				{
					array[j, i] = int.MaxValue;
				}
				else
				{
					array[j, i] = 1;
				}
			}
		});
		return array;
	}

	public void AddWire(PowerlineNode node)
	{
		string key = node.transform.root.name;
		if (!wires.ContainsKey(key))
		{
			wires.Add(key, new List<PowerlineNode>());
		}
		wires[key].Add(node);
	}

	// Powerline wire meshes are visual only (GenerateWireMeshes): not generated.
	public void CreateWires()
	{
	}

	public MonumentInfo FindMonumentWithBoundsOverlap(Vector3 position, MonumentType[] types = null)
	{
		foreach (MonumentInfo monument in Monuments)
		{
			if (monument != null && (types == null || Array.IndexOf(types, monument.Type) != -1) && monument.IsInBounds(position))
			{
				return monument;
			}
		}
		return null;
	}

	public void AddRoad(List<PathList> newRoadList, bool addToMaster = true)
	{
		foreach (PathList newRoad in newRoadList)
		{
			AddRoad(newRoad, addToMaster);
		}
	}

	public void AddRoad(PathList newRoad, bool addToMaster = true)
	{
		switch (newRoad?.Hierarchy)
		{
		case 0:
			MainRoads.Add(newRoad);
			break;
		case 1:
			SideRoads.Add(newRoad);
			break;
		case 2:
			TrailRoads.Add(newRoad);
			break;
		default:
			MainRoads.Add(newRoad);
			break;
		}
		if (addToMaster && newRoad != null)
		{
			Roads.Add(newRoad);
		}
	}
}
