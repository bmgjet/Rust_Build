using System;
using System.Collections.Generic;
using RustWorldGen;
using UnityEngine;

// Multi-threaded PlaceDecorUniform with the game's result (Coastal Rocks walks every metre of the map): the grid points
// and their random draws are made in order for a batch of rows; the pivot filter and the terrain filter / anchor / check /
// water tests (read-only on the terrain) run on worker threads; then the points are taken in order (footprint check,
// fill, spawn). A spawn changes the terrain around it, so points within reach of a spawn made after the batch was
// evaluated are tested again on this thread (same reach bounds as PlaceCliffsUniform).
public partial class PlaceDecorUniform
{
	private struct DecorPoint
	{
		public float X, Z, NormX, NormZ, Roll;
		public Prefab Prefab;
		public bool Ok;   // passed everything but the footprint check (as of the worker pass)
		public Vector3 Pos, Scale;
		public Quaternion Rot;
	}

	private void ProcessPar(Prefab[] array, TerrainHeightMap heightMap, float x, float z, float num, float num2, uint seed)
	{
		float reachCheck = 0f;
		var warm = new HashSet<Prefab>(ReferenceEqualityComparer.Instance);
		foreach (Prefab p in array)
		{
			if (!warm.Add(p)) continue;
			p.WarmCaches();
			reachCheck = Mathf.Max(reachCheck, PlaceCliffsUniform.CheckReach(p));
		}
		float margin = PlaceCliffsUniform.CellMargin();
		var spawned = new List<(Vector3 pos, float r)>();
		var points = new List<DecorPoint>();
		int want = 1 << 16;
		void Flush()
		{
			int n = points.Count;
			if (n == 0) return;
			DecorPoint[] pts = points.ToArray();
			Par.Ranges(n, (a, b) => { for (int i = a; i < b; i++) Test(ref pts[i], heightMap); });
			spawned.Clear();
			for (int i = 0; i < n; i++)
			{
				ref DecorPoint pt = ref pts[i];
				bool stale = false;
				foreach (var (sp, r) in spawned)
				{
					float dx = sp.x - pt.X, dz = sp.z - pt.Z, d = r + reachCheck + margin;
					if (dx * dx + dz * dz <= d * d) { stale = true; break; }
				}
				if (stale) Test(ref pt, heightMap);
				if (!pt.Ok || !pt.Prefab.CheckTerrainFootprint(pt.Pos, pt.Rot, pt.Scale)) continue;
				pt.Prefab.FillTerrainFootprint(pt.Pos, pt.Rot, pt.Scale);
				World.AddPrefab("Decor", pt.Prefab, pt.Pos, pt.Rot, pt.Scale);
				spawned.Add((pt.Pos, PlaceCliffsUniform.ModifyReach(pt.Prefab, pt.Scale)));
			}
			points.Clear();
		}
		for (float num3 = z; num3 < num2; num3 += ObjectDistance)
		{
			for (float num4 = x; num4 < num; num4 += ObjectDistance)
			{
				float x2 = num4 + SeedRandom.Range(ref seed, 0f - ObjectDithering, ObjectDithering);
				float z2 = num3 + SeedRandom.Range(ref seed, 0f - ObjectDithering, ObjectDithering);
				float num5 = SeedRandom.Value(ref seed);
				Prefab random = array.GetRandom(ref seed);
				if (!RustWorldGen.BrushArea.Inside(x2, z2)) continue;   // editor Cliff brush
				points.Add(new DecorPoint { X = x2, Z = z2, NormX = TerrainMeta.NormalizeX(x2), NormZ = TerrainMeta.NormalizeZ(z2), Roll = num5, Prefab = random });
			}
			if (points.Count >= want) Flush();
		}
		Flush();
	}

	// the game's per-point tests up to (not including) the footprint check
	private void Test(ref DecorPoint pt, TerrainHeightMap heightMap)
	{
		pt.Ok = false;
		if ((FilterMode & SpawnFilterMode.PivotPoint) != 0)
		{
			float factor = Filter.GetFactor(pt.NormX, pt.NormZ);
			if (factor * factor < pt.Roll)
			{
				return;
			}
		}
		Prefab random = pt.Prefab;
		float height = heightMap.GetHeight(pt.NormX, pt.NormZ);
		Vector3 pos = new Vector3(pt.X, height, pt.Z);
		Quaternion rot = random.Object.transform.localRotation;
		Vector3 scale = random.Object.transform.localScale;
		random.ApplyDecorComponents(ref pos, ref rot, ref scale);
		if (random.ApplyTerrainFilters(pos, rot, scale) && random.ApplyTerrainAnchors(ref pos, rot, scale, AnchorMode, ((FilterMode & SpawnFilterMode.TerrainAnchorPoints) != 0) ? Filter : null) && random.ApplyTerrainChecks(pos, rot, scale, ((FilterMode & SpawnFilterMode.TerrainCheckPoints) != 0) ? Filter : null) && random.ApplyWaterChecks(pos, rot, scale) && random.ApplyEnvironmentVolumeChecks(pos, rot, scale) && IsValidLocation(pos, rot, scale))
		{
			pt.Ok = true;
			pt.Pos = pos;
			pt.Rot = rot;
			pt.Scale = scale;
		}
	}
}
