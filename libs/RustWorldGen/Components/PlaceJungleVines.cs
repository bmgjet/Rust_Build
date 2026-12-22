// ConVar.Server is not ported: DecorStub_Server holds server.spawnVineTrees (default true)
using UnityEngine;

public class PlaceJungleVines : PlaceDecorUniform
{
	public override void Process(uint seed)
	{
		if (!DecorStub_Server.spawnVineTrees)
		{
			Debug.LogWarning("server.spawnVineTrees is disabled, skipping vine spawn...");
		}
		else
		{
			base.Process(seed);
		}
	}
}
