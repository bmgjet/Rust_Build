using Godot;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Play mode shows the map as a player sees it. Editor-only overlays that stayed up from the edit session — the selected
// path's node handles + green node numbers + highlight + node gizmo, the selection box, IO slot handles / labels, orphan IO
// markers, NPC spawner spheres + tags, logic-prefab gizmos and purple's grey markers with their name tags, zip-line test
// markers / labels, the road preview, powerline path ribbons — are hidden on enter and restored on exit. Per-frame overlays (path editor) check
// _playMode themselves. View ▸ Volumes stays as the user set it.
public partial class Main
{
    readonly List<Node3D> _playOverlayHidden = new();
    PathViz _playPathOverlayPv; Material _playPathOverlay;

    // PlayExtrasEnter hook
    void PlayOverlaysEnter()
    {
        _playOverlayHidden.Clear();
        foreach (var n in PlayEditorOverlays()) if (n.Visible) { n.Visible = false; _playOverlayHidden.Add(n); }
        _playPathOverlayPv = null; _playPathOverlay = null;
        if (_selPath != null && IsInstanceValid(_selPath.Mesh) && _selPath.Mesh.MaterialOverlay != null)
        {
            _playPathOverlayPv = _selPath; _playPathOverlay = _selPath.Mesh.MaterialOverlay;
            _selPath.Mesh.MaterialOverlay = null;
        }
    }

    // PlayExtrasExit hook
    void PlayOverlaysExit()
    {
        foreach (var n in _playOverlayHidden) if (IsInstanceValid(n)) n.Visible = true;
        _playOverlayHidden.Clear();
        if (_playPathOverlayPv != null && _playPathOverlayPv == _selPath && IsInstanceValid(_selPath.Mesh) && _selPath.Mesh.MaterialOverlay == null)
            _selPath.Mesh.MaterialOverlay = _playPathOverlay;
        _playPathOverlayPv = null; _playPathOverlay = null;
    }

    IEnumerable<Node3D> PlayEditorOverlays()
    {
        bool Ok(Node3D n) => n != null && IsInstanceValid(n);
        foreach (var n in new Node3D[] { _handleMM, _selBox, _ioHandleRoot, _ioTgtRoot, _ioMarkerRoot, _npcMarkerRoot, _roadPreviewRoot, _pedLabelRoot, _pedSelMM, _pedGizmo })
            if (Ok(n)) yield return n;
        if (Ok(_zipRoot))
            foreach (var c in _zipRoot.GetChildren()) if (c is Node3D z && z.Name != "Cables") yield return z;   // cables stay: they are real zip lines
        foreach (var pv in _pathVizes)   // powerline paths: a flat yellow editor ribbon (the game has only the towers + wires)
            if (pv.Data?.name != null && pv.Data.name.StartsWith("Powerline") && Ok(pv.Mesh)) yield return pv.Mesh;
        foreach (var ins in instances)
        {
            if (ins.Node == null || !IsInstanceValid(ins.Node)) continue;
            if (ins.Node.GetNodeOrNull<Node3D>("Gizmo") is Node3D g) yield return g;
            if (ins.Node.GetNodeOrNull<Node3D>("GizmoLabel") is Node3D l) yield return l;
        }
    }



    bool PlayOwnedNode(Node n)
    {
        for (var p = n; p != null; p = p.GetParent())
            if (p == _playRoot || p == _cam) return true;
        return false;
    }
}
