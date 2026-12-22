using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using RustWorldGen;
using UnityEngine;

/// <summary>
/// Private stand-in for EnvironmentVolume / EnvironmentVolumeEx / EnvironmentManager.Check (not ported in the
/// library yet). EnvironmentVolume data (Type, Center, Size) is read from the prefab templates, either from a
/// ported EnvironmentVolume component (any class registered under that script name) or from the raw
/// SerializedComponent. The prefab-side checks are the decompiled EnvironmentVolumeEx code.
///
/// EnvironmentManager.Check (a physics overlap against the trigger colliders of all EnvironmentVolumes in the scene)
/// is emulated with an OBB overlap test against the volumes of every prefab spawned so far
/// (GameManager.server.Spawned), using each volume's Center/Size box in its node's world pose — what
/// EnvironmentVolume.UpdateTrigger sets up as the BoxCollider. Volumes not on the Trigger layer (18) are ignored,
/// like the game's layer mask 262144.
/// </summary>
public static class RailsStub_EnvironmentVolume
{
	public const string ScriptName = "EnvironmentVolume";

	public struct Volume
	{
		/// <summary>Node on the prefab template.</summary>
		public Transform node;

		/// <summary>Sibling-index path from the template root.</summary>
		public int[] path;

		public Vector3 Center;

		public Vector3 Size;

		public RailsStub_EnvironmentType Type;

		public int Layer;
	}

	static readonly ConditionalWeakTable<GameObject, Volume[]> templateVolumes = new ConditionalWeakTable<GameObject, Volume[]>();

	// scene snapshot (rebuilt when the spawned set changes)
	static GameManager sceneManager;
	static int sceneSpawnedCount = -1;
	static readonly List<(OBB obb, RailsStub_EnvironmentType type)> scene = new List<(OBB, RailsStub_EnvironmentType)>();

	/// <summary>EnvironmentVolumes of a prefab template in GetComponentsInChildren(includeInactive: true) order.</summary>
	public static Volume[] GetVolumes(GameObject template)
	{
		if (template == null) return Array.Empty<Volume>();
		lock (templateVolumes)
		{
			if (templateVolumes.TryGetValue(template, out var cached)) return cached;
			var list = new List<Volume>();
			Type ported = ComponentRegistry.Resolve(ScriptName);
			Collect(template.transform, new List<int>(), ported, list);
			Volume[] arr = list.ToArray();
			templateVolumes.Add(template, arr);
			return arr;
		}
	}

	static void Collect(Transform t, List<int> path, Type ported, List<Volume> list)
	{
		foreach (Component c in t.gameObject.GetComponents<Component>())
		{
			Volume v = new Volume { node = t, path = path.ToArray(), Center = Vector3.zero, Size = Vector3.one, Type = RailsStub_EnvironmentType.Underground, Layer = t.gameObject.layer };
			if (c is SerializedComponent s)
			{
				if (s.Type != ScriptName) continue;
				if (s.Fields != null)
				{
					if (s.Fields.TryGetValue("Center", out var ce) && ce != null) v.Center = (Vector3)FieldBinder.Convert(ce, typeof(Vector3));
					if (s.Fields.TryGetValue("Size", out var sz) && sz != null) v.Size = (Vector3)FieldBinder.Convert(sz, typeof(Vector3));
					if (s.Fields.TryGetValue("Type", out var ty) && ty != null) v.Type = (RailsStub_EnvironmentType)(int)FieldBinder.ToLong(ty);
				}
				list.Add(v);
			}
			else if (ported != null && ported.IsInstanceOfType(c))
			{
				v.Center = ReadVector(c, "Center", Vector3.zero);
				v.Size = ReadVector(c, "Size", Vector3.one);
				v.Type = (RailsStub_EnvironmentType)ReadInt(c, "Type");
				list.Add(v);
			}
		}
		for (int i = 0; i < t.childCount; i++)
		{
			path.Add(i);
			Collect(t.GetChild(i), path, ported, list);
			path.RemoveAt(path.Count - 1);
		}
	}

	static int ReadInt(object o, string field)
	{
		for (Type t = o.GetType(); t != null; t = t.BaseType)
		{
			FieldInfo f = t.GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
			if (f != null) return Convert.ToInt32(f.GetValue(o));
		}
		return 0;
	}

	static Vector3 ReadVector(object o, string field, Vector3 def)
	{
		for (Type t = o.GetType(); t != null; t = t.BaseType)
		{
			FieldInfo f = t.GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
			if (f != null && f.GetValue(o) is Vector3 v) return v;
		}
		return def;
	}

	static OBB TemplateOBB(Volume v) => new OBB(v.node, new Bounds(v.Center, v.Size));

	// ---- EnvironmentVolumeEx (decompiled), on Prefab.Object -----------------------------------------------------

	public static bool CheckEnvironmentVolumes(Prefab prefab, Vector3 pos, Quaternion rot, Vector3 scale, RailsStub_EnvironmentType type)
	{
		foreach (Volume v in GetVolumes(prefab.Object))
		{
			OBB obb = TemplateOBB(v);
			obb.Transform(pos, scale, rot);
			if (Check(obb, type)) return true;
		}
		return false;
	}

	public static bool CheckEnvironmentVolumesInsideTerrain(Prefab prefab, Vector3 pos, Quaternion rot, Vector3 scale, RailsStub_EnvironmentType typeRequire, RailsStub_EnvironmentType typeIgnore, float padding = 0f)
	{
		if (TerrainMeta.HeightMap == null) return true;
		Volume[] vols = GetVolumes(prefab.Object);
		if (vols.Length == 0) return true;
		foreach (Volume v in vols)
		{
			if ((v.Type & typeRequire) == 0 || (v.Type & typeIgnore) != 0) continue;
			OBB oBB = TemplateOBB(v);
			oBB.Transform(pos, scale, rot);
			Vector3 point = oBB.GetPoint(-1f, 0f, -1f);
			Vector3 point2 = oBB.GetPoint(1f, 0f, -1f);
			Vector3 point3 = oBB.GetPoint(-1f, 0f, 1f);
			Vector3 point4 = oBB.GetPoint(1f, 0f, 1f);
			float max = oBB.ToBounds().max.y + padding;
			bool fail = false;
			TerrainMeta.HeightMap.ForEachParallel(point, point2, point3, point4, delegate(int x, int z)
			{
				if (TerrainMeta.HeightMap.GetHeight(x, z) <= max) fail = true;
			});
			if (fail) return false;
		}
		return true;
	}

	public static bool CheckEnvironmentVolumesOutsideTerrain(Prefab prefab, Vector3 pos, Quaternion rot, Vector3 scale, RailsStub_EnvironmentType typeRequire, RailsStub_EnvironmentType typeIgnore, float padding = 0f)
	{
		if (TerrainMeta.HeightMap == null) return true;
		Volume[] vols = GetVolumes(prefab.Object);
		if (vols.Length == 0) return true;
		foreach (Volume v in vols)
		{
			if ((v.Type & typeRequire) == 0 || (v.Type & typeIgnore) != 0) continue;
			OBB oBB = TemplateOBB(v);
			oBB.Transform(pos, scale, rot);
			Vector3 point = oBB.GetPoint(-1f, 0f, -1f);
			Vector3 point2 = oBB.GetPoint(1f, 0f, -1f);
			Vector3 point3 = oBB.GetPoint(-1f, 0f, 1f);
			Vector3 point4 = oBB.GetPoint(1f, 0f, 1f);
			float min = oBB.ToBounds().min.y - padding;
			bool fail = false;
			TerrainMeta.HeightMap.ForEachParallel(point, point2, point3, point4, delegate(int x, int z)
			{
				if (TerrainMeta.HeightMap.GetHeight(x, z) >= min) fail = true;
			});
			if (fail) return false;
		}
		return true;
	}

	public static bool CheckEnvironmentVolumesBelowAltitude(Prefab prefab, Vector3 pos, Quaternion rot, Vector3 scale, RailsStub_EnvironmentType typeRequire, RailsStub_EnvironmentType typeIgnore, float altitude = 0f)
	{
		Volume[] vols = GetVolumes(prefab.Object);
		if (vols.Length == 0) return true;
		foreach (Volume v in vols)
		{
			if ((v.Type & typeRequire) == 0 || (v.Type & typeIgnore) != 0) continue;
			OBB oBB = TemplateOBB(v);
			oBB.Transform(pos, scale, rot);
			if (oBB.ToBounds().max.y >= altitude) return false;
		}
		return true;
	}

	// ---- EnvironmentManager.Check (scene overlap) --------------------------------------------------------------

	/// <summary>Forget the scene snapshot (call when objects were spawned/moved without changing the spawn count).</summary>
	public static void InvalidateScene() => sceneSpawnedCount = -1;

	/// <summary>Number of scene volumes in the current snapshot (diagnostics).</summary>
	public static int SceneVolumeCount { get { RefreshScene(); return scene.Count; } }

	public static bool Check(OBB obb, RailsStub_EnvironmentType type)
	{
		RefreshScene();
		Bounds b = obb.ToBounds();
		foreach (var (vol, vtype) in scene)
		{
			if ((vtype & type) == 0) continue;
			Bounds vb = vol.ToBounds();
			if (!b.Intersects(vb)) continue;
			if (obb.Intersects(vol)) return true;
		}
		return false;
	}

	// WorldGenerator.ReleaseScene: the snapshot keeps the last GameManager (whole spawned scene) alive
	internal static void ReleaseScene() { sceneManager = null; sceneSpawnedCount = -1; scene.Clear(); }

	static void RefreshScene()
	{
		GameManager gm = GameManager.server;
		if (ReferenceEquals(gm, sceneManager) && gm.Spawned.Count == sceneSpawnedCount) return;
		sceneManager = gm;
		sceneSpawnedCount = gm.Spawned.Count;
		scene.Clear();
		foreach (GameObject root in gm.Spawned)
		{
			if (root == null || string.IsNullOrEmpty(root.prefabPath) || !root.activeInHierarchy) continue;
			GameObject template = gm.FindPrefab(root.prefabPath);
			if (template == null) continue;
			Volume[] vols = GetVolumes(template);
			if (vols.Length == 0) continue;
			Matrix4x4 toWorld = root.transform.localToWorldMatrix * template.transform.worldToLocalMatrix;
			foreach (Volume v in vols)
			{
				if (v.Layer != 18) continue;
				Transform cnode = root.transform;
				foreach (int i in v.path)
				{
					if (cnode == null || i >= cnode.childCount) { cnode = null; break; }
					cnode = cnode.GetChild(i);
				}
				if (cnode != null && !cnode.gameObject.activeInHierarchy) continue;
				OBB obb;
				if (cnode != null)
				{
					obb = new OBB(cnode, new Bounds(v.Center, v.Size));
				}
				else
				{
					Matrix4x4 m = toWorld * v.node.localToWorldMatrix;
					Vector3 p = m.MultiplyPoint3x4(Vector3.zero);
					Vector3 fx = m.MultiplyVector(Vector3.right), fy = m.MultiplyVector(Vector3.up), fz = m.MultiplyVector(Vector3.forward);
					Quaternion r = fz.sqrMagnitude > 0f ? Quaternion.LookRotation(fz, fy) : Quaternion.identity;
					obb = new OBB(p, new Vector3(fx.magnitude, fy.magnitude, fz.magnitude), r, new Bounds(v.Center, v.Size));
				}
				scene.Add((obb, v.Type));
			}
		}
	}
}
