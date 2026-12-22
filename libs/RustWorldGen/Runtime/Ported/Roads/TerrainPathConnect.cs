using UnityEngine;

// Ported from Assembly-CSharp (TerrainPathConnect): road/trail/power/rail connection points inside monument
// prefabs. A runtime component, so monuments carrying it are fully cloned on spawn and
// MonumentInfo.GetComponentsInChildren<TerrainPathConnect>(true) finds them.
public class TerrainPathConnect : MonoBehaviour
{
	public InfrastructureType Type;

	public PathFinder.Point GetPathFinderPoint(int res)
	{
		return PathFinder.GetPoint(base.transform.position, res);
	}
}
