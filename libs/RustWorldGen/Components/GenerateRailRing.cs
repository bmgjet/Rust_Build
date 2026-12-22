// Ported from Assembly-CSharp. The ring search lives in RingBuilder (shared with GenerateRoadRing); the constants are
// tunables (Tune "rail.ring.*", rail costmap "rail.cost.*") and Multi Island runs it once per island.
using System.Collections.Generic;
using System.Linq;
using RustWorldGen;
using UnityEngine;

public class GenerateRailRing : ProceduralComponent
{
	public const float Width = 4f;

	public const float InnerPadding = 1f;

	public const float OuterPadding = 1f;

	public const float InnerFade = 1f;

	public const float OuterFade = 32f;

	public const float RandomScale = 1f;

	public const float MeshOffset = 0f;

	public const float TerrainOffset = -0.125f;

	private const int MaxDepth = 250000;

	public int MinWorldSize;

	public override void Process(uint seed)
	{
		if (World.Networked || World.Size < Tune.MinSize(MinWorldSize) || !World.Config.AboveGroundRails)
		{
			return;
		}
		int[,] costmap = TerrainPath.CreateRailCostmap(ref seed);
		int length = costmap.GetLength(0);
		IslandMap.ForEach((island, _) =>
		{
			if (island != null && island.Index >= Tune.I("island.rails"))	// Multi Island: only the N largest islands (Index 0 = biggest)
			{
				Debug.Log($"[GenerateRailRing] no ring rail on {island} (only the {Tune.I("island.rails")} largest islands)");
				return;
			}
			int[,] array = IslandMap.MaskCostmap(costmap);
			PathFinder pathFinder = new PathFinder(array);
			foreach (MonumentInfo monument in TerrainMeta.Path.Monuments)
			{
				TerrainPathConnect[] array2 = (from target in monument.GetComponentsInChildren<TerrainPathConnect>(includeInactive: true)
					where target.Type == InfrastructureType.Rail
					select target).ToArray();
				foreach (TerrainPathConnect terrainPathConnect in array2)
				{
					pathFinder.PushPointsAdditional.Add(PathFinder.GetPoint(terrainPathConnect.transform.position, length));
				}
			}
			if (pathFinder.PushPointsAdditional.Count > 0)
			{
				pathFinder.PushDistance = 10;
				pathFinder.PushMultiplier = int.MaxValue;
			}
			var (node10, node11) = island == null
				? RingBuilder.Build(pathFinder, length, RingBuilder.GameNodes(length, Tune.F("rail.ring.inset"), Tune.I("rail.ring.nodes")), pathFinder.IsWalkableWithNeighbours, Tune.I("rail.ring.maxdepth"))
				: RingBuilder.BuildIsland(pathFinder, length, island, pathFinder.IsWalkableWithNeighbours, Tune.I("rail.ring.maxdepth"));
			if (node10 == null)
			{
				Debug.Log($"[GenerateRailRing] no ring rail fits{(island != null ? " on " + island : "")}");
				return;
			}
			List<Vector3> list2 = RingBuilder.Points(node10, length);
			if (island != null)
			{
				Debug.Log($"[GenerateRailRing] ring rail on {island}: {list2.Count} nodes");
			}
			if (list2.Count >= 2)
			{
				PathList pathList = new PathList("Rail " + TerrainMeta.Path.Rails.Count, list2.ToArray());
				pathList.Spline = true;
				pathList.Width = Tune.F("rail.ring.width");
				pathList.InnerPadding = 1f;
				pathList.OuterPadding = 1f;
				pathList.InnerFade = Tune.F("rail.ring.innerfade");
				pathList.OuterFade = Tune.F("rail.ring.outerfade");
				pathList.RandomScale = 1f;
				pathList.MeshOffset = 0f;
				pathList.TerrainOffset = Tune.F("rail.ring.terrainoffset");
				pathList.Topology = 524288;
				pathList.Splat = 128;
				pathList.Start = false;
				pathList.End = false;
				pathList.ProcgenStartNode = node10;
				pathList.ProcgenEndNode = node11;
				pathList.Path.Smoothen(Tune.I("rail.ring.smoothxz"), new Vector3(1f, 0f, 1f));
				pathList.Path.Smoothen(Tune.I("rail.ring.smoothy"), new Vector3(0f, 1f, 0f));
				pathList.Path.Resample(7.5f);
				pathList.Path.RecalculateTangents();
				RailCurveGen.Apply(pathList, "ring", 0, 0, RailCurveGen.Walkable(pathFinder, length), 8f);	// rail51: no hairpins / kinks under rail.curve.minradius (+8 m: sidings and branch lead-ins run up to 8 m inside the ring)
				pathList.AdjustPlacementMap(Tune.F("rail.ring.placement"));
				TerrainMeta.Path.Rails.Add(pathList);
			}
		});
	}
}
