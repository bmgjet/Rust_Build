using Godot;
using System.Collections.Generic;

namespace RustBuild;

// Placing a prefab lands on whatever is under the pointer: a monument's floor, roof or wall, another prefab, or the
// terrain, whichever is nearest along the ray (it used to always go through to the terrain). The ghost previews the same.
public partial class Main
{
    const float PsCell = 32f;
    readonly Dictionary<(int, int), List<Inst>> _psGrid = new();
    readonly HashSet<Inst> _psSeen = new();
    readonly List<(Inst ins, float tb)> _psCands = new();
    int _psGridStamp = -1;
    bool _placeOnPrefab;   // the last PlaceSurfaceRay hit a prefab, not the terrain (ApplyPlacementSnap reads and clears it)

    // Every drawn prefab by the 32 m cells its bounds cover; rebuilt when prefabs are added, removed or edited (undo step).
    void PsGridEnsure()
    {
        int stamp = instances.Count * 7919 + _undoTop;
        if (stamp == _psGridStamp) return;
        _psGridStamp = stamp;
        _psGrid.Clear();
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !ins.Node.IsInsideTree()) continue;
            var g = InstGeoOf(ins);
            if (g == null || !g.Any) continue;
            int x0 = (int)Mathf.Floor(g.All.Position.X / PsCell), x1 = (int)Mathf.Floor(g.All.End.X / PsCell);
            int z0 = (int)Mathf.Floor(g.All.Position.Z / PsCell), z1 = (int)Mathf.Floor(g.All.End.Z / PsCell);
            if ((long)(x1 - x0 + 1) * (z1 - z0 + 1) > 4096) continue;   // degenerate bounds
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    if (!_psGrid.TryGetValue((x, z), out var l)) _psGrid[(x, z)] = l = new List<Inst>();
                    l.Add(ins);
                }
        }
    }

    // Nearest surface along the ray: terrain or a visible prefab mesh (triangle-accurate, PickCache.cs).
    bool PlaceSurfaceRay(Vector3 o, Vector3 d, out Vector3 hit)
    {
        _placeOnPrefab = false;
        bool any = RayTerrain(o, d, out hit);
        float best = any ? (hit - o).Dot(d) : 4000f;
        PsGridEnsure();
        _psCands.Clear(); _psSeen.Clear();
        // walk the cells under the ray (with their neighbours) up to the terrain hit
        float hl = new Vector2(d.X, d.Z).Length();
        int n = hl < 1e-4f ? 1 : (int)(best * hl / (PsCell * 0.5f)) + 2;
        for (int k = 0; k < n; k++)
        {
            var p = o + d * (hl < 1e-4f ? 0f : k * PsCell * 0.5f / hl);
            int cx = (int)Mathf.Floor(p.X / PsCell), cz = (int)Mathf.Floor(p.Z / PsCell);
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (!_psGrid.TryGetValue((cx + dx, cz + dz), out var l)) continue;
                    foreach (var ins in l)
                    {
                        if (!_psSeen.Add(ins) || ins.Deleted || ins.Node == null || !ins.Node.IsInsideTree() || !ins.Node.Visible) continue;
                        if (_hiddenByFilter.Contains(ins)) continue;
                        var g = InstGeoOf(ins);
                        if (g == null || !g.Any) continue;
                        if (RayAabb(o, d, g.All, out float tb) && tb < best) _psCands.Add((ins, tb));
                    }
                }
        }
        if (_psCands.Count == 0) return any;
        _psCands.Sort((a, b) => a.tb.CompareTo(b.tb));
        foreach (var (ins, tb) in _psCands)
        {
            if (tb >= best) break;
            if (IsTriggerVolume(InstPath(ins))) continue;   // trigger / volume gizmo boxes are not surfaces
            float t = Mathf.Max(tb, 0f);
            if (!PickRefineFast(ins, o, d, ref t) || t <= 0f || t >= best) continue;
            best = t; any = true; _placeOnPrefab = true;
        }
        if (_placeOnPrefab) hit = o + d * best;
        return any;
    }
}
