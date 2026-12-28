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
    const int PerfBoostMax = 256, PerfBoostMeshes = 3000;
    Inst _perfBoostPrim; int _perfBoostN; readonly List<Inst> _perfBoostSel = new();   // selection the boosted set was made for
    readonly HashSet<Inst> _perfBoosted = new();
    float _perfFloor = PerfMinDist;

    // Every frame (PerfTick): re-range the instances that joined or left the selection.
    void PerfSyncBoost()
    {
        PerfSliceRun();   // SelectionPerf.cs: boosts applied a few ms per frame
        int n = _selection.Count;
        bool few = n <= PerfBoostMax;
        if (_selected == _perfBoostPrim && (few ? n : -1) == _perfBoostN && (!few || _selection.SequenceEqual(_perfBoostSel))) return;
        _perfBoostPrim = _selected; _perfBoostN = few ? n : -1; _perfBoostSel.Clear(); if (few) _perfBoostSel.AddRange(_selection);
        var want = new HashSet<Inst>();
        if (_selected != null) want.Add(_selected);
        // a group with monuments in it is tens of thousands of meshes: re-ranging them took seconds after every click, and all of
        // them were then drawn from anywhere on the map
        if (few)
        {
            int meshes = 0;
            foreach (var i in _selection)
            {
                meshes += _instGeo.TryGetValue(i, out var g) ? g.Meshes.Length : 40;
                if (meshes > PerfBoostMeshes) break;
                want.Add(i);
            }
        }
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
