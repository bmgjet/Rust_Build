using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Monument HLOD (LODMasterMesh) without overlap: the game swaps the baked low-res proxy in for its ChildComponents as one
// unit, by the master's distance. Here the proxy is the Godot visibility parent of every mesh built for those components
// (all their LOD copies too): Godot draws them only while the camera is closer than the proxy's begin distance, so exactly
// one of the two is drawn — no z-fighting, no blurry atlas over the detail, no gap. The begin distance is kept outside the
// proxy's own footprint so walking inside a large monument never shows it.
public partial class Main
{
    readonly Dictionary<long, MeshInstance3D> _lodHlodOf = new();        // LOD component → HLOD node of the prefab being built
    readonly Dictionary<long, MeshInstance3D> _lodHlodRenderer = new();  // RendererLOD renderer → HLOD node

    bool _lodHlodParentOff;   // A/B: the old cut at the HLOD distance

    void LodHlodMade(MeshInstance3D hl, LodDesc d)
    {
        if (_lodHlodParentOff) return;
        foreach (long c in d.Children) _lodHlodOf[c] = hl;
        var a = hl.Mesh.GetAabb();
        hl.SetMeta("lodmin", 0.5f * new Vector2(a.Size.X, a.Size.Z).Length());   // distance is measured to the AABB centre
    }

    MeshInstance3D LodHlodFor(AssetStudio.GameObject go, AssetStudio.Renderer mr)
    {
        if (_lodHlodOf.Count == 0 || EntLodOwn) return null;   // MonumentEntities.cs
        foreach (var d in LodDescsFor(go)) if (d.Kind == 1 && _lodHlodOf.TryGetValue(d.CompId, out var h)) return h;
        return _lodHlodRenderer.TryGetValue(mr.m_PathID, out var h2) ? h2 : null;
    }

    static void LodHlodChild(MeshInstance3D mi, MeshInstance3D hl)
    {
        if (hl == null || mi == null || mi == hl) return;
        mi.VisibilityParent = mi.GetPathTo(hl);
    }

    // Verifier part (DebugMatFidelity): HLOD children of a built prefab: (with parent, parent resolves to the HLOD).
    static (int withParent, int resolved) LodHlodChildren(Node root)
    {
        int w = 0, ok = 0;
        foreach (var m in root.FindChildren("*", "MeshInstance3D", true, false).Cast<MeshInstance3D>())
        {
            if (m.VisibilityParent.IsEmpty) continue;
            w++;
            if (m.GetNodeOrNull(m.VisibilityParent) is MeshInstance3D p && p.Name.ToString().EndsWith("_HLOD")) ok++;
        }
        return (w, ok);
    }

    // FPS / screenshot helper: places `path` at (x, ground, z) with the end-of-load draw distances (HLOD parent on/off);
    // empty path removes it.
    Node3D _lodProbe;

}
