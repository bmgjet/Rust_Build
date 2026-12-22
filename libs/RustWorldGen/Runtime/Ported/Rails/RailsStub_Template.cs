using UnityEngine;

/// <summary>
/// GetComponentInChildren (includeInactive: false) on a prefab template (Prefab.Object). Templates built from the
/// bundles keep the prefab root's serialized active flag (often inactive) until the first spawn activates them,
/// which makes the shim's GetComponentInChildren return null for an asset the game would search normally; this
/// ignores the root's own flag and honours activeSelf below it.
/// </summary>
public static class RailsStub_Template
{
	public static T GetComponentInChildren<T>(GameObject root) where T : class
	{
		return root == null ? null : Find<T>(root.transform, isRoot: true);
	}

	static T Find<T>(Transform t, bool isRoot) where T : class
	{
		if (!isRoot && !t.gameObject.activeSelf) return null;
		T own = t.gameObject.GetComponent<T>();
		if (own != null && !(own is Object o && !o)) return own;
		for (int i = 0; i < t.childCount; i++)
		{
			T r = Find<T>(t.GetChild(i), isRoot: false);
			if (r != null) return r;
		}
		return null;
	}
}
