extern alias wg;
using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using RC = wg::RustWorldGen.RailCurve;
using RB = wg::RustWorldGen.RailBed;
using SN = System.Numerics;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// track52: terrain over the rail track and vertical kinks.
//   • Train Test read the ground on the terrain mesh's grid (every 4th height texel, ~10 m on a 2500 m map): a 6 m wide rail
//     cutting between two of its points read as a bank over the track, a bump between them was missed. It now reads every
//     height texel (bilinear, like the game's terrain collider).
//   • Rail bed (RustWorldGen RailBed): the train's footprint on every map rail is kept clear after the Rail Terrain step,
//     after each later generator step and once more here, at the end of New Procedural Map / Rerun / Set Up the Terrain,
//     over ground changed since the rail was laid and rails that moved since (bridges, Island Link, wider bends).
//   • Vertical kinks: rails are kept above RC.MinVertical (crests and dips) by the generator, by this last pass and by
//     Train Test's Auto fix "Ease the slope"; Train Test lists every kink under the limit.
public partial class Main
{
    public bool RailTrackBedOn = true, RailTrackBedFine = true;
    public string RailTrackBedLast = "";
    short[] _railTrackBedStart; List<RB.Rail> _railTrackBedStartRails;

    // Hook (GeneratorStepsRunStart / Set Up the Terrain): a new run; a Rerun / Set Up compares with the map as it was
    void RailTrackBedBegin(bool rerun)
    {
        RB.Reset();
        RailTrackBedCar();
        _railTrackBedStart = rerun && _heightRaw != null ? (short[])_heightRaw.Clone() : null;
        _railTrackBedStartRails = rerun ? RailTrackBedRails() : null;
    }

    // the generator's footprint: the widest car of Train Test's trains (+ its clearance)
    void RailTrackBedCar()
    {
        try
        {
            float w = 0f;
            foreach (var c in TrEngines.Select(e => TrCar(e.path, e.label)).Concat(TrWagons.Select(x => TrCar(x.path, x.label))).Where(c => c?.Env != null))
                w = Mathf.Max(w, c.Env.Half.X + Mathf.Abs(c.Env.O.X));
            if (w > 0.5f) RB.Half = Mathf.Clamp(w, 1.2f, 2.5f);
            RB.Margin = Mathf.Max(0.3f, _trOptMargin);
        }
        catch (Exception ex) { GD.Print("[trackbed] car sizes: " + ex.Message); }
    }

    RB.Grid RailTrackBedGrid() => new() { H = _heightRaw, Res = _heightRes, Size = _heightSize, Hole = (x, z) => TrHole(x, z) };

    // map rails in Godot coordinates (z = -Unity z); rails without node heights lie on the ground
    List<RB.Rail> RailTrackBedRails(Func<PathViz, bool> which = null)
    {
        var l = new List<RB.Rail>();
        foreach (var pv in _pathVizes)
        {
            if (pv.BlobKind != 0 || PathTypeOf(pv) != "Rail" || pv.Data?.nodes == null || pv.Data.nodes.Length < 2 || (which != null && !which(pv))) continue;
            bool ny = PathUsesNodeY(pv.Data);
            var p = pv.Data.nodes.Select(n => new SN.Vector3(n.x, ny ? n.y : HeightAt(n.x, -n.z), -n.z)).ToArray();
            l.Add(new RB.Rail { P = p, Closed = p.Length > 2 && new Vector2(p[0].X - p[^1].X, p[0].Z - p[^1].Z).Length() < 0.1f, Name = pv.Data.name });
        }
        return l;
    }

    // texels near rail that moved since the reference rails (new rails, eased bends, bridge ramps): the bed there is new
    HashSet<int> RailTrackBedMoved(List<RB.Rail> now, List<RB.Rail> refs, out int movedSamples)
    {
        movedSamples = 0;
        var free = new HashSet<int>();
        var grid = new Dictionary<(int, int), List<SN.Vector3>>();
        foreach (var r in refs ?? new()) foreach (var q in RC.Dense(r.P, r.Closed)) { var k = ((int)Mathf.Floor(q.X / 2f), (int)Mathf.Floor(q.Z / 2f)); if (!grid.TryGetValue(k, out var l)) grid[k] = l = new(); l.Add(q); }
        int res = _heightRes; float mps = _heightSize / (res - 1f), half = _heightSize * 0.5f;
        float reach = RB.Half + RB.Margin + 3f + RB.BankMax + mps;
        int rb = Mathf.CeilToInt(reach / mps);
        foreach (var r in now)
        {
            var s = RC.Dense(r.P, r.Closed);
            for (int k = 0; k < s.Count; k += 2)
            {
                var q = s[k]; bool same = false;
                int cx = (int)Mathf.Floor(q.X / 2f), cz = (int)Mathf.Floor(q.Z / 2f);
                for (int dx = -1; dx <= 1 && !same; dx++) for (int dz = -1; dz <= 1 && !same; dz++)
                        if (grid.TryGetValue((cx + dx, cz + dz), out var l))
                            foreach (var o in l) if ((o.X - q.X) * (o.X - q.X) + (o.Z - q.Z) * (o.Z - q.Z) < 0.09f && Mathf.Abs(o.Y - q.Y) < 0.1f) { same = true; break; }
                if (same) continue;
                movedSamples++;
                int ci = (int)Mathf.Round((q.Z + half) / mps), cj = (int)Mathf.Round((q.X + half) / mps);
                for (int di = -rb; di <= rb; di++)
                    for (int dj = -rb; dj <= rb; dj++)
                    {
                        int ii = ci + di, jj = cj + dj;
                        if (ii < 0 || jj < 0 || ii >= res || jj >= res || (di * di + dj * dj) * mps * mps > reach * reach) continue;
                        free.Add(ii * res + jj);
                    }
            }
        }
        return free;
    }

    // a height change as one SculptOp (+ rocks / decor left in the air settled when asked)
    int RailTrackBedSculpt(Dictionary<int, short> news, List<IUndoable> ops, bool settle)
    {
        if (news == null || news.Count == 0 || _heightRaw == null) return 0;
        int res = _heightRes, sc = Step * Chunk;
        var idxs = news.Keys.Where(i => news[i] != _heightRaw[i]).ToArray();
        if (idxs.Length == 0) return 0;
        var olds = idxs.Select(i => _heightRaw[i]).ToArray(); var nv = idxs.Select(i => news[i]).ToArray();
        int mini = idxs.Min(i => i / res), maxi = idxs.Max(i => i / res), minj = idxs.Min(i => i % res), maxj = idxs.Max(i => i % res);
        var op = new SculptOp(this, idxs, olds, nv, Math.Clamp((mini - 2) / sc, 0, _chunksX - 1), Math.Clamp((maxi + 2) / sc, 0, _chunksX - 1), Math.Clamp((minj - 2) / sc, 0, _chunksX - 1), Math.Clamp((maxj + 2) / sc, 0, _chunksX - 1));
        op.DoRedo(); ops.Add(op);
        if (settle) TsSettle(TsSnapFromChange(idxs, olds), null, ops);
        return idxs.Length;
    }

    // ---------------------------------------------------------------- vertical kinks on a map rail
    // nodes that keep their height: where another rail starts / ends on this one, bridge decks and spans (over water or well
    // above the ground), tunnels (well under the ground, terrain holes), the ends of an open rail (monument links, junction lead-ins)
    Func<SN.Vector3, bool> RailTrackBedLocks(PathViz pv)
    {
        var ends = _pathVizes.Where(o => o != pv && o.Data?.nodes is { Length: >= 2 } && PathTypeOf(o) == "Rail").SelectMany(o => new[] { o.Data.nodes[0], o.Data.nodes[^1] }).Select(n => new Vector2(n.x, n.z)).ToArray();
        var decks = RailTrackBedDecks();
        return q =>
        {
            var u = new Vector2(q.X, q.Z);
            foreach (var e in ends) if (e.DistanceSquaredTo(u) < 2.25f) return true;
            var g = new Vector3(q.X, q.Y, -q.Z);
            foreach (var b in decks) if (b.Grow(1f).HasPoint(g)) return true;   // on a bridge deck piece (also one low over its bank)
            WaterSurfaceAt(q.X, -q.Z, out bool wet);
            return wet || Mathf.Abs(q.Y - HeightAt(q.X, -q.Z)) > 1.5f || TrHole(q.X, -q.Z);   // decks / spans in the air, tunnels (Island Link) under the ground
        };
    }

    // world boxes of the bridge deck pieces (the Bridges step's girder / viaduct spans) on the map
    List<Aabb> RailTrackBedDecks()
    {
        var l = new List<Aabb>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            string path = InstPath(ins) ?? "";
            if (path != BrDeckGirder && !BrDeckViaduct.Contains(path)) continue;
            if (DcWorldAabb(ins, out var box)) l.Add(box.Grow(1f));
        }
        return l;
    }

    // the train's footprint on one rail cleared near `at` (Godot), within `radius` m: after an edit moved the rail there
    int RailTrackBedClearNear(PathViz pv, List<Vector3> at, float radius, List<IUndoable> ops)
    {
        if (_heightRaw == null || at.Count == 0) return 0;
        var rails = RailTrackBedRails(v => v == pv);
        if (rails.Count == 0) return 0;
        int res = _heightRes; float mps = _heightSize / (res - 1f), half = _heightSize * 0.5f, r2 = radius * radius;
        var r = RB.Clear(RailTrackBedGrid(), rails, c => { float x = -half + (c % res) * mps, z = -half + (c / res) * mps; foreach (var a in at) if ((a.X - x) * (a.X - x) + (a.Z - z) * (a.Z - z) < r2) return true; return false; }, false);
        return RailTrackBedSculpt(r.New, ops, true);
    }

    // Hook (BridgesAsync, after BrPaths): a rail bridge's ramps eased where they meet the old rail, the rail bed cleared round it
    void RailTrackBedAfterBridge(BrPlan plan, List<IUndoable> ops)
    {
        if (!RailTrackBedOn || plan?.X == null || !plan.X.Rail) return;
        var pv = _pathVizes.FirstOrDefault(v => v.Data == plan.X.Way);
        if (pv == null) return;
        var c = (plan.A + plan.B) * 0.5f; float reach = plan.Len * 0.5f + 200f;
        int n = RailTrackBedVertical(pv, ops, q => (q.X - c.X) * (q.X - c.X) + (q.Z - c.Z) * (q.Z - c.Z) < reach * reach, out string lg);
        int t = RailTrackBedClearNear(pv, new List<Vector3> { new(c.X, c.Y, -c.Z) }, reach, ops);
        if (n + t > 0) GD.Print($"[trackbed] bridge {plan.X.Way.name}: {n} slope kink(s) eased, {t} texels of rail bed lowered — {lg}");
    }

    // eases the kinks of one rail (near `focus` only when given); the ground under the eased stretch follows it. Returns kinks eased.
    int RailTrackBedVertical(PathViz pv, List<IUndoable> ops, Func<SN.Vector3, bool> focus, out string log)
    {
        log = "";
        var pd = pv?.Data;
        if (pd?.nodes == null || pd.nodes.Length < 5 || !PathUsesNodeY(pd)) return 0;
        var l = RailBendsNodes(pd.nodes); bool closed = RailBendsClosed(l);
        var old = l.ToArray();
        int n = RC.SmoothVertical(l, closed, closed ? 0 : 1, closed ? 0 : 1, RailTrackBedLocks(pv), 150f, focus);
        log = RC.LastVLog;
        if (n == 0) return 0;
        var after = l.Select(q => new VD(q.X, q.Y, q.Z)).ToArray();
        if (closed) after[^1] = new VD(after[0].x, after[0].y, after[0].z);
        var before = CloneNodes(pd.nodes);
        var op = new PathNodesOp(this, pv, "rail profile eased", before, after, pd.start, pd.end, pd.start, pd.end, -1, -1);
        op.DoRedo(); ops.Add(op);
        var f = RB.Follow(RailTrackBedGrid(), old.Select(q => new SN.Vector3(q.X, q.Y, -q.Z)).ToArray(), l.Select(q => new SN.Vector3(q.X, q.Y, -q.Z)).ToArray(), closed);
        RailTrackBedSculpt(f, ops, true);
        return n;
    }

    // ---------------------------------------------------------------- the last pass (GeneratorStepsRunGenerators / Set Up the Terrain, before the rocks' last pass)
    public string RailTrackBedFinal(string tag)
    {
        if (!RailTrackBedOn || _world == null || _heightRaw == null) return "";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ops = new List<IUndoable>();
        int eased = 0; var vlog = new List<string>();
        foreach (var pv in _pathVizes.Where(p => p.BlobKind == 0 && PathTypeOf(p) == "Rail").ToList())
        {
            int e = RailTrackBedVertical(pv, ops, null, out string lg); eased += e;
            if (lg.Length > 0) vlog.Add($"{pv.Data.name}: {lg}");
        }
        var rails = RailTrackBedRails();
        if (rails.Count == 0) { RailTrackBedLast = $"{tag}: no map rails"; return ""; }
        short[] refH = null; List<RB.Rail> refRails = null; string refWhat = "none (whole rail)";
        if (RB.RefH is { } g && RB.RefRes == _heightRes && g.Length == _heightRaw.Length)
        {
            refH = PftRev(g, _heightRes, 1); refWhat = "the ground after the Rail Terrain step";
            refRails = RB.RefRails?.Select(r => new RB.Rail { P = r.P.Select(q => new SN.Vector3(q.X, q.Y, -q.Z)).ToArray(), Closed = r.Closed, Name = r.Name }).ToList();
        }
        else if (_railTrackBedStart != null && _railTrackBedStart.Length == _heightRaw.Length) { refH = _railTrackBedStart; refRails = _railTrackBedStartRails; refWhat = "the ground before this run"; }
        int movedS = 0;
        HashSet<int> free = refH != null ? RailTrackBedMoved(rails, refRails, out movedS) : null;
        var raw = _heightRaw;
        Func<int, bool> allow = refH == null ? null : c => raw[c] > refH[c] + 1 || free.Contains(c);
        var r = RB.Clear(RailTrackBedGrid(), rails, allow, false);
        int tex = RailTrackBedSculpt(r.New, ops, false);   // the rocks' last pass (FloatingRocksFinal) follows: it settles rocks over every changed texel
        if (ops.Count > 0) Push(new CompositeOp("rail bed", ops));
        RailTrackBedLast = $"{tag}: {rails.Count} rails, {eased} vertical kink(s) eased, {r} (reference: {refWhat}; {movedS} samples of moved rail) in {sw.ElapsedMilliseconds} ms" + (vlog.Count > 0 ? " | " + string.Join(" | ", vlog) : "");
        GD.Print("[trackbed] " + RailTrackBedLast);
        return eased + tex > 0 ? $"rail bed: {(eased > 0 ? $"{eased} slope kink(s) eased, " : "")}ground lowered over {r.Over} m of track" : "";
    }

    // ---------------------------------------------------------------- Train Test: vertical kink rows + Auto fix "Ease the slope"
    readonly Dictionary<TrHit, float> _railTrackBedKink = new();

    // TrStart hook
    void RailTrackBedKinks(TrRun run)
    {
        _railTrackBedKink.Clear();
        foreach (int gi in run.Order.Select(i => run.Sp[i].Group).Distinct().ToList())
        {
            var g = run.Groups[gi]; var pd = g.Path?.Data;
            if (pd?.nodes == null || pd.nodes.Length < 5 || !PathUsesNodeY(pd)) continue;
            var l = RailBendsNodes(pd.nodes); bool closed = RailBendsClosed(l);
            var vq = RC.NodeVerticalRatio(l, closed, 0, l.Count - 1, out var dips);
            int k = 0;
            while (k < l.Count)
            {
                if (vq[k] >= 1f) { k++; continue; }
                int mi = k; while (k + 1 < l.Count && vq[k + 1] < 1f) { k++; if (vq[k] < vq[mi]) mi = k; }
                k++;
                var q = l[mi]; var p = new Vector3(q.X, q.Y + TrRailLift, -q.Z);
                bool dip = dips[mi]; float rv = vq[mi] * RC.VLimit(dip);
                float along = 0f, bd = float.MaxValue;
                foreach (int pi in g.Pieces) { var s = run.Sp[pi]; for (int j = 0; j < s.S.Length; j += 2) { float d = s.S[j].DistanceSquaredTo(p); if (d < bd) { bd = d; along = s.GroupOff + s.D[j]; } } }
                var h = new TrHit { Name = $"Slope kink: {(dip ? "dip" : "crest")} of radius {rv:0} m (rails need {RC.VLimit(dip):0} m)", Sev = 0, Point = p, Along = along, AlongEnd = along, Rail = g.Name, Group = gi, Car = "", Samples = 1 };
                run.Hits.Add(h); _railTrackBedKink[h] = rv; run.Dirty = true;
                GD.Print($"[trackbedtrain] vertical radius {rv:F0} m ({(dip ? "dip" : "crest")}) at {q.X:F1},{q.Y:F1},{q.Z:F1} — {g.Name} {along:F0} m");
            }
        }
    }

    bool RailTrackBedIsKink(TrHit h) => h != null && _railTrackBedKink.ContainsKey(h);

    // TrainTestAutoFixPlan hook
    bool RailTrackBedPlan(TrRun run, TrHit h)
    {
        if (!RailTrackBedIsKink(h)) return false;
        var f = new TrFix { Hit = h, Group = h.Group, P = h.Point };
        var pv = h.Group >= 0 && h.Group < run.Groups.Count ? run.Groups[h.Group].Path : null;
        if (pv?.Data?.nodes != null)
        {
            var l = RailBendsNodes(pv.Data.nodes); bool closed = RailBendsClosed(l);
            var c = new SN.Vector3(h.Point.X, 0f, -h.Point.Z);
            int n = RC.SmoothVertical(l, closed, closed ? 0 : 1, closed ? 0 : 1, RailTrackBedLocks(pv), 150f, q => (q.X - c.X) * (q.X - c.X) + (q.Z - c.Z) * (q.Z - c.Z) < 40f * 40f);
            if (n > 0)
            {
                f.RailAfter = l.Select(q => new VD(q.X, q.Y, q.Z)).ToArray(); f.Kinds.Add(6);
                f.Why = "The rail's heights are eased round the kink (the ground under it follows): " + RC.LastVLog;
            }
            else f.Why = "No smooth slope fits here (" + RC.LastVLog + "): a bridge deck, a junction or the end of the rail is in the way.";
        }
        else f.Why = "A track inside a prefab: the prefab's own track can't be changed.";
        f.Kinds.Add(4); f.Kind = f.Kinds[0];
        _trainTestAutoFixFixes.Add(f);
        return true;
    }

    // TrainTestAutoFixApply hook: every kink row of a rail eased on one node list, the ground under the eased stretches follows
    int RailTrackBedApply(List<TrFix> fixes, List<IUndoable> ops)
    {
        int n = 0;
        // rail51's wider bends (already applied): the new line's slope eased and its bed cleared (it may cross ground nobody shaped)
        foreach (var grp in fixes.Where(f => f.Kind == 5).GroupBy(f => f.Group))
        {
            var pv = _trLast.Groups[grp.Key].Path;
            if (pv?.Data?.nodes == null) continue;
            var pts = grp.Select(f => new SN.Vector3(f.Hit.Point.X, 0f, -f.Hit.Point.Z)).ToList();
            RailTrackBedVertical(pv, ops, q => pts.Any(c => (q.X - c.X) * (q.X - c.X) + (q.Z - c.Z) * (q.Z - c.Z) < 80f * 80f), out _);
            var near = grp.Select(f => f.Hit.Point).ToList();
            foreach (var t in fixes.Where(t => t.Kind == 2 && t.Group == grp.Key && near.Any(c => new Vector2(c.X - t.Hit.Point.X, c.Z - t.Hit.Point.Z).Length() < 120f))) t.Terr = null;   // planned on the old line
            RailTrackBedClearNear(pv, near, 120f, ops);
        }
        foreach (var grp in fixes.Where(f => f.Kind == 6).GroupBy(f => f.Group))
        {
            var pv = _trLast.Groups[grp.Key].Path;
            if (pv?.Data?.nodes == null) continue;
            var pts = grp.Select(f => new SN.Vector3(f.Hit.Point.X, 0f, -f.Hit.Point.Z)).ToList();
            int e = RailTrackBedVertical(pv, ops, q => pts.Any(c => (q.X - c.X) * (q.X - c.X) + (q.Z - c.Z) * (q.Z - c.Z) < 40f * 40f), out _);
            if (e == 0) continue;
            n += e;
            // the ground under the eased rail is new: "Lower the terrain" rows planned on the old rail there are dropped, the bed is cleared on the new one
            var near = grp.Select(f => f.Hit.Point).ToList();
            foreach (var t in fixes.Where(t => t.Kind == 2 && t.Group == grp.Key && near.Any(c => new Vector2(c.X - t.Hit.Point.X, c.Z - t.Hit.Point.Z).Length() < 200f))) t.Terr = null;
            RailTrackBedClearNear(pv, near, 200f, ops);
        }
        return n;
    }
}
