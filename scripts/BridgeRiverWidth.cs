using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using PD = RustBuild.MapIO.PathData;

namespace RustBuild;

// gen35: wider river bridges and rail sidings removed at rivers (Bridges*.cs hooks).
//   • The river's real width is measured from its cross-section upstream and downstream of the crossing (the crossing
//     itself is dammed by the road): wet half-width = where the bed comes up to the water, bank = where the ground is
//     2 m over the water. The deck reaches past the banks (+ 6 m), so the ramps start on dry ground.
//   • The channel under the deck is cut back to that section over its full width; the ramps' embankments never spill
//     into the channel (they fade out between the water's edge and the bank top). Water layer, River topology and the
//     river-bed splat follow the wet width. Piers stand outside the water (very wide rivers: outside the boat lane).
//   • Rail sidings / branches (hierarchy ≥ 1, both ends on another rail, so the network stays joined without them) that
//     cross a river are removed with their rail prefabs and Rail topology: only the main line gets a bridge.
public partial class Main
{
    const float BrBankH = 2f, BrBoatLane = 70f;

    // signed side offsets from the river line: wet = water's edge, bank = ground BrBankH over the water (each the larger side)
    (float wet, float bank) BrSection(BrCross x, List<Vector3> rp, float[] rc, float water)
    {
        float rw0 = Mathf.Max(2f, x.River.width * 0.5f), R = Mathf.Min(160f, rw0 * 3f + 60f);
        int nP = (int)(2 * R) + 1; var prof = new float[nP]; var cnt = new int[nP];
        foreach (float ds in new[] { -70f, -50f, -35f, 35f, 50f, 70f })
        {
            float s = x.SRiv + ds;
            if (s < 2f || s > rc[^1] - 2f) continue;
            var c = XZ(BrAt(rp, rc, s)); var t = BrTan(rp, rc, s); var nrm = new Vector2(-t.Y, t.X);
            for (int k = 0; k < nP; k++)
            {
                var q = c + nrm * (k - R);
                float so = BrRiverOffset(rp, rc, q, out _);
                int kk = Mathf.Clamp(Mathf.RoundToInt(so + R), 0, nP - 1);
                prof[kk] += HeightAt(q.X, -q.Y); cnt[kk]++;
            }
        }
        float P(int sg, int d) { int k = Mathf.Clamp((int)R + sg * d, 0, nP - 1); return cnt[k] > 0 ? prof[k] / cnt[k] : float.NaN; }
        float Side(int sg, float over)
        {
            for (int d = 0; d <= (int)R; d++)
            {
                float v = P(sg, d);
                if (float.IsNaN(v)) continue;
                if (v >= water + over) return d;
                // low flat land beside the river: the bank top is where the ground stops rising
                float v8 = P(sg, d + 8);
                if (over > 1f && v >= water + 0.5f && !float.IsNaN(v8) && v8 - v < 0.3f) return d;
            }
            return R;
        }
        if (cnt.All(v => v == 0)) return (rw0, rw0 + BrBank);
        float wet = Mathf.Max(Side(-1, 0.2f), Side(1, 0.2f)), bank = Mathf.Max(Side(-1, BrBankH), Side(1, BrBankH));
        wet = Mathf.Max(rw0, Mathf.Min(wet, rw0 + 40f));
        return (wet, Mathf.Clamp(bank, wet, wet + 30f));
    }

    // ramp fill weight by distance from the river line: none in the water, full past the bank top
    static float BrRampMask(float so, float wet, float bank)
    {
        float a = wet + 1f, b = Mathf.Max(a + 2f, bank + 2f);
        float t = Mathf.Clamp((Mathf.Abs(so) - a) / (b - a), 0f, 1f);
        return t * t * (3 - 2 * t);
    }

    // piers stay out of the water; a very wide river: out of the middle (the boat lane)
    static float BrPierClear(float wet) => wet * 2f <= BrBoatLane ? wet + 1.5f : Mathf.Max(BrBoatLane * 0.5f, wet * 0.5f) + 3f;

    // ---------------------------------------------------------------- rail sidings across rivers
    string _brSidingNote = "";
    static float BrDist(List<Vector3> pts, float[] cum, Vector2 p) => Mathf.Abs(BrRiverOffset(pts, cum, p, out _));

    void BrRemoveSidings(List<IUndoable> ops)
    {
        _brSidingNote = "";
        if (_world?.paths == null) return;
        var rails = _world.paths.Where(p => p?.nodes != null && p.nodes.Length >= 2 && (p.name ?? "").StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase)).ToList();
        var rivers = _world.paths.Where(p => p?.nodes != null && p.nodes.Length >= 2 && (p.name ?? "").StartsWith("River", System.StringComparison.OrdinalIgnoreCase)).ToList();
        if (rails.Count < 2 || rivers.Count == 0) return;
        var geo = rails.ToDictionary(r => r, r => { var p = BrPts(r); return (p, BrCum(p)); });
        bool Crosses(PD w)
        {
            var wp = geo[w].p;
            foreach (var r in rivers)
            {
                var rp = r.nodes;
                for (int i = 0; i + 1 < wp.Count; i++)
                    for (int j = 0; j + 1 < rp.Length; j++)
                    {
                        var a = XZ(wp[i]); var b = XZ(wp[i + 1]); var c = new Vector2(rp[j].x, rp[j].z); var d = new Vector2(rp[j + 1].x, rp[j + 1].z);
                        if (Mathf.Max(a.X, b.X) < Mathf.Min(c.X, d.X) || Mathf.Max(c.X, d.X) < Mathf.Min(a.X, b.X) || Mathf.Max(a.Y, b.Y) < Mathf.Min(c.Y, d.Y) || Mathf.Max(c.Y, d.Y) < Mathf.Min(a.Y, b.Y)) continue;
                        if (RoadClearSegCross(a, b, c, d)) return true;
                    }
            }
            return false;
        }
        var gone = new HashSet<PD>(); var kept = new List<string>();
        int prefabs = 0;
        foreach (var w in rails.Where(r => r.hierarchy >= 1).OrderByDescending(r => r.hierarchy))
        {
            if (!Crosses(w)) continue;
            var (wp, wc) = geo[w];
            bool Joined(Vector3 e) => rails.Any(o => o != w && !gone.Contains(o) && BrDist(geo[o].p, geo[o].Item2, XZ(e)) < 6f);
            if (!Joined(wp[0]) || !Joined(wp[^1])) { kept.Add(w.name); continue; }   // the only way to somewhere: it gets a bridge
            var pv = _pathVizes.FirstOrDefault(v => v.Data == w);
            if (pv == null) continue;
            gone.Add(w);
            int ix = _world.paths.IndexOf(w);
            var op = new DeletePathOp(this, pv, 0, ix); op.DoRedo(); ops.Add(op);
            bool Own(Vector2 q) => BrDist(wp, wc, q) < 5f && !rails.Any(o => o != w && !gone.Contains(o) && BrDist(geo[o].p, geo[o].Item2, q) < 7f);
            // its rail prefabs (not monuments)
            foreach (var ins in instances.ToList())
            {
                if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
                string p = (InstPath(ins) ?? "").ToLowerInvariant();
                if (p.Contains("/monument/") || !(p.Contains("/train/") || p.Contains("train_") || p.Contains("railroad") || p.Contains("railway") || p.Contains("/rail/"))) continue;
                var gp = ins.Node.GlobalPosition;
                if (!Own(new Vector2(gp.X, -gp.Z))) continue;
                var dop = new DeleteOp(this, ins, ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop); prefabs++;
            }
            // Rail topology along it
            if (_topo != null && _topoRes >= 2)
            {
                int n = _topoRes; float half = _heightSize * 0.5f, tm = _heightSize / (float)n, hw = Mathf.Max(2f, w.width * 0.5f) + 2f;
                var idx = new List<int>(); var ol = new List<int>(); var nw = new List<int>(); var seen = new HashSet<int>();
                foreach (var q in wp)
                {
                    int c0 = System.Math.Max(0, (int)((q.X - hw + half) / tm)), c1 = System.Math.Min(n - 1, (int)((q.X + hw + half) / tm));
                    int r0 = System.Math.Max(0, (int)((-q.Z - hw + half) / tm)), r1 = System.Math.Min(n - 1, (int)((-q.Z + hw + half) / tm));
                    for (int r = r0; r <= r1; r++) for (int c = c0; c <= c1; c++)
                    {
                        int i = r * n + c;
                        if ((_topo[i] & 524288) == 0 || !seen.Add(i)) continue;
                        var u = new Vector2(-half + (c + 0.5f) * tm, -(-half + (r + 0.5f) * tm));
                        if (BrDist(wp, wc, u) > hw || rails.Any(o => o != w && !gone.Contains(o) && BrDist(geo[o].p, geo[o].Item2, u) < hw + 4f)) continue;
                        idx.Add(i); ol.Add(_topo[i]); nw.Add(_topo[i] & ~524288);
                    }
                }
                if (idx.Count > 0) { var top = new TopoPaintOp(this, idx.ToArray(), ol.ToArray(), nw.ToArray()); top.DoRedo(); ops.Add(top); }
            }
            GD.Print($"[bridges] removed rail siding {w.name} (hierarchy {w.hierarchy}, {wc[^1]:0} m) crossing a river");
        }
        if (gone.Count > 0) _brSidingNote = $"{gone.Count} rail siding{(gone.Count == 1 ? "" : "s")} across rivers removed ({string.Join(", ", gone.Select(g => g.name))}{(prefabs > 0 ? $", {prefabs} rail prefabs" : "")})";
        if (kept.Count > 0) _brSidingNote += (_brSidingNote.Length > 0 ? "; " : "") + $"kept {string.Join(", ", kept)} (the only rail to somewhere: bridged)";
        BrRemovedSidings = gone.Select(g => g.name).ToList();
    }
    public List<string> BrRemovedSidings = new();
}
