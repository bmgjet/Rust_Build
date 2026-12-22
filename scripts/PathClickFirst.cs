using Godot;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// misc29: while Path Tools is open, a click goes to the paths first: a node of the selected path (screen-space radius, so small
// handles far away are still hit), then a path's drawn line (its ribbon width, at least PathFirstPx), and only then to prefabs
// (monuments used to win because their bounds cover the road). Hook in the select-mode click before the prefab pick.
public partial class Main
{
    const float PathFirstPx = 10f;
    string _pathFirstLast = "";

    bool PathClickFirst(Vector2 mouse)
    {
        if (_pathPanel?.Visible != true || _cam == null || world == null) return false;
        // 1) a node of the selected path near the cursor
        if (_selPath?.Data?.nodes != null)
        {
            int ni = PathNodeNearPx(mouse, PathFirstPx + 4f);
            if (ni >= 0)
            {
                PedSyncSel();
                _pedInterest = -1;
                if (Input.IsKeyPressed(Key.Shift))
                {
                    if (_pedSel.Contains(ni)) { _pedSel.Remove(ni); _selNode = _pedSel.Count > 0 ? _pedSel[^1] : -1; }
                    else { _pedSel.Add(ni); _selNode = ni; }
                }
                else
                {
                    if (!_pedSel.Contains(ni) || _pedSel.Count <= 1) { _pedSel.Clear(); _pedSel.Add(ni); }
                    _selNode = ni;
                    PedBeginDrag(mouse, -1);
                }
                _pathFirstLast = "node " + ni;
                return true;
            }
        }
        // 2) a path's line (precise pick even when "Precise pick" is off: the bounding box would cover half the map)
        bool was = _pedPrecisePick; _pedPrecisePick = true;
        PathViz pv;
        try { PathEdPick(mouse, out pv); } finally { _pedPrecisePick = was; }
        if (pv == null) { _pathFirstLast = "none"; return false; }
        HidePickList();
        if (pv != _selPath) SelectPath(pv);
        PathSelectNodeAtPick();   // PathEditor.cs: a road clicked on the ground under its path
        MarqueePressPath(mouse);   // BoxSelect.cs: a drag from a path boxes, as before
        _pathFirstLast = "path " + (pv.Data?.name ?? "?");
        return true;
    }

    int PathNodeNearPx(Vector2 mouse, float px)
    {
        int best = -1; float bd = px;
        for (int i = 0; i < _nodeWorld.Count; i++)
        {
            var g = _nodeWorld[i];
            if (_cam.IsPositionBehind(g)) continue;
            float d = _cam.UnprojectPosition(g).DistanceTo(mouse);
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }
}
