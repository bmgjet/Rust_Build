using UnityEngine;

/// <summary>
/// Prefab.CheckEnvironmentVolumes (game: Prefab → Transform.CheckEnvironmentVolumes → EnvironmentManager.Check),
/// routed to the rails group's EnvironmentVolume stand-in (RailsStub_EnvironmentVolume: template volumes vs. an OBB
/// overlap against the volumes of every prefab spawned so far, e.g. train tunnels / dungeon cells).
/// Extension method so an instance method added to Prefab later wins; switch the enum to EnvironmentType once the
/// real EnvironmentVolume/EnvironmentType are ported.
/// </summary>
public static class PrefabEnvironmentVolumeEx
{
	public static bool CheckEnvironmentVolumes(this Prefab prefab, Vector3 pos, Quaternion rot, Vector3 scale, RailsStub_EnvironmentType type)
	{
		bool r = RailsStub_EnvironmentVolume.CheckEnvironmentVolumes(prefab, pos, rot, scale, type);
		if (RustWorldGen.WgTrace.W != null) RustWorldGen.WgTrace.L("V", prefab.Name, pos, r.ToString());
		return r;
	}
}
