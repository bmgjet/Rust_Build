using System;
using System.Collections.Generic;
using RustWorldGen;
using UnityEngine;

// Multi-threaded TryFindSpawn: same result as the game's loop. The random draws of each attempt (x, z, filter roll) are
// made in order on the calling thread, the pure checks of a batch of attempts (filter, decor, distances, terrain filters,
// anchors, placement, terrain/water/volume checks) run on worker threads, then the attempts are walked in order with the
// game's running best score, boat-path test and candidate limit. The seed ends where the game's loop would have stopped.
public partial class PlaceMonuments
{
	private struct ParAttempt
	{
		public uint SeedAfter;
		public bool Drawn;      // false: outside the current island (the game draws x/z only)
		public float X, Z, Roll;
		public bool Near;       // filter + distances passed
		public bool Valid;      // every terrain check passed
		public int Score;
		public Vector3 Pos, DungeonPos;
		public Quaternion Rot;
		public Vector3 Scale;
	}

	private bool TryFindSpawnPar(Prefab<MonumentInfo> prefab, List<SpawnInfo> spawns, ref uint seed, ref PathFinder pathFinder, ref List<PathFinder.Point> pathTargets, float minDistanceSameType, float minDistanceDifferentType, int priorityScore, int minCorners, bool allowAdjacentTier, int attempts, float x, float z, float max, float max2, int candidates, out SpawnInfo resultSpawn, out int resultScore)
	{
		MonumentInfo component = prefab.Component;
		DungeonGridInfo dungeonEntrance = component.DungeonEntrance;
		TerrainHeightMap heightMap = TerrainMeta.HeightMap;
		Island island = IslandMap.Current;
		prefab.WarmCaches();
		_ = RailsStub_EnvironmentVolume.SceneVolumeCount;   // scene snapshot built here, read-only on the workers
		int num = 0;
		bool result = false;
		int num2 = int.MinValue;
		SpawnInfo spawnInfo = default(SpawnInfo);
		int batch = Math.Max(32, Par.Count * 4);
		var buf = new ParAttempt[Math.Min(attempts, 4096)];
		uint s = seed;
		for (int start = 0; start < attempts; start += batch, batch = Math.Min(batch * 2, buf.Length))
		{
			WorldGenContext.Config?.Cancel.ThrowIfCancellationRequested();
			int n = Math.Min(batch, attempts - start);
			if (buf.Length < n) buf = new ParAttempt[n];
			for (int k = 0; k < n; k++)
			{
				ref ParAttempt a = ref buf[k];
				a = default;
				a.X = SeedRandom.Range(ref s, x, max);
				a.Z = SeedRandom.Range(ref s, z, max2);
				if (island == null || IslandMap.OwnerAt(a.X, a.Z) == island.Index)
				{
					a.Drawn = true;
					a.Roll = SeedRandom.Value(ref s);
				}
				a.SeedAfter = s;
			}
			ParAttempt[] arr = buf;
			Par.For(0, n, k => Evaluate(ref arr[k], prefab, component, dungeonEntrance, heightMap, spawns, minDistanceSameType, minDistanceDifferentType, priorityScore, minCorners, allowAdjacentTier));
			for (int k = 0; k < n; k++)
			{
				ref ParAttempt a = ref buf[k];
				if (!a.Near || a.Score <= num2 || !a.Valid)
				{
					continue;
				}
				if (!BoatReachable(prefab, a.Pos, a.Rot, a.Scale, ref pathFinder, ref pathTargets))
				{
					continue;
				}
				SpawnInfo spawnInfo2 = new SpawnInfo { prefab = prefab, position = a.Pos, rotation = a.Rot, scale = a.Scale };
				if ((bool)dungeonEntrance)
				{
					spawnInfo2.dungeonEntrance = true;
					spawnInfo2.dungeonEntrancePos = a.DungeonPos;
				}
				num2 = a.Score;
				spawnInfo = spawnInfo2;
				result = true;
				num++;
				if (num >= candidates || DistanceDifferentType == DistanceMode.Any)
				{
					seed = a.SeedAfter;
					resultSpawn = spawnInfo;
					resultScore = num2;
					return true;
				}
			}
		}
		seed = s;
		resultSpawn = spawnInfo;
		resultScore = num2;
		return result;
	}

	// the pure part of one attempt of TryFindSpawn (no score gate: the caller applies it in order)
	private void Evaluate(ref ParAttempt a, Prefab<MonumentInfo> prefab, MonumentInfo component, DungeonGridInfo dungeonEntrance, TerrainHeightMap heightMap, List<SpawnInfo> spawns, float minDistanceSameType, float minDistanceDifferentType, int priorityScore, int minCorners, bool allowAdjacentTier)
	{
		if (!a.Drawn)
		{
			return;
		}
		float normX = TerrainMeta.NormalizeX(a.X);
		float normZ = TerrainMeta.NormalizeZ(a.Z);
		float factor = Filter.GetFactor(normX, normZ);
		if (factor * factor < a.Roll)
		{
			return;
		}
		float height = heightMap.GetHeight(normX, normZ);
		Vector3 pos = new Vector3(a.X, height, a.Z);
		Quaternion rot = prefab.Object.transform.localRotation;
		Vector3 scale = prefab.Object.transform.localScale;
		Vector3 vector = pos;
		prefab.ApplyDecorComponents(ref pos, ref rot, ref scale);
		DistanceInfo distanceInfo = GetDistanceInfo(spawns, prefab, pos, rot, scale, vector);
		if (distanceInfo.minDistanceSameType < minDistanceSameType || distanceInfo.minDistanceDifferentType < minDistanceDifferentType || ((bool)dungeonEntrance && distanceInfo.minDistanceDungeonEntrance < dungeonEntrance.MinDistance))
		{
			return;
		}
		int num4 = priorityScore;
		if (distanceInfo.minDistanceSameType != float.MaxValue)
		{
			float num5 = distanceInfo.minDistanceSameType / (float)World.Size;
			int num6 = Mathf.RoundToInt((float)priorityScore * num5 * num5 * (1f / 60f) * 2f);
			if (DistanceSameType == DistanceMode.Min)
			{
				num4 -= num6;
			}
			else if (DistanceSameType == DistanceMode.Max)
			{
				num4 += num6;
			}
		}
		if (distanceInfo.minDistanceDifferentType != float.MaxValue)
		{
			float num7 = distanceInfo.minDistanceDifferentType / (float)World.Size;
			int num8 = Mathf.RoundToInt((float)priorityScore * num7 * num7 * (1f / 60f) * 1f);
			if (DistanceDifferentType == DistanceMode.Min)
			{
				num4 -= num8;
			}
			else if (DistanceDifferentType == DistanceMode.Max)
			{
				num4 += num8;
			}
		}
		a.Near = true;
		a.Score = num4;
		if (!prefab.ApplyTerrainFilters(pos, rot, scale) || !prefab.ApplyTerrainAnchors(ref pos, rot, scale, Filter) || !component.CheckPlacement(pos, rot, scale, minCorners, allowAdjacentTier))
		{
			return;
		}
		if ((bool)dungeonEntrance)
		{
			Vector3 vector2 = pos + rot * Vector3.Scale(scale, dungeonEntrance.transform.position);
			Vector3 vector3 = dungeonEntrance.SnapPosition(vector2);
			pos += vector3 - vector2;
			if (!dungeonEntrance.IsValidSpawnPosition(vector3))
			{
				return;
			}
			vector = vector3;
		}
		if (!prefab.ApplyTerrainChecks(pos, rot, scale, Filter) || !prefab.ApplyWaterChecks(pos, rot, scale) || !prefab.ApplyEnvironmentVolumeChecks(pos, rot, scale) || prefab.CheckEnvironmentVolumes(pos, rot, scale, RailsStub_EnvironmentType.Underground | RailsStub_EnvironmentType.TrainTunnels))
		{
			return;
		}
		a.Valid = true;
		a.Pos = pos;
		a.Rot = rot;
		a.Scale = scale;
		a.DungeonPos = vector;
	}

	private static bool BoatReachable(Prefab<MonumentInfo> prefab, Vector3 pos, Quaternion rot, Vector3 scale, ref PathFinder pathFinder, ref List<PathFinder.Point> pathTargets)
	{
		TerrainPathConnect[] componentsInChildren = prefab.Object.GetComponentsInChildren<TerrainPathConnect>(includeInactive: true);
		foreach (TerrainPathConnect terrainPathConnect in componentsInChildren)
		{
			if (terrainPathConnect.Type != InfrastructureType.Boat)
			{
				continue;
			}
			if (pathFinder == null)
			{
				int[,] array = TerrainPath.CreateBoatCostmap(4f);
				int length = array.GetLength(0);
				pathFinder = new PathFinder(array);
				pathTargets = new List<PathFinder.Point>
				{
					new PathFinder.Point(0, 0),
					new PathFinder.Point(0, length / 2),
					new PathFinder.Point(0, length - 1),
					new PathFinder.Point(length / 2, 0),
					new PathFinder.Point(length / 2, length - 1),
					new PathFinder.Point(length - 1, 0),
					new PathFinder.Point(length - 1, length / 2),
					new PathFinder.Point(length - 1, length - 1)
				};
			}
			PathFinder.Point point = PathFinder.GetPoint(pos + rot * Vector3.Scale(scale, terrainPathConnect.transform.localPosition), pathFinder.GetResolution(0));
			if (pathFinder.FindPathUndirected(new List<PathFinder.Point> { point }, pathTargets, 100000) == null)
			{
				return false;
			}
		}
		return true;
	}
}
