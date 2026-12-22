using System;
using System.Collections.Generic;
using UnityEngine;

// Ported from Assembly-CSharp (PathMeshTemplate + PathList.CreateMeshTemplates/CreateMesh/MeshObject).
// The game writes into Mesh.MeshDataArray (jobs); here the same vertex math fills plain arrays of the shim Mesh.
// PathList.CreateMesh/MeshObject live in PathListMesh (extension) because PathList.cs is shared library code;
// call sites read exactly like the game's: path.CreateMesh(meshes, ...).

/// <summary>Stand-in for the Facepunch MeshCache.Data the templates read (positions/normals/tangents/uv/triangles/bounds).</summary>
public class RoadsStub_MeshCacheData
{
	public Mesh mesh;
	public Vector3[] vertices;
	public Vector3[] normals;
	public Vector4[] tangents;
	public Vector2[] uv;
	public int[] triangles;
	public Bounds bounds;

	public static RoadsStub_MeshCacheData Get(Mesh mesh)
	{
		int n = mesh.vertices.Length;
		return new RoadsStub_MeshCacheData
		{
			mesh = mesh,
			vertices = mesh.vertices,
			normals = mesh.normals != null && mesh.normals.Length == n ? mesh.normals : new Vector3[n],
			tangents = mesh.tangents != null && mesh.tangents.Length == n ? mesh.tangents : new Vector4[n],
			uv = mesh.uv != null && mesh.uv.Length == n ? mesh.uv : new Vector2[n],
			triangles = mesh.triangles,
			bounds = mesh.bounds,
		};
	}
}

public class PathMeshTemplate
{
	private static Quaternion rot90 = Quaternion.Euler(0f, 90f, 0f);

	public RoadsStub_MeshCacheData[] srcData;

	public float normalSmoothing;

	public bool snapToTerrain;

	public bool snapStartToTerrain;

	public bool snapEndToTerrain;

	public bool scaleWidthWithLength;

	public bool topAligned;

	public int roundVertices;

	public PathList PathList;

	public TerrainHeightMap heightmap;

	public Vector3 Position;

	public Vector3 origin;

	public int stepIndex;

	public int segmentCount;

	public float stepSize;

	public Mesh[] outputMeshes;

	public void Generate()
	{
		GenerateCertainLODs();
	}

	public void GenerateCertainLODs(params int[] filter)
	{
		for (int i = 0; i < outputMeshes.Length; i++)
		{
			if (filter == null || filter.Length == 0 || Array.IndexOf(filter, i) != -1)
			{
				outputMeshes[i] = new Mesh();
			}
		}
		GenerateImpl();
		for (int i = 0; i < outputMeshes.Length; i++)
		{
			outputMeshes[i]?.RecalculateBounds();
		}
	}

	private void GenerateImpl()
	{
		Bounds bounds = srcData[srcData.Length - 1].bounds;
		Vector3 min = bounds.min;
		Vector3 size = bounds.size;
		float randomScale = PathList.RandomScale;
		float meshOffset = PathList.MeshOffset;
		float baseRadius = PathList.Width * 0.5f;
		for (int i = 0; i < srcData.Length; i++)
		{
			if (outputMeshes[i] == null)
			{
				continue;
			}
			RoadsStub_MeshCacheData data = srcData[i];
			int num = data.vertices.Length;
			int num2 = data.triangles.Length;
			int num3 = segmentCount * num;
			int indexCount = segmentCount * num2;
			Vector3[] vertexData = new Vector3[num3];
			Vector3[] vertexData2 = new Vector3[num3];
			Vector4[] vertexData3 = new Vector4[num3];
			Vector2[] vertexData4 = new Vector2[num3];
			int[] indexData = new int[indexCount];
			for (int j = 0; j < segmentCount; j++)
			{
				float num4 = (float)(stepIndex + j) * stepSize;
				int num5 = j * num;
				int num6 = j * num2;
				for (int k = 0; k < num; k++)
				{
					Vector2 value = data.uv[k];
					Vector3 vector = data.vertices[k];
					Vector3 vector2 = data.normals[k];
					Vector4 value2 = data.tangents[k];
					float t = (vector.x - min.x) / size.x;
					float num7 = vector.y - min.y;
					if (topAligned)
					{
						num7 -= size.y;
					}
					float num8 = (vector.z - min.z) / size.z;
					float num9 = num4 + num8 * stepSize;
					Vector3 obj = (PathList.Spline ? PathList.Path.GetPointCubicHermite(num9) : PathList.Path.GetPoint(num9));
					Vector3 tangent = PathList.Path.GetTangent(num9);
					Vector3 normalized = tangent.XZ3D().normalized;
					Vector3 vector3 = rot90 * normalized;
					Vector3 vector4 = Vector3.Cross(tangent, vector3);
					Quaternion quaternion = Quaternion.LookRotation(normalized, vector4);
					float radius = PathList.GetRadius(num9, PathList.Path.Length, baseRadius, randomScale, scaleWidthWithLength);
					Vector3 vector5 = obj - vector3 * radius;
					Vector3 vector6 = obj + vector3 * radius;
					if (snapToTerrain)
					{
						vector5.y = heightmap.GetHeight(vector5);
						vector6.y = heightmap.GetHeight(vector6);
					}
					vector5 += vector4 * meshOffset;
					vector6 += vector4 * meshOffset;
					vector = Vector3.Lerp(vector5, vector6, t);
					if ((snapStartToTerrain && num9 < 0.1f) || (snapEndToTerrain && num9 > PathList.Path.Length - 0.1f))
					{
						vector.y = heightmap.GetHeight(vector);
					}
					else
					{
						vector.y += num7;
					}
					vector -= origin;
					vector2 = quaternion * vector2;
					Vector3 vector7 = new Vector3(value2.x, value2.y, value2.z);
					vector7 = quaternion * vector7;
					value2 = new Vector4(vector7.x, vector7.y, vector7.z, value2.w);
					if (normalSmoothing > 0f)
					{
						vector2 = Vector3.Slerp(vector2, Vector3.up, normalSmoothing);
					}
					if (roundVertices > 0)
					{
						vector.x = (float)Math.Round(vector.x, roundVertices);
						vector.y = (float)Math.Round(vector.y, roundVertices);
						vector.z = (float)Math.Round(vector.z, roundVertices);
					}
					vertexData[num5 + k] = vector;
					vertexData2[num5 + k] = vector2;
					vertexData3[num5 + k] = value2;
					vertexData4[num5 + k] = value;
				}
				for (int l = 0; l < num2; l++)
				{
					indexData[num6 + l] = num5 + data.triangles[l];
				}
			}
			Mesh mesh = outputMeshes[i];
			mesh.vertices = vertexData;
			mesh.normals = vertexData2;
			mesh.tangents = vertexData3;
			mesh.uv = vertexData4;
			mesh.triangles = indexData;
		}
	}
}

/// <summary>PathList.CreateMeshTemplates / CreateMesh / MeshObject (mesh builders trimmed from the shared PathList port).</summary>
public static class PathListMesh
{
	public class MeshObject
	{
		public Vector3 Position;

		public Mesh[] Meshes;
	}

	public static List<PathMeshTemplate> CreateMeshTemplates(this PathList path, Mesh[] meshes, float normalSmoothing, bool snapToTerrain, bool snapStartToTerrain, bool snapEndToTerrain, bool scaleWidthWithLength = false, bool topAligned = false, int roundVertices = 0)
	{
		RoadsStub_MeshCacheData[] array = new RoadsStub_MeshCacheData[meshes.Length];
		for (int i = 0; i < meshes.Length; i++)
		{
			array[i] = RoadsStub_MeshCacheData.Get(meshes[i]);
		}
		Bounds bounds = meshes[^1].bounds;
		float num = path.Width / bounds.size.x;
		List<PathMeshTemplate> list = new List<PathMeshTemplate>();
		int num2 = (int)(path.Path.Length / (num * bounds.size.z));
		int num3 = 5;
		float num4 = path.Path.Length / (float)num2;
		TerrainHeightMap heightMap = TerrainMeta.HeightMap;
		for (int j = 0; j < num2; j += num3)
		{
			float distance = (float)j * num4 + 0.5f * (float)num3 * num4;
			Vector3 vector = (path.Spline ? path.Path.GetPointCubicHermite(distance) : path.Path.GetPoint(distance));
			int segmentCount = Math.Min(num3, num2 - j);
			PathMeshTemplate item = new PathMeshTemplate
			{
				srcData = array,
				normalSmoothing = normalSmoothing,
				snapToTerrain = snapToTerrain,
				snapStartToTerrain = snapStartToTerrain,
				snapEndToTerrain = snapEndToTerrain,
				scaleWidthWithLength = scaleWidthWithLength,
				topAligned = topAligned,
				roundVertices = roundVertices,
				PathList = path,
				heightmap = heightMap,
				Position = vector,
				origin = vector,
				stepIndex = j,
				segmentCount = segmentCount,
				stepSize = num4,
				outputMeshes = new Mesh[array.Length]
			};
			list.Add(item);
		}
		return list;
	}

	public static List<MeshObject> CreateMesh(this PathList path, Mesh[] meshes, float normalSmoothing, bool snapToTerrain, bool snapStartToTerrain, bool snapEndToTerrain, bool scaleWidthWithLength = false, bool topAligned = false, int roundVertices = 0)
		=> CreateMeshLODs(path, meshes, null, normalSmoothing, snapToTerrain, snapStartToTerrain, snapEndToTerrain, scaleWidthWithLength, topAligned, roundVertices);

	/// <summary>
	/// CreateMesh restricted to some LODs (PathMeshTemplate.GenerateCertainLODs); the others stay null. Collision
	/// only uses Meshes[0], so the generator builds just LOD0 (vertex math identical to CreateMesh).
	/// </summary>
	public static List<MeshObject> CreateMeshLODs(this PathList path, Mesh[] meshes, int[] lods, float normalSmoothing, bool snapToTerrain, bool snapStartToTerrain, bool snapEndToTerrain, bool scaleWidthWithLength = false, bool topAligned = false, int roundVertices = 0)
	{
		List<MeshObject> list = new List<MeshObject>();
		if (meshes.Length == 0)
		{
			return list;
		}
		foreach (PathMeshTemplate item in path.CreateMeshTemplates(meshes, normalSmoothing, snapToTerrain, snapStartToTerrain, snapEndToTerrain, scaleWidthWithLength, topAligned, roundVertices))
		{
			item.GenerateCertainLODs(lods ?? Array.Empty<int>());
			list.Add(new MeshObject
			{
				Meshes = item.outputMeshes,
				Position = item.Position
			});
		}
		return list;
	}
}
