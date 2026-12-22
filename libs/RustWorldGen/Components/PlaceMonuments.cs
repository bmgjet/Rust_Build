using System;
using System.Collections.Generic;
using System.Linq;
using RustWorldGen;
using UnityEngine;

public partial class PlaceMonuments : ProceduralComponent
{
	private readonly struct PlacementRung(float spacing, int minCorners, bool allowAdjacentTier)
	{
		public readonly float Spacing = spacing;

		public readonly int MinCorners = minCorners;

		public readonly bool AllowAdjacentTier = allowAdjacentTier;
	}

	public struct WorldSizeInfo
	{
		public int WorldSizeMin;

		public int WorldSizeMax;

		public int TargetCount;
	}

	private struct SpawnInfo
	{
		public Prefab<MonumentInfo> prefab;

		public Vector3 position;

		public Quaternion rotation;

		public Vector3 scale;

		public bool dungeonEntrance;

		public Vector3 dungeonEntrancePos;
	}

	private struct DistanceInfo
	{
		public float minDistanceSameType;

		public float maxDistanceSameType;

		public float minDistanceDifferentType;

		public float maxDistanceDifferentType;

		public float minDistanceDungeonEntrance;

		public float maxDistanceDungeonEntrance;
	}

	public enum DistanceMode
	{
		Any,
		Min,
		Max
	}

	public SpawnFilter Filter;

	[Tooltip("Use this to spawn all monuments in a folder.")]
	public string ResourceFolder = string.Empty;

	[Tooltip("Use this to spawn specific monument prefabs.")]
	public GameObjectRef[] Monuments = Array.Empty<GameObjectRef>();

	public int TargetCount;

	public AnimationCurve TargetCountWorldSizeMultiplier = new AnimationCurve(new Keyframe(1000f, 1f), new Keyframe(6000f, 1f)); // AnimationCurve.Constant(1000f, 6000f, 1f)

	[FormerlySerializedAs("MinDistance")]
	public int MinDistanceSameType = 500;

	public int MinDistanceDifferentType;

	[FormerlySerializedAs("MinSize")]
	public int MinWorldSize;

	[Tooltip("Distance to monuments of the same type")]
	public DistanceMode DistanceSameType = DistanceMode.Max;

	[Tooltip("Distance to monuments of a different type")]
	public DistanceMode DistanceDifferentType;

	[Tooltip("Enable to only spawn these monuments when running as a nexus")]
	public bool NexusOnly;

	private const PrefabPriority RequiredPriority = PrefabPriority.Highest;

	private const int MinDistanceFloor = 50;

	private const int GroupCandidates = 8;

	private const int IndividualCandidates = 8;

	private const int Attempts = 10000;

	private const int RetryCandidates = 8;

	private const float DistanceScoreWeight = 0.1f;

	private const float SameTypeDistanceWeight = 2f;

	private const float DifferentTypeDistanceWeight = 1f;

	private const float DistanceScoreScale = 1f / 60f;

	private static readonly float[] RelaxationTiers = new float[4] { 1f, 0.75f, 0.5f, 0.25f };

	private static readonly PlacementRung[] PlacementRungs = new PlacementRung[9]
	{
		new PlacementRung(1f, 3, allowAdjacentTier: false),
		new PlacementRung(0.75f, 3, allowAdjacentTier: false),
		new PlacementRung(0.5f, 3, allowAdjacentTier: false),
		new PlacementRung(1f, 2, allowAdjacentTier: false),
		new PlacementRung(0.5f, 2, allowAdjacentTier: false),
		new PlacementRung(1f, 1, allowAdjacentTier: false),
		new PlacementRung(0.5f, 1, allowAdjacentTier: false),
		new PlacementRung(1f, 3, allowAdjacentTier: true),
		new PlacementRung(0.5f, 3, allowAdjacentTier: true)
	};

	private const int RemainingAttemptMultiplier = 4;

	private const int MaxDepth = 100000;

	public override void Process(uint seed)
	{
		ProcessGame(seed);
		EveryPass(seed);   // proc26: PlaceMonuments.Every.cs
		MorePass(seed);   // PlaceMonuments.More.cs: more fishing villages / stables on the largest islands
	}

	private void ProcessGame(uint seed)
	{
		if (NexusOnly && !World.Nexus)
		{
			return;
		}
		if (Filter != null && ResourceFolder == "tunnel-entrance" && Tune.B("rail.tunnel.islands")) Filter.TopologyAll = (TerrainTopology.Enum)((int)Filter.TopologyAll & ~TerrainTopology.MAINLAND);   // rail36: entrances on every island
		string[] array = Array.Empty<string>();
		if (!string.IsNullOrWhiteSpace(ResourceFolder))
		{
			array = (from folder in ResourceFolder.Split(',')
				select "assets/bundled/prefabs/autospawn/" + folder + "/").ToArray();
		}
		// World.Networked is always false in the generator (World.Spawn branch dropped)
		{
			if (World.Size < Tune.MinSize(MinWorldSize))
			{
				return;
			}
			PathFinder pathFinder = null;
			List<PathFinder.Point> pathTargets = null;
			List<Prefab<MonumentInfo>> list = new List<Prefab<MonumentInfo>>();
			string[] array2 = array;
			foreach (string text in array2)
			{
				if (!text.Contains("underwater_lab") || World.Config.UnderwaterLabs)
				{
					Prefab<MonumentInfo>[] array3 = Prefab.Load<MonumentInfo>(text);
					array3.Shuffle(ref seed);
					list.AddRange(array3);
				}
			}
			int num2 = Monuments.Length;
			if (num2 > 0)
			{
				GameObjectRef[] array4 = Monuments;
				if (num2 > 1)
				{
					GameObjectRef[] array5 = Monuments.ToArray();
					array5.Shuffle(ref seed);
					array4 = array5;
				}
				for (int num3 = 0; num3 < num2; num3++)
				{
					GameObjectRef gameObjectRef = array4[num3];
					if (gameObjectRef.isValid)
					{
						Prefab<MonumentInfo> item = Prefab.Load<MonumentInfo>(gameObjectRef.resourceID);
						list.Add(item);
					}
				}
			}
			Prefab<MonumentInfo>[] array6 = list.ToArray();
			if (array6 == null || array6.Length == 0)
			{
				return;
			}
			array6.BubbleSort();
			int num8 = Mathf.RoundToInt((float)TargetCount * TargetCountWorldSizeMultiplier.Evaluate(World.Size));
			float countMult = Tune.F("mon.countmult");
			if (num8 > 0 && countMult != 1f)
			{
				num8 = Mathf.RoundToInt(num8 * countMult);
				if (num8 <= 0)
				{
					return;
				}
			}
			bool noDouble = IslandMap.NoDouble;
			if (noDouble || IslandMap.Enabled)
			{
				array6 = array6.Where(p => !(noDouble && IslandMap.IsPlaced(p.Name)) && !IslandMap.IsUniquePlaced(p.Name)).ToArray();
				if (array6.Length == 0)
				{
					Debug.Log($"[{GetType().Name}] {Description}: every monument is already on the map (don't double up)");
					return;
				}
			}
			IReadOnlyList<Island> islands = IslandMap.Enabled ? IslandMap.Islands : Array.Empty<Island>();
			if (islands.Count == 0)
			{
				AddSpawns(PlaceSet(array6, num8, ref seed, ref pathFinder, ref pathTargets), null);
				return;
			}
			if (!noDouble)
			{
				// every island gets the step's full set, as if it were its own map
				foreach (Island island in islands)
				{
					List<SpawnInfo> b = null;
					uint s = seed;
					PathFinder pf = pathFinder;
					List<PathFinder.Point> pt = pathTargets;
					Prefab<MonumentInfo>[] set = array6.Where(p => !IslandMap.IsUniquePlaced(p.Name)).ToArray();   // no-duplicate list: an earlier island has it
					if (set.Length == 0)
					{
						continue;
					}
					IslandMap.With(island, () => b = PlaceSet(set, num8, ref s, ref pf, ref pt));
					seed = s; pathFinder = pf; pathTargets = pt;
					AddSpawns(b, island);
				}
				return;
			}
			// don't double up: deal the monuments out over the islands by land area, then let any island take what did not fit
			double totalArea = islands.Sum(i => Math.Max(i.AreaKm2, 1e-6));
			var dealt = islands.Select(_ => new List<Prefab<MonumentInfo>>()).ToArray();
			foreach (Prefab<MonumentInfo> prefab in array6)
			{
				int best = 0;
				double bestLoad = double.MaxValue;
				for (int k = 0; k < islands.Count; k++)
				{
					double load = (dealt[k].Count + 1) / Math.Max(islands[k].AreaKm2, 1e-6);
					if (load < bestLoad)
					{
						bestLoad = load;
						best = k;
					}
				}
				dealt[best].Add(prefab);
			}
			int placedTotal = 0;
			var placedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (int pass = 0; pass < 2; pass++)
			{
				for (int k = 0; k < islands.Count; k++)
				{
					int remaining = num8 > 0 ? num8 - placedTotal : 0;
					if (num8 > 0 && remaining <= 0)
					{
						break;
					}
					Prefab<MonumentInfo>[] set = (pass == 0 ? dealt[k] : (IEnumerable<Prefab<MonumentInfo>>)array6)
						.Where(p => !placedKeys.Contains(IslandMap.Key(p.Name))).ToArray();
					if (set.Length == 0)
					{
						continue;
					}
					int target = num8 > 0 ? (pass == 0 ? Math.Min(remaining, (int)Math.Ceiling(num8 * Math.Max(islands[k].AreaKm2, 1e-6) / totalArea)) : remaining) : 0;
					List<SpawnInfo> b = null;
					uint s = seed;
					PathFinder pf = pathFinder;
					List<PathFinder.Point> pt = pathTargets;
					IslandMap.With(islands[k], () => b = PlaceSet(set, target, ref s, ref pf, ref pt));
					seed = s; pathFinder = pf; pathTargets = pt;
					foreach (SpawnInfo sp in b)
					{
						placedKeys.Add(IslandMap.Key(sp.prefab.Name));
					}
					placedTotal += b.Count;
					AddSpawns(b, islands[k]);
				}
			}
		}
	}

	private void AddSpawns(List<SpawnInfo> b, Island island)
	{
		// diagnostic (not in the game): what this step placed
		Debug.Log($"[{GetType().Name}] {Description}{(island != null ? $" (island {island.Index})" : "")}: placed {b.Count}" + (b.Count > 0 ? ": " + string.Join(", ", b.Select(s => System.IO.Path.GetFileNameWithoutExtension(s.prefab.Name))) : ""));
		foreach (SpawnInfo item2 in b)
		{
			World.AddPrefab("Monument", item2.prefab, item2.position, item2.rotation, item2.scale);
		}
	}

	private bool IsDouble(Prefab<MonumentInfo> prefab, List<SpawnInfo> spawns)
	{
		if (!IslandMap.NoDouble && IslandMap.UniqueGroup(prefab.Name) == null)
		{
			return false;
		}
		string key = IslandMap.Key(prefab.Name);
		foreach (SpawnInfo spawn in spawns)
		{
			if (spawn.prefab != prefab && IslandMap.Key(spawn.prefab.Name) == key)
			{
				return true;
			}
		}
		return false;
	}

	// the game's placement of one monument set (main relaxation loop + remaining monuments); returns the chosen spawns
	private List<SpawnInfo> PlaceSet(Prefab<MonumentInfo>[] array6, int num8, ref uint seed, ref PathFinder pathFinder, ref List<PathFinder.Point> pathTargets)
	{
		long num4 = 0L;
		int num5 = 0;
		List<SpawnInfo> a = new List<SpawnInfo>();
		long num6 = 0L;
		int num7 = 0;
		List<SpawnInfo> b = new List<SpawnInfo>();
		int num9 = 0;
		int minSame = Mathf.RoundToInt(MinDistanceSameType * Tune.F("mon.distmult"));
		int minDiff = Mathf.RoundToInt(MinDistanceDifferentType * Tune.F("mon.distmult"));
		int attempts = Tune.I("mon.attempts");
		Prefab<MonumentInfo>[] array7 = array6;
		foreach (Prefab<MonumentInfo> prefab in array7)
		{
			if (!(prefab.Component == null) && World.Size >= Tune.MinSize(prefab.Component.MinWorldSize) && GetPriority(prefab) >= PrefabPriority.Highest)
			{
				num9++;
			}
		}
		if (num8 > 0)
		{
			num9 = Mathf.Min(num9, num8);
		}
		int num10 = 8 + ((num9 > 0) ? (RelaxationTiers.Length * 8) : 0);
		for (int num11 = 0; num11 < num10; num11++)
		{
			bool flag = num11 >= 8;
			if (flag && num7 >= num9)
			{
				break;
			}
			float relaxation = (flag ? RelaxationTiers[(num11 - 8) / 8] : 1f);
			float num12 = RelaxDistance(minSame, relaxation);
			float num13 = RelaxDistance(minDiff, relaxation);
			num4 = 0L;
			num5 = 0;
			a.Clear();
			bool flag2 = false;
			array7 = array6;
			foreach (Prefab<MonumentInfo> prefab2 in array7)
			{
				MonumentInfo component = prefab2.Component;
				if (component == null || World.Size < Tune.MinSize(component.MinWorldSize) || IsDouble(prefab2, a))
				{
					continue;
				}
				_ = component.DungeonEntrance;
				PrefabPriority priority = GetPriority(prefab2);
				bool flag3 = priority >= PrefabPriority.Highest;
				int num14 = (int)(priority + 1);
				int priorityScore = 100000 * num14 * num14 * num14 * num14;
				float minDistanceSameType = (flag3 ? num12 : ((float)minSame));
				float minDistanceDifferentType = (flag3 ? num13 : ((float)minDiff));
				if (TryFindSpawn(prefab2, a, ref seed, ref pathFinder, ref pathTargets, minDistanceSameType, minDistanceDifferentType, priorityScore, PlacementRungs[0].MinCorners, PlacementRungs[0].AllowAdjacentTier, attempts, out var resultSpawn, out var resultScore))
				{
					a.Add(resultSpawn);
					num4 += resultScore;
					if (flag3)
					{
						num5++;
					}
				}
				else if (flag3 & flag)
				{
					flag2 = true;
					break;
				}
				if (num8 > 0 && a.Count >= num8)
				{
					break;
				}
			}
			if (!flag2 && (num5 > num7 || (num5 == num7 && num4 > num6)))
			{
				num7 = num5;
				num6 = num4;
				GenericsUtil.Swap(ref a, ref b);
			}
		}
		PlaceRemainingMonuments(array6, b, ref seed, ref pathFinder, ref pathTargets, num8, minSame, minDiff);
		return b;
	}

	private void PlaceRemainingMonuments(Prefab<MonumentInfo>[] prefabs, List<SpawnInfo> spawns, ref uint seed, ref PathFinder pathFinder, ref List<PathFinder.Point> pathTargets, int targetCount, int minSame, int minDiff)
	{
		int attempts = Tune.I("mon.retryattempts");
		foreach (Prefab<MonumentInfo> prefab in prefabs)
		{
			if (targetCount > 0 && spawns.Count >= targetCount)
			{
				break;
			}
			MonumentInfo component = prefab.Component;
			if (component == null || World.Size < Tune.MinSize(component.MinWorldSize))
			{
				continue;
			}
			bool flag = false;
			foreach (SpawnInfo spawn in spawns)
			{
				if (spawn.prefab == prefab)
				{
					flag = true;
					break;
				}
			}
			if (flag || IsDouble(prefab, spawns))
			{
				continue;
			}
			int num = (int)(GetPriority(prefab) + 1);
			int priorityScore = 100000 * num * num * num * num;
			PlacementRung[] placementRungs = PlacementRungs;
			for (int j = 0; j < placementRungs.Length; j++)
			{
				PlacementRung placementRung = placementRungs[j];
				float minDistanceSameType = RelaxDistance(minSame, placementRung.Spacing);
				float minDistanceDifferentType = RelaxDistance(minDiff, placementRung.Spacing);
				if (TryFindSpawn(prefab, spawns, ref seed, ref pathFinder, ref pathTargets, minDistanceSameType, minDistanceDifferentType, priorityScore, placementRung.MinCorners, placementRung.AllowAdjacentTier, attempts, out var resultSpawn, out var _))
				{
					spawns.Add(resultSpawn);
					break;
				}
			}
		}
	}

	private bool TryFindSpawn(Prefab<MonumentInfo> prefab, List<SpawnInfo> spawns, ref uint seed, ref PathFinder pathFinder, ref List<PathFinder.Point> pathTargets, float minDistanceSameType, float minDistanceDifferentType, int priorityScore, int minCorners, bool allowAdjacentTier, int attempts, out SpawnInfo resultSpawn, out int resultScore)
	{
		MonumentInfo component = prefab.Component;
		DungeonGridInfo dungeonEntrance = component.DungeonEntrance;
		TerrainHeightMap heightMap = TerrainMeta.HeightMap;
		Vector3 position = TerrainMeta.Position;
		Vector3 size = TerrainMeta.Size;
		float x = position.x;
		float z = position.z;
		float max = position.x + size.x;
		float max2 = position.z + size.z;
		Island island = IslandMap.Current;
		if (island != null)
		{
			x = Mathf.Max(x, island.RegionMinX);
			z = Mathf.Max(z, island.RegionMinZ);
			max = Mathf.Min(max, island.RegionMaxX);
			max2 = Mathf.Min(max2, island.RegionMaxZ);
		}
		int candidates = Tune.I("mon.candidates");
		int num = 0;
		bool result = false;
		int num2 = int.MinValue;
		SpawnInfo spawnInfo = default(SpawnInfo);
		if (RustWorldGen.Par.On)
		{
			return TryFindSpawnPar(prefab, spawns, ref seed, ref pathFinder, ref pathTargets, minDistanceSameType, minDistanceDifferentType, priorityScore, minCorners, allowAdjacentTier, attempts, x, z, max, max2, candidates, out resultSpawn, out resultScore);
		}
		for (int i = 0; i < attempts; i++)
		{
			float x2 = SeedRandom.Range(ref seed, x, max);
			float z2 = SeedRandom.Range(ref seed, z, max2);
			if (island != null && IslandMap.OwnerAt(x2, z2) != island.Index)
			{
				continue;
			}
			float normX = TerrainMeta.NormalizeX(x2);
			float normZ = TerrainMeta.NormalizeZ(z2);
			float num3 = SeedRandom.Value(ref seed);
			float factor = Filter.GetFactor(normX, normZ);
			if (factor * factor < num3)
			{
				continue;
			}
			float height = heightMap.GetHeight(normX, normZ);
			Vector3 pos = new Vector3(x2, height, z2);
			Quaternion rot = prefab.Object.transform.localRotation;
			Vector3 scale = prefab.Object.transform.localScale;
			Vector3 vector = pos;
			prefab.ApplyDecorComponents(ref pos, ref rot, ref scale);
			DistanceInfo distanceInfo = GetDistanceInfo(spawns, prefab, pos, rot, scale, vector);
			if (distanceInfo.minDistanceSameType < minDistanceSameType || distanceInfo.minDistanceDifferentType < minDistanceDifferentType || ((bool)dungeonEntrance && distanceInfo.minDistanceDungeonEntrance < dungeonEntrance.MinDistance))
			{
				continue;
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
			if (num4 <= num2 || !prefab.ApplyTerrainFilters(pos, rot, scale) || !prefab.ApplyTerrainAnchors(ref pos, rot, scale, Filter) || !component.CheckPlacement(pos, rot, scale, minCorners, allowAdjacentTier))
			{
				continue;
			}
			if ((bool)dungeonEntrance)
			{
				Vector3 vector2 = pos + rot * Vector3.Scale(scale, dungeonEntrance.transform.position);
				Vector3 vector3 = dungeonEntrance.SnapPosition(vector2);
				pos += vector3 - vector2;
				if (!dungeonEntrance.IsValidSpawnPosition(vector3))
				{
					continue;
				}
				vector = vector3;
			}
			if (!prefab.ApplyTerrainChecks(pos, rot, scale, Filter) || !prefab.ApplyWaterChecks(pos, rot, scale) || !prefab.ApplyEnvironmentVolumeChecks(pos, rot, scale) || prefab.CheckEnvironmentVolumes(pos, rot, scale, RailsStub_EnvironmentType.Underground | RailsStub_EnvironmentType.TrainTunnels))
			{
				continue;
			}
			bool flag = false;
			TerrainPathConnect[] componentsInChildren = prefab.Object.GetComponentsInChildren<TerrainPathConnect>(includeInactive: true);
			foreach (TerrainPathConnect terrainPathConnect in componentsInChildren)
			{
				if (terrainPathConnect.Type == InfrastructureType.Boat)
				{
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
						flag = true;
						break;
					}
				}
			}
			if (!flag)
			{
				SpawnInfo spawnInfo2 = new SpawnInfo
				{
					prefab = prefab,
					position = pos,
					rotation = rot,
					scale = scale
				};
				if ((bool)dungeonEntrance)
				{
					spawnInfo2.dungeonEntrance = true;
					spawnInfo2.dungeonEntrancePos = vector;
				}
				num2 = num4;
				spawnInfo = spawnInfo2;
				result = true;
				num++;
				if (num >= candidates || DistanceDifferentType == DistanceMode.Any)
				{
					break;
				}
			}
		}
		resultSpawn = spawnInfo;
		resultScore = num2;
		return result;
	}

	private static PrefabPriority GetPriority(Prefab<MonumentInfo> prefab)
	{
		if (!prefab.Parameters)
		{
			return PrefabPriority.Lowest;
		}
		return prefab.Parameters.Priority;
	}

	private static float RelaxDistance(int configured, float relaxation)
	{
		float floor = Tune.F("mon.distancefloor");
		if (configured <= floor)
		{
			return configured;
		}
		return Mathf.Max((float)configured * relaxation, floor);
	}

	private DistanceInfo GetDistanceInfo(List<SpawnInfo> spawns, Prefab<MonumentInfo> prefab, Vector3 monumentPos, Quaternion monumentRot, Vector3 monumentScale, Vector3 dungeonPos)
	{
		DistanceInfo result = new DistanceInfo
		{
			minDistanceSameType = float.MaxValue,
			maxDistanceSameType = float.MinValue,
			minDistanceDifferentType = float.MaxValue,
			maxDistanceDifferentType = float.MinValue,
			minDistanceDungeonEntrance = float.MaxValue,
			maxDistanceDungeonEntrance = float.MinValue
		};
		OBB oBB = new OBB(monumentPos, monumentScale, monumentRot, prefab.Component.Bounds);
		if (RustWorldGen.RailExits.Blocks(prefab, monumentPos, monumentRot, monumentScale) != null)
		{	// the ground in front of a monument's rail exit stays free (RailExits.cs)
			result.minDistanceDifferentType = -1f; result.minDistanceSameType = -1f;   // below any spacing, also the relaxed pass's 0
			return result;
		}
		if (spawns != null)
		{
			foreach (SpawnInfo spawn in spawns)
			{
				float num = new OBB(spawn.position, spawn.scale, spawn.rotation, spawn.prefab.Component.Bounds).SqrDistance(oBB);
				if (spawn.prefab.Folder == prefab.Folder)
				{
					if (num < result.minDistanceSameType)
					{
						result.minDistanceSameType = num;
					}
					if (num > result.maxDistanceSameType)
					{
						result.maxDistanceSameType = num;
					}
				}
				else
				{
					if (num < result.minDistanceDifferentType)
					{
						result.minDistanceDifferentType = num;
					}
					if (num > result.maxDistanceDifferentType)
					{
						result.maxDistanceDifferentType = num;
					}
				}
			}
			foreach (SpawnInfo spawn2 in spawns)
			{
				if (spawn2.dungeonEntrance)
				{
					float sqrMagnitude = (spawn2.dungeonEntrancePos - dungeonPos).sqrMagnitude;
					if (sqrMagnitude < result.minDistanceDungeonEntrance)
					{
						result.minDistanceDungeonEntrance = sqrMagnitude;
					}
					if (sqrMagnitude > result.maxDistanceDungeonEntrance)
					{
						result.maxDistanceDungeonEntrance = sqrMagnitude;
					}
				}
			}
		}
		if (TerrainMeta.Path != null)
		{
			foreach (MonumentInfo monument in TerrainMeta.Path.Monuments)
			{
				float num2 = monument.SqrDistance(oBB);
				if (num2 < result.minDistanceDifferentType)
				{
					result.minDistanceDifferentType = num2;
				}
				if (num2 > result.maxDistanceDifferentType)
				{
					result.maxDistanceDifferentType = num2;
				}
			}
			foreach (DungeonGridInfo dungeonGridEntrance in TerrainMeta.Path.DungeonGridEntrances)
			{
				float num3 = dungeonGridEntrance.SqrDistance(dungeonPos);
				if (num3 < result.minDistanceDungeonEntrance)
				{
					result.minDistanceDungeonEntrance = num3;
				}
				if (num3 > result.maxDistanceDungeonEntrance)
				{
					result.maxDistanceDungeonEntrance = num3;
				}
			}
		}
		if (result.minDistanceSameType != float.MaxValue)
		{
			result.minDistanceSameType = Mathf.Sqrt(result.minDistanceSameType);
		}
		if (result.maxDistanceSameType != float.MinValue)
		{
			result.maxDistanceSameType = Mathf.Sqrt(result.maxDistanceSameType);
		}
		if (result.minDistanceDifferentType != float.MaxValue)
		{
			result.minDistanceDifferentType = Mathf.Sqrt(result.minDistanceDifferentType);
		}
		if (result.maxDistanceDifferentType != float.MinValue)
		{
			result.maxDistanceDifferentType = Mathf.Sqrt(result.maxDistanceDifferentType);
		}
		if (result.minDistanceDungeonEntrance != float.MaxValue)
		{
			result.minDistanceDungeonEntrance = Mathf.Sqrt(result.minDistanceDungeonEntrance);
		}
		if (result.maxDistanceDungeonEntrance != float.MinValue)
		{
			result.maxDistanceDungeonEntrance = Mathf.Sqrt(result.maxDistanceDungeonEntrance);
		}
		return result;
	}
}
