using System.Collections.Generic;
using RustWorldGen;
using UnityEngine;

// Game: GenerateRoadRing. The ring search lives in RingBuilder (shared with GenerateRailRing); the constants are
// tunables (Tune "road.ring.*", road costmap "road.cost.*") and Multi Island runs it once per island.
public class GenerateRoadRing : ProceduralComponent
{
	public const float Width = 12f;

	public const float InnerPadding = 1f;

	public const float OuterPadding = 1f;

	public const float InnerFade = 1f;

	public const float OuterFade = 8f;

	public const float RandomScale = 0.75f;

	public const float MeshOffset = 0f;

	public const float TerrainOffset = -0.125f;

	private const int MaxDepth = 250000;

	public int MinWorldSize;

	public override void Process(uint seed)
	{
		if (World.Networked || World.Size < Tune.MinSize(MinWorldSize) || !World.Config.MainRoads)
		{
			return;
		}
		int[,] costmap = TerrainPath.CreateRoadCostmap(ref seed);
		int length = costmap.GetLength(0);
		IslandMap.ForEach((island, _) =>
		{
			if (island != null && island.Index >= Tune.I("island.roads"))	// Multi Island: only the N largest islands (Index 0 = biggest)
			{
				Debug.Log($"[GenerateRoadRing] no ring road on {island} (only the {Tune.I("island.roads")} largest islands)");
				return;
			}
			int[,] array = IslandMap.MaskCostmap(costmap);
			PathFinder pathFinder = new PathFinder(array);
			var (node10, node11) = island == null
				? RingBuilder.Build(pathFinder, length, RingBuilder.GameNodes(length, Tune.F("road.ring.inset"), Tune.I("road.ring.nodes")), pathFinder.IsWalkable, Tune.I("road.ring.maxdepth"))
				: RingBuilder.BuildIsland(pathFinder, length, island, pathFinder.IsWalkable, Tune.I("road.ring.maxdepth"));
			if (node10 == null)
			{
				Debug.Log($"[GenerateRoadRing] no ring road fits{(island != null ? " on " + island : "")}");
				return;
			}
			List<Vector3> list2 = RingBuilder.Points(node10, length);
			if (island != null)
			{
				Debug.Log($"[GenerateRoadRing] ring road on {island}: {list2.Count} nodes");
			}
			if (list2.Count >= 2)
			{
				PathList pathList = new PathList("Road " + TerrainMeta.Path.Roads.Count, list2.ToArray());
				pathList.Spline = true;
				pathList.Width = Tune.F("road.ring.width");
				pathList.InnerPadding = Tune.F("road.ring.innerpadding");
				pathList.OuterPadding = Tune.F("road.ring.outerpadding");
				pathList.InnerFade = Tune.F("road.ring.innerfade");
				pathList.OuterFade = Tune.F("road.ring.outerfade");
				pathList.RandomScale = 0.75f;
				pathList.MeshOffset = 0f;
				pathList.TerrainOffset = Tune.F("road.ring.terrainoffset");
				pathList.Topology = 2048;
				pathList.Splat = 128;
				pathList.Start = false;
				pathList.End = false;
				pathList.ProcgenStartNode = node10;
				pathList.ProcgenEndNode = node11;
				pathList.Path.Smoothen(Tune.I("road.ring.smoothxz"), new Vector3(1f, 0f, 1f));
				pathList.Path.Smoothen(Tune.I("road.ring.smoothy"), new Vector3(0f, 1f, 0f));
				pathList.Path.Resample(7.5f);
				pathList.Path.RecalculateTangents();
				if (Tune.F("road.curve.minradius") > 0f) RailCurveGen.Apply(pathList, "road ring", 0, 0, RailCurveGen.Walkable(pathFinder, length), Tune.F("road.curve.minradius") - Tune.F("rail.curve.minradius"));	// gen58: the ring road's spikes too (out to a point of land and back along itself) become a U across the neck, no bend under rail.curve.minradius
				pathList.AdjustPlacementMap(Tune.F("road.ring.placement"));
				TerrainMeta.Path.AddRoad(pathList);
			}
		});
	}
}
