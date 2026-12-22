using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// gen45: rail bridges and the ground round bridges.
//   • Cause of the train hits at both ends of a rail bridge: the deck runs 3 m (BrExt) past each bank end over the ramp,
//     but the rail's ramp nodes started at the bank end on the ground (0.08 m under the deck end, falling at the ramp
//     grade), so for those 3 m the rail ran inside the girder and its end face. Now the deck nodes cover the whole deck
//     (outer end to outer end, on its top), the ramp starts at the deck's outer end at the same height, and the rail eases
//     from the deck's grade into the ramp grade over 12 m (vertical curve) before following it down to the ground.
//   • Rocks round a bridge: the ramp lift moved a rock by the rise under its origin, so big formations whose footprint
//     reached past the fill floated over the ramp's side, and the channel cut left others hanging. Rocks now rise only
//     by the smallest rise under their footprint; afterwards the TerrainSettle41 helper runs over the bridge's changed
//     ground (floating / hanging / buried rocks and cliffs removed, small decor moved with the ground).
public partial class Main
{
    public static bool BridgeRailRampsRailOn = true;   // the verifier compares with the old rail ends
    const float BridgeRailRampsEase = 12f;

    void BridgeRailRamps(BrPlan p, System.Action<float, int, float, float, float> ramp)
    {
        if (!BridgeRailRampsRailOn) { ramp(p.SA, -1, p.YA, p.LrA, BrExt + 0.6f); ramp(p.SB, 1, p.YB, p.LrB, BrExt + 0.6f); return; }
        float slope = (p.YB - p.YA) / p.Len;
        float fb = RailRampsOn ? BrExt + 0.6f : 2 * BrExt + 0.6f;   // rail46: the exact fill reaches 0.6 m under the deck (was 3.6 m), the abutment cone takes over
        ramp(p.SA - BrExt, -1, p.YA - slope * BrExt, p.LrA, fb);
        ramp(p.SB + BrExt, 1, p.YB + slope * BrExt, p.LrB, fb);
    }

    // rail height e metres out from a deck's outer end (deck grade dg falling away from the deck, ramp grade gr)
    static float BridgeRailRampsLine(float y0, float dg, float gr, float e)
    {
        if (e <= 0f) return y0;
        if (e >= BridgeRailRampsEase) return y0 - dg * BridgeRailRampsEase - (gr - dg) * BridgeRailRampsEase * 0.5f - gr * (e - BridgeRailRampsEase);
        return y0 - dg * e - (gr - dg) * e * e / (2f * BridgeRailRampsEase);
    }

    void BridgeRailRampsRailPath(BrPlan p, PathViz pv, List<Vector3> wp, float[] wc, List<IUndoable> ops)
    {
        var pd = p.X.Way;
        float slope = (p.YB - p.YA) / p.Len, ext = BrExt;
        float sA0 = p.SA - ext, sB0 = p.SB + ext, yA0 = p.YA - slope * ext, yB0 = p.YB + slope * ext;
        float grA = p.GrA > 0f ? p.GrA : 0.035f, grB = p.GrB > 0f ? p.GrB : 0.035f;
        float reachA = p.LrA * 1.5f + 6f + BridgeRailRampsEase, reachB = p.LrB * 1.5f + 6f + BridgeRailRampsEase;
        if (RailRampsOn && p.PlA > 0f) reachA = p.PlA + 6f;   // rail46: nodes are moved only along the short eased ramp
        if (RailRampsOn && p.PlB > 0f) reachB = p.PlB + 6f;
        float s0 = Mathf.Max(0f, sA0 - reachA), s1 = Mathf.Min(wc[^1], sB0 + reachB);
        float Off(float s) { var q = BrAt(wp, wc, s); return Mathf.Clamp(q.Y - HeightAt(q.X, -q.Z), 0f, 1f); }   // the rail's own height over the ground outside the ramps (never under it)
        float offA = Off(s0), offB = Off(s1);
        var nodes = new List<VD>();
        for (int i = 0; i < wp.Count && wc[i] < s0 - 3f; i++) nodes.Add(new VD(wp[i].X, wp[i].Y, wp[i].Z));   // big53: no node within 3 m of a ramp sample (the track spline loops over a short gap)
        // ramp A: outwards → inwards; the line down from the deck end, or the ground where that is higher
        int nA = System.Math.Max(1, Mathf.CeilToInt((sA0 - 2f - s0) / 4f));
        for (int k = 0; k <= nA; k++)
        {
            float s = s0 + (sA0 - 2f - s0) * k / nA; if (s < 0f || s > sA0 - 1.9f) continue;
            var q = BrAt(wp, wc, s); float e = sA0 - s;
            nodes.Add(new VD(q.X, RailBigMapsOver(p.PdA, HeightAt(q.X, -q.Z) + offA, RailRampsLine(p, -1, yA0, grA, e)), q.Z));   // a deck rising to B falls towards A: dg = slope (rail54: a climbing ramp cuts into the ground)
        }
        // the deck: outer end to outer end, straight, on its top
        var a0 = XZ(p.A) - p.Dir * ext; float L = p.Len + 2f * ext;
        int nd = System.Math.Max(1, Mathf.CeilToInt(L / 4f));
        for (int k = 0; k <= nd; k++) { var g = a0 + p.Dir * (L * k / nd); nodes.Add(new VD(g.X, yA0 + slope * L * k / nd, g.Y)); }
        int nB = System.Math.Max(1, Mathf.CeilToInt((s1 - (sB0 + 2f)) / 4f));
        for (int k = 0; k <= nB; k++)
        {
            float s = sB0 + 2f + (s1 - (sB0 + 2f)) * k / nB; if (s > wc[^1] || s < sB0 + 1.9f) continue;
            var q = BrAt(wp, wc, s); float e = s - sB0;
            nodes.Add(new VD(q.X, RailBigMapsOver(p.PdB, HeightAt(q.X, -q.Z) + offB, RailRampsLine(p, 1, yB0, grB, e)), q.Z));
        }
        int tailAt = nodes.Count;
        for (int i = 0; i < wp.Count; i++) if (wc[i] > s1 + 3f) nodes.Add(new VD(wp[i].X, wp[i].Y, wp[i].Z));
        RailBendsEaseDeck(nodes, a0, p.Dir, L, tailAt, pd, ops);   // rail51 (RailBends.cs): the ramps ease into the deck's line (no kink at the deck ends)
        var joins = BridgesOn ? BridgeRailJunctionsJoins(pd, wp, wc, s0 - 3f, s1 + 3f, nodes) : null;   // bridge57: branches joining on the ramps keep a node to join
        var op = new PathNodesOp(this, pv, "bridge: rail on the deck", pd.nodes, nodes.ToArray(), pd.start, pd.end, pd.start, pd.end, -1, -1);
        op.DoRedo(); ops.Add(op);
        if (joins != null) BridgeRailJunctionsFollow(joins, ops);
    }

    // rocks on raised ramp ground: the smallest rise under their footprint (0 when part of it stays on the old ground)
    float BridgeRailRampsRockLift(Inst ins, Dictionary<int, float> d)
    {
        if (!DcWorldAabb(ins, out var box)) return 0f;
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1), lo = float.MaxValue;
        var c = box.GetCenter(); float hx = box.Size.X * 0.35f, hz = box.Size.Z * 0.35f;
        for (int a = -2; a <= 2; a++)
            for (int b = -2; b <= 2; b++)
            {
                int cc = Mathf.RoundToInt((c.X + a * hx * 0.5f + half) / mps), rr = Mathf.RoundToInt((c.Z + b * hz * 0.5f + half) / mps);
                lo = Mathf.Min(lo, cc >= 0 && rr >= 0 && cc < res && rr < res && d.TryGetValue(rr * res + cc, out var v) ? v : 0f);
            }
        return lo;
    }

    // snapshot of the ground a bridge is about to change (deck, channel, both ramps and their side slopes)
    TsSnap BridgeRailRampsSnap(BrPlan p)
    {
        var wp = BrPts(p.X.Way); var wc = BrCum(wp);
        var pts = new List<Vector3> { p.A, p.B };
        foreach (var (s, l) in new[] { (p.SA - BrExt, -(p.LrA * 1.5f + 6f)), (p.SB + BrExt, p.LrB * 1.5f + 6f) })
            for (float e = 0; Mathf.Abs(e) <= Mathf.Abs(l); e += Mathf.Sign(l) * 4f) pts.Add(BrAt(wp, wc, Mathf.Clamp(s + e, 0f, wc[^1])));
        return TsBeginAround(pts, p.DeckW * 0.5f + 40f);
    }
}
