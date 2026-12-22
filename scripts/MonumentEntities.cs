using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Entities nested in a prefab (junkyard car shredder, launch site SAM sites, water treatment pump jack, recyclers…):
// the client strips them from the monument (PrefabPreProcess StripEmptyChildren: children with a BaseEntity) and the
// server spawns each as its own networked entity, so in the game they keep their own RendererLOD and are never part of
// the monument's baked far proxy (LODMasterMesh "_hlod"). The editor built them as HLOD children, so beyond the HLOD
// distance (~100 m) they vanished: the proxy mesh does not contain them. Inside an entity subtree the HLOD visibility
// parent and the HLOD distance cut are now skipped (Lod.cs / MonumentHlod.cs check EntLodOwn).
public partial class Main
{
    int _entDepth;
    bool EntLodOwn => _entDepth > 0 && !_entFixOff;   // Lod.cs / MonumentHlod.cs: inside a nested entity
    bool _entFixOff;   // A/B: the old behaviour (nested entities as HLOD children)
    readonly System.Collections.Concurrent.ConcurrentDictionary<(SerializedFile, long), bool> _entGoCache = new();

    bool IsEntityGo(GameObject go)
    {
        var key = (go.assetsFile, go.m_PathID);
        if (_entGoCache.TryGetValue(key, out bool r)) return r;
        r = false;
        if (go.m_Components != null)
            foreach (var cp in go.m_Components)
                if (cp.TryGet(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && EntityClassNames.Contains(ms.m_ClassName)) { r = true; break; }
        _entGoCache[key] = r;
        return r;
    }

    // Recurse hook (non-root GameObjects): true = entered an entity subtree (Recurse decrements on the way out).
    bool EntityGoEnter(GameObject go)
    {
        if (!IsEntityGo(go)) return false;
        _entDepth++;
        return true;
    }

    Dictionary<long, List<MeshInstance3D>> _entAudit = null;   // verifier: entity GameObject → meshes built for it
    void EntityGoExit(GameObject go, Node node)   // Recurse hook, before its empty-node pruning
    {
        _entDepth--;
        if (node is Node3D n3 && !_entFixOff && _entOwnBuild == 0 && CountMeshes(node) == 0 && EntityOwnModelPath(go) is string own) EntityOwnModel(n3, own);
        if (_entAudit == null || _entDepth != 0 || node == null) return;
        var mis = node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().ToList();
        if (node is MeshInstance3D self) mis.Add(self);
        _entAudit[go.m_PathID] = mis;
    }

    // A nested entity whose copy in the monument draws nothing (workbench2.static on the oil rig: its MeshLOD states are
    // empty there) is drawn in the game from the entity's own prefab, which the client spawns by prefab id. Same name
    // (minus Unity's " (n)") in the string pool, same entity script on its root, and a model of its own.
    Dictionary<string, string> _poolByFile;
    readonly Dictionary<string, string> _entOwnCache = new(System.StringComparer.OrdinalIgnoreCase);
    int _entOwnBuild, _entOwnBuilt;
    string EntityOwnModelPath(GameObject g)
    {
        string n = DmgCounterRx.Replace(g.m_Name ?? "", "").Trim();
        if (n.Length == 0 || n.Contains("invis", System.StringComparison.OrdinalIgnoreCase) || pool == null) return null;
        if (_entOwnCache.TryGetValue(n, out var hit)) return hit;
        string r = null;
        _poolByFile ??= pool.Paths.Where(p => p.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase))
                                  .GroupBy(p => System.IO.Path.GetFileNameWithoutExtension(p), System.StringComparer.OrdinalIgnoreCase)
                                  .ToDictionary(x => x.Key, x => x.First(), System.StringComparer.OrdinalIgnoreCase);
        if (_poolByFile.TryGetValue(n, out var path) && ResolveDataGo(path) is GameObject own && own != g)
        {
            var cls = EntityClassesOf(g);
            if (cls.Count > 0 && EntityClassesOf(own).Overlaps(cls) && GoDrawsModel(own, 0, false)) r = path;
        }
        _entOwnCache[n] = r;
        return r;
    }

    HashSet<string> EntityClassesOf(GameObject g)
    {
        g.EnsureLinks();
        var h = new HashSet<string>();
        if (g.m_Components != null)
            foreach (var cp in g.m_Components)
                if (cp.TryGet(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && EntityClassNames.Contains(ms.m_ClassName)) h.Add(ms.m_ClassName);
        return h;
    }

    // Would Recurse draw a mesh somewhere under `g` (active, not a damage state / lower LOD, enabled renderer, resolvable mesh)?
    bool GoDrawsModel(GameObject g, int d, bool buildState)
    {
        g.EnsureLinks();
        if (g.m_Transform == null || d > 40) return false;
        if (d > 0 && ((!g.m_IsActive && !(buildState && _biomeVisKeep.Contains(g.m_PathID))) || IsDamageStateGo(g) || (buildState && _biomeVisSkip.Contains(g.m_PathID)) || (_skipLowerLODs && IsLowerLOD(g.m_Name)))) return false;
        Renderer mr = (Renderer)g.m_MeshRenderer ?? g.m_SkinnedMeshRenderer;
        if (mr != null && mr.m_Enabled)
        {
            var mref = MeshLodFallback(g, g.m_MeshFilter?.m_Mesh ?? g.m_SkinnedMeshRenderer?.m_Mesh);
            if (mref != null && mref.m_PathID != 0 && (mref.TryGet(out _) || BuiltinMesh(mref, g) != null)) return true;
        }
        if (mr == null && BreakShimMesh(g) != null) return true;   // Ferrite (PrefabBreakExtras.cs)
        foreach (var cr in g.m_Transform.m_Children)
            if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg) && GoDrawsModel(cg, d + 1, buildState)) return true;
        return false;
    }

    void EntityOwnModel(Node3D node, string path)
    {
        var go = ResolveDataGo(path);
        if (go == null) return;
        var holder = new Node3D { Name = "EntityModel" };
        node.AddChild(holder);
        _entOwnBuild++;
        try { LodStateKeep(() => { int budget = MaxPrefabGameObjects; Recurse(go, holder, true, ref budget, new HashSet<long>()); }); }
        finally { _entOwnBuild--; }
        if (CountMeshes(holder) == 0) { node.RemoveChild(holder); holder.Free(); } else _entOwnBuilt++;
    }

    // A prefab built inside another one (entity models, tree proxies) starts a root LOD scan that would clear the outer
    // prefab's LOD / HLOD state, and the outer biome-variant skips (path ids) could hit the inner prefab's objects: both
    // are set aside for the inner build.
    void LodStateKeep(System.Action build)
    {
        var byR = new Dictionary<long, Vector2>(_lodByRenderer); var cull = new HashSet<long>(_lodCullRenderer);
        var cut = _lodCut == null ? null : new HashSet<long>(_lodCut); float cutD = _lodCutDist; bool act = _lodBuildActive;
        var hOf = new Dictionary<long, MeshInstance3D>(_lodHlodOf); var hR = new Dictionary<long, MeshInstance3D>(_lodHlodRenderer);
        // biome-variant choices are path ids of the outer prefab's file: the inner prefab's ids can collide with them
        var bSkip = new HashSet<long>(_biomeVisSkip); var bKeep = new HashSet<long>(_biomeVisKeep);
        _biomeVisSkip.Clear(); _biomeVisKeep.Clear();
        try { build(); }
        finally
        {
            _lodByRenderer.Clear(); foreach (var kv in byR) _lodByRenderer[kv.Key] = kv.Value;
            _lodCullRenderer.Clear(); _lodCullRenderer.UnionWith(cull);
            _lodCut = cut; _lodCutDist = cutD; _lodBuildActive = act;
            _lodHlodOf.Clear(); foreach (var kv in hOf) _lodHlodOf[kv.Key] = kv.Value;
            _lodHlodRenderer.Clear(); foreach (var kv in hR) _lodHlodRenderer[kv.Key] = kv.Value;
            _biomeVisSkip.Clear(); _biomeVisSkip.UnionWith(bSkip); _biomeVisKeep.Clear(); _biomeVisKeep.UnionWith(bKeep);
        }
    }






}
