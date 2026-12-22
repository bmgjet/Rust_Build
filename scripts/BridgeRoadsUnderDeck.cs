using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// bridge57 (a road "flying" under a road bridge, 5 m over the river bed): a ring road that runs out along a
// point of land and back crossed the river twice at the same place. The first crossing got the bridge (the road split at its
// ends); the second, under that deck, was dropped as "already bridged" (RoadBridgesPending) and kept its old line through the river,
// while the bridge took the road's embankment away under the deck. After the Bridges step a road that still crosses a river
// inside a road deck's outline is the same crossing: its stretch through the bridge area (the deck's outline widened by the
// ramps' reach) goes, and its two parts end on the deck ends.
public partial class Main
{
    void BridgeRoadsUnderDeck(List<IUndoable> ops)
    {
        var decks = _roadBridgesDecks.Where(d => !d.rail).ToList();
        if (decks.Count == 0 || _world?.paths == null) return;
        int split = 0; var skip = new HashSet<(MapIO.PathData, Vector2)>();
        for (int guard = 0; guard < 100; guard++)
        {
            bool did = false;
            foreach (var x in BrCrossings(true, false))
            {
                if (skip.Contains((x.Way, x.P))) continue;
                var hit = decks.Where(d => RoadBridgesInRect(x.P, d.a, d.b, d.hw + 2f)).ToList();
                if (hit.Count == 0) continue;
                var d = hit[0];
                var pd = x.Way; var n = pd.nodes;
                var pv = _pathVizes.FirstOrDefault(v => v.Data == pd); if (pv == null) continue;
                var dir = (d.b - d.a).Normalized();
                bool Area(int i) => RoadBridgesInRect(new Vector2(n[i].x, n[i].z), d.a - dir * 6f, d.b + dir * 6f, d.hw + 12f);
                // the node nearest the crossing, then out both ways while inside the bridge area
                var wp = BrPts(pd); var wc = BrCum(wp);
                int k = 0; float best = float.MaxValue;
                for (int i = 0; i < n.Length; i++) { float dd = Mathf.Abs(wc[i] - x.SWay); if (dd < best) { best = dd; k = i; } }
                int i0 = k, i1 = k;
                while (i0 > 0 && Area(i0 - 1)) i0--;
                while (i1 < n.Length - 1 && Area(i1 + 1)) i1++;
                VD End(int j) { var u = new Vector2(n[j].x, n[j].z); bool nearA = u.DistanceTo(d.a) <= u.DistanceTo(d.b); var e = nearA ? d.a : d.b; return new VD(e.X, nearA ? d.ya : d.yb, e.Y); }
                var head = n.Take(i0).ToList(); var tail = n.Skip(i1 + 1).ToList();
                if (head.Count > 0) head.Add(End(i0 - 1));
                if (tail.Count > 0) tail.Insert(0, End(i1 + 1));
                bool hasHead = head.Count >= 2, hasTail = tail.Count >= 2;
                var keep = hasHead ? head : hasTail ? tail : null;
                if (keep == null) { skip.Add((pd, x.P)); continue; }   // a road wholly inside the bridge area: left as it is
                {
                    var op = new PathNodesOp(this, pv, "bridge: road under the deck split", pd.nodes, keep.ToArray(), pd.start, pd.end, hasHead ? pd.start : false, hasHead ? false : pd.end, -1, -1);
                    op.DoRedo(); ops.Add(op);
                    if (hasHead && hasTail)
                    {
                        var npd = ClonePathProps(pd); npd.hierarchy = pd.hierarchy;
                        npd.name = SplitPathName(pd.name); npd.nodes = tail.ToArray(); npd.start = false; npd.end = pd.end;
                        int ix = _world.paths.IndexOf(pd) + 1; if (ix <= 0) ix = _world.paths.Count;
                        _world.paths.Insert(ix, npd);
                        var npv = MakePathViz(npd, ix);
                        ops.Add(new PathAddOp(this, npv, ix, "bridge: road under the deck split (far side)"));
                    }
                }
                split++; did = true;
                GD.Print($"[bridges] {pd.name} crosses {x.River.name} again under the bridge on {d.name}: {i1 - i0 + 1} node(s) through the bridge area removed, the road ends on the deck ends");
                break;
            }
            if (!did) break;
        }
        if (split > 0) BrSkipped.Add($"{split} road pass(es) under a road bridge joined onto it");
    }
}
