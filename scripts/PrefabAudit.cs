using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using GTransform = Godot.Transform3D;
using GAABB = Godot.Aabb;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Prefab audit: walks every .prefab in the string pool the same way Recurse builds it and reports the ones
// that would render nothing (the magenta name-label placeholder), with the reason. Run from eval:
//   get_tree().root.get_node("Main").DebugPrefabAudit("")        → all prefabs
//   get_tree().root.get_node("Main").DebugPrefabTree("assets/…") → one prefab's hierarchy + mesh status
public partial class Main
{
    sealed class AuditStat
    {
        public int Renderers, Meshes, NoMaterial, EmptyMesh, LodSkipped, Gos;
        public readonly List<string> Missing = new();
    }

    void AuditWalk(GameObject go, AuditStat st, HashSet<long> visited, int depth)
    {
        if (go == null || depth > 64 || st.Gos > MaxPrefabGameObjects) return;
        go.EnsureLinks();
        var ut = go.m_Transform;
        if (ut == null || !visited.Add(ut.m_PathID)) return;
        st.Gos++;
        Renderer mr = go.m_MeshRenderer;
        PPtr<ASM> meshRef = go.m_MeshFilter?.m_Mesh;
        if ((go.m_MeshFilter == null || mr == null) && go.m_SkinnedMeshRenderer != null) { mr = go.m_SkinnedMeshRenderer; meshRef = go.m_SkinnedMeshRenderer.m_Mesh; }
        if (mr != null && meshRef != null)
        {
            st.Renderers++;
            bool noMat = mr.m_Materials != null && mr.m_Materials.Length > 0 && System.Array.TrueForAll(mr.m_Materials, p => p.m_FileID == 0 && p.m_PathID == 0);
            if (noMat) st.NoMaterial++;
            else if (!meshRef.TryGet(out var mesh)) { if (BuiltinMesh(meshRef, go) != null) st.Meshes++; else st.Missing.Add(MeshRefName(meshRef, go)); }
            else if (mesh.m_VertexCount == 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length < mesh.m_VertexCount * 3) st.EmptyMesh++;
            else st.Meshes++;
        }
        foreach (var cr in ut.m_Children)
            if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo))
            {
                if (_skipLowerLODs && IsLowerLOD(cgo.m_Name)) { st.LodSkipped++; continue; }
                AuditWalk(cgo, st, visited, depth + 1);
            }
    }

    static string MeshRefName(PPtr<ASM> p, GameObject owner)
    {
        if (p.m_FileID == 0 && p.m_PathID == 0) return "null";
        string file = "self";
        var ext = owner.assetsFile?.m_Externals;
        if (p.m_FileID > 0 && ext != null && p.m_FileID - 1 < ext.Count) file = ext[p.m_FileID - 1].fileName ?? ext[p.m_FileID - 1].pathName;
        return $"{file}#{p.m_PathID}";
    }



    // Tools > Prefab Test Grid: every library prefab matching the library search box, laid out in a grid.
    void ConfirmPrefabGrid()
    {
        if (world == null || _allPaths == null) return;
        string f = _search?.Text?.Trim() ?? "";
        int n = _allPaths.Count(p => f.Length == 0 || p.Contains(f, System.StringComparison.OrdinalIgnoreCase));
        var dlg = new ConfirmationDialog
        {
            Title = "Prefab Test Grid",
            DialogText = $"Place {n} prefab(s) {(f.Length == 0 ? "(the whole library — slow, needs a big map)" : $"matching \"{f}\"")} in a grid from the map corner?\n"
                       + "Prefabs without a model show a small grey marker with their name. Undo removes the whole grid.",
        };
        dlg.Confirmed += () => { dlg.QueueFree(); _ = PrefabGridUiAsync(f); };   // PrefabGridUi.cs: progress window, Cancel
        dlg.Canceled += () => dlg.QueueFree();
        AddChild(dlg);
        dlg.PopupCentered();
    }

    // Bounds of every mesh under `root`, in root's local space.
    static GAABB LocalBounds(Node3D root)
    {
        GAABB acc = default; bool any = false;
        void Walk(Node n, GTransform xf)
        {
            foreach (var c in n.GetChildren())
            {
                if (c is not Node3D c3) continue;
                var cxf = xf * c3.Transform;
                if (c3 is MeshInstance3D mi && mi.Mesh != null && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly)
                {
                    var b = cxf * mi.Mesh.GetAabb();
                    acc = any ? acc.Merge(b) : b; any = true;
                }
                Walk(c3, cxf);
            }
        }
        Walk(root, GTransform.Identity);
        return any ? acc : new GAABB(new Vector3(-1, 0, -1), new Vector3(2, 2, 2));
    }


}
