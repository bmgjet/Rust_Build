using System;

public class PrefabWeight : PrefabAttribute
{
	public float Scale = 1f;

	// Era (seasonal/event content) is not modelled: every prefab counts as active.
	public int Era;

	protected override Type GetIndexedType()
	{
		return typeof(PrefabWeight);
	}

	public bool IsActiveInEra()
	{
		return true;
	}
}
