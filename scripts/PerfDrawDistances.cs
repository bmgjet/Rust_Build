using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Draw-distance guarantees for an editor (on top of PerfModes.cs): placed map prefabs are drawn to at least PerfMinDist
// whatever the category maximum / detail distance / game cull distance / vegetation thinning say, and the selected
// prefabs (up to PerfBoostMax of a multi-selection, else the primary one) are never culled at all.
public partial class Main
{
    const int PerfBoostMax = 256;
    readonly HashSet<Inst> _perfBoosted = new();
    float _perfFloor = PerfMinDist;

    // Every frame (PerfTick): re-range the instances that joined or left the selection.
    void PerfSyncBoost()
    {
        PerfSliceRun();   // SelectionPerf.cs: boosts applied a few ms per frame
        int n = _selection.Count;
        bool few = n <= PerfBoostMax;
        int wantN = few ? n : 0;
        if (_selected != null && (!few || !_selection.Contains(_selected))) wantN++;
        bool same = wantN == _perfBoosted.Count && (!few || _selection.TrueForAll(_perfBoosted.Contains)) && (_selected == null || _perfBoosted.Contains(_selected));
        if (same) return;
        var want = new HashSet<Inst>();
        if (few) want.UnionWith(_selection);
        if (_selected != null) want.Add(_selected);
        var drop = _perfBoosted.Where(i => !want.Contains(i)).ToList();
        var add = want.Where(i => !_perfBoosted.Contains(i)).ToList();
        _perfBoosted.Clear(); _perfBoosted.UnionWith(want);
        float det = _gfx.Detail, veg = Math.Clamp(_gfx.Vegetation, 0f, 1f);
        foreach (var i in drop) PerfSliceEnqueue(i);   // SelectionPerf.cs: a monument re-ranged at once took 40–100 ms on select
        foreach (var i in add) PerfSliceEnqueue(i);
    }

    // Farthest distance any part of the instance is drawn at (∞ = no cull, 0 = never drawn).
    static float PerfInstDrawDist(Node n)
    {
        float best = 0f;
        void W(Node nd)
        {
            if (nd is MeshInstance3D mi && mi.Mesh != null && mi.Visible && (mi.Layers & 1u) != 0)
            {
                float e = mi.VisibilityRangeEnd <= 0f ? float.PositiveInfinity : mi.VisibilityRangeEnd;
                if (e > mi.VisibilityRangeBegin) best = Math.Max(best, e);
            }
            foreach (var c in nd.GetChildren()) W(c);
        }
        W(n);
        return best;
    }

}

public partial class Main
{
}
