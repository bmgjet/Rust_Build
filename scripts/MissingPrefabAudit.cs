using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using ASM = AssetStudio.Mesh;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// "Purple text" audit: every .prefab of the string pool that resolves to a GameObject is checked for what the editor
// would draw. A cheap data walk (same skip rules as Recurse) clears prefabs with a drawable mesh; the rest are built
// off-screen for real (PlacePrefab, incl. visual proxies) in time-sliced batches and the ones that still draw nothing
// are grouped by cause. Runs async with the shared progress window:
//   get_tree().root.get_node("Main").DebugPurpleAudit("", 0)   → "started"; poll DebugPurpleStatus(); report in purple_audit.txt
public partial class Main
{
    string _purpleStatus = "idle";


    sealed class PurpleRow { public string Path, Cause, Detail; public bool Marker; }

    async Task MissingPrefabAuditAsync(string filter, int max)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var paths = pool.Paths.Where(p => p.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase)
                                       && (filter.Length == 0 || p.Contains(filter, System.StringComparison.OrdinalIgnoreCase)))
                              .Distinct().OrderBy(p => p).ToList();
        if (max > 0 && paths.Count > max) paths = paths.Take(max).ToList();
        var b = BusyBegin("Prefab model audit", cancellable: true);
        int unresolved = 0, quickOk = 0, builtOk = 0, i = 0, errors = 0;
        var purple = new List<PurpleRow>();
        try
        {
            ulong slice = Time.GetTicksMsec();
            foreach (var path in paths)
            {
                if (b.Cancelled) break;
                i++;
                if (Time.GetTicksMsec() - slice > 30)
                {
                    BusyReport(b, i / (float)paths.Count, $"{i}/{paths.Count}  without model: {purple.Count}");
                    _purpleStatus = $"running {i}/{paths.Count} purple={purple.Count}";
                    await BusyFrames(1);
                    slice = Time.GetTicksMsec();
                }
                GameObject go;
                try { go = ResolveDataGo(path); } catch { go = null; }
                if (go == null) { unresolved++; continue; }
                try
                {
                    int budget = 4000;
                    if (QuickHasDrawable(go, true, ref budget, new HashSet<long>())) { quickOk++; continue; }
                    var node = PlacePrefab(go, path, new Vector3(0, -5000, 0), 0f);
                    int meshes = node != null ? CountMeshes(node) : 0;
                    bool marker = node != null && meshes == 0 && PurpleIsMarkerOnly(path, go);
                    node?.Free();
                    if (meshes > 0) { builtOk++; continue; }
                    var (cause, detail) = PurpleCause(path, go);
                    purple.Add(new PurpleRow { Path = path, Cause = cause, Detail = detail, Marker = marker });
                }
                catch (System.Exception ex) { errors++; purple.Add(new PurpleRow { Path = path, Cause = "error", Detail = ex.Message }); }
            }
        }
        finally { BusyEnd(b); }
        var sb = new System.Text.StringBuilder();
        int markers = purple.Count(r => r.Marker), loud = purple.Count - markers;
        string head = $"[purple] {i}/{paths.Count} prefabs in {sw.ElapsedMilliseconds} ms: unresolved={unresolved} meshOk={quickOk} proxyOk={builtOk} noModel={purple.Count} (neutral marker={markers}, label={loud}) errors={errors}";
        sb.AppendLine(head);
        sb.AppendLine("by cause:");
        foreach (var g in purple.GroupBy(r => r.Cause).OrderByDescending(g => g.Count()))
            sb.Append("  ").Append(g.Count().ToString().PadLeft(5)).Append("  ").Append(g.Key).Append("  (marker ").Append(g.Count(r => r.Marker)).AppendLine(")");
        sb.AppendLine("by folder:");
        foreach (var g in purple.GroupBy(r => string.Join("/", r.Path.Split('/').Take(3))).OrderByDescending(g => g.Count()).Take(40))
            sb.Append("  ").Append(g.Count().ToString().PadLeft(5)).Append("  ").AppendLine(g.Key);
        foreach (var g in purple.GroupBy(r => r.Cause).OrderByDescending(g => g.Count()))
        {
            sb.Append("== ").Append(g.Key).Append(' ').Append(g.Count()).AppendLine();
            foreach (var r in g) sb.Append(r.Marker ? "  m " : "  L ").Append(r.Path).Append("  ").AppendLine(r.Detail);
        }
        try { System.IO.File.WriteAllText(WP("purple_audit.txt"), sb.ToString()); } catch { }
        GD.Print(head);
        var summary = sb.ToString();
        int cut = summary.IndexOf("== ", System.StringComparison.Ordinal);
        _purpleStatus = "done " + (cut > 0 ? summary[..cut] : summary);
    }

    // Data-only twin of Recurse: does this hierarchy contain a renderer the editor draws?
    bool QuickHasDrawable(GameObject go, bool isRoot, ref int budget, HashSet<long> visited)
    {
        if (budget-- <= 0 || go == null) return false;
        go.EnsureLinks();
        var ut = go.m_Transform;
        if (ut == null || !visited.Add(ut.m_PathID)) return false;
        if (!isRoot && !go.m_IsActive) return false;
        if (!isRoot && (IsMotionBlurProxy(go) || IsDamageStateGo(go))) return false;
        Renderer mr = go.m_MeshRenderer;
        PPtr<ASM> meshRef = go.m_MeshFilter?.m_Mesh;
        if ((go.m_MeshFilter == null || mr == null) && go.m_SkinnedMeshRenderer != null) { mr = go.m_SkinnedMeshRenderer; meshRef = go.m_SkinnedMeshRenderer.m_Mesh; }
        if (mr != null) meshRef = MeshLodFallback(go, meshRef);
        if (mr != null && mr.m_Enabled && meshRef != null && mr.m_Materials != null && mr.m_Materials.Length > 0
            && !System.Array.TrueForAll(mr.m_Materials, p => p.m_FileID == 0 && p.m_PathID == 0)
            && mr.m_CastShadows != 3 && !(go.m_Name != null && go.m_Name.Replace("_", "").Contains("shadowproxy", System.StringComparison.OrdinalIgnoreCase)))
        {
            if (meshRef.TryGet(out var mesh) ? mesh.m_VertexCount > 0 && mesh.m_Vertices != null && mesh.m_Vertices.Length >= mesh.m_VertexCount * 3 : BuiltinMesh(meshRef, go) != null)
                return true;
        }
        var kids = new List<GameObject>();
        foreach (var cr in ut.m_Children)
            if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo)) kids.Add(cgo);
        var orphan = _skipLowerLODs ? OrphanLodKeep(kids, false) : null;
        foreach (var cgo in kids)
        {
            if (_skipLowerLODs && IsLowerLOD(cgo.m_Name) && !(orphan?.Contains(cgo) ?? false)) continue;
            if (QuickHasDrawable(cgo, false, ref budget, visited)) return true;
        }
        return false;
    }

    // Root MonoBehaviour class names (the entity / item type) + the GameObjectRef fields they carry.
    List<(string cls, MonoBehaviour mb)> RootBehaviours(GameObject go)
    {
        var l = new List<(string, MonoBehaviour)>();
        go.EnsureLinks();
        if (go.m_Components == null) return l;
        foreach (var cp in go.m_Components)
            if (cp.TryGet(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms)) l.Add((ms.m_ClassName, mb));
        return l;
    }

    static void CollectRefs(object v, string name, List<(string field, string guid)> acc, int depth)
    {
        if (depth > 4 || acc.Count > 12) return;
        if (v is System.Collections.Specialized.OrderedDictionary od)
        {
            if (od.Contains("guid") && od["guid"] is string g && g.Length > 0) { acc.Add((name, g)); return; }
            foreach (System.Collections.DictionaryEntry e in od) CollectRefs(e.Value, e.Key?.ToString(), acc, depth + 1);
        }
        else if (v is System.Collections.IList list)
            foreach (var x in list.Cast<object>().Take(8)) CollectRefs(x, name, acc, depth + 1);
    }

    (string cause, string detail) PurpleCause(string path, GameObject go)
    {
        var mbs = RootBehaviours(go);
        var classes = mbs.Select(m => m.cls).Distinct().ToList();
        var refs = new List<(string field, string guid)>();
        foreach (var (cls, mb) in mbs)
        {
            if (refs.Count > 12) break;
            try { CollectRefs(mb.ToType(), cls, refs, 0); } catch { }
        }
        string RefStr() => string.Join(" ", refs.Take(5).Select(r => r.field + "=" + (bundles.GuidToPath != null && bundles.GuidToPath.TryGetValue(r.guid, out var p) ? System.IO.Path.GetFileName(p) : "?")));
        string cls0 = classes.FirstOrDefault(c => c != "Transform") ?? "-";
        int renderers = 0, children = 0;
        void Walk(GameObject g, int d)
        {
            if (d > 6 || children > 2000) return;
            g.EnsureLinks();
            children++;
            if (g.m_MeshRenderer != null || g.m_SkinnedMeshRenderer != null) renderers++;
            if (g.m_Transform != null)
                foreach (var cr in g.m_Transform.m_Children)
                    if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, d + 1);
        }
        Walk(go, 0);
        string lp = path.ToLowerInvariant();
        string cause =
            lp.EndsWith(".item.prefab") ? "item definition" :
            lp.Contains("worldmodel") ? "worldmodel" :
            lp.Contains(".viewmodel") ? "viewmodel" :
            renderers > 0 ? "renderers dropped (" + cls0 + ")" :
            "no renderer (" + cls0 + ")";
        return (cause, $"[{string.Join(",", classes.Take(4))}] gos={children} r={renderers} {RefStr()}");
    }

    // Prefabs that legitimately have nothing to draw (triggers, sounds, logic) — shown with a small neutral marker.
    bool PurpleIsMarkerOnly(string path, GameObject go) => IsMeshlessPrefab(path);
}
