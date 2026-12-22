using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// gen28: monuments in the way of a road (found by the Road Bradley's hull sweep, SimRoadBradley.cs): a road that ends
// inside a monument (fishing village piers at the road end, a well at the end of a short road) is shortened to stop before
// it; a monument standing on a road's middle (a satellite dish) splits the road around it. A road piece left shorter than
// 15 m is removed. Monuments are never moved. Repeats until a sweep finds no monument in the way (at most 8 passes).
public partial class Main
{
    const float RcMonGap = 5f, RcMonEnd = 30f, RcMinRoad = 15f;

    static bool RcIsMonument(string p) => p != null && p.IndexOf("/autospawn/monument/", System.StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>Monuments the Bradley's hull sweep hits on usable roads: (road path, along, monument name).</summary>
    List<(PD pd, float s, string name)> RcMonumentHits()
    {
        var res = new List<(PD, float, string)>();
        BrdScan();
        foreach (var r in _brdRoads.Where(r => r.Uses && r.Pts.Count >= 2))
        {
            BrdSweep(r);
            var pd = r.Pv.Data; var wp = BrPts(pd); var wc = BrCum(wp);
            foreach (var iss in r.Issues.Where(i => i.Sev == 0 && i.Ins != null && RcIsMonument(InstPath(i.Ins))))
                res.Add((pd, BrProj(wp, wc, new Vector2(iss.At.X, -iss.At.Z)), System.IO.Path.GetFileNameWithoutExtension(InstPath(iss.Ins))));
        }
        _brdRoads.Clear(); _brdWorld = null;
        return res;
    }

    string RcMonumentRoads(List<IUndoable> ops)
    {
        int trimmed = 0, split = 0, removed = 0; var names = new SortedSet<string>();
        for (int pass = 0; pass < 8; pass++)
        {
            var hits = RcMonumentHits();
            if (hits.Count == 0) break;
            foreach (var g in hits.GroupBy(h => h.pd))
            {
                var pd = g.Key; var pv = _pathVizes.FirstOrDefault(v => v.Data == pd);
                if (pv == null || !_world.paths.Contains(pd)) continue;
                var wp = BrPts(pd); var wc = BrCum(wp); float L = wc[^1];
                var h = g.OrderBy(x => x.s).First(); names.Add(h.name);
                List<VD> Part(float a, float b)
                {
                    var l = new List<VD> { V(BrAt(wp, wc, a)) };
                    for (int i = 0; i < wp.Count; i++) if (wc[i] > a + 0.5f && wc[i] < b - 0.5f) l.Add(V(wp[i]));
                    l.Add(V(BrAt(wp, wc, b)));
                    return l;
                }
                static VD V(Vector3 v) => new VD(v.X, v.Y, v.Z);
                float h0 = h.s - RcMonGap, h1 = h.s + RcMonGap;
                bool nearStart = h.s < RcMonEnd, nearEnd = h.s > L - RcMonEnd;
                if (nearEnd || (!nearStart && h0 >= RcMinRoad && L - h1 < RcMinRoad))
                {   // the road runs into it at its end: stop before it
                    if (h0 < RcMinRoad) { RcDropPath(pv, ops); removed++; continue; }
                    var op = new PathNodesOp(this, pv, "road shortened before a monument", pd.nodes, Part(0, h0).ToArray(), pd.start, pd.end, pd.start, false, -1, -1); op.DoRedo(); ops.Add(op); trimmed++;
                }
                else if (nearStart || h0 < RcMinRoad)
                {   // at its start: start after it (the sweep found the first contact; the next pass trims further if needed)
                    float a = h.s + RcMonGap * 2f;
                    if (L - a < RcMinRoad) { RcDropPath(pv, ops); removed++; continue; }
                    var op = new PathNodesOp(this, pv, "road shortened before a monument", pd.nodes, Part(a, L).ToArray(), pd.start, pd.end, false, pd.end, -1, -1); op.DoRedo(); ops.Add(op); trimmed++;
                }
                else
                {   // in the middle: split around it
                    float b = h.s + RcMonGap * 2f;
                    var tail = Part(b, L);
                    var op = new PathNodesOp(this, pv, "road split around a monument", pd.nodes, Part(0, h0).ToArray(), pd.start, pd.end, pd.start, false, -1, -1); op.DoRedo(); ops.Add(op);
                    if (L - b >= RcMinRoad)
                    {
                        var npd = ClonePathProps(pd); npd.hierarchy = pd.hierarchy; npd.name = SplitPathName(pd.name); npd.nodes = tail.ToArray(); npd.start = false;
                        int ix = _world.paths.IndexOf(pd) + 1; if (ix <= 0) ix = _world.paths.Count;
                        _world.paths.Insert(ix, npd);
                        ops.Add(new PathAddOp(this, MakePathViz(npd, ix), ix, "road split around a monument (far side)"));
                    }
                    split++;
                }
            }
        }
        string r = trimmed + split + removed == 0 ? "" : $"roads clear of monuments: {trimmed} road end{(trimmed == 1 ? "" : "s")} shortened, {split} road{(split == 1 ? "" : "s")} split, {removed} short road{(removed == 1 ? "" : "s")} removed ({string.Join(", ", names.Take(6))})";
        if (r.Length > 0) GD.Print("[roadclear] " + r);
        return r;
    }

    void RcDropPath(PathViz pv, List<IUndoable> ops)
    {
        int ix = _world.paths.IndexOf(pv.Data);
        var op = new DeletePathOp(this, pv, 0, ix); op.DoRedo(); ops.Add(op);
    }
}
