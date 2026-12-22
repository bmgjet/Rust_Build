extern alias wg;
using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using RC = wg::RustWorldGen.RailCurve;
using SN = System.Numerics;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// rail51: tight rail bends in Train Test and its Auto fix.
//   • The game's train jams on tight bends: a trailing car finds its place by walking back from the front wheel of the car
//     ahead in the direction its own body faces (TrainTrackSpline.IsForward); once the track there has turned more than 90°
//     from that body the walk goes the wrong way. Train Test now checks exactly that for every car at every step ("the train
//     jams"), and lists every bend of a map rail tighter than RailCurve.MinRadius ("bend too tight").
//   • Auto fix "Widen the bend": the stretch is replaced by a smooth curve between two nodes further out (RailCurve.Fix, the
//     same code the rail generator uses), growing until it is wide enough; an out-and-back loop (the rail comes back within
//     12 m of itself) is cut out. New nodes sit at the rail's own height over the ground, previewed like the other fixes.
public partial class Main
{
    readonly Dictionary<TrHit, float> _railBendsBend = new();
    TrHit _railBendsJamHit; int _railBendsJamGroup = -1;
    public float RailBendsWorstJam; public Vector3 RailBendsWorstJamAt;

    static List<SN.Vector3> RailBendsNodes(VD[] n) => n.Select(v => new SN.Vector3(v.x, v.y, v.z)).ToList();
    static bool RailBendsClosed(List<SN.Vector3> l) => l.Count > 2 && SN.Vector3.Distance(l[0], l[^1]) < 0.1f;

    // TrStart hook: every bend of a map rail below the limit, as a collision
    void RailBends(TrRun run)
    {
        _railBendsBend.Clear(); _railBendsJamHit = null; _railBendsJamGroup = -1; RailBendsWorstJam = 0f;
        var groups = run.Order.Select(i => run.Sp[i].Group).Distinct().ToList();
        foreach (int gi in groups)
        {
            var g = run.Groups[gi]; var pd = g.Path?.Data;
            if (pd?.nodes == null || pd.nodes.Length < 3) continue;
            var l = RailBendsNodes(pd.nodes);
            if (!PathUsesNodeY(pd)) for (int i = 0; i < l.Count; i++) l[i] = new SN.Vector3(l[i].X, SampleTerrain(l[i].X, -l[i].Z), l[i].Z);
            foreach (var t in RC.Tight(l, RailBendsClosed(l), RC.MinRadius, true))
            {
                var p = new Vector3(t.at.X, t.at.Y + TrRailLift, -t.at.Z);
                float along = 0f, bd = float.MaxValue;
                foreach (int pi in g.Pieces) { var s = run.Sp[pi]; for (int k = 0; k < s.S.Length; k += 2) { float d = s.S[k].DistanceSquaredTo(p); if (d < bd) { bd = d; along = s.GroupOff + s.D[k]; } } }
                var h = new TrHit { Name = $"Bend too tight (radius {t.r:0.0} m, rails need {RC.MinRadius:0} m)", Sev = 0, Point = p, Along = along, AlongEnd = along, Rail = g.Name, Group = gi, Car = "", Samples = 1 };
                run.Hits.Add(h); _railBendsBend[h] = t.r; run.Dirty = true;
                GD.Print($"[bendtrain] bend radius {t.r:F1} m at {t.at.X:F1},{t.at.Y:F1},{t.at.Z:F1} — {g.Name} {along:F0} m");
            }
        }
    }

    // TrTest hook: the game's trailing-car walk (CompleteTrain.MoveOtherTrainCar → TrainTrackSpline.IsForward)
    void RailBendsJam(TrRun run, int pi)
    {
        if (run.Cars.Count < 2 || run.Poses.Count < run.Cars.Count) return;
        var front = new TrPos { S = pi, D = run.D, Fwd = true };
        for (int ci = 1; ci < run.Cars.Count; ci++)
        {
            var lead = front;
            Vector3 P(TrPos q) => TrAt(run.Sp[q.S], q.D);
            var a = lead; TrMove(run.Sp, ref a, 0.5f); var b = lead; TrMove(run.Sp, ref b, -0.5f);
            var tl = P(a) - P(b); tl.Y = 0f;
            if (!TrMove(run.Sp, ref front, -(run.Cars[ci - 1].FWtoBC + run.Cars[ci].FWtoFC))) return;   // end of the line: the game stops the train there anyway
            var rear = front; if (!TrMove(run.Sp, ref rear, -run.Cars[ci].WB)) return;   // the car's rear wheels past the end of the line
            var fw = P(front) - P(rear); fw.Y = 0f;
            if (tl.LengthSquared() < 1e-6f || fw.LengthSquared() < 1e-6f) continue;
            float ang = Mathf.RadToDeg(tl.Normalized().AngleTo(fw.Normalized()));
            var s = run.Sp[pi]; float along = s.GroupOff + run.D;
            if (ang > RailBendsWorstJam) { RailBendsWorstJam = ang; RailBendsWorstJamAt = P(lead); }
            if (ang < 90f) continue;
            var h = _railBendsJamHit;
            if (h == null || _railBendsJamGroup != s.Group || along - h.AlongEnd > 15f)
            {
                h = new TrHit { Name = "The train jams: a wagon turns back on this bend", Sev = 0, Point = P(lead), Along = along, AlongEnd = along, Rail = run.Groups[s.Group].Name, Car = run.Cars[ci].Label, Group = s.Group };
                run.Hits.Add(h); _railBendsJamHit = h; _railBendsJamGroup = s.Group; run.Dirty = true;
                GD.Print($"[bendtrain] JAM: car {ci} turned {ang:F0}° from the car ahead at {h.Point.X:F1},{h.Point.Y:F1},{-h.Point.Z:F1} — {h.Rail} {along:F0} m");
            }
            h.AlongEnd = along; h.Samples++;
        }
    }

    // ---------------------------------------------------------------- Auto fix "Widen the bend" (Ui35Train hooks)
    bool RailBendsIsBend(TrHit h) => h != null && (_railBendsBend.ContainsKey(h) || h == _railBendsJamHit || (h.Name ?? "").StartsWith("The train jams"));

    // TrainTestAutoFixPlan hook: a bend / jam row gets "Widen the bend" when the map rail can be widened there
    bool RailBendsPlan(TrRun run, TrHit h)
    {
        if (!RailBendsIsBend(h)) return false;
        var f = new TrFix { Hit = h, Group = h.Group, P = h.Point };
        var pv = h.Group >= 0 && h.Group < run.Groups.Count ? run.Groups[h.Group].Path : null;
        if (pv?.Data?.nodes != null)
        {
            var after = RailBendsWidenOrDrop(pv, CloneNodes(pv.Data.nodes), h.Point, out string log, out var drop);
            if (after != null)
            {
                f.RailAfter = after; f.Kinds.Add(5); _railBendsDrop[f] = drop;
                f.Why = "The rail is laid on a wider curve here" + (drop.Count > 0 ? $" and the siding{(drop.Count > 1 ? "s" : "")} starting on the bend ({string.Join(", ", drop.Select(d => d.Data.name))}) removed" : "") + ": " + log;
            }
            else f.Why = "No room for a wider curve here (" + log + "): move the rail by hand.";
        }
        else f.Why = "A track inside a prefab: the prefab's own track can't be changed.";
        f.Kinds.Add(4); f.Kind = f.Kinds[0];
        _trainTestAutoFixFixes.Add(f);
        return true;
    }

    readonly Dictionary<TrFix, List<PathViz>> _railBendsDrop = new();

    // as RailBendsWiden; when a siding that starts or ends near the bend blocks it, again without that siding (to be removed)
    VD[] RailBendsWidenOrDrop(PathViz pv, VD[] nodes, Vector3 at, out string log, out List<PathViz> drop)
    {
        drop = new List<PathViz>();
        var r = RailBendsWiden(pv, nodes, at, out log, null);
        if (r != null) return r;
        var u = new Vector2(at.X, -at.Z);
        drop = _pathVizes.Where(o => o != pv && o.Data?.nodes is { Length: >= 2 } && PathTypeOf(o) == "Rail" && o.Data.hierarchy >= 2
            && (new Vector2(o.Data.nodes[0].x, o.Data.nodes[0].z).DistanceTo(u) < 60f || new Vector2(o.Data.nodes[^1].x, o.Data.nodes[^1].z).DistanceTo(u) < 60f)).ToList();
        if (drop.Count == 0) return null;
        r = RailBendsWiden(pv, nodes, at, out string log2, drop.ToHashSet());
        if (r == null) { drop.Clear(); return null; }
        log = log2; return r;
    }

    // the rail's nodes with the bend near `at` (Godot) widened, or null
    VD[] RailBendsWiden(PathViz pv, VD[] nodes, Vector3 at, out string log, HashSet<PathViz> drop)
    {
        log = "";
        var l = RailBendsNodes(nodes);
        bool ny = PathUsesNodeY(pv.Data), closed = RailBendsClosed(l);
        float half = _heightSize * 0.5f - 20f;
        // the rail's own height over the ground (median of the nodes)
        var offs = l.Select(q => q.Y - HeightAt(q.X, -q.Z)).OrderBy(x => x).ToList();
        float off = ny && offs.Count > 0 ? Mathf.Clamp(offs[offs.Count / 2], -1f, 2f) : 0f;
        var others = _pathVizes.Where(o => o != pv && (drop == null || !drop.Contains(o)) && o.Data?.nodes != null && PathTypeOf(o) == "Rail").SelectMany(o => o.Data.nodes).Select(n => new Vector2(n.x, n.z)).ToArray();
        bool Ok(SN.Vector3 q)
        {
            if (Mathf.Abs(q.X) > half || Mathf.Abs(q.Z) > half) return false;
            WaterSurfaceAt(q.X, -q.Z, out bool wet); if (wet || HeightAt(q.X, -q.Z) < 0.5f) return false;
            var u = new Vector2(q.X, q.Z); foreach (var o in others) if (o.DistanceSquaredTo(u) < 64f) return false;
            return true;
        }
        // bridge decks stay: nodes over water or well above the ground (closed rings are turned, so these are not locked there)
        // and junctions: where another rail starts or ends on this one
        var joins = _pathVizes.Where(o => o != pv && (drop == null || !drop.Contains(o)) && o.Data?.nodes is { Length: >= 2 } && PathTypeOf(o) == "Rail").SelectMany(o => new[] { o.Data.nodes[0], o.Data.nodes[^1] }).Select(n => new Vector2(n.x, n.z)).ToArray();
        bool Deck(SN.Vector3 q)
        {
            var u = new Vector2(q.X, q.Z); foreach (var j in joins) if (j.DistanceSquaredTo(u) < 4f) return true;
            WaterSurfaceAt(q.X, -q.Z, out bool w); return w || (ny && q.Y - HeightAt(q.X, -q.Z) > 1.5f);
        }
        var c = new SN.Vector3(at.X, 0f, -at.Z);
        int n = RC.Fix(l, closed, RC.MinRadius, closed ? 0 : 2, closed ? 0 : 2, Deck, Ok, (x, z) => ny ? HeightAt(x, -z) + off : 0f, 20, q => { float dx = q.X - c.X, dz = q.Z - c.Z; return dx * dx + dz * dz < 60f * 60f; });
        log = RC.LastLog;
        if (n == 0) return null;
        var r = l.Select(q => new VD(q.X, ny ? q.Y : 0f, q.Z)).ToArray();
        if (closed) r[^1] = new VD(r[0].x, r[0].y, r[0].z);
        return r;
    }

    // BridgeRailRampsRailPath hook: a curving rail met the straight deck at an angle (up to 20°: a kink of ~13 m radius at each deck end).
    // The ramp nodes (between the old rail and the deck) are laid on a curve that leaves the deck along its line; the deck,
    // the rail beyond the ramps and the ends of a closed ring stay. Heights follow the ramp profile along the way.
    public bool RailBendsBridgeOn = true;
    void RailBendsEaseDeck(List<VD> nodes, Vector2 a0, Vector2 dir, float len, int tailAt, RustBuild.MapIO.PathData pd, List<IUndoable> ops)
    {
        if (!RailBendsBridgeOn || nodes.Count < 6) return;
        var l = nodes.Select(v => new SN.Vector3(v.x, v.y, v.z)).ToList();
        bool closed = pd?.nodes != null && pd.nodes.Length > 2 && new Vector3(pd.nodes[0].x - pd.nodes[^1].x, 0f, pd.nodes[0].z - pd.nodes[^1].z).Length() < 0.1f;
        bool OnDeck(SN.Vector3 q) { var u = new Vector2(q.X, q.Z) - a0; float al = u.Dot(dir); return al >= -0.05f && al <= len + 0.05f && Mathf.Abs(u.X * dir.Y - u.Y * dir.X) < 0.05f; }
        int first = l.FindIndex(OnDeck), last = l.FindLastIndex(OnDeck);
        if (first < 0) return;
        // only the ramp nodes may move: from the first node the ramps changed to the last one
        int rampA = first; while (rampA > 0 && !SameXZ(nodes[rampA - 1], pd)) rampA--;
        int rampB = Math.Min(tailAt, l.Count) - 1;
        var keep = new HashSet<int>();
        for (int i = 0; i < l.Count; i++) if (i < rampA || i > rampB || (i >= first && i <= last)) keep.Add(i);
        var keyKeep = new HashSet<(int, int)>(keep.Select(i => ((int)Mathf.Round(l[i].X * 4f), (int)Mathf.Round(l[i].Z * 4f))));
        var prof = l.ToList();
        float Y(float x, float z)
        {   // the ramp profile at the nearest point of the planned rail
            float bd = float.MaxValue, y = 0f;
            for (int i = 0; i + 1 < prof.Count; i++)
            {
                var a = new Vector2(prof[i].X, prof[i].Z); var b = new Vector2(prof[i + 1].X, prof[i + 1].Z); var ab = b - a;
                float t = Mathf.Clamp((new Vector2(x, z) - a).Dot(ab) / Mathf.Max(1e-6f, ab.LengthSquared()), 0f, 1f);
                float d = (a + ab * t).DistanceSquaredTo(new Vector2(x, z));
                if (d < bd) { bd = d; y = Mathf.Lerp(prof[i].Y, prof[i + 1].Y, t); }
            }
            return y;
        }
        if (RC.Tight(l, false, RC.MinRadius).Count == 0) return;
        int n = RC.Fix(l, false, RC.MinRadius, 1, 1, q => keyKeep.Contains(((int)Mathf.Round(q.X * 4f), (int)Mathf.Round(q.Z * 4f))), null, Y, 12);
        GD.Print($"[railbends] bridge on {pd?.name}: {n} deck end(s) eased — {RC.LastLog}");
        if (n == 0) return;
        nodes.Clear(); nodes.AddRange(l.Select(q => new VD(q.X, q.Y, q.Z)));
        if (closed) nodes[^1] = new VD(nodes[0].x, nodes[0].y, nodes[0].z);
        RailBendsBed(l, prof, keyKeep, ops);
    }

    // the ramp ground follows the eased rail: under the moved stretch the ground is set to the rail's old height over its
    // ramp (3 m each side, raised or lowered), blended into the ground beside it over the next 6 m
    void RailBendsBed(List<SN.Vector3> l, List<SN.Vector3> prof, HashSet<(int, int)> keep, List<IUndoable> ops)
    {
        if (_heightRaw == null) return;
        var moved = new List<int>();
        var old = new HashSet<(int, int)>(prof.Select(q => ((int)Mathf.Round(q.X * 4f), (int)Mathf.Round(q.Z * 4f))));
        for (int i = 0; i < l.Count; i++) if (!old.Contains(((int)Mathf.Round(l[i].X * 4f), (int)Mathf.Round(l[i].Z * 4f)))) moved.Add(i);
        if (moved.Count == 0) return;
        int i0 = Math.Max(0, moved.Min() - 1), i1 = Math.Min(l.Count - 1, moved.Max() + 1);
        int res = _heightRes; float mps = _heightSize / (res - 1f), half = _heightSize * 0.5f;
        var best = new Dictionary<int, (float d, float h)>();
        float Off(Vector2 u)
        {   // the old rail's height over its ground at its point nearest u
            float bd = float.MaxValue, off = 0f;
            for (int i = 0; i + 1 < prof.Count; i++)
            {
                var a = new Vector2(prof[i].X, prof[i].Z); var b = new Vector2(prof[i + 1].X, prof[i + 1].Z); var ab = b - a;
                float t = Mathf.Clamp((u - a).Dot(ab) / Mathf.Max(1e-6f, ab.LengthSquared()), 0f, 1f); var c = a + ab * t;
                float d = c.DistanceSquaredTo(u);
                if (d < bd) { bd = d; off = Mathf.Lerp(prof[i].Y, prof[i + 1].Y, t) - HeightAt(c.X, -c.Y); }
            }
            return off;
        }
        for (int i = i0; i < i1; i++)
        {
            var a = l[i]; var b = l[i + 1]; float seg = new Vector2(b.X - a.X, b.Z - a.Z).Length();
            if (seg < 1e-3f) continue;
            var t = new Vector2(b.X - a.X, b.Z - a.Z) / seg; var nrm = new Vector2(-t.Y, t.X);
            for (float s = 0f; s <= seg; s += 0.5f)
            {
                var q = SN.Vector3.Lerp(a, b, s / seg); var u = new Vector2(q.X, q.Z);
                float bed = q.Y - Off(u);
                for (float o = -9f; o <= 9f; o += mps * 0.5f)
                {
                    var w = u + nrm * o;
                    int ci = (int)Mathf.Round((-w.Y + half) / mps), cj = (int)Mathf.Round((w.X + half) / mps);
                    if (ci < 0 || cj < 0 || ci >= res || cj >= res) continue;
                    int idx = ci * res + cj; float ad = Mathf.Abs(o);
                    if (best.TryGetValue(idx, out var e) && e.d <= ad) continue;
                    float cur = YOff + _heightRaw[idx] / 32766f * MaxH;
                    float k = ad <= 3f ? 1f : Mathf.Clamp(1f - (ad - 3f) / 6f, 0f, 1f);
                    best[idx] = (ad, Mathf.Lerp(cur, bed, k));
                }
            }
        }
        var idxs = best.Keys.Where(i => Mathf.Abs(best[i].h - (YOff + _heightRaw[i] / 32766f * MaxH)) > 0.01f).ToArray();
        if (idxs.Length == 0) return;
        var olds = idxs.Select(i => _heightRaw[i]).ToArray();
        var nv = idxs.Select(i => (short)Math.Clamp((best[i].h - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue)).ToArray();
        int sc = Step * Chunk;
        int mini = idxs.Min(i => i / res), maxi = idxs.Max(i => i / res), minj = idxs.Min(i => i % res), maxj = idxs.Max(i => i % res);
        var op = new SculptOp(this, idxs, olds, nv, Math.Clamp((mini - 2) / sc, 0, _chunksX - 1), Math.Clamp((maxi + 2) / sc, 0, _chunksX - 1), Math.Clamp((minj - 2) / sc, 0, _chunksX - 1), Math.Clamp((maxj + 2) / sc, 0, _chunksX - 1));
        op.DoRedo(); ops.Add(op);
        GD.Print($"[railbends] bridge ramp ground under the eased rail: {idxs.Length} texels");
    }
    static bool SameXZ(VD v, RustBuild.MapIO.PathData pd) => pd?.nodes != null && pd.nodes.Any(o => Mathf.Abs(o.x - v.x) < 0.01f && Mathf.Abs(o.z - v.z) < 0.01f);

    // TrainTestAutoFixApply hook: the widened bends, rail by rail on one node list each
    int RailBendsApply(List<TrFix> fixes, List<IUndoable> ops)
    {
        int n = 0;
        foreach (var grp in fixes.Where(f => f.Kind == 5).GroupBy(f => f.Group))
        {
            var pv = _trLast.Groups[grp.Key].Path;
            if (pv?.Data?.nodes == null) continue;
            var before = CloneNodes(pv.Data.nodes); var cur = CloneNodes(before);
            var gone = new HashSet<PathViz>();
            foreach (var f in grp)
            {
                var a = RailBendsWidenOrDrop(pv, cur, f.Hit.Point, out _, out var drop);
                if (a == null) continue;
                cur = a; n++;
                foreach (var d in drop)
                    if (gone.Add(d) && _world.paths.Contains(d.Data)) { var dop = new DeletePathOp(this, d, 0, _world.paths.IndexOf(d.Data)); dop.DoRedo(); ops.Add(dop); }
            }
            if (n == 0) continue;
            var op = new PathNodesOp(this, pv, "train fix: wider bend", before, cur, pv.Data.start, pv.Data.end, pv.Data.start, pv.Data.end, -1, -1);
            op.DoRedo(); ops.Add(op);
        }
        return n;
    }
}
