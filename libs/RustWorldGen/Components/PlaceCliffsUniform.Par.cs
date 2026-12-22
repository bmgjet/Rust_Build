using System;
using System.Collections.Generic;
using RustWorldGen;
using UnityEngine;

// Multi-threaded PlaceCliffsUniform with the game's result: grid points and their random draws are made in order; the
// rotation search of every prefab at a point (the expensive part, read-only on the terrain) runs on worker threads per
// row; the points are then taken in order (pivot filter, prefab sort, footprint check, spawn). A spawn changes the
// terrain (placements, modifiers, footprint fill) around it, so points of the row within reach of a spawn made after the
// row was evaluated are searched again on this thread, against the changed terrain.
public partial class PlaceCliffsUniform
{
	private struct CliffFit
	{
		public bool Ok;
		public Vector3 Pos;
		public Quaternion Rot;
		public Vector3 Scale;
	}

	private struct CliffPoint
	{
		public float X, Z, NormX, NormZ, Roll;
		public bool Evaluated;
	}

	private void ProcessPar(Prefab[] array, TerrainHeightMap heightMap, float x, float z, float num, float num2, uint seed)
	{
		// one rotation search per distinct prefab (Prefab.Load repeats a prefab by its spawn probability)
		var unique = new List<Prefab>();
		var slotOf = new Dictionary<Prefab, int>(ReferenceEqualityComparer.Instance);
		var byName = new Dictionary<string, int>(StringComparer.Ordinal);
		foreach (Prefab p in array)
		{
			if (!byName.TryGetValue(p.Name, out int slot))
			{
				slot = unique.Count;
				byName[p.Name] = slot;
				unique.Add(p);
				p.WarmCaches();
			}
			slotOf[p] = slot;
		}
		int np = unique.Count;
		float reachCheck = 0f;
		foreach (Prefab p in unique) reachCheck = Mathf.Max(reachCheck, CheckReach(p));
		float margin = CellMargin();
		var spawned = new List<(Vector3 pos, float r)>();
		var points = new List<CliffPoint>();
		var fits = new CliffFit[0];
		int pending = 0, want = Par.Count / 2;
		// worker pass over the collected points (rows), then the points in order
		void Flush()
		{
			int n = points.Count;
			if (n == 0) return;
			if (fits.Length < n * np) fits = new CliffFit[n * np];
			var pts = points.ToArray();
			CliffFit[] f = fits;
			Par.For(0, n * np, k =>
			{
				int i = k / np;
				if (pts[i].Evaluated) f[k] = Search(unique[k % np], pts[i].X, pts[i].Z, heightMap.GetHeight(pts[i].NormX, pts[i].NormZ));
			});
			spawned.Clear();
			for (int i = 0; i < n; i++)
			{
				ref CliffPoint pt = ref pts[i];
				array.BubbleSort();
				if (!PivotOk(pt))
				{
					continue;
				}
				// stale if the terrain around this point changed after the worker pass (or the point was not searched)
				bool stale = !pt.Evaluated;
				foreach (var (sp, r) in spawned)
				{
					float dx = sp.x - pt.X, dz = sp.z - pt.Z, d = r + reachCheck + margin;
					if (dx * dx + dz * dz <= d * d) { stale = true; break; }
				}
				float height = stale ? heightMap.GetHeight(pt.NormX, pt.NormZ) : 0f;
				foreach (Prefab prefab in array)
				{
					CliffFit fit = stale ? SearchPar(prefab, pt.X, pt.Z, height) : f[i * np + slotOf[prefab]];
					if (!fit.Ok)
					{
						continue;
					}
					Quaternion rot2 = Quaternion.Euler(fit.Rot.eulerAngles);
					if (prefab.CheckTerrainFootprint(fit.Pos, rot2, fit.Scale))
					{
						prefab.FillTerrainFootprint(fit.Pos, rot2, fit.Scale);
						prefab.SpawnedCount++;
						World.AddPrefab("Decor", prefab, fit.Pos, fit.Rot, fit.Scale);
						spawned.Add((fit.Pos, ModifyReach(prefab, fit.Scale)));
						break;
					}
				}
			}
			points.Clear();
			pending = 0;
		}
		for (int num3 = 128; num3 > 0; num3 /= 2)
		{
			float num4 = ObjectDistance * (float)num3;
			for (float num5 = z; num5 < num2; num5 += num4)
			{
				for (float num6 = x; num6 < num; num6 += num4)
				{
					float x2 = num6 + SeedRandom.Range(ref seed, 0f - ObjectDithering, ObjectDithering);
					float z2 = num5 + SeedRandom.Range(ref seed, 0f - ObjectDithering, ObjectDithering);
					float num7 = SeedRandom.Value(ref seed);
					if (!RustWorldGen.BrushArea.Inside(x2, z2)) continue;   // editor Cliff brush
					var cp = new CliffPoint { X = x2, Z = z2, NormX = TerrainMeta.NormalizeX(x2), NormZ = TerrainMeta.NormalizeZ(z2), Roll = num7 };
					cp.Evaluated = PivotOk(cp);   // against the terrain as of the last flush; rechecked in order
					if (cp.Evaluated) pending++;
					points.Add(cp);
				}
				if (pending >= want) Flush();
			}
			Flush();
		}
	}

	private bool PivotOk(in CliffPoint pt)
	{
		if ((FilterMode & SpawnFilterMode.PivotPoint) == 0)
		{
			return true;
		}
		float factor = Filter.GetFactor(pt.NormX, pt.NormZ);
		return !(factor * factor < pt.Roll);
	}

	// the game's rotation search of one prefab at one point (highest valid anchor height wins)
	private CliffFit Search(Prefab prefab, float x2, float z2, float height)
	{
		Vector3 pos = new Vector3(x2, height, z2);
		Quaternion rot = prefab.Object.transform.localRotation;
		Vector3 scale = prefab.Object.transform.localScale;
		CliffFit r = default;
		prefab.ApplyDecorComponents(ref pos, ref rot, ref scale);
		for (int j = min_rotation_z; j <= max_rotation_z; j += rotation_delta_z)
		{
			for (int k = min_rotation_x; k <= max_rotation_x; k += rotation_delta_x)
			{
				for (int l = -1; l <= 1; l += 2)
				{
					for (int m = -1; m <= 1; m += 2)
					{
						Vector3 pos2 = pos;
						Quaternion quaternion = rot * Quaternion.Euler(m * k, 0f, l * j);
						Vector3 vector2 = scale;
						if (prefab.ApplyTerrainFilters(pos2, quaternion, vector2) && prefab.ApplyTerrainAnchors(ref pos2, quaternion, vector2, AnchorMode, ((FilterMode & SpawnFilterMode.TerrainAnchorPoints) != 0) ? Filter : null) && prefab.ApplyTerrainChecks(pos2, quaternion, vector2, ((FilterMode & SpawnFilterMode.TerrainCheckPoints) != 0) ? Filter : null) && prefab.ApplyWaterChecks(pos2, quaternion, vector2) && prefab.ApplyEnvironmentVolumeChecks(pos2, quaternion, vector2) && (!r.Ok || r.Pos.y < pos2.y))
						{
							r.Ok = true;
							r.Pos = pos2;
							r.Rot = quaternion;
							r.Scale = vector2;
						}
					}
				}
			}
		}
		return r;
	}

	// Search with the rotations on worker threads (a stale point is searched on the ordered pass, one at a time): the
	// candidates are then taken in the game's loop order, so the first highest one wins as in Search.
	private CliffFit[] rotFits = new CliffFit[0];
	private CliffFit SearchPar(Prefab prefab, float x2, float z2, float height)
	{
		Vector3 pos = new Vector3(x2, height, z2);
		Quaternion rot = prefab.Object.transform.localRotation;
		Vector3 scale = prefab.Object.transform.localScale;
		prefab.ApplyDecorComponents(ref pos, ref rot, ref scale);
		int nj = (max_rotation_z - min_rotation_z) / rotation_delta_z + 1, nk = (max_rotation_x - min_rotation_x) / rotation_delta_x + 1, n = nj * nk * 4;
		if (rotFits.Length < n) rotFits = new CliffFit[n];
		CliffFit[] c = rotFits;
		SpawnFilter anchorFilter = ((FilterMode & SpawnFilterMode.TerrainAnchorPoints) != 0) ? Filter : null, checkFilter = ((FilterMode & SpawnFilterMode.TerrainCheckPoints) != 0) ? Filter : null;
		Par.For(0, n, q =>
		{
			int j = min_rotation_z + q / (nk * 4) * rotation_delta_z, k = min_rotation_x + q / 4 % nk * rotation_delta_x, l = (q & 2) == 0 ? -1 : 1, m = (q & 1) == 0 ? -1 : 1;
			Vector3 pos2 = pos;
			Quaternion quaternion = rot * Quaternion.Euler(m * k, 0f, l * j);
			Vector3 vector2 = scale;
			c[q] = prefab.ApplyTerrainFilters(pos2, quaternion, vector2) && prefab.ApplyTerrainAnchors(ref pos2, quaternion, vector2, AnchorMode, anchorFilter) && prefab.ApplyTerrainChecks(pos2, quaternion, vector2, checkFilter) && prefab.ApplyWaterChecks(pos2, quaternion, vector2) && prefab.ApplyEnvironmentVolumeChecks(pos2, quaternion, vector2)
				? new CliffFit { Ok = true, Pos = pos2, Rot = quaternion, Scale = vector2 } : default;
		});
		CliffFit r = default;
		for (int q = 0; q < n; q++)
			if (c[q].Ok && (!r.Ok || r.Pos.y < c[q].Pos.y)) r = c[q];
		return r;
	}

	// ---- reach of the terrain reads of a candidate and of the terrain writes of a spawn (generous bounds) ----
	static float XZ(Vector3 v) => Mathf.Sqrt(v.x * v.x + v.z * v.z);
	static float MaxC(Vector3 v) => Mathf.Max(Mathf.Abs(v.x), Mathf.Max(Mathf.Abs(v.y), Mathf.Abs(v.z)));

	internal static float CellMargin()
	{
		int res = int.MaxValue;
		if (TerrainMeta.HeightMap != null) res = Math.Min(res, TerrainMeta.HeightMap.res);
		if (TerrainMeta.SplatMap != null) res = Math.Min(res, TerrainMeta.SplatMap.res);
		if (TerrainMeta.TopologyMap != null) res = Math.Min(res, TerrainMeta.TopologyMap.res);
		if (TerrainMeta.BiomeMap != null) res = Math.Min(res, TerrainMeta.BiomeMap.res);
		if (TerrainMeta.AlphaMap != null) res = Math.Min(res, TerrainMeta.AlphaMap.res);
		if (TerrainMeta.WaterMap != null) res = Math.Min(res, TerrainMeta.WaterMap.res);
		if (TerrainMeta.PlacementMap != null) res = Math.Min(res, TerrainMeta.PlacementMap.res);
		float cell = res == int.MaxValue || res <= 0 ? 4f : TerrainMeta.Size.x / res;
		return 4f * cell + 8f;
	}

	internal static float CheckReach(Prefab p)
	{
		float s = MaxC(p.Object.transform.localScale), off = 0f;
		foreach (DecorComponent d in p.Attribute.FindAll<DecorComponent>(p.ID))
		{
			if (d is DecorScale ds) s *= Mathf.Max(1f, MaxC(ds.MaxScale));
			if (d is DecorOffset dof) off += Mathf.Max(MaxC(dof.MinOffset), MaxC(dof.MaxOffset));
		}
		float r = 0f;
		foreach (TerrainAnchor a in p.Attribute.FindAll<TerrainAnchor>(p.ID)) r = Mathf.Max(r, XZ(a.worldPosition) * s + a.Radius + a.Extents * s);
		foreach (TerrainCheck c in p.Attribute.FindAll<TerrainCheck>(p.ID)) r = Mathf.Max(r, XZ(c.worldPosition) * s + c.Extents * s);
		foreach (TerrainFilter f in p.Attribute.FindAll<TerrainFilter>(p.ID)) r = Mathf.Max(r, XZ(f.worldPosition) * s + f.CheckTopologyRadius);
		foreach (WaterCheck w in p.Attribute.FindAll<WaterCheck>(p.ID)) r = Mathf.Max(r, XZ(w.worldPosition) * s);
		return 1.5f * (r + off * s);
	}

	internal static float ModifyReach(Prefab p, Vector3 scale)
	{
		float s = MaxC(scale), r = 0f;
		foreach (TerrainPlacement t in p.Attribute.FindAll<TerrainPlacement>(p.ID)) r = Mathf.Max(r, (XZ(t.worldPosition) + XZ(t.offset) + t.extents.magnitude) * s);
		foreach (TerrainModifier t in p.Attribute.FindAll<TerrainModifier>(p.ID)) r = Mathf.Max(r, XZ(t.worldPosition) * s + (t.Radius + t.Fade) * s);
		TerrainFootprint fp = p.Attribute.Find<TerrainFootprint>(p.ID);
		if (fp != null)
		{
			float ring = XZ(fp.Center);
			foreach (Vector3 v in fp.Ring) ring = Mathf.Max(ring, XZ(v));
			r = Mathf.Max(r, ring * s + fp.RimWidth + fp.Feather + 4f);
		}
		return 1.5f * r;
	}
}
