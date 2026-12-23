extern alias wg;
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using RB = wg::RustWorldGen.RailBed;
using RP = wg::RustWorldGen.RailPair;
using SN = System.Numerics;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;

namespace RustBuild;

// final56: the very last
// pass of New Procedural Map / Rerun Generation Steps / Set Up the Terrain, whichever steps ran. Each step fixes what it
// knows it changed; this one looks at the whole map once more and repairs what is still wrong, whoever left it:
//   1. rails beside each other at heights the ground between them cannot hold (a branch 4–9 m beside a main line climbing a
//      hill and 8 m under it: one rail bed took the other's ground) → the branch within the bank between them (RailPair);
//   2. rail over air (not on a bridge deck, in a tunnel or a monument) → the ground filled back under the track with a
//      1 : 1.5 embankment, never over another rail, a river or a monument (RailBed.Fill, repeated until nothing changes);
//   3. ground in the train's way over every rail (RailBed.Clear, whole map);
//   4. rocks / cliffs whose underside hangs in the air, whole map (Rocks51 without the "changed ground" limit);
//   5. bridge piers standing in a road / rail lane under the deck → removed;
//   6. river water and banks again (River55: the fills above may have reached a river's edge).
// Then the map is checked again and anything left is listed with where it is (log + the generation summary).
public partial class Main
{
    public static bool FinalCheckOn = true;
    public string FinalCheckLast = "";

    // Tools ▸ Generation ▸ Final Check: the same pass on a map that is already made
    void FinalCheckMenu()
    {
        if (_world == null) return;
        int mark = _undoTop;
        string r = RunFinalCheck("menu");
        UndoFold(mark, "final check");
        Notify(r.Length > 0 ? r : "final check: nothing to fix");
    }

    public string RunFinalCheck(string tag)
    {
        FinalCheckLast = "";
        if (!FinalCheckOn || _world == null || _heightRaw == null) return "";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ops = new List<IUndoable>();
        var did = new List<string>();
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);

        // 1. rail pairs
        var pvs = _pathVizes.Where(p => p.BlobKind == 0 && PathTypeOf(p) == "Rail" && p.Data?.nodes is { Length: >= 2 } && PathUsesNodeY(p.Data)).ToList();
        var pr = pvs.Select(p => new RP.Rail { P = p.Data.nodes.Select(n => new SN.Vector3(n.x, n.y, n.z)).ToArray(), Hierarchy = p.Data.hierarchy, Name = p.Data.name,
            Closed = p.Data.nodes.Length > 2 && Mathf.Abs(p.Data.nodes[0].x - p.Data.nodes[^1].x) + Mathf.Abs(p.Data.nodes[0].z - p.Data.nodes[^1].z) < 0.1f }).ToList();
        var moved = RP.Clamp(pr);
        foreach (var (i, np) in moved)
        {
            var pd = pvs[i].Data;
            var after = CloneNodes(pd.nodes);
            for (int k = 0; k < after.Length && k < np.Length; k++) after[k].y = np[k].Y;
            var op = new PathNodesOp(this, pvs[i], "rail beside another rail", CloneNodes(pd.nodes), after, pd.start, pd.end, pd.start, pd.end, -1, -1);
            op.DoRedo(); ops.Add(op);
        }
        if (moved.Count > 0) { did.Add($"{moved.Count} rail(s) brought within the bank of the rail beside them"); GD.Print("[finalcheck] " + RP.LastLog); }
        // dips / crests too sharp for the cars (the heights above, or any step since the rail bed pass): eased, the ground follows
        int eased = 0;
        foreach (var pv in pvs) eased += RailTrackBedVertical(pv, ops, null, out _);
        if (eased > 0) did.Add($"{eased} rail dip(s) / crest(s) eased");

        // rivers and roads first (own undo step): their cuts come before the rail ground is settled
        if (ops.Count > 0) { Push(new CompositeOp("final check: rails beside rails", ops)); ops = new List<IUndoable>(); }
        string rv = RiverFinalPass(tag + " (final check)");
        if (rv.Length > 0) did.Add(rv);

        var decks = RailTrackBedDecks();
        bool OnDeck(float x, float z) { foreach (var b in decks) if (x >= b.Position.X - 1f && x <= b.End.X + 1f && z >= b.Position.Z - 1f && z <= b.End.Z + 1f) return true; return false; }
        bool Mon(float x, float z) => (TopoAtWorld(x, z) & 1024) != 0;
        // gen59: river water too: a rail / road the Bridges step could not bridge gets the game's raised ground across the river
        // (an embankment), never a path flying over it
        bool Allow(int c) { float x = -half + (c % res) * mps, z = -half + (c / res) * mps; return !Mon(x, z) && !OnDeck(x, z); }
        List<RB.Rail> Ways() { var l = RailTrackBedRails(); l.AddRange(FinalCheckRoads()); return l; }

        // 2. ground in the train's way, every rail (cuts first, then the fills: a cut after a fill took it away again)
        var cl = RB.Clear(RailTrackBedGrid(), RailTrackBedRails(), null, false);
        int cut = RailTrackBedSculpt(cl.New, ops, true);
        if (cut > 0) did.Add($"ground in the train's way lowered ({cut} texels, up to {cl.Lowered:0.0} m)");
        // gen63: ground standing on a road (another path's bank filled over it: bugs8 Road 0 at 233,507), dug off with a 45° bank
        // that stops at the other paths' beds and banks
        var rc = RB.Clear(RailTrackBedGrid(), Ways(), Allow, false);
        int dug = RailTrackBedSculpt(rc.New, ops, true);
        if (dug > 0) did.Add($"ground over roads dug off ({dug} texels, up to {rc.Lowered:0.0} m)");

        // 3. rail over air: fill (repeated: a fill can uncover the next gap along a steep rail)
        int filled = 0; float most = 0f;
        for (int it = 0; it < 6; it++)
        {
            var f = RB.Fill(RailTrackBedGrid(), Ways(), (x, z) => OnDeck(x, z) || Mon(x, z), Allow, false);
            if (f.New.Count == 0) break;
            filled += RailTrackBedSculpt(f.New, ops, true); most = Mathf.Max(most, f.Lowered);
        }
        if (filled > 0) did.Add($"ground filled back under rails / roads over air ({filled} texels, up to {most:0.0} m)");

        // 4. rocks hanging in the air, whole map
        if (FloatingRocksOn)
        {
            _floatingRocksAnyBad = true;
            int low, del;
            try { (low, del, _, _) = FloatingRocksPass(new List<short[]>(), false, ops); } finally { _floatingRocksAnyBad = false; }
            if (low + del > 0) did.Add($"rocks in the air: {low} lowered, {del} removed");
        }

        // 5. bridge piers in a road / rail lane
        int piers = FinalCheckPiers(ops);
        if (piers > 0) did.Add($"{piers} bridge pier(s) standing in a road / rail removed");

        if (ops.Count > 0) Push(new CompositeOp("final check: nothing flying", ops));

        // check again
        var left = new List<string>();
        var f2 = RB.Fill(RailTrackBedGrid(), Ways(), (x, z) => OnDeck(x, z) || Mon(x, z), null, false);
        if (f2.Over > 0) left.Add($"rail / road over air at {f2.Over} track samples (worst {f2.Worst:0.0} m at {FinalCheckWhere(f2.At)})");
        var c2 = RB.Clear(RailTrackBedGrid(), RailTrackBedRails(), null, false);
        if (c2.Over > 0) left.Add($"ground in the train's way at {c2.Over} track samples (worst {c2.Worst:0.0} m at {FinalCheckWhere(c2.At)})");
        FinalCheckLast = $"{tag}: " + (did.Count > 0 ? string.Join(", ", did) : "nothing to fix") + (left.Count > 0 ? " | STILL LEFT: " + string.Join("; ", left) : " | nothing left in the air") + $" ({sw.ElapsedMilliseconds} ms)";
        GD.Print("[finalcheck] " + FinalCheckLast);
        if (did.Count == 0 && left.Count == 0) return "";
        return "final check: " + (did.Count > 0 ? string.Join(", ", did) : "nothing to fix") + (left.Count > 0 ? " — still left: " + string.Join("; ", left) : "");
    }

    // the map's roads for the fill (Godot coordinates like RailTrackBedRails; their own width)
    List<RB.Rail> FinalCheckRoads()
    {
        var l = new List<RB.Rail>();
        if (_world?.paths == null) return l;
        foreach (var w in _world.paths)
        {
            if (w?.nodes == null || w.nodes.Length < 2 || !(w.name ?? "").StartsWith("Road", StringComparison.OrdinalIgnoreCase)) continue;
            var p = PathDrawNodes(w).Select(n => new SN.Vector3(n.x, n.y, -n.z)).ToArray();
            l.Add(new RB.Rail { P = p, Name = w.name, HalfWidth = Mathf.Max(2f, w.width * 0.5f), Closed = p.Length > 2 && new Vector2(p[0].X - p[^1].X, p[0].Z - p[^1].Z).Length() < 0.1f });
        }
        return l;
    }

    // a few places (Unity x, z), the rest counted
    static string FinalCheckWhere(List<SN.Vector3> at)
    {
        var spots = new List<SN.Vector3>();
        foreach (var p in at) if (spots.All(q => (q - p).Length() > 40f)) spots.Add(p);
        return string.Join(", ", spots.Take(6).Select(p => $"({p.X:0}, {-p.Z:0})")) + (spots.Count > 6 ? $" and {spots.Count - 6} more places" : "");
    }

    // piers (ferry road bridge supports) whose foot stands in a road or rail that passes under the deck
    int FinalCheckPiers(List<IUndoable> ops)
    {
        if (_world?.paths == null) return 0;
        var ways = _world.paths.Where(w => w?.nodes != null && w.nodes.Length >= 2 && ((w.name ?? "").StartsWith("Road", StringComparison.OrdinalIgnoreCase) || (w.name ?? "").StartsWith("Rail", StringComparison.OrdinalIgnoreCase)))
            .Select(w => (pts: PathDrawNodes(w).Select(n => new Vector3(n.x, n.y, -n.z)).ToArray(), hw: Mathf.Max(1.5f, w.width * 0.5f) + 0.5f)).ToList();
        int n = 0;
        foreach (var ins in instances.ToList())
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || InstPath(ins) != BrPier || !DcWorldAabb(ins, out var box)) continue;
            bool hit = false;
            foreach (var (pts, hw) in ways)
            {
                for (int i = 0; i + 1 < pts.Length && !hit; i++)
                {
                    var a = pts[i]; var b = pts[i + 1];
                    if (Mathf.Max(a.X, b.X) < box.Position.X - hw || Mathf.Min(a.X, b.X) > box.End.X + hw || Mathf.Max(a.Z, b.Z) < box.Position.Z - hw || Mathf.Min(a.Z, b.Z) > box.End.Z + hw) continue;
                    for (int k = 0; k <= 8 && !hit; k++)
                    {
                        var q = a.Lerp(b, k / 8f);
                        if (q.Y > box.End.Y - 0.5f) continue;   // the way the deck carries (over the pier), not one under it
                        if (q.X > box.Position.X - hw && q.X < box.End.X + hw && q.Z > box.Position.Z - hw && q.Z < box.End.Z + hw && q.Y > box.Position.Y - 1f) hit = true;
                    }
                }
                if (hit) break;
            }
            if (!hit) continue;
            GD.Print($"[finalcheck] pier in a road / rail removed at ({ins.Node.GlobalPosition.X:0}, {-ins.Node.GlobalPosition.Z:0})");
            var dop = new DeleteOp(this, ins, ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop); n++;
        }
        return n;
    }
}
