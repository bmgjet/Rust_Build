using UnityEngine;

// Ported from Assembly-CSharp. Only the saved-data side is kept: per road (Hierarchy < 2) the PathList.CreateMesh
// collision chunks get a MeshCollider + AddToHeightMap, which ProcessProceduralObjects bakes into the height map
// (road surface lift). Visual meshes/materials are not built, so only LOD0 (Meshes[0], the collider mesh) is
// generated; the bounds still come from the last LOD exactly as in CreateMesh. The template mesh references of
// the world setup prefab cannot be resolved from the step parameters, so the embedded road_9x18_asphalt LODs are used.
public class GenerateRoadMeshes : ProceduralComponent
{
	public const float NormalSmoothing = 0f;

	public const bool SnapToTerrain = true;

	public Mesh RoadMesh;

	public Mesh[] RoadMeshes;

	public Material RoadMaterial;

	public Material RoadRingMaterial;

	public PhysicsMaterial RoadPhysicMaterial;

	public override bool RunOnCache => true;

	public override void Process(uint seed)
	{
		if (RoadMeshes == null || RoadMeshes.Length == 0 || System.Array.Exists(RoadMeshes, m => m == null || m.vertexCount == 0))
		{
			RoadMeshes = PathMeshAssets.RoadMeshes;
		}
		foreach (PathList road in TerrainMeta.Path.Roads)
		{
			if (road.Hierarchy >= 2)
			{
				continue;
			}
			GameObject gameObject = new GameObject(road.Name);
			foreach (PathListMesh.MeshObject item in road.CreateMeshLODs(RoadMeshes, new int[1], 0f, snapToTerrain: true, !road.Path.Circular, !road.Path.Circular))
			{
				GameObject obj = new GameObject("Road Mesh");
				obj.transform.position = item.Position;
				obj.layer = 16;
				obj.tag = "IgnoreCollider";
				obj.transform.SetParent(gameObject.transform, worldPositionStays: true);
				obj.SetActive(value: false);
				MeshCollider meshCollider = obj.AddComponent<PathMeshCollider>();
				meshCollider.sharedMaterial = RoadPhysicMaterial;
				meshCollider.sharedMesh = item.Meshes[0];
				obj.AddComponent<AddToHeightMap>();
				obj.SetActive(value: true);
			}
		}
	}
}
