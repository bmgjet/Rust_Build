using UnityEngine;

// Mesh-building steps. In the game these also attach AddToHeightMap (road/rail meshes) and AddToWaterMap (river
// meshes) to the generated colliders, which the final ProcessProceduralObjects bakes into the height/water maps.
// TODO(port): build PathList.CreateMesh collision meshes (UnityEngine.Mesh with vertices/triangles) and attach
// those components here; until then these steps only log and the river water level / road surface lift is missing.




/// <summary>Powerline wire meshes: purely visual.</summary>
public class GenerateWireMeshes : ProceduralComponent
{
    public override bool RunOnCache => true;
    public override void Process(uint seed) { }
}
