using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// MeshCollider for the procedural road/river collision meshes (GenerateRoadMeshes/GenerateRiverMeshes). Same
/// results as the shim MeshCollider (two-sided triangle raycast, nearest hit), but vertical rays (the only ones
/// AddToHeightMap/AddToWaterMap/RaycastWaterColliders cast) are answered from an XZ grid of world-space triangles
/// instead of testing every triangle per heightmap cell.
/// </summary>
public class PathMeshCollider : MeshCollider
{
	const float CellSize = 4f;

	Mesh cachedMesh;
	Vector3 cachedPosition;
	Vector3[] worldTris;   // 3 per triangle
	float gridMinX, gridMinZ;
	int gridW, gridH;
	List<int>[] cells;

	public override bool Raycast(Ray ray, out RaycastHit hit, float maxDistance)
	{
		Vector3 d = ray.direction;
		if (Math.Abs(d.x) > 1e-6f || Math.Abs(d.z) > 1e-6f || d.y >= 0f)
		{
			return base.Raycast(ray, out hit, maxDistance);
		}
		hit = default;
		if (sharedMesh == null || sharedMesh.vertexCount == 0)
		{
			return false;
		}
		EnsureGrid();
		int cx = (int)Math.Floor((ray.origin.x - gridMinX) / CellSize);
		int cz = (int)Math.Floor((ray.origin.z - gridMinZ) / CellSize);
		if (cx < 0 || cz < 0 || cx >= gridW || cz >= gridH)
		{
			return false;
		}
		List<int> cell = cells[cz * gridW + cx];
		if (cell == null)
		{
			return false;
		}
		float best = maxDistance;
		bool any = false;
		foreach (int t in cell)
		{
			Vector3 a = worldTris[t * 3], b = worldTris[t * 3 + 1], c = worldTris[t * 3 + 2];
			if (RayTriangle(ray, a, b, c, out float dist) && dist <= best)
			{
				best = dist;
				any = true;
				hit.normal = Vector3.Cross(b - a, c - a).normalized;
			}
		}
		if (!any)
		{
			return false;
		}
		hit.distance = best;
		hit.point = ray.GetPoint(best);
		hit.collider = this;
		return true;
	}

	void EnsureGrid()
	{
		if (cells != null && ReferenceEquals(cachedMesh, sharedMesh) && cachedPosition == transform.position)
		{
			return;
		}
		cachedMesh = sharedMesh;
		cachedPosition = transform.position;
		Matrix4x4 l2w = transform.localToWorldMatrix;
		Vector3[] v = sharedMesh.vertices;
		int[] tri = sharedMesh.triangles;
		int n = tri.Length / 3;
		worldTris = new Vector3[n * 3];
		float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
		for (int i = 0; i < n * 3; i++)
		{
			Vector3 p = l2w.MultiplyPoint3x4(v[tri[i]]);
			worldTris[i] = p;
			minX = Math.Min(minX, p.x); maxX = Math.Max(maxX, p.x);
			minZ = Math.Min(minZ, p.z); maxZ = Math.Max(maxZ, p.z);
		}
		gridMinX = minX - 0.01f;
		gridMinZ = minZ - 0.01f;
		gridW = Math.Max(1, (int)Math.Ceiling((maxX + 0.01f - gridMinX) / CellSize));
		gridH = Math.Max(1, (int)Math.Ceiling((maxZ + 0.01f - gridMinZ) / CellSize));
		cells = new List<int>[gridW * gridH];
		for (int t = 0; t < n; t++)
		{
			Vector3 a = worldTris[t * 3], b = worldTris[t * 3 + 1], c = worldTris[t * 3 + 2];
			int x0 = (int)Math.Floor((Math.Min(a.x, Math.Min(b.x, c.x)) - gridMinX) / CellSize);
			int x1 = (int)Math.Floor((Math.Max(a.x, Math.Max(b.x, c.x)) - gridMinX) / CellSize);
			int z0 = (int)Math.Floor((Math.Min(a.z, Math.Min(b.z, c.z)) - gridMinZ) / CellSize);
			int z1 = (int)Math.Floor((Math.Max(a.z, Math.Max(b.z, c.z)) - gridMinZ) / CellSize);
			for (int z = Math.Max(0, z0); z <= Math.Min(gridH - 1, z1); z++)
			{
				for (int x = Math.Max(0, x0); x <= Math.Min(gridW - 1, x1); x++)
				{
					(cells[z * gridW + x] ??= new List<int>()).Add(t);
				}
			}
		}
	}

	static bool RayTriangle(Ray r, Vector3 a, Vector3 b, Vector3 c, out float t)
	{
		t = 0f;
		Vector3 e1 = b - a, e2 = c - a, p = Vector3.Cross(r.direction, e2);
		float det = Vector3.Dot(e1, p);
		if (Math.Abs(det) < 1e-9f) return false;
		float inv = 1f / det;
		Vector3 s = r.origin - a;
		float u = Vector3.Dot(s, p) * inv;
		if (u < 0f || u > 1f) return false;
		Vector3 q = Vector3.Cross(s, e1);
		float vv = Vector3.Dot(r.direction, q) * inv;
		if (vv < 0f || u + vv > 1f) return false;
		t = Vector3.Dot(e2, q) * inv;
		return t >= 0f;
	}
}

/// <summary>
/// WaterLevel.RaycastWaterColliders: the game raycasts layer "Water" (mask 16) from the top of the terrain. The
/// physics-free port tests the generated river mesh colliders (RiverInfo objects of GenerateRiverMeshes); water
/// colliders inside monument prefabs (lakes, ponds) are not raycastable here.
/// </summary>
public static class RoadsWaterLevel
{
	public static float RaycastWaterColliders(Vector3 pos)
	{
		Ray ray = new Ray(pos.WithY(TerrainMeta.Max.y), Vector3.down);
		float maxDistance = TerrainMeta.Size.y;
		float best = float.MaxValue;
		bool any = false;
		if (TerrainMeta.Path != null)
		{
			foreach (RiverInfo river in TerrainMeta.Path.RiverObjs)
			{
				if (river == null || river.gameObject.layer != 4)
				{
					continue;
				}
				Collider collider = river.GetComponent<Collider>();
				if (collider == null)
				{
					continue;
				}
				Bounds b = collider.bounds;
				if (pos.x < b.min.x || pos.x > b.max.x || pos.z < b.min.z || pos.z > b.max.z)
				{
					continue;
				}
				if (collider.Raycast(ray, out RaycastHit hit, maxDistance) && hit.distance < best)
				{
					best = hit.distance;
					any = true;
				}
			}
		}
		if (!any)
		{
			return WaterSystem.OceanLevel;
		}
		return ray.GetPoint(best).y;
	}
}
