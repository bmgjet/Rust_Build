using System;
using System.Collections.Generic;
using System.IO;
using RustWorldGen;
using UnityEngine;

// Port of Prefab / Prefab<T>. Same API; FindPrefabNames goes through IPrefabSource.PrefabsInFolder.

public class Prefab<T> : Prefab, IComparable<Prefab<T>> where T : Component
{
    public T Component;

    public Prefab(string name, GameObject prefab, T component, GameManager manager, PrefabAttribute.Library attribute)
        : base(name, prefab, manager, attribute)
    {
        Component = component;
    }

    public int CompareTo(Prefab<T> that) => CompareTo((Prefab)that);
}

public class Prefab : IComparable<Prefab>
{
    /// <summary>
    /// Sort order of FindPrefabNames. The game uses List&lt;string&gt;.Sort() (culture-sensitive under Mono);
    /// default here is ordinal per the IPrefabSource contract. Changing it changes which prefab a seed picks.
    /// </summary>
    public static IComparer<string> NameComparer = StringComparer.Ordinal;

    public const string AutospawnRoot = "assets/bundled/prefabs/autospawn/";

    public uint ID;
    public string Name;
    public string Folder;
    public GameObject Object;
    public GameManager Manager;
    public PrefabAttribute.Library Attribute;
    public PrefabParameters Parameters;
    public PrefabWeight Weight;
    public int SpawnedCount;

    private TerrainAnchor[] cachedTerrainAnchors;
    private TerrainCheck[] cachedTerrainChecks;
    private TerrainFilter[] cachedTerrainFilters;
    private TerrainModifier[] cachedTerrainModifiers;
    private TerrainPlacement[] cachedTerrainPlacements;
    private TerrainFootprint cachedTerrainFootprint;
    private bool cachedTerrainFootprintValid;
    private WaterCheck[] cachedWaterChecks;
    private DecorComponent[] cachedDecorComponents;

    private TerrainFootprint TerrainFootprint
    {
        get
        {
            if (!cachedTerrainFootprintValid)
            {
                cachedTerrainFootprint = Attribute.Find<TerrainFootprint>(ID);
                cachedTerrainFootprintValid = true;
            }
            return cachedTerrainFootprint;
        }
    }

    public static PrefabAttribute.Library DefaultAttribute => PrefabAttribute.server;
    public static GameManager DefaultManager => GameManager.server;

    public Prefab(string name, GameObject prefab, GameManager manager, PrefabAttribute.Library attribute)
    {
        ID = StringPool.Get(name);
        Name = name;
        Folder = string.IsNullOrWhiteSpace(name) ? "" : Path.GetDirectoryName(name);
        Object = prefab;
        Manager = manager;
        Attribute = attribute;
        Parameters = prefab ? prefab.GetComponent<PrefabParameters>() : null;
        Weight = attribute?.Find<PrefabWeight>(ID);
    }

    public static implicit operator GameObject(Prefab prefab) => prefab.Object;

    /// <summary>Fills the lazy attribute caches, so the checks below can run on worker threads (Par).</summary>
    public void WarmCaches()
    {
        cachedTerrainAnchors ??= Attribute.FindAll<TerrainAnchor>(ID);
        cachedTerrainChecks ??= Attribute.FindAll<TerrainCheck>(ID);
        cachedTerrainFilters ??= Attribute.FindAll<TerrainFilter>(ID);
        cachedTerrainModifiers ??= Attribute.FindAll<TerrainModifier>(ID);
        cachedTerrainPlacements ??= Attribute.FindAll<TerrainPlacement>(ID);
        cachedWaterChecks ??= Attribute.FindAll<WaterCheck>(ID);
        cachedDecorComponents ??= Attribute.FindAll<DecorComponent>(ID);
        _ = TerrainFootprint;
        if (Object != null) RailsStub_EnvironmentVolume.GetVolumes(Object);
    }

    public int CompareTo(Prefab that) => that?.PriorityCompare(this) ?? 1;

    private int PriorityCompare(Prefab that)
    {
        int num = (int)((Parameters != null) ? Parameters.Priority : PrefabPriority.Default);
        int num2 = (int)((that.Parameters != null) ? that.Parameters.Priority : PrefabPriority.Default);
        if (num == num2)
        {
            int spawnedCount = SpawnedCount;
            int spawnedCount2 = that.SpawnedCount;
            if (spawnedCount == spawnedCount2) return 0;
            if (spawnedCount >= spawnedCount2) return -1;
            return 1;
        }
        if (num <= num2) return -1;
        return 1;
    }

    public bool ApplyTerrainAnchors(ref Vector3 pos, Quaternion rot, Vector3 scale, TerrainAnchorMode mode, SpawnFilter filter = null)
    {
        if (cachedTerrainAnchors == null) cachedTerrainAnchors = Attribute.FindAll<TerrainAnchor>(ID);
        var p0 = pos; bool r = Object.transform.ApplyTerrainAnchors(cachedTerrainAnchors, ref pos, rot, scale, mode, filter);
        if (RustWorldGen.WgTrace.W != null) RustWorldGen.WgTrace.L("A", Name, p0, RustWorldGen.WgTrace.F(pos.y) + " " + r); return r;
    }
    public bool ApplyTerrainAnchors(ref Vector3 pos, Quaternion rot, Vector3 scale, SpawnFilter filter = null)
    {
        if (cachedTerrainAnchors == null) cachedTerrainAnchors = Attribute.FindAll<TerrainAnchor>(ID);
        var p0 = pos; bool r = Object.transform.ApplyTerrainAnchors(cachedTerrainAnchors, ref pos, rot, scale, filter);
        if (RustWorldGen.WgTrace.W != null) RustWorldGen.WgTrace.L("A", Name, p0, RustWorldGen.WgTrace.F(pos.y) + " " + r); return r;
    }
    public bool CheckTerrainFootprint(Vector3 pos, Quaternion rot, Vector3 scale) { bool r = Object.transform.CheckTerrainFootprint(TerrainFootprint, pos, rot, scale); if (RustWorldGen.WgTrace.W != null) RustWorldGen.WgTrace.L("P", Name, pos, r.ToString()); return r; }
    public void FillTerrainFootprint(Vector3 pos, Quaternion rot, Vector3 scale) => Object.transform.FillTerrainFootprint(TerrainFootprint, pos, rot, scale);
    public bool ApplyTerrainChecks(Vector3 pos, Quaternion rot, Vector3 scale, SpawnFilter filter = null)
    {
        if (cachedTerrainChecks == null) cachedTerrainChecks = Attribute.FindAll<TerrainCheck>(ID);
        bool r = Object.transform.ApplyTerrainChecks(cachedTerrainChecks, pos, rot, scale, filter); if (RustWorldGen.WgTrace.W != null) RustWorldGen.WgTrace.L("C", Name, pos, r.ToString()); return r;
    }
    public bool ApplyTerrainFilters(Vector3 pos, Quaternion rot, Vector3 scale, SpawnFilter filter = null)
    {
        if (cachedTerrainFilters == null) cachedTerrainFilters = Attribute.FindAll<TerrainFilter>(ID);
        if (RustWorldGen.KeepOut.Any && RustWorldGen.KeepOut.Blocks(this, pos, rot, scale)) return false;   // procmon24
        bool r = Object.transform.ApplyTerrainFilters(cachedTerrainFilters, pos, rot, scale, filter); if (RustWorldGen.WgTrace.W != null) RustWorldGen.WgTrace.L("F", Name, pos, r.ToString()); return r;
    }
    public void ApplyTerrainModifiers(Vector3 pos, Quaternion rot, Vector3 scale)
    {
        if (cachedTerrainModifiers == null) cachedTerrainModifiers = Attribute.FindAll<TerrainModifier>(ID);
        Object.transform.ApplyTerrainModifiers(cachedTerrainModifiers, pos, rot, scale);
    }
    public void ApplyTerrainPlacements(Vector3 pos, Quaternion rot, Vector3 scale)
    {
        if (cachedTerrainPlacements == null) cachedTerrainPlacements = Attribute.FindAll<TerrainPlacement>(ID);
        Object.transform.ApplyTerrainPlacements(cachedTerrainPlacements, pos, rot, scale);
    }
    public bool ApplyWaterChecks(Vector3 pos, Quaternion rot, Vector3 scale)
    {
        if (cachedWaterChecks == null) cachedWaterChecks = Attribute.FindAll<WaterCheck>(ID);
        bool r = Object.transform.ApplyWaterChecks(cachedWaterChecks, pos, rot, scale); if (RustWorldGen.WgTrace.W != null) RustWorldGen.WgTrace.L("W", Name, pos, r.ToString()); return r;
    }
    /// <summary>BoundsCheck needs BaseEntity + physics overlap; entities are not simulated, so always passes.</summary>
    public bool ApplyBoundsChecks(Vector3 pos, Quaternion rot, Vector3 scale, LayerMask rejectOnLayer) => true;
    public void ApplyDecorComponents(ref Vector3 pos, ref Quaternion rot, ref Vector3 scale)
    {
        if (cachedDecorComponents == null) cachedDecorComponents = Attribute.FindAll<DecorComponent>(ID);
        var p0 = pos; Object.transform.ApplyDecorComponents(cachedDecorComponents, ref pos, ref rot, ref scale);
        if (RustWorldGen.WgTrace.W != null) RustWorldGen.WgTrace.L("D", Name, p0, RustWorldGen.WgTrace.F(pos.x) + " " + RustWorldGen.WgTrace.F(pos.y) + " " + RustWorldGen.WgTrace.F(pos.z));
    }
    /// <summary>EnvironmentVolume checks need the EnvironmentManager volume set (not ported yet): always passes.</summary>
    public bool ApplyEnvironmentVolumeChecks(Vector3 pos, Quaternion rot, Vector3 scale) { if (RustWorldGen.WgTrace.W != null) RustWorldGen.WgTrace.L("E", Name, pos, "True"); return true; }

    public void ApplySequenceReplacement(List<Prefab> sequence, ref Prefab replacement, Prefab[] possibleReplacements, int pathLength, int pathIndex, Vector3 position)
    {
        PathSequence pathSequence = Attribute.Find<PathSequence>(ID);
        if (pathSequence != null)
            pathSequence.ApplySequenceReplacement(sequence, ref replacement, possibleReplacements, pathLength, pathIndex, position);
    }

    public GameObject Spawn(Transform transform, bool active = true) => Manager.CreatePrefab(Name, transform, active);
    public GameObject Spawn(Vector3 pos, Quaternion rot, bool active = true) => Manager.CreatePrefab(Name, pos, rot, active);
    public GameObject Spawn(Vector3 pos, Quaternion rot, Vector3 scale, bool active = true) => Manager.CreatePrefab(Name, pos, rot, scale, active);

    public static Prefab<T> Load<T>(uint id, GameManager manager = null, PrefabAttribute.Library attribute = null) where T : Component
    {
        manager ??= DefaultManager;
        attribute ??= DefaultAttribute;
        string text = StringPool.Get(id);
        if (string.IsNullOrWhiteSpace(text)) { Debug.LogWarning($"Could not find path for prefab ID {id}"); return null; }
        GameObject gameObject = manager.FindPrefab(text);
        T component = gameObject ? gameObject.GetComponent<T>() : null;
        return new Prefab<T>(text, gameObject, component, manager, attribute);
    }

    public static Prefab Load(uint id, GameManager manager = null, PrefabAttribute.Library attribute = null)
    {
        manager ??= DefaultManager;
        attribute ??= DefaultAttribute;
        string text = StringPool.Get(id);
        if (string.IsNullOrWhiteSpace(text)) { Debug.LogWarning($"Could not find path for prefab ID {id}"); return null; }
        return new Prefab(text, manager.FindPrefab(text), manager, attribute);
    }

    public static Prefab[] Load(string folder, GameManager manager = null, PrefabAttribute.Library attribute = null, bool useProbabilities = true, bool useWorldConfig = true)
    {
        if (string.IsNullOrEmpty(folder)) return null;
        manager ??= DefaultManager;
        attribute ??= DefaultAttribute;
        string[] array = FindPrefabNames(folder, useProbabilities, useWorldConfig);
        Prefab[] array2 = new Prefab[array.Length];
        for (int i = 0; i < array2.Length; i++)
            array2[i] = new Prefab(array[i], manager.FindPrefab(array[i]), manager, attribute);
        return array2;
    }

    public static Prefab<T>[] Load<T>(string folder, GameManager manager = null, PrefabAttribute.Library attribute = null, bool useProbabilities = true, bool useWorldConfig = true) where T : Component
    {
        if (string.IsNullOrEmpty(folder)) return null;
        return Load<T>(FindPrefabNames(folder, useProbabilities, useWorldConfig), manager, attribute);
    }

    public static Prefab<T>[] Load<T>(string[] names, GameManager manager = null, PrefabAttribute.Library attribute = null) where T : Component
    {
        manager ??= DefaultManager;
        attribute ??= DefaultAttribute;
        Prefab<T>[] array = new Prefab<T>[names.Length];
        for (int i = 0; i < array.Length; i++)
        {
            string text = names[i];
            GameObject gameObject = manager.FindPrefab(text);
            if (gameObject == null) Debug.LogError("Can't find prefab '" + text + "'");
            T component = gameObject ? gameObject.GetComponent<T>() : null;
            array[i] = new Prefab<T>(text, gameObject, component, manager, attribute);
        }
        return array;
    }

    public static Prefab LoadRandom(string folder, ref uint seed, GameManager manager = null, PrefabAttribute.Library attribute = null, bool useProbabilities = true)
    {
        if (string.IsNullOrEmpty(folder)) return null;
        manager ??= DefaultManager;
        attribute ??= DefaultAttribute;
        string[] array = FindPrefabNames(folder, useProbabilities);
        if (array.Length == 0) return null;
        string text = array[SeedRandom.Range(ref seed, 0, array.Length)];
        return new Prefab(text, manager.FindPrefab(text), manager, attribute);
    }

    public static Prefab<T> LoadRandom<T>(string folder, ref uint seed, GameManager manager = null, PrefabAttribute.Library attribute = null, bool useProbabilities = true) where T : Component
    {
        if (string.IsNullOrEmpty(folder)) return null;
        manager ??= DefaultManager;
        attribute ??= DefaultAttribute;
        string[] array = FindPrefabNames(folder, useProbabilities);
        if (array.Length == 0) return null;
        string text = array[SeedRandom.Range(ref seed, 0, array.Length)];
        GameObject gameObject = manager.FindPrefab(text);
        T component = gameObject ? gameObject.GetComponent<T>() : null;
        return new Prefab<T>(text, gameObject, component, manager, attribute);
    }

    /// <summary>
    /// FindPrefabNames: prefabs directly in a folder (lower-case "folder/name.prefab"), filtered by the world config
    /// black/whitelist, repeated PrefabParameters.Count times when useProbabilities, then sorted.
    /// </summary>
    private static string[] FindPrefabNames(string strPrefab, bool useProbabilities = false, bool useWorldConfig = false)
    {
        strPrefab = strPrefab.TrimEnd('/').ToLower();
        var source = WorldGenContext.Source;
        IReadOnlyList<string> paths = Array.Empty<string>();
        if (source != null)
        {
            string rel = strPrefab.StartsWith(AutospawnRoot, StringComparison.Ordinal) ? strPrefab.Substring(AutospawnRoot.Length) : strPrefab;
            paths = source.PrefabsInFolder(rel) ?? Array.Empty<string>();
        }
        List<string> list = new List<string>(paths.Count);
        foreach (string p in paths)
        {
            string text = strPrefab + "/" + Path.GetFileNameWithoutExtension(p).ToLower() + ".prefab";
            if (useWorldConfig && World.Config != null && !World.Config.IsPrefabAllowed(text)) continue;
            if (!useProbabilities) { list.Add(text); continue; }
            GameObject go = GameManager.server.FindPrefab(text);
            PrefabParameters component = go ? go.GetComponent<PrefabParameters>() : null;
            float num = component ? component.Count : 1f;
            for (int j = 0; (float)j < num; j++) list.Add(text);
        }
        list.Sort(NameComparer);
        return list.ToArray();
    }
}
