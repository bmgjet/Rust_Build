// rail36: train tunnel density (extra loops between far-apart parts of the network, more exits up to the surface rails)
// and sea rules for tunnels between islands. All of it is off at the default settings (density 0, islands off), so the
// game's layout is unchanged.
//   • Sea cells: a 216 m cell is sea when most of it is below sea level. The tunnel grid has one depth for every cell and
//     the game lowers it until every cell is inside the terrain (IsValidPrefabPlacement), so one cell under deep water
//     pulls the whole network down. Cells over a sea floor deeper than rail.tunnel.seadepth, or further from land than
//     half of rail.tunnel.sealength, are closed; other sea cells cost more than land so tunnels cross at narrow straits.
//   • Loops: tunnel cells with two connections (straights, curves) become T junctions joined by a new tunnel through
//     free cells to another such cell that is close on the map but far along the network.
using System.Collections.Generic;
using RustWorldGen;
using UnityEngine;

public partial class GenerateDungeonGrid
{
	private int[,] r36Sea;   // 0 land, 3 sea that can be crossed, int.MaxValue closed
	private float[,] r36Min;   // lowest ground in each cell
	private bool[,] r36Shut;   // closed by the sea rules on the game's cost map
	private int r36Forced;
	public static string UndergroundRailRebuildLastReport = "";
	public static int UndergroundRailRebuildLoopsAdded, UndergroundRailRebuildCrossed;   // last run: extra loops built, station ends that had to cross closed sea

	private void R36SeaMap(WorldSpaceGrid<Prefab<DungeonGridCell>> g)
	{
		int n = g.CellCount;
		r36Sea = new int[n, n];
		r36Min = new float[n, n];
		TerrainHeightMap hm = TerrainMeta.HeightMap;
		if (hm == null) return;
		float maxDepth = Tune.F("rail.tunnel.seadepth");
		int maxRun = Mathf.Max(1, Mathf.RoundToInt(Tune.F("rail.tunnel.sealength") / CellSize));
		bool[,] sea = new bool[n, n], deep = new bool[n, n];
		for (int x = 0; x < n; x++)
		{
			for (int y = 0; y < n; y++)
			{
				Vector3 c = g.GridToWorldCoords(new Vector2i(x, y));
				int below = 0;
				float min = float.MaxValue;
				for (int i = 0; i < 5; i++)
				{
					for (int j = 0; j < 5; j++)
					{
						Vector3 p = c + new Vector3((i - 2) * CellSize * 0.22f, 0f, (j - 2) * CellSize * 0.22f);
						float h = hm.GetHeight(p);
						if (h < 0f) below++;
						min = Mathf.Min(min, h);
					}
				}
				sea[x, y] = below > 12;
				r36Min[x, y] = min;
				deep[x, y] = sea[x, y] && min < 0f - maxDepth;
			}
		}
		// distance in cells from the nearest land cell (through sea)
		int[,] dist = new int[n, n];
		Queue<Vector2i> q = new Queue<Vector2i>();
		for (int x = 0; x < n; x++)
		{
			for (int y = 0; y < n; y++)
			{
				dist[x, y] = sea[x, y] ? int.MaxValue : 0;
				if (!sea[x, y]) q.Enqueue(new Vector2i(x, y));
			}
		}
		while (q.Count > 0)
		{
			Vector2i v = q.Dequeue();
			foreach (Vector2i d in R36Dirs)
			{
				int nx = v.x + d.x, ny = v.y + d.y;
				if (nx < 0 || ny < 0 || nx >= n || ny >= n || dist[nx, ny] != int.MaxValue) continue;
				dist[nx, ny] = dist[v.x, v.y] + 1;
				q.Enqueue(new Vector2i(nx, ny));
			}
		}
		int closed = 0, open = 0;
		for (int x = 0; x < n; x++)
		{
			for (int y = 0; y < n; y++)
			{
				if (!sea[x, y]) continue;
				bool shut = deep[x, y] || dist[x, y] == int.MaxValue || dist[x, y] * 2 > maxRun + 1;
				r36Sea[x, y] = shut ? int.MaxValue : 3 + Mathf.Clamp(Mathf.RoundToInt(-r36Min[x, y] / 4f), 0, 50);   // shallower crossings first
				if (shut) closed++; else open++;
			}
		}
		UndergroundRailRebuildLastReport = $"sea cells {open} open / {closed} closed (depth ≤ {maxDepth:0} m, crossing ≤ {maxRun} cells)";
	}

	private static readonly Vector2i[] R36Dirs = { new Vector2i(0, 1), new Vector2i(1, 0), new Vector2i(0, -1), new Vector2i(-1, 0) };

	// islands mode: sea rules on the game's path cost map (cells holding a tunnel entrance stay open)
	private void R36ApplySea(int[,] costmap, WorldSpaceGrid<Prefab<DungeonGridCell>> g, List<DungeonGridInfo> entrances)
	{
		if (r36Sea == null) return;
		HashSet<Vector2i> keep = new HashSet<Vector2i>();
		if (entrances != null)
		{
			foreach (DungeonGridInfo e in entrances)
			{
				foreach (TerrainPathConnect c in e.GetComponentsInChildren<TerrainPathConnect>(includeInactive: true))
				{
					Vector2i k = g.WorldToGridCoords(c.transform.position);
					keep.Add(k);
					foreach (Vector2i d in R36Dirs) keep.Add(new Vector2i(k.x + d.x, k.y + d.y));   // the station's two ends
				}
				keep.Add(g.WorldToGridCoords(e.transform.position));
			}
		}
		int n = g.CellCount;
		r36Shut = new bool[n, n];
		r36Forced = 0;
		for (int x = 0; x < n; x++)
		{
			for (int y = 0; y < n; y++)
			{
				if (r36Sea[x, y] == 0 || keep.Contains(new Vector2i(x, y))) continue;
				costmap[x, y] = r36Sea[x, y];
				if (r36Sea[x, y] == int.MaxValue) r36Shut[x, y] = true;
			}
		}
	}

	private static int R36Deg(DungeonGridConnectionHash h) => (h.North ? 1 : 0) + (h.South ? 1 : 0) + (h.West ? 1 : 0) + (h.East ? 1 : 0);

	private static void R36Join(DungeonGridConnectionHash[,] hm, Vector2i a, Vector2i b)
	{
		DungeonGridConnectionHash ha = hm[a.x, a.y], hb = hm[b.x, b.y];
		if (b.x < a.x) { ha.West = true; hb.East = true; }
		if (b.x > a.x) { ha.East = true; hb.West = true; }
		if (b.y < a.y) { ha.South = true; hb.North = true; }
		if (b.y > a.y) { ha.North = true; hb.South = true; }
		hm[a.x, a.y] = ha;
		hm[b.x, b.y] = hb;
	}

	private static bool R36Linked(DungeonGridConnectionHash h, Vector2i d) => (d.x == 1 && h.East) || (d.x == -1 && h.West) || (d.y == 1 && h.North) || (d.y == -1 && h.South);

	// Extra loops (density > 0): returns the number of new tunnels.
	private int R36Loops(WorldSpaceGrid<Prefab<DungeonGridCell>> g, DungeonGridConnectionHash[,] hm, int density, int entrances, ref uint seed)
	{
		int n = g.CellCount;
		bool Station(int x, int y) => g[x, y] != null;
		bool Net(int x, int y) => hm[x, y].Value != 0 || Station(x, y);
		bool NearStation(int x, int y)
		{
			foreach (Vector2i d in R36Dirs)
			{
				int nx = x + d.x, ny = y + d.y;
				if (nx >= 0 && ny >= 0 && nx < n && ny < n && Station(nx, ny)) return true;   // a station's ends stay plain tunnels
			}
			return false;
		}
		bool Cand(int x, int y) => !Station(x, y) && R36Deg(hm[x, y]) == 2 && x > 0 && y > 0 && x < n - 1 && y < n - 1 && !NearStation(x, y);
		// new tunnels never make the network deeper: the whole grid already sits below its lowest cell
		float floor = float.MaxValue;
		for (int x = 0; x < n; x++) for (int y = 0; y < n; y++) if (Net(x, y) && r36Min != null) floor = Mathf.Min(floor, r36Min[x, y]);
		bool islands = Tune.B("rail.tunnel.islands");
		int[,] cost = new int[n, n];
		for (int x = 0; x < n; x++)
		{
			for (int y = 0; y < n; y++)
			{
				bool deeper = r36Min != null && r36Min[x, y] < floor - 0.5f;
				bool shut = islands && r36Sea != null && r36Sea[x, y] == int.MaxValue;
				cost[x, y] = Net(x, y) || deeper || shut ? int.MaxValue : (r36Sea != null && r36Sea[x, y] != 0 ? 3 : 1);
			}
		}
		int noPartner = 0, noPath = 0;
		int target = Mathf.CeilToInt(density * Mathf.Max(1, entrances) / 3f);
		int attempts = target * 8 + 10, added = 0;
		int[,] nd = new int[n, n];
		Queue<Vector2i> q = new Queue<Vector2i>();
		for (int at = 0; at < attempts && added < target; at++)
		{
			List<Vector2i> cands = new List<Vector2i>();
			for (int x = 0; x < n; x++) for (int y = 0; y < n; y++) if (Cand(x, y)) cands.Add(new Vector2i(x, y));
			if (cands.Count < 2) break;
			Vector2i a = cands[SeedRandom.Range(ref seed, 0, cands.Count)];
			// distances along the network from a
			for (int x = 0; x < n; x++) for (int y = 0; y < n; y++) nd[x, y] = int.MaxValue;
			nd[a.x, a.y] = 0;
			q.Clear();
			q.Enqueue(a);
			while (q.Count > 0)
			{
				Vector2i v = q.Dequeue();
				foreach (Vector2i d in R36Dirs)
				{
					int nx = v.x + d.x, ny = v.y + d.y;
					if (nx < 0 || ny < 0 || nx >= n || ny >= n || nd[nx, ny] != int.MaxValue) continue;
					if (!R36Linked(hm[v.x, v.y], d)) continue;
					nd[nx, ny] = nd[v.x, v.y] + 1;
					q.Enqueue(new Vector2i(nx, ny));
				}
			}
			Vector2i best = default;
			float bestScore = float.MinValue;
			foreach (Vector2i b in cands)
			{
				int dm = Mathf.Abs(b.x - a.x) + Mathf.Abs(b.y - a.y);
				if (dm < 2 || dm > 14) continue;
				float along = nd[b.x, b.y] == int.MaxValue ? 1000f : nd[b.x, b.y];
				if (along < dm + 4) continue;
				float score = along - dm + SeedRandom.Value(ref seed) * 4f;
				if (score > bestScore) { bestScore = score; best = b; }
			}
			if (bestScore == float.MinValue) { noPartner++; continue; }
			cost[a.x, a.y] = 1;
			cost[best.x, best.y] = 1;
			PathFinder pf = new PathFinder(cost, diagonals: false);
			PathFinder.Node path = pf.FindPath(new PathFinder.Point(a.x, a.y), new PathFinder.Point(best.x, best.y), 100000);
			cost[a.x, a.y] = int.MaxValue;
			cost[best.x, best.y] = int.MaxValue;
			int len = 0;
			for (PathFinder.Node k = path; k != null; k = k.next) len++;
			int dmb = Mathf.Abs(best.x - a.x) + Mathf.Abs(best.y - a.y);
			if (path == null || len > dmb * 2 + 5) { noPath++; continue; }
			for (PathFinder.Node k = path; k != null && k.next != null; k = k.next)
			{
				R36Join(hm, new Vector2i(k.point.x, k.point.y), new Vector2i(k.next.point.x, k.next.point.y));
				cost[k.next.point.x, k.next.point.y] = int.MaxValue;
			}
			added++;
		}
		UndergroundRailRebuildLoopsAdded = added;
		UndergroundRailRebuildLastReport += (UndergroundRailRebuildLastReport.Length > 0 ? "; " : "") + $"density {density}: {added}/{target} extra loop(s) ({noPartner} without a partner, {noPath} without a way)";
		return added;
	}

	// islands mode: a station whose second end can't loop back inside its island (closed sea all around) would be left open;
	// that one connection may then cross the closed sea (counted in the report)
	private PathFinder.Node R36Relaxed(int[,] costmap, List<PathFinder.Point> from, List<PathFinder.Point> to)
	{
		if (r36Shut == null) return null;
		int n = costmap.GetLength(0);
		int[,] c = (int[,])costmap.Clone();
		for (int x = 0; x < n; x++) for (int y = 0; y < n; y++) if (r36Shut[x, y]) c[x, y] = 400;
		PathFinder.Node r = new PathFinder(c, diagonals: false).FindPathUndirected(from, to, 100000);
		if (r == null) return null;
		r36Forced++;
		// the game's piece pass skips cells it marked int.MaxValue (stations): the crossed cells become normal cells again
		for (PathFinder.Node k = r; k != null; k = k.next)
		{
			if (!r36Shut[k.point.x, k.point.y]) continue;
			r36Shut[k.point.x, k.point.y] = false;
			costmap[k.point.x, k.point.y] = 400;
		}
		return r;
	}

	private void R36AfterPaths(WorldSpaceGrid<Prefab<DungeonGridCell>> g, DungeonGridConnectionHash[,] hm, int entrances, ref uint seed)
	{
		UndergroundRailRebuildCrossed = r36Forced;
		if (r36Forced > 0) UndergroundRailRebuildLastReport += $"; {r36Forced} station end(s) had to cross closed sea";
		int density = Tune.I("rail.tunnel.density");
		if (density > 0) R36Loops(g, hm, density, entrances, ref seed);
	}

	private static int R36UpCount() => 2 + Tune.I("rail.tunnel.density") / 2;
	private static float R36UpSpacing() => 1500f / (1f + Tune.I("rail.tunnel.density") * 0.25f);
}
