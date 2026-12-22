using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Prefabs that showed only their magenta name (MissingPrefabAudit.cs finds them):
//  • item definitions (*.item.prefab) draw their world model / deployed entity / wearable / projectile;
//    item pickups their itemModel, vehicle / horse spawners their first prefabToSpawn, animal corpses their ragdoll
//    (or the living animal) — ModelRefProxy, used by VisualProxyPath (ServerData.cs);
//  • human NPCs (scientists, bandits, shopkeepers, dwellers …) have no mesh of their own (the game dresses a
//    SkinnedMultiMesh player body at runtime): they wear the matching Rust suit (scientist / heavy / arctic / naval /
//    diving / nomad), like the co-op avatars;
//  • LOD sets without a LOD0 child (rock.worldmodel: w_rock_LOD1..3, beancan grenade) keep their best level;
//  • MeshLOD renderers whose MeshFilter is empty (the component sets States[0].mesh at runtime: workbench2.static,
//    cave_entrance_c, syringe_junk) draw that mesh;
//  • prefabs with nothing to draw (sounds, effects, UI, triggers, spawn points, sub-entity storages) get a small neutral
//    grey marker with a short-range grey name instead of the loud magenta diamond + label.
public partial class Main
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<(SerializedFile, long), string> _modelRefCache = new();
    static readonly string NoRef = "\0";

    static readonly string[] SuitPaths =
    {
        "assets/prefabs/clothes/suit.hazmat/scientist/scientistsuitwearable.prefab",        // 0 scientist
        "assets/prefabs/clothes/suit.heavyscientist/suit_heavyscientist.wearable.prefab",    // 1 heavy
        "assets/prefabs/clothes/suit.hazmat/scientist/scientistsuitarctic.prefab",           // 2 arctic
        "assets/prefabs/clothes/suit.hazmat/scientist/scientistsuitpeacekeeper.prefab",      // 3 peacekeeper
        "assets/prefabs/clothes/suit.hazmat/scientist/scientistsuitnaval.prefab",            // 4 naval
        "assets/prefabs/clothes/suit.hazmat/diver/divingsuit_hazmat.prefab",                 // 5 underwater
        "assets/prefabs/clothes/suit.hazmat/hazmat_suit.prefab",                             // 6 tunnel / player
        "assets/prefabs/clothes/suit.hazmat/nomad/hazmat_suit_nomadsuit.prefab",             // 7 bandits, vendors, others
    };

    // The suit a human NPC prefab is shown in (its real outfit is a server-side loadout).
    static string HumanNpcSuit(string path)
    {
        string p = (path ?? "").ToLowerInvariant();
        int i = p.Contains("heavy") ? 1 : p.Contains("arctic") ? 2 : p.Contains("peacekeeper") ? 3
              : p.Contains("ptboat") || p.Contains("rhib") || p.Contains("naval") ? 4
              : p.Contains("scientist") ? 0 : p.Contains("underwater") || p.Contains("diver") ? 5
              : p.Contains("tunneldweller") || p.Contains("assets/prefabs/player/") || p.Contains("bottest") ? 6 : 7;
        return SuitPaths[i];
    }

    static bool IsPlayerBodyGo(List<(string cls, MonoBehaviour mb)> mbs) => mbs.Any(m => m.cls is "SkinnedMultiMesh" or "PlayerModel");

    // Hook (VisualProxyPathUncached): the prefab a model-less entity / item stands for, or null.
    string ModelRefProxy(GameObject go, string path)
    {
        if (go == null || _purpleFixOff) return null;
        var key = (go.assetsFile, go.m_PathID);
        if (_modelRefCache.TryGetValue(key, out var c)) return ReferenceEquals(c, NoRef) ? null : c;
        _modelRefCache[key] = NoRef;   // cycle guard (A references B references A)
        string r = null;
        try { r = ModelRefProxyUncached(go, path); } catch { }
        _modelRefCache[key] = r ?? NoRef;
        return r;
    }

    string ModelRefProxyUncached(GameObject go, string path)
    {
        var mbs = RootBehaviours(go);
        if (mbs.Count == 0) return null;
        bool human = mbs.Any(m => m.cls == "PlayerMetabolism"), humanCorpse = mbs.Any(m => m.cls is "PlayerCorpse" or "NPCPlayerCorpse" or "LootableCorpse");
        if (human) return HumanNpcSuit(path ?? go.m_Name);   // nested NPCs (vendors in monuments) pass no path
        var cands = new List<string>();
        var fields = new Dictionary<string, System.Collections.Specialized.OrderedDictionary>();
        foreach (var (cls, mb) in mbs)
            if (!fields.ContainsKey(cls)) { try { if (mb.ToType() is System.Collections.Specialized.OrderedDictionary od) fields[cls] = od; } catch { } }
        void Add(string cls, string field)
        {
            if (cls != null) { if (fields.TryGetValue(cls, out var od) && od.Contains(field)) AddVal(od[field]); return; }
            foreach (var od in fields.Values) if (od.Contains(field)) AddVal(od[field]);
        }
        void AddVal(object v)
        {
            if (v is System.Collections.IList l) { foreach (var x in l) AddVal(x); return; }
            if (RefPath(v) is string p && !p.Equals(path, System.StringComparison.OrdinalIgnoreCase) && !p.Contains("building_planner", System.StringComparison.OrdinalIgnoreCase)) cands.Add(p);
        }
        Add("ItemDefinition", "worldModelPrefab");
        Add("ItemModDeployable", "entityPrefab");
        Add("ItemModEntity", "entityPrefab");
        Add("ItemModWearable", "entityPrefab");
        Add("ItemModProjectile", "projectileObject");
        Add(null, "itemModel");
        Add(null, "prefabRagdoll");
        Add(null, "SourceEntity");
        foreach (var od in fields.Values) AddNested(od, "prefabToSpawn", 0);   // VehicleSpawner / HorseSpawner: objectsToSpawn[].prefabToSpawn
        void AddNested(object v, string field, int depth)
        {
            if (depth > 4) return;
            if (v is System.Collections.Specialized.OrderedDictionary d) { if (d.Contains(field)) AddVal(d[field]); else foreach (System.Collections.DictionaryEntry e in d) AddNested(e.Value, field, depth + 1); }
            else if (v is System.Collections.IList l) foreach (var x in l) AddNested(x, field, depth + 1);
        }
        foreach (var cp in cands.Distinct())
        {
            var pgo = ResolveDataGo(cp);
            if (pgo == null) continue;
            if (IsPlayerBodyGo(RootBehaviours(pgo))) continue;   // runtime-dressed player body: only censor cubes in the prefab
            int budget = 4000;
            if (QuickHasDrawable(pgo, true, ref budget, new HashSet<long>()) || ModelRefProxy(pgo, cp) != null) return cp;
        }
        return humanCorpse ? HumanNpcSuit(path) : null;
    }

    // Hook (Recurse, renderer without a mesh): Rust MeshLOD assigns its first state's mesh at runtime.
    PPtr<ASM> MeshLodFallback(GameObject go, PPtr<ASM> meshRef)
    {
        if (_purpleFixOff || (meshRef != null && meshRef.m_PathID != 0)) return meshRef;
        foreach (var d in LodDescsFor(go))
            if (d.Kind == 1 && d.Meshes != null)
                foreach (var m in d.Meshes) if (m != null && m.m_PathID != 0) return m;
        return meshRef;
    }

    // Hook (Recurse child loop): children named *_LOD1.._LOD9 are skipped as lower LODs, but some sets have no LOD0
    // child (w_rock_LOD1/2/3 where LOD1 holds the LOD0 mesh). Keep the lowest level of a set that has no LOD0 sibling
    // and whose parent draws nothing itself.
    HashSet<GameObject> OrphanLodKeep(List<GameObject> kids, bool parentDraws)
    {
        if (parentDraws || kids.Count == 0 || _purpleFixOff) return null;
        HashSet<GameObject> keep = null;
        Dictionary<string, (GameObject go, int lvl)> best = null;
        foreach (var k in kids)
        {
            string n = k.m_Name;
            k.EnsureLinks();
            if (!IsLowerLOD(n) || (k.m_MeshFilter == null && k.m_SkinnedMeshRenderer == null)) continue;
            int at = LodTokenAt(n);
            if (at < 0) continue;
            string bas = n[..at].TrimEnd('_', ' ', '-', '.').ToLowerInvariant();
            int lvl = n[at + 3] - '0';
            best ??= new();
            if (!best.TryGetValue(bas, out var b) || lvl < b.lvl) best[bas] = (k, lvl);
        }
        if (best == null) return null;
        foreach (var (bas, b) in best)
        {
            bool hasLod0 = kids.Any(k => k != b.go && !IsLowerLOD(k.m_Name) && k.m_Name != null
                && (bas.Length == 0 ? k.m_Name.Contains("lod0", System.StringComparison.OrdinalIgnoreCase) : k.m_Name.StartsWith(bas, System.StringComparison.OrdinalIgnoreCase)));
            if (!hasLod0) (keep ??= new()).Add(b.go);
        }
        return keep;
    }

    static int LodTokenAt(string n)
    {
        for (int i = 0; i + 3 < n.Length; i++)
            if ((n[i] == 'l' || n[i] == 'L') && (n[i + 1] == 'o' || n[i + 1] == 'O') && (n[i + 2] == 'd' || n[i + 2] == 'D') && n[i + 3] >= '1' && n[i + 3] <= '9')
                return i;
        return -1;
    }

    // ---------------------------------------------------------------- neutral marker
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _meshlessCache = new(System.StringComparer.OrdinalIgnoreCase);
    static readonly Color MarkerColor = new Color(0.4f, 0.42f, 0.44f);
    StandardMaterial3D _neutralMarkerMat;
    Godot.Mesh _neutralMarkerMesh;

    // A prefab the game itself shows nothing of by default — no active, enabled renderer with a mesh and material
    // (sounds, effects, UI, triggers, spawn points, logic, sub-entity seats / storages whose art is switched off)
    // and no model it stands for: nothing is missing, it simply has nothing to draw.
    bool IsMeshlessPrefab(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return false;
        if (_meshlessCache.TryGetValue(path, out var r)) return r;
        r = false;
        try
        {
            var go = ResolveDataGo(path);
            int budget = 20000;
            if (go != null) r = !QuickHasDrawable(go, true, ref budget, new HashSet<long>()) && ModelRefProxy(go, path) == null;
        }
        catch { r = false; }
        _meshlessCache[path] = r;
        return r;
    }

    // Hook (AddPrefabGizmo, after trigger volumes): true when the neutral marker was added.
    bool AddNeutralMarker(Node3D root, string path)
    {
        if (_purpleFixOff || !IsMeshlessPrefab(path)) return false;
        _neutralMarkerMat ??= new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = MarkerColor };
        _neutralMarkerMesh ??= new BoxMesh { Size = new Vector3(0.3f, 0.3f, 0.3f) };
        root.AddChild(new MeshInstance3D { Name = "Gizmo", Mesh = _neutralMarkerMesh, MaterialOverride = _neutralMarkerMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Position = new Vector3(0, 0.15f, 0) });
        root.AddChild(new Label3D
        {
            Name = "GizmoLabel",
            Text = System.IO.Path.GetFileNameWithoutExtension(path),
            FontSize = 20, PixelSize = 0.008f, OutlineSize = 4,
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            Modulate = new Color(0.7f, 0.71f, 0.72f, 0.75f),
            Position = new Vector3(0, 0.55f, 0),
            VisibilityRangeEnd = 30f,
            Visible = _gizmoLabels,
        });
        return true;
    }

    // Debug: switch this branch's fixes off (before/after screenshots). Caches filled while off stay empty.
    bool _purpleFixOff;


}
