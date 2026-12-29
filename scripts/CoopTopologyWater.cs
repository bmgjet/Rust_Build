using Godot;
using System;
using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

// coop20:
//  • Water follows topology from the other editors: received topology tiles (strokes, undo / redo, resyncs) only copied the
//    cells, so ocean / lake / river water stayed as it was until the next local rebuild. CoopFlushRefresh now marks the
//    topology received; once the Ocean / Oceanside / Offshore / River / Lake bits really differ from what the water was
//    last built from, the water is rebuilt — at once, then at most every CoopFixesInterval (or 4× the build time on big maps)
//    while a long stroke keeps sending, with a trailing rebuild for the last packets. The topology overlay refreshes too.
//  • Appearance "0 items": LoadPrefs validates the saved outfit before the Rust client is loaded, which built the clothes
//    catalog from the empty boot string pool and kept that empty list for the session (Outfit.cs OfCatalog now waits).
public partial class Main
{
    const double CoopTopologyWaterInterval = 0.75;
    byte[] _coopFixesWater;   // water bits per topology cell as of the last BuildWaterMesh
    bool _coopFixesPending; double _coopFixesNext; int _coopFixesRebuilds, _coopFixesReceived;

    static byte CoopTopologyWaterBits(int t) => (byte)(((t & OceanMask) != 0 ? 1 : 0) | ((t & RiverBit) != 0 ? 2 : 0) | ((t & LakeBit) != 0 ? 4 : 0));

    // BuildWaterMesh hook: what the water now shows
    void CoopTopologyWaterSnap()
    {
        var t = _topo;
        if (t == null || !CoopActive) { _coopFixesWater = null; return; }   // the first co-op change then rebuilds once
        if (_coopFixesWater == null || _coopFixesWater.Length != t.Length) _coopFixesWater = new byte[t.Length];
        for (int i = 0; i < t.Length; i++) _coopFixesWater[i] = CoopTopologyWaterBits(t[i]);
    }

    bool CoopTopologyWaterWaterChanged()
    {
        var t = _topo; var w = _coopFixesWater;
        if (t == null) return false;
        if (w == null || w.Length != t.Length) return true;
        for (int i = 0; i < t.Length; i++) if (CoopTopologyWaterBits(t[i]) != w[i]) return true;
        return false;
    }

    // CoopFlushRefresh hook: topology tiles from another editor were applied this frame
    void CoopTopologyWaterTopoReceived() { _coopFixesPending = true; _coopFixesReceived++; MarkLayerOverlayDirty(); }

    // CoopFlushRefresh hook (every co-op frame)
    void CoopTopologyWaterTick()
    {
        if (!_coopFixesPending) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (now < _coopFixesNext) return;
        _coopFixesPending = false;
        if (!CoopTopologyWaterWaterChanged()) { _coopFixesNext = now + 0.2; return; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        BuildWaterMesh();
        _coopFixesRebuilds++;
        _coopFixesNext = now + Math.Max(CoopTopologyWaterInterval, sw.Elapsed.TotalSeconds * 4);
    }

}
