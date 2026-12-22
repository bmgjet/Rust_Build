using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Port of ProceduralComponent. A generation step: the orchestrator binds the step's serialized parameters
/// (worldsetup.json) onto the public fields of the subclass (same names as the game), then calls Process(seed)
/// with seed = World.Seed + index-in-pipeline.
/// </summary>
public abstract class ProceduralComponent : MonoBehaviour
{
    public enum Realm
    {
        Client = 1,
        Server
    }

    [InspectorFlags] public Realm Mode = (Realm)(-1);
    public bool Disabled;
    public string Description = "Procedural Component";
    public bool HideInMapCreator;
    public string MapCreatorCategory = "";

    /// <summary>Raw parameter dictionary of this pipeline entry (already bound to fields; kept for custom parsing).</summary>
    [NonSerialized] public IReadOnlyDictionary<string, object> Parameters;
    /// <summary>Index of this entry in the pipeline (seed offset).</summary>
    [NonSerialized] public int PipelineIndex;

    public virtual bool RunOnCache => false;

    public bool ShouldRun()
    {
        if (Disabled) return false;
        if (World.Cached && !RunOnCache) return false;
        if ((Mode & Realm.Server) != 0) return true;
        return false;
    }

    public abstract void Process(uint seed);
}

/// <summary>
/// The WorldSetup singleton subset generation code touches (procedural object queue, monument nodes).
/// </summary>
public class WorldSetup : SingletonComponent<WorldSetup>
{
    internal List<ProceduralObject> ProceduralObjects = new List<ProceduralObject>();
    /// <summary>MonumentNode instances (typed loosely until MonumentNode is ported).</summary>
    internal List<Component> MonumentNodes = new List<Component>();
}

namespace RustWorldGen
{
    /// <summary>
    /// Registers a ProceduralComponent class for a pipeline entry name (the component type in worldsetup.json).
    /// Optional: a class whose C# name equals the pipeline name is found automatically.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public sealed class WorldGenComponentAttribute : Attribute
    {
        public string Name { get; }
        public WorldGenComponentAttribute(string name) { Name = name; }
    }
}
