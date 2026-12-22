using System.Collections.Generic;
using UnityEngine;

public class ProcessMonumentNodes : ProceduralComponent
{
	public override void Process(uint seed)
	{
		// WorldSetup.MonumentNodes is List<Component> in this library
		List<Component> monumentNodes = SingletonComponent<WorldSetup>.Instance.MonumentNodes;
		if (!World.Cached)
		{
			for (int i = 0; i < monumentNodes.Count; i++)
			{
				((MonumentNode)monumentNodes[i]).Process(ref seed);
			}
		}
		monumentNodes.Clear();
	}
}
