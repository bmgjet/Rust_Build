using UnityEngine;

// Ported from Assembly-CSharp; data side only. Per rail the PathList.CreateMeshTemplates collision chunks get a
// MeshCollider (PathMeshCollider, fast vertical raycasts) + AddToHeightMap, which ProcessProceduralObjects bakes into
// the height map (terrain raised to the top of the track mesh), and the rail root gets its TrainTrackSpline for
// CollateTrainTracks. Only LOD0 (outputMeshes[0], the collider mesh) is generated (GenerateCertainLODs(0), vertex
// math identical to Generate()); materials/tags for rendering are not needed. The world setup prefab's mesh
// references cannot be resolved from the step parameters, so the embedded train_track_3x18_procgen LODs
// (RailMeshAssets) are used.
public class GenerateRailMeshes : ProceduralComponent
{
	public const float NormalSmoothing = 0f;

	public const bool SnapToTerrain = false;

	public Mesh RailMesh;

	public Mesh[] RailMeshes;

	public Material RailMaterial;

	public PhysicsMaterial RailPhysicMaterial;

	public override bool RunOnCache => true;

	/// <summary>Rail root objects of the last run (the game finds their TrainTrackSplines with FindObjectsByType).</summary>
	public static readonly System.Collections.Generic.List<GameObject> RailObjects = new System.Collections.Generic.List<GameObject>();

	public override void Process(uint seed)
	{
		RailObjects.Clear();
		TrainTrackSpline.SidingSplines.Clear();
		if (RailMeshes == null || RailMeshes.Length == 0 || System.Array.Exists(RailMeshes, m => m == null || m.vertexCount == 0))
		{
			RailMeshes = ((RailMesh != null && RailMesh.vertexCount > 0) ? new Mesh[1] { RailMesh } : RailMeshAssets.RailMeshes);
		}
		int pieces = 0;
		foreach (PathList rail in TerrainMeta.Path.Rails)
		{
			GameObject gameObject = new GameObject(rail.Name);
			RailObjects.Add(gameObject);
			foreach (PathMeshTemplate item in rail.CreateMeshTemplates(RailMeshes, 0f, snapToTerrain: false, !rail.Path.Circular && !rail.Start, !rail.Path.Circular && !rail.End))
			{
				GameObject obj = new GameObject("Rail Mesh");
				obj.transform.position = item.Position;
				obj.tag = "Railway";
				obj.layer = 16;
				obj.transform.SetParent(gameObject.transform, worldPositionStays: true);
				obj.SetActive(value: false);
				MeshCollider meshCollider = obj.AddComponent<PathMeshCollider>();
				meshCollider.sharedMaterial = RailPhysicMaterial;
				item.GenerateCertainLODs(0);
				meshCollider.sharedMesh = item.outputMeshes[0];
				obj.AddComponent<AddToHeightMap>();
				obj.SetActive(value: true);
				pieces++;
			}
			AddTrackSpline(gameObject, rail);
		}
		Debug.Log($"[GenerateRailMeshes] {TerrainMeta.Path.Rails.Count} rails, {pieces} collider pieces");
	}

	private void AddTrackSpline(GameObject rootGO, PathList rail)
	{
		TrainTrackSpline trainTrackSpline = rootGO.AddComponent<TrainTrackSpline>();
		trainTrackSpline.aboveGroundSpawn = rail.Hierarchy == 2;
		trainTrackSpline.hierarchy = rail.Hierarchy;
		if (trainTrackSpline.aboveGroundSpawn)
		{
			TrainTrackSpline.SidingSplines.Add(trainTrackSpline);
		}
		Vector3[] array = new Vector3[rail.Path.Points.Length];
		for (int i = 0; i < array.Length; i++)
		{
			array[i] = rail.Path.Points[i];
			array[i].y += 0.41f;
		}
		Vector3[] array2 = new Vector3[rail.Path.Tangents.Length];
		for (int j = 0; j < array.Length; j++)
		{
			array2[j] = rail.Path.Tangents[j];
		}
		trainTrackSpline.SetAll(array, array2, 0.25f);
	}
}
