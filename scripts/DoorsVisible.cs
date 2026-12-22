using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Door / hatch visibility diagnostics.
public partial class Main
{

    // Godot node name of a GameObject (set_name replaces . : @ / " %).
    static string DoorNodeName(string n)
    {
        if (string.IsNullOrEmpty(n)) return "";
        var c = n.ToCharArray();
        for (int i = 0; i < c.Length; i++) if (c[i] is '.' or ':' or '@' or '/' or '"' or '%') c[i] = '_';
        return new string(c);
    }

    // Built node of each child GameObject (same order / first unused node of that name, as Recurse adds them).
    static List<(GameObject go, Node node)> DoorChildNodes(GameObject g, Node n)
    {
        var res = new List<(GameObject, Node)>();
        var used = new HashSet<Node>();
        foreach (var cg in GoChildren(g))
        {
            Node cn = null;
            if (n != null && cg.m_IsActive)
            {
                string nm = DoorNodeName(cg.m_Name);
                var lt = cg.m_Transform != null ? LocalTransform(cg.m_Transform) : Transform3D.Identity;
                // same name and transform; a second sibling of the same name gets Godot's generated "@Class@id" name
                foreach (var ch in n.GetChildren())
                    if (!used.Contains(ch) && ch is Node3D c3 && (ch.Name.ToString() == nm || ch.Name.ToString().StartsWith("@")) && c3.Transform.IsEqualApprox(lt)) { cn = ch; break; }
                if (cn == null) foreach (var ch in n.GetChildren()) if (!used.Contains(ch) && ch.Name.ToString() == nm) { cn = ch; break; }
                if (cn != null) used.Add(cn);
            }
            res.Add((cg, cn));
        }
        return res;
    }

    // Node a prefab root GameObject was built into under the instance root (a root renderer becomes a child mesh).
    static Node DoorRootNode(GameObject go, Node instNode)
    {
        if (((Renderer)go.m_MeshRenderer ?? go.m_SkinnedMeshRenderer) == null) return instNode;
        string nm = DoorNodeName(go.m_Name);
        foreach (var ch in instNode.GetChildren()) if (ch is MeshInstance3D && ch.Name.ToString().StartsWith(nm.Length > 0 ? nm : "go_")) return ch;
        return instNode;
    }

    // A renderer node is drawn at distance d when it, or one of its game-LOD siblings (<name>_LOD#), has a mesh, is
    // visible in the tree and its visibility range covers d.
    static bool DoorDrawnAt(MeshInstance3D mi, float d)
    {
        bool Ok(MeshInstance3D m) => m.Mesh != null && m.Mesh.GetSurfaceCount() > 0 && m.Mesh.GetAabb().Size.Length() > 0.02f && m.IsVisibleInTree() && (m.Layers & 1u) != 0
            && m.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly
            && m.VisibilityRangeBegin <= d && (m.VisibilityRangeEnd <= 0f || m.VisibilityRangeEnd > d);
        if (Ok(mi)) return true;
        string key = DoorLodKey(mi.Name);
        foreach (var s in mi.GetParent().GetChildren()) if (s is MeshInstance3D sm && sm != mi && DoorLodKey(sm.Name) == key && Ok(sm)) return true;
        return false;
    }


}

public partial class Main
{
    static readonly System.Text.RegularExpressions.Regex DoorLodRx = new(@"_lod\d.*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static string DoorLodKey(string n) => DoorLodRx.Replace(n ?? "", "");
}

public partial class Main
{
    // View > Show Volumes toggles only its own overlays (collider placeholders, trigger-volume gizmos). It used to toggle
    // every node built from a layer-21 GameObject too — Rust's Construction layer: doors, hatches, vents, elevator doors —
    // so switching the view off again hid them all (and switching it on forced hidden game-LOD copies visible).
    bool IsVolumeOverlay(Node n) => n is MeshInstance3D mi && mi.MaterialOverride != null && (mi.MaterialOverride == _volMat || mi.MaterialOverride == _volGizmoMat);

}
