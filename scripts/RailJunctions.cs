extern alias wg;
using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using RC = wg::RustWorldGen.RailCurve;
using SN = System.Numerics;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// rail54: junction lead-ins. The game's connection lead-ins (RailJunction.TryAlignConnection) accept 20° of turn per node and
// shape only min(16, nodes - 8) nodes, so a short rail merging into its twin (the paired entrance rails of a rail tunnel
// intersection: 6 shaped nodes) or a connection meeting a branch at a steep angle hooks in at R 14–19 m; big maps have many
// more of these. The editor's last pass (before the rail bed pass) reshapes such a lead-in: the junction point may slide along
// the main line and the last nodes become a smooth curve that meets the main line along its own direction (R >= 25 m, >= 20 m
// over the last 16 nodes), clear of the main line, other rails, water and monuments.
public partial class Main
{
    public static bool RailJunctionsJuncOn = false;   // off until checked on a 6000 m map (DebugRailBigMaps "opt:1:1:1")
    public string RailJunctionsJuncLast = "";

    public string RailJunctions(string tag)
    {
        if (!RailJunctionsJuncOn || _world == null || _heightRaw == null) return "";
        var ops = new List<IUndoable>(); var log = new List<string>(); int fixedN = 0, left = 0;
        var rails = _pathVizes.Where(p => p.BlobKind == 0 && PathTypeOf(p) == "Rail" && p.Data?.nodes is { Length: >= 2 }).ToList();
        foreach (var pv in rails)
            for (int end = 0; end < 2; end++)
            {
                var pd = pv.Data; if (pd.nodes.Length < 6 || !PathUsesNodeY(pd)) continue;
                var l = RailBendsNodes(pd.nodes); if (RailBendsClosed(l)) continue;
                if (end == 0) l.Reverse();
                var e = l[^1];
                PathViz par = null; int k = -1;
                foreach (var o in rails)
                {
                    if (o == pv) continue;
                    var on = o.Data.nodes;
                    for (int i = 0; i < on.Length; i++) if (Mathf.Abs(on[i].x - e.X) < 0.1f && Mathf.Abs(on[i].z - e.Z) < 0.1f) { par = o; k = i; break; }
                    if (par != null) break;
                }
                if (par == null) continue;
                var tight = RC.Tight(l, false, RC.MinRadius, false).Where(t => t.i1 >= l.Count - 1 - 18).ToList();
                if (tight.Count == 0 || (tight.Min(t => t.r) >= RC.TurnoutRadius && tight.All(t => t.i0 > l.Count - 1 - RC.TurnoutNodes))) continue;
                float before = tight.Min(t => t.r);
                var nl = RailJunctionsLeadIn(l, par, k, rails, pv, out string why);
                if (nl == null) { left++; log.Add($"{pd.name} {(end == 0 ? "start" : "end")} on {par.Data.name}: R {before:0.0} m left ({why})"); continue; }
                float after = RC.NodeRadius(nl, false).Skip(Math.Max(0, nl.Count - 30)).Min();
                if (end == 0) nl.Reverse();
                var nodes = nl.Select(q => new VD(q.X, q.Y, q.Z)).ToArray();
                var op = new PathNodesOp(this, pv, "rail junction lead-in widened", CloneNodes(pd.nodes), nodes, pd.start, pd.end, pd.start, pd.end, -1, -1);
                op.DoRedo(); ops.Add(op); fixedN++;
                log.Add($"{pd.name} {(end == 0 ? "start" : "end")} on {par.Data.name}: R {before:0.0} → {after:0.0} m ({why})");
            }
        if (ops.Count > 0) Push(new CompositeOp("rail junction lead-ins", ops));
        RailJunctionsJuncLast = $"{tag}: {fixedN} junction lead-in(s) widened, {left} left" + (log.Count > 0 ? " | " + string.Join(" | ", log) : "");
        GD.Print("[railjunctions] " + RailJunctionsJuncLast);
        return fixedN + left > 0 ? $"junction lead-ins: {fixedN} widened{(left > 0 ? $", {left} left" : "")}" : "";
    }

    // the lead-in rebuilt: rail l ends on node k of par. Returns the new node list (junction last) or null.
    List<SN.Vector3> RailJunctionsLeadIn(List<SN.Vector3> l, PathViz par, int k, List<PathViz> rails, PathViz self, out string why)
    {
        why = "no room";
        var P = RailBendsNodes(par.Data.nodes); bool pc = RailBendsClosed(P); int np = P.Count;
        int W(int i) => pc ? ((i % (np - 1)) + (np - 1)) % (np - 1) : i;
        SN.Vector3 Tan(int i)
        {
            int a = pc ? W(i - 1) : Math.Max(0, i - 1), b = pc ? W(i + 1) : Math.Min(np - 1, i + 1);
            var d = P[b] - P[a]; d.Y = 0f; return d.LengthSquared() > 1e-6f ? SN.Vector3.Normalize(d) : SN.Vector3.UnitX;
        }
        float MainY(SN.Vector3 q, out float dm)
        {
            dm = float.MaxValue; float y = q.Y;
            for (int i = 0; i + 1 < np; i++)
            {
                var a = P[i]; var b = P[i + 1]; float abx = b.X - a.X, abz = b.Z - a.Z, l2 = abx * abx + abz * abz;
                float t = l2 < 1e-6f ? 0f : Mathf.Clamp(((q.X - a.X) * abx + (q.Z - a.Z) * abz) / l2, 0f, 1f);
                float px = a.X + abx * t - q.X, pz = a.Z + abz * t - q.Z, d = Mathf.Sqrt(px * px + pz * pz);
                if (d < dm) { dm = d; y = a.Y + (b.Y - a.Y) * t; }
            }
            return y;
        }
        var arr = l[^1] - l[^2]; arr.Y = 0f;
        int sg = SN.Vector3.Dot(arr, Tan(k)) >= 0f ? 1 : -1;
        var others = rails.Where(o => o != self && o != par).SelectMany(o => o.Data.nodes).Select(q => new Vector2(q.x, q.z)).ToList();
        var ends = rails.Where(o => o != self).SelectMany(o => new[] { o.Data.nodes[0], o.Data.nodes[^1] }).Select(q => new Vector2(q.x, q.z)).ToList();
        var ps = new List<Vector2>(); for (int i = 0; i < np; i++) ps.Add(new Vector2(P[i].X, P[i].Z));
        float half = _heightSize * 0.5f - 30f;
        bool Ground(SN.Vector3 q)
        {
            if (Mathf.Abs(q.X) > half || Mathf.Abs(q.Z) > half) return false;
            WaterSurfaceAt(q.X, -q.Z, out bool wet); if (wet) return false;
            int t = TopoAtWorld(q.X, -q.Z); return t < 0 || (t & (1024 | 128 | 16384 | 65536)) == 0;
        }
        static bool Cross(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
        {
            float d1 = (b - a).Cross(c - a), d2 = (b - a).Cross(d - a), d3 = (d - c).Cross(a - c), d4 = (d - c).Cross(b - c);
            return d1 * d2 < 0f && d3 * d4 < 0f;
        }
        int n = l.Count; string bw = "";
        foreach (float target in new[] { RC.MinRadius, RC.TurnoutRadius })
        {
            List<SN.Vector3> best = null; float bestCost = float.MaxValue;
            for (int m = 0; m <= 24; m++)
            {
                int kk = k + sg * m; if (!pc && (kk < 2 || kk > np - 3)) break; kk = W(kk);
                var C = P[kk]; var tC = Tan(kk) * sg;
                if (m > 0 && ends.Any(q => q.DistanceTo(new Vector2(C.X, C.Z)) < 12f)) continue;   // not onto another junction
                for (int j = n - 3; j >= Math.Max(2, n - 40); j--)
                {
                    float cost = (n - 1 - j) + m * 1.5f;
                    if (cost >= bestCost) break;
                    var A = l[j]; var tA = l[j] - l[j - 1]; tA.Y = 0f; if (tA.LengthSquared() < 1e-6f) continue; tA = SN.Vector3.Normalize(tA);
                    float chord = new Vector2(C.X - A.X, C.Z - A.Z).Length();
                    if (chord < 8f) continue;
                    foreach (float f in new[] { 1.0f, 0.75f, 1.35f })
                    {
                        var dense = new List<SN.Vector3>(); var acc = new List<float> { 0f };
                        for (int i = 0; i <= 96; i++)
                        {
                            float u = i / 96f, u2 = u * u, u3 = u2 * u;
                            var q = (2 * u3 - 3 * u2 + 1) * A + (u3 - 2 * u2 + u) * (tA * chord * f) + (-2 * u3 + 3 * u2) * C + (u3 - u2) * (tC * chord * f);
                            if (i > 0) acc.Add(acc[^1] + new Vector2(q.X - dense[^1].X, q.Z - dense[^1].Z).Length());
                            dense.Add(q);
                        }
                        float L = acc[^1]; int cnt = Math.Max(2, Mathf.RoundToInt(L / 7.5f));
                        var cand = new List<SN.Vector3>(l.Take(j + 1));
                        bool ok = true; int di = 0;
                        for (int i = 1; i < cnt && ok; i++)
                        {
                            float want = L * i / cnt;
                            while (di < acc.Count - 2 && acc[di + 1] < want) di++;
                            float t = (want - acc[di]) / Mathf.Max(1e-4f, acc[di + 1] - acc[di]);
                            var q = SN.Vector3.Lerp(dense[di], dense[di + 1], t);
                            float fy = i / (float)cnt;
                            q.Y = HeightAt(q.X, -q.Z);
                            if (fy > 0.6f) q.Y = Mathf.Lerp(q.Y, C.Y, (fy - 0.6f) / 0.4f);   // into the main line's height at the junction
                            float my = MainY(q, out float dm);   // rail56: beside / on the main line: its height (they share one bed; 3 m apart, one of them flew)
                            q.Y = Mathf.Lerp(q.Y, my, 1f - Mathf.SmoothStep(2f, 8f, dm));
                            if (!Ground(q)) { ok = false; bw = "water / monument in the way"; break; }
                            var uv = new Vector2(q.X, q.Z);
                            if (others.Any(o => o.DistanceSquaredTo(uv) < 36f)) { ok = false; bw = "another rail in the way"; break; }
                            cand.Add(q);
                        }
                        if (!ok) continue;
                        cand.Add(C);
                        for (int i = j; i + 2 < cand.Count && ok; i++)   // never across the main line (only the last segment meets it)
                        {
                            var a = new Vector2(cand[i].X, cand[i].Z); var b = new Vector2(cand[i + 1].X, cand[i + 1].Z);
                            for (int q = 0; q + 1 < np && ok; q++) if (Cross(a, b, ps[q], ps[q + 1])) ok = false;
                        }
                        if (!ok) { bw = "the curve crosses the main line"; continue; }
                        var r = RC.NodeRadius(cand, false); bool good = true;
                        for (int i = Math.Max(1, j - 3); i < cand.Count - 1 && good; i++)
                        {
                            float need = i > cand.Count - 1 - RC.TurnoutNodes ? target : RC.MinRadius;
                            if (r[i] < need) good = false;
                        }
                        if (!good) { bw = "no curve wide enough"; continue; }
                        best = cand; bestCost = cost; why = $"junction moved {m} node(s) along {par.Data.name}, last {n - 1 - j} node(s) reshaped";
                        break;
                    }
                }
            }
            if (best != null) return best;
        }
        why = bw.Length > 0 ? bw : why;
        return null;
    }
}

// rail54: power poles, cliffs and rocks the generator left in the train's way (a pole on a siding laid after the power lines,
// a cliff over a rail tunnel piece's curve): the editor's last pass runs the instant Train Test once and applies its own
// Auto fix to those rows only (poles moved sideways off the track, cliffs / rocks / trees deleted).
public partial class Main
{
    public static bool RailJunctionsClearOn = true;
    public string RailJunctionsClearLast = "";

    public string RailJunctionsClear(string tag)
    {
        if (!RailJunctionsClearOn || _world == null || bundles == null) return "";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int wagons = _trOptWagons; bool terr = _trOptTerrain, anim = _trOptAnim;
        var ops = new List<IUndoable>(); int moved = 0, deleted = 0; var what = new List<string>();
        try
        {
            _trOptWagons = 2; _trOptTerrain = false; _trOptAnim = false;
            _trSig = null;
            if (TrStart(-1) != "ok") return "";
            while (_tr != null && !TrAdvance(_tr, float.MaxValue, 0)) { }
            if (_tr != null) { TrFinish(_tr, "finished"); TrStop("finished"); }
            var run = _trLast; if (run == null) return "";
            TrainTestAutoFixPlan(run);
            var done = new HashSet<Inst>();
            foreach (var f in _trainTestAutoFixFixes.ToList())
            {
                var h = f.Hit; if (h.Terrain || h.Ins == null || (f.Kind != 0 && f.Kind != 1)) continue;
                string path = InstPath(h.Ins) ?? "";
                bool pole = path.Contains("powerline", StringComparison.OrdinalIgnoreCase);
                if (!pole && !TrainTestAutoFixNatural(path)) continue;
                var ins = h.Ins;
                if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !done.Add(ins)) continue;
                if (f.Kind == 0)
                {
                    var b = ins.Node.GlobalTransform; var a = b;
                    var o = b.Origin + f.Lat * f.Shift;
                    o.Y = b.Origin.Y + SampleTerrain(o.X, o.Z) - SampleTerrain(b.Origin.X, b.Origin.Z);
                    a.Origin = o;
                    var op = new TransformOp(this, ins, b, a); op.DoRedo(); ops.Add(op); moved++;
                }
                else if (ins.Node.GetParent() is Node3D parent) { var op = new DeleteOp(this, ins, parent); op.DoRedo(); ops.Add(op); deleted++; }
                else continue;
                var g = ins.Node.GlobalPosition;
                what.Add($"{System.IO.Path.GetFileNameWithoutExtension(path)} on {h.Rail} at ({g.X:0}, {-g.Z:0}) {(f.Kind == 0 ? $"moved {Mathf.Abs(f.Shift):0.0} m" : "deleted")}");
            }
            _trainTestAutoFixFixes.Clear();
        }
        finally { _trOptWagons = wagons; _trOptTerrain = terr; _trOptAnim = anim; TrClear(); }
        if (ops.Count > 0) Push(new CompositeOp("prefabs off the rails", ops));
        RailJunctionsClearLast = $"{tag}: {moved} pole(s) moved, {deleted} cliff(s) / rock(s) deleted in {sw.ElapsedMilliseconds} ms" + (what.Count > 0 ? " | " + string.Join(" | ", what) : "");
        GD.Print("[railjunctions] " + RailJunctionsClearLast);
        return moved + deleted > 0 ? $"off the rails: {moved} pole(s) moved, {deleted} cliff(s) / rock(s) removed" : "";
    }
}
