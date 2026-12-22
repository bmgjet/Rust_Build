using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using PD = RustBuild.MapIO.PathData;

namespace RustBuild;

// rail46: the two terrain limits bridge46 left.
//   • Rail bridge ends: on curving rails the deck stays short (a long straight deck leaves the curve and trains hit its
//     railings), so its ends stood close to the water and the ramp's fill ran at rail height right up to them: a near
//     vertical face under each deck end (up to 77°). Now each rail deck end gets approach spans (the same girder deck,
//     piers, railings) that follow the rail's own curve until the 1 : 1.5 slope from the water's edge reaches rail height;
//     the ramp's fill starts there and under the approach the ground is a cone at 1 : 1.5 (kept under the girders). The
//     rail itself is unchanged: same deck, same eased ramp line, same grade.
//   • Removed-siding ground away from bridges: the corridor rebuild faded out next to kept rails, roads, rivers and
//     monuments by a weight over ~18 m, so where the siding had been cut into a slope the restored ground rose up to
//     +31° steeper at those edges. Now the change is limited to 1 : 3 from each protected strip (kept rail beds and roads
//     exact, monuments untouched within 6 m) and blurred into the ground round it, then TerrainSettle41 as before.
//   • Rail ramps: the 3.5 % ramp grade made rail ramps up to 200 m long, re-laid ~320 m of rail and,
//     where the fill was held back (monuments, other rails), left rail nodes up to 10 m in the air far from the bridge.
//     Now each ramp is an eased S curve (vertical radius ≥ 120 m, never steeper than the rail generator's own slope limit,
//     rail.cost.maxslope) from the deck end down to the ground; no node past it moves (≈ 60–110 m for a 8–15 m high deck).
//   • Deck crash barriers a curving rail swings the locomotive over just past a deck end are left out.
public partial class Main
{
    const float RailRampsMaxAp = 60f, RailRampsApSeg = 12f, RailRampsSideK = 3f;

    // ---------------------------------------------------------------- rail ramps: the rail generator's slope limit, eased in and out (vertical curves)
    // The rail leaves the deck end at the deck's grade and meets the ground level again over L metres along an S curve
    // (smoothstep): steepest 1.5 D / L ≤ the generator's rail slope limit, curvature 6 D / L² ≤ 1 / RailRampsVR. Nothing past L moves.
    const float RailRampsVR = 125f, RailRampsVRMin = 125f;   // track52: never under the dip limit (RailCurve.MinVertical 120 m; were 120 / 60 m)
    float RailRampsGMax() => Mathf.Tan(Mathf.DegToRad(Mathf.Clamp(GenF("rail.cost.maxslope", 30f), 2f, 60f)));
    float RailRampsLen(float d, float steep)
    {
        if (d <= 0.3f) return 0f;
        float vr = Mathf.Max(RailRampsVRMin, RailRampsVR / (steep * steep));
        return Mathf.Clamp(Mathf.Max(Mathf.Sqrt(6f * d * vr), 1.5f * d / RailRampsGMax()), 4f, 200f);
    }
    // profile for one deck end starting at s0 (deck outer end) at height y: length / drop to the ground there; 0 = no ramp
    float RailRampsProf(BrPlan p, float s0, int sgn, float y, List<Vector3> wp, float[] wc)
    {
        float room = sgn < 0 ? s0 - 1f : wc[^1] - 1f - s0, L = 0f, D = 0f;
        float G(float e) { var q = BrAt(wp, wc, Mathf.Clamp(s0 + sgn * e, 0f, wc[^1])); return HeightAt(q.X, -q.Z); }
        D = y - G(0f);
        for (int it = 0; it < 5 && D > 0.3f; it++) { L = Mathf.Min(RailRampsLen(D, p.Steep), Mathf.Max(4f, room)); D = y - G(L); }
        if (D <= 0.3f || room < 4f) { L = 0f; D = 0f; }
        if (L == 0f && room >= 4f) RailBigMapsClimb(p, y, room, G, ref L, ref D);   // rail54: ground above the deck end: the rail climbs out on the same eased curve (was the ground's own slope)
        if (sgn < 0) { p.PlA = L; p.PdA = D; } else { p.PlB = L; p.PdB = D; }
        return L;
    }
    float RailRampsY(BrPlan p, int sgn, float y0, float e)
    {
        float L = sgn < 0 ? p.PlA : p.PlB, D = sgn < 0 ? p.PdA : p.PdB, dg = (p.YB - p.YA) / p.Len * (sgn < 0 ? 1f : -1f);
        if (e > L + 0.01f) return -1e4f;   // past the ramp: the ground (and the rail's own line) takes over
        float t = Mathf.Clamp(e / Mathf.Max(1e-3f, L), 0f, 1f), S = t * t * (3f - 2f * t);
        return y0 - dg * e + (dg * e - D) * S;
    }
    float RailRampsLine(BrPlan p, int sgn, float y0, float gr, float e)
    {
        float dg = (p.YB - p.YA) / p.Len * (sgn < 0 ? 1f : -1f);
        return RailRampsOn && (sgn < 0 ? p.PlA : p.PlB) > 0f ? RailRampsY(p, sgn, y0, e) : BridgeRailRampsLine(y0, dg, gr, e);
    }

    // ---------------------------------------------------------------- rail bridge ends: approach length (m along the rail) beyond a deck end
    float RailRampsSkip(BrPlan p, float s0, int sgn, float y, float grade, List<Vector3> wp, float[] wc, List<Vector3> rp, float[] rc, float wayHw)
    {
        float ap = 0f;
        if (RailRampsOn && BridgeGroundOn && BridgeRailRampsRailOn && p.X.Rail && !p.NoRamps)
        {
            int ok = 0; bool done = false;
            for (float e = 0f; e <= RailRampsMaxAp; e += 1f)
            {
                float s = s0 + sgn * e; if (s < 0f || s > wc[^1]) { ap = Mathf.Max(0f, e - 1f); done = true; break; }
                var q = XZ(BrAt(wp, wc, s)); var t = BrTan(wp, wc, s); var nrm = new Vector2(t.Y, -t.X);
                float hr = (sgn < 0 ? p.PlA : p.PlB) > 0f ? RailRampsY(p, sgn, y, e) - 0.08f : y - 0.08f - grade * e, need = -1e9f;
                for (float k = -(wayHw + 3f); k <= wayHw + 3.01f; k += (wayHw + 3f) * 0.25f)
                {   // across the ramp's exact strip and 3 m beside it: rail height must fit under the 1 : 1.5 slope up from the water's edge
                    var c = q + nrm * k; float rso = Mathf.Abs(BrRiverOffset(rp, rc, c, out _)), g = HeightAt(c.X, -c.Y);
                    float cap = Mathf.Max(g, Mathf.Min(p.WaterY + 0.2f, g) + (rso - p.Rw - 1f) / 1.5f);
                    need = Mathf.Max(need, hr - cap);
                }
                if (need <= 0.1f) { if (++ok >= 3) { ap = e - 2f; done = true; break; } } else ok = 0;
            }
            if (!done) ap = RailRampsMaxAp;
            if (ap < 1.5f) ap = 0f;
        }
        if (sgn < 0) p.ApA = ap; else p.ApB = ap;
        return ap;
    }

    // ---------------------------------------------------------------- the approach spans (deck pieces, piers, railings) + prefabs in their way
    // deck railings a curving rail swings the wagons over just past a deck end: left out (they are the last items BrPieces added)
    void RailRampsDeckRailings(BrPlan p, BrSettings st)
    {
        if (!RailRampsOn || !p.X.Rail || p.NoRamps || ResolveDataGo(BrRail) == null) return;
        var wp = BrPts(p.X.Way); float slope = (p.YB - p.YA) / p.Len;
        var A2 = XZ(p.A); float hw = p.DeckW * 0.5f - 0.3f;
        var outside = wp.Select(XZ).Where(u => { float al = (u - A2).Dot(p.Dir); return (al < -BrExt && al > -BrExt - 40f) || (al > p.Len + BrExt && al < p.Len + BrExt + 40f); }).ToList();
        for (int i = 0; i + 1 < wp.Count; i++)   // densify (nodes can be far apart)
            for (float t = 0.25f; t < 1f; t += 0.25f) { var u = XZ(wp[i]).Lerp(XZ(wp[i + 1]), t); float al = (u - A2).Dot(p.Dir); if ((al < -BrExt && al > -BrExt - 40f) || (al > p.Len + BrExt && al < p.Len + BrExt + 40f)) outside.Add(u); }
        if (outside.Count == 0) return;
        var (rlo, rhi) = BrBoxU(BrRail);
        float rl = Mathf.Max(1f, rhi.Z - rlo.Z), L3 = (p.Len + 2 * BrExt) * Mathf.Sqrt(1 + slope * slope);
        int nr = System.Math.Max(1, Mathf.CeilToInt(L3 / rl - 0.15f)), first = p.Items.Count - nr * 2;
        if (first < 0) return;
        var a0 = A2 - p.Dir * BrExt; float hstep = (p.Len + 2 * BrExt) / nr;
        // the side each end's rail curves to (its offset 15 m past the outer end)
        var wc = BrCum(wp); var drift = new float[2];
        for (int e = 0; e < 2; e++)
        {
            float se = e == 0 ? p.SA - BrExt - 15f : p.SB + BrExt + 15f;
            var u = XZ(BrAt(wp, wc, Mathf.Clamp(se, 0f, wc[^1])));
            drift[e] = (u - A2).Dot(p.Right);
        }
        var drop = new List<int>();
        for (int k = 0; k < nr; k++)
            for (int side = -1, j = 0; side <= 1; side += 2, j++)
            {
                if (p.Items[first + k * 2 + j].Path != BrRail) continue;
                bool hit = false;
                for (float f = 0f; f <= 1.001f && !hit; f += 0.25f)
                {
                    var q = a0 + p.Dir * ((k + f) * hstep) - p.Right * (side * hw);   // BrPieces' side -1 ends up on the +Right side once placed
                    hit = outside.Any(u => u.DistanceTo(q) < 2.8f);
                }
                float m0 = k * hstep, m1 = (k + 1) * hstep, tot = p.Len + 2 * BrExt;
                if (!hit && m0 < 9f && Mathf.Abs(drift[0]) > 0.8f && Mathf.Sign(drift[0]) == -side) hit = true;
                if (!hit && m1 > tot - 9f && Mathf.Abs(drift[1]) > 0.8f && Mathf.Sign(drift[1]) == -side) hit = true;
                if (hit) drop.Add(first + k * 2 + j);
            }
        for (int i = drop.Count - 1; i >= 0; i--) p.Items.RemoveAt(drop[i]);
        if (drop.Count > 0) GD.Print($"[bridges] rail46: {p.X.Way.name}: {drop.Count} deck railing pieces left out where the curving rail swings the train over them");
    }

    void RailRampsApproach(BrPlan p, BrSettings st, List<IUndoable> ops)
    {
        RailRampsDeckRailings(p, st);
        if (!RailRampsOn || !p.X.Rail || p.NoRamps || (p.ApA <= 0f && p.ApB <= 0f) || st.Style != 0) { if (p.Info != null) RailRampsInfo[p.Info] = ""; return; }
        var wp = BrPts(p.X.Way); var wc = BrCum(wp); var rp = BrPts(p.X.River); var rc = BrCum(rp);
        float slope = (p.YB - p.YA) / p.Len;
        var (lo, hi) = BrBoxU(BrDeckGirder);
        if (hi == lo) return;
        float pw = hi.X - lo.X, pl = hi.Z - lo.Z;
        bool pier = ResolveDataGo(BrPier) != null, rail = ResolveDataGo(BrRail) != null;
        var segs = new List<(Vector3 a, Vector3 b)>(); var rails = new List<bool>();
        var desc = new List<string>();
        foreach (var (sg, ap) in new[] { (-1, p.ApA), (1, p.ApB) })
        {
            if (ap <= 0f) continue;
            float s0 = sg < 0 ? p.SA - BrExt : p.SB + BrExt, y0 = sg < 0 ? p.YA - slope * BrExt : p.YB + slope * BrExt, dg = sg < 0 ? slope : -slope;
            float gr = (sg < 0 ? p.GrA : p.GrB) is var g && g > 0f ? g : 0.035f;
            var end0 = sg < 0 ? XZ(p.A) - p.Dir * BrExt : XZ(p.B) + p.Dir * BrExt;
            float L = ap + 2f; int n = System.Math.Max(1, Mathf.CeilToInt(L / RailRampsApSeg));
            Vector3 P(int k)
            {
                float e = Mathf.Min(L * k / n, (sg < 0 ? p.PlA : p.PlB) > 0f ? (sg < 0 ? p.PlA : p.PlB) : 1e9f);
                var q = k == 0 ? end0 : XZ(BrAt(wp, wc, s0 + sg * e));
                return new Vector3(q.X, RailRampsLine(p, sg, y0, gr, e) - 0.03f, q.Y);   // the chord under the eased rail line (it never rises into the rail)
            }
            for (int k = 0; k < n; k++)
            {
                var a = P(k); var b = P(k + 1); segs.Add((a, b));
                // railings only where the rail stays on the span's centre line (a curving rail would bring the wagons' overhang to them)
                var ab = XZ(b) - XZ(a); float l2 = Mathf.Max(1e-4f, ab.LengthSquared()), off = 0f;
                for (float e = L * k / n; e <= L * (k + 1) / n + 0.01f; e += 1f)
                {
                    var q = XZ(BrAt(wp, wc, s0 + sg * e)); float t = Mathf.Clamp((q - XZ(a)).Dot(ab) / l2, 0, 1);
                    off = Mathf.Max(off, (XZ(a) + ab * t).DistanceTo(q));
                }
                rails.Add(off <= 0.25f);
            }
            desc.Add($"{(sg < 0 ? "A" : "B")} {L:0} m ({n} span{(n == 1 ? "" : "s")})");
        }
        int pieces = 0, piers = 0;
        for (int si = 0; si < segs.Count; si++)
        {
            var (a, b) = segs[si];
            var d2 = XZ(b) - XZ(a); float len = d2.Length(); if (len < 0.5f) continue; d2 /= len;
            float sl = (b.Y - a.Y) / len;
            var q = BrRot(d2, sl); var d3 = new Vector3(d2.X, sl, d2.Y).Normalized(); var right = q * new Vector3(1, 0, 0);
            float L3 = len * Mathf.Sqrt(1 + sl * sl);
            int m = System.Math.Max(1, Mathf.RoundToInt(p.DeckW / pw)); float sx = p.DeckW / (m * pw);
            int n = System.Math.Max(1, Mathf.CeilToInt(L3 / pl - 0.15f)); float seg = L3 / n, sz = seg / pl;
            var cl = new Vector3((lo.X + hi.X) * 0.5f * sx, hi.Y, (lo.Z + hi.Z) * 0.5f * sz);
            for (int k = 0; k < n; k++)
                for (int j = 0; j < m; j++)
                {
                    var T = a + d3 * ((k + 0.5f) * seg) + right * ((j - (m - 1) * 0.5f) * (p.DeckW / m));
                    p.Items.Add(new DgItem { Path = BrDeckGirder, Pos = T - q * cl, URot = q, Scale = new Vector3(sx, 1, sz) }); pieces++;
                }
            if (pier)
            {   // a pier under the joint at the span's start (the outer end rests on the ramp)
                var (slo, shi) = BrBoxU(BrPier);
                float sw = shi.X - slo.X, sh = Mathf.Max(1f, shi.Y - slo.Y);
                var g2 = XZ(a) + d2 * 1.2f;
                float top = a.Y + sl * 1.2f - p.Depth, ground = HeightAt(g2.X, -g2.Y);
                if (Mathf.Abs(BrRiverOffset(rp, rc, g2, out _)) >= BrPierClear(p.Rw) && top - ground >= 0.8f)
                {
                    float bottom = ground - 1.5f, hgt = top - bottom; var qy = BrRot(d2, 0);
                    var sc = new Vector3(p.DeckW * 0.92f / sw, hgt / sh, 1f);
                    var cs = new Vector3((slo.X + shi.X) * 0.5f * sc.X, shi.Y * sc.Y, (slo.Z + shi.Z) * 0.5f);
                    p.Items.Add(new DgItem { Path = BrPier, Pos = new Vector3(g2.X, top, g2.Y) - qy * cs, URot = qy, Scale = sc }); piers++;
                    p.Info?.Piers.Add(g2);
                }
            }
            if (rail && rails[si])
            {
                var (rlo, rhi) = BrBoxU(BrRail);
                float rl = Mathf.Max(1f, rhi.Z - rlo.Z);
                int nr = System.Math.Max(1, Mathf.CeilToInt(L3 / rl - 0.15f)); float rseg = L3 / nr, rsz = rseg / rl;
                var q180 = q * new Godot.Quaternion(0, 1, 0, 0);
                for (int k = 0; k < nr; k++)
                    for (int side = -1; side <= 1; side += 2)
                    {
                        var off = right * (side * (p.DeckW * 0.5f - 0.3f));
                        if (side < 0) p.Items.Add(new DgItem { Path = BrRail, Pos = a + d3 * (k * rseg) + off - q * new Vector3(0, rlo.Y, rlo.Z * rsz), URot = q, Scale = new Vector3(1, 1, rsz) });
                        else p.Items.Add(new DgItem { Path = BrRail, Pos = a + d3 * ((k + 1) * rseg) + off - q180 * new Vector3(0, rlo.Y, rlo.Z * rsz), URot = q180, Scale = new Vector3(1, 1, rsz) });
                    }
            }
        }
        if (p.Info != null) { p.Info.Pieces += pieces; RailRampsInfo[p.Info] = "approach " + string.Join(", ", desc); RailRampsSpans[p.Info] = segs.Select(s => (XZ(s.a), XZ(s.b), s.a.Y, s.b.Y)).ToList(); }
        // trees / rocks / decor poking up through the approach spans
        float hw = p.DeckW * 0.5f + 0.5f;
        foreach (var ins in instances.ToList())
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || RcKind(InstPath(ins)) == 0) continue;
            if (!InstanceAabb(ins, out var gb) || gb.Size.X > 200f || gb.Size.Z > 200f) continue;
            var c = new Vector2((gb.Position.X + gb.End.X) * 0.5f, -(gb.Position.Z + gb.End.Z) * 0.5f); float rad = new Vector2(gb.Size.X, gb.Size.Z).Length() * 0.5f;
            foreach (var (a, b) in segs)
            {
                var ab = XZ(b) - XZ(a); float l2 = Mathf.Max(1e-4f, ab.LengthSquared()), t = (c - XZ(a)).Dot(ab) / l2;
                if (t < -0.05f || t > 1.05f || (XZ(a) + ab * Mathf.Clamp(t, 0, 1)).DistanceTo(c) > hw + rad) continue;
                if (gb.End.Y < Mathf.Lerp(a.Y, b.Y, Mathf.Clamp(t, 0, 1)) - p.Depth - 0.3f) continue;
                var dop = new DeleteOp(this, ins, ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop);
                break;
            }
        }
        GD.Print($"[bridges] rail46: {p.X.Way.name} approach spans {string.Join(", ", desc)}: {pieces} deck pieces, {piers} piers");
    }
    public readonly Dictionary<BrBuilt, List<(Vector2 a, Vector2 b, float ya, float yb)>> RailRampsSpans = new();

    // largest function ≤ v (v ≥ 0) that rises at most `step` per texel (chamfer, two passes); outside the window counts as 0; fixed texels keep their value
    static void RailRampsLip(float[] v, bool[] fixd, int w, int h, float step)
    {
        float d2 = step * 1.41421f;
        float At(int r, int c) => r < 0 || c < 0 || r >= h || c >= w ? 0f : v[r * w + c];
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
            {
                int k = r * w + c; if (fixd != null && fixd[k]) continue;
                v[k] = Mathf.Min(v[k], Mathf.Min(Mathf.Min(At(r, c - 1), At(r - 1, c)) + step, Mathf.Min(At(r - 1, c - 1), At(r - 1, c + 1)) + d2));
            }
        for (int r = h - 1; r >= 0; r--)
            for (int c = w - 1; c >= 0; c--)
            {
                int k = r * w + c; if (fixd != null && fixd[k]) continue;
                v[k] = Mathf.Min(v[k], Mathf.Min(Mathf.Min(At(r, c + 1), At(r + 1, c)) + step, Mathf.Min(At(r + 1, c + 1), At(r + 1, c - 1)) + d2));
            }
    }

    // new ground hn over old ground h0 (window w × h): a raised point is lowered (never under h0) until it stands at most
    // `step` per texel over each neighbour, a lowered point is raised (never over h0) until it is at most `step` under each;
    // fixed points (exact strips, the wet channel) and unchanged points stay. Steep ground the change didn't make stays too.
    static void RailRampsAbsLimit(float[] hn, float[] h0, bool[] fixd, int w, int h, float step, bool cutsOnly = false)
    {
        float d2 = step * 1.41421f;
        var mv = new bool[hn.Length];
        for (int k = 0; k < hn.Length; k++) mv[k] = (fixd == null || !fixd[k]) && (cutsOnly ? hn[k] < h0[k] - 0.005f : Mathf.Abs(hn[k] - h0[k]) > 0.005f);
        void One(int r, int c)
        {
            int k = r * w + c; if (!mv[k]) return;
            float lo = float.MinValue, hi = float.MaxValue;
            for (int dr = -1; dr <= 1; dr++)
                for (int dc = -1; dc <= 1; dc++)
                {
                    if ((dr | dc) == 0) continue; int rr = r + dr, cc = c + dc; if (rr < 0 || cc < 0 || rr >= h || cc >= w) continue;
                    float v = hn[rr * w + cc], d = dr != 0 && dc != 0 ? d2 : step;
                    hi = Mathf.Min(hi, v + d); lo = Mathf.Max(lo, v - d);
                }
            if (hn[k] > h0[k]) hn[k] = Mathf.Max(h0[k], Mathf.Min(hn[k], hi));
            else hn[k] = Mathf.Min(h0[k], Mathf.Max(hn[k], lo));
        }
        for (int it = 0; it < 4; it++)
        {
            for (int r = 0; r < h; r++) for (int c = 0; c < w; c++) One(r, c);
            for (int r = h - 1; r >= 0; r--) for (int c = w - 1; c >= 0; c--) One(r, c);
        }
    }

    // ---------------------------------------------------------------- a bridge's change: no new slope steeper than ~1 : 1.45 (just over the ramp's own 1 : 1.5 cones / 1 : 2.4 sides, so only cliffs
    // left where those shapes meet the channel cut, the old fill or the ground round them are eased; the exact strip and the wet channel keep theirs)
    void RailRampsLimitSlope(BrPlan p, Dictionary<int, float> news, HashSet<int> core, int r0, int c0, int w, int h, List<Vector3> rp, float[] rc)
    {
        if (!RailRampsOn || news.Count == 0) return;
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        var h0 = new float[w * h]; var hn = new float[w * h]; var fx = new bool[w * h];
        for (int r = 0; r < h; r++) for (int c = 0; c < w; c++) { int i = (r0 + r) * res + c0 + c; h0[r * w + c] = hn[r * w + c] = YOff + _heightRaw[i] / 32766f * MaxH; }
        foreach (var kv in news)
        {
            int r = kv.Key / res - r0, c = kv.Key % res - c0; if (r < 0 || c < 0 || r >= h || c >= w) continue;
            int k = r * w + c; hn[k] = kv.Value;
            var u = new Vector2(-half + kv.Key % res * mps, -(-half + kv.Key / res * mps));
            var du = u - XZ(p.A); float al = du.Dot(p.Dir);
            fx[k] = core.Contains(kv.Key) || (kv.Value < h0[k] && !(RoadBigMapsOn && p.NoRamps) && al >= 0f && al <= p.Len && Mathf.Abs(du.Dot(p.Right)) <= p.DeckW * 0.5f + 2f && Mathf.Abs(BrRiverOffset(rp, rc, u, out _)) < p.Rw + 1f);   // the channel under the deck stays exactly cut (road54: a restored siding channel has no deck: eased like the rest)
        }
        RailRampsAbsLimit(hn, h0, fx, w, h, mps / 1.45f);
        foreach (int i in news.Keys.ToList())
        {
            int r = i / res - r0, c = i % res - c0; if (r < 0 || c < 0 || r >= h || c >= w) continue;
            int k = r * w + c;
            if (Mathf.Abs(hn[k] - h0[k]) < 0.01f) news.Remove(i); else news[i] = hn[k];
        }
    }

    // ---------------------------------------------------------------- removed-siding ground: limited near protected strips, blurred
    void RailRampsSidingGround(List<(List<Vector3> p, float[] c)> chain, List<(List<Vector3> p, float[] c)> keep, List<(List<Vector3> p, float[] c, float hw)> rv,
                         List<(List<Vector3> p, float[] c, float hw)> roads, float xMin, float xMax, float zMin, float zMax, List<IUndoable> ops)
    {
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        float H(int i) => YOff + _heightRaw[i] / 32766f * MaxH;
        const int Pad = 6;
        int c0 = System.Math.Max(0, (int)((xMin + half) / mps) - Pad), c1 = System.Math.Min(res - 1, (int)((xMax + half) / mps) + 1 + Pad);
        int r0 = System.Math.Max(0, (int)((-zMax + half) / mps) - Pad), r1 = System.Math.Min(res - 1, (int)((-zMin + half) / mps) + 1 + Pad);
        int w = c1 - c0 + 1, h = r1 - r0 + 1;
        var D = new float[w * h]; var Lim = new float[w * h];
        System.Threading.Tasks.Parallel.For(0, h, r =>
        {
            for (int c = 0; c < w; c++)
            {
                int k = r * w + c, i = (r0 + r) * res + c0 + c;
                var u = new Vector2(-half + (c0 + c) * mps, -(-half + (r0 + r) * mps));
                float d = RailSidingsAtRiversNear(chain, u, out var foot, out var nrm);
                if (d > RailSidingsAtRiversCorr + Pad * mps) continue;
                // how far the change may go here: nothing on kept rail beds / roads / rivers / monuments, then at most 1 : 3 away from them
                float lim = Mathf.Max(0f, BridgeGroundFree(u, out _)) / RailRampsSideK;
                foreach (var (pp, cc) in keep) lim = Mathf.Min(lim, Mathf.Max(0f, BrDist(pp, cc, u) - 5f) / RailRampsSideK);
                foreach (var (pp, cc, hw) in roads) lim = Mathf.Min(lim, Mathf.Max(0f, BrDist(pp, cc, u) - hw - 3f) / RailRampsSideK);
                foreach (var (pp, cc, hw) in rv) lim = Mathf.Min(lim, Mathf.Max(0f, BrDist(pp, cc, u) - hw - 4f) / RailRampsSideK);
                if (_topo != null && _topoRes >= 2)
                {
                    int tc = Mathf.Clamp((int)((u.X + half) / _heightSize * _topoRes), 0, _topoRes - 1), tr = Mathf.Clamp((int)((-u.Y + half) / _heightSize * _topoRes), 0, _topoRes - 1);
                    if ((_topo[tr * _topoRes + tc] & 0x400) != 0) lim = 0f;   // monument
                }
                Lim[k] = lim;
                if (d > RailSidingsAtRiversCorr - 1f) continue;
                var Lp = foot + nrm * RailSidingsAtRiversCorr; var Rp = foot - nrm * RailSidingsAtRiversCorr;
                float so = (u - foot).Dot(nrm), lin = Mathf.Lerp(HeightAt(Rp.X, -Rp.Y), HeightAt(Lp.X, -Lp.Y), (so + RailSidingsAtRiversCorr) / (2f * RailSidingsAtRiversCorr));
                float t = Mathf.Clamp(1f - d / RailSidingsAtRiversCorr, 0, 1);
                D[k] = Mathf.Clamp((lin - H(i)) * t * t * (3 - 2 * t), -lim, lim);
            }
        });
        float[] Blur(float[] src)
        {
            var tmp = new float[src.Length]; var o = new float[src.Length];
            for (int r = 0; r < h; r++) for (int c = 0; c < w; c++) { float s = 0; int n = 0; for (int k = -2; k <= 2; k++) { int cc = c + k; if (cc < 0 || cc >= w) continue; s += src[r * w + cc]; n++; } tmp[r * w + c] = s / n; }
            for (int r = 0; r < h; r++) for (int c = 0; c < w; c++) { float s = 0; int n = 0; for (int k = -2; k <= 2; k++) { int rr = r + k; if (rr < 0 || rr >= h) continue; s += tmp[rr * w + c]; n++; } o[r * w + c] = s / n; }
            return o;
        }
        // no steeper than 1 : 3 anywhere (also at the corridor's outer edge, where the straight line across it can be far off the ground)
        var P = D.Select(v => Mathf.Max(0f, v)).ToArray(); var N = D.Select(v => Mathf.Max(0f, -v)).ToArray();
        RailRampsLip(P, null, w, h, mps / RailRampsSideK); RailRampsLip(N, null, w, h, mps / RailRampsSideK);
        for (int k = 0; k < D.Length; k++) D[k] = P[k] - N[k];
        var B = Blur(Blur(D));
        // and no new slope steeper than 1 : 2.5 against the ground round it (also ground an earlier siding already rebuilt)
        var h0 = new float[w * h]; var hn = new float[w * h];
        for (int r = 0; r < h; r++) for (int c = 0; c < w; c++) { int k = r * w + c, i = (r0 + r) * res + c0 + c; h0[k] = H(i); hn[k] = H(i) + Mathf.Clamp(B[k], -Lim[k], Lim[k]); }
        RailRampsAbsLimit(hn, h0, null, w, h, mps / 2.5f);
        var idx = new List<int>(); var olds = new List<short>(); var news = new List<short>();
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
            {
                int k = r * w + c, i = (r0 + r) * res + c0 + c;
                if (Mathf.Abs(hn[k] - h0[k]) < 0.02f) continue;
                idx.Add(i); olds.Add(_heightRaw[i]); news.Add((short)System.Math.Clamp((hn[k] - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue));
            }
        GD.Print($"[bridges] rail46: siding ground {idx.Count} height points (1 : {RailRampsSideK:0} from kept rails / roads / rivers / monuments, blurred)");
        if (idx.Count == 0) return;
        int mi = idx.Min(i => i / res), ma = idx.Max(i => i / res), mj = idx.Min(i => i % res), mb = idx.Max(i => i % res), sc = Step * Chunk, m2 = 2 * Step;
        var op = new SculptOp(this, idx.ToArray(), olds.ToArray(), news.ToArray(), System.Math.Clamp((mi - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((ma + m2) / sc, 0, _chunksX - 1), System.Math.Clamp((mj - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((mb + m2) / sc, 0, _chunksX - 1));
        op.DoRedo(); ops.Add(op);
        if (BridgeGroundOn) TsSettle(TsSnapFromChange(idx, olds), null, ops);
    }

    public readonly Dictionary<BrBuilt, string> RailRampsInfo = new();

    public bool RailRampsOn = true;

    void RailRampsSnapRails() => _railRampsRails = _world.paths.Where(q => q?.nodes != null && q.nodes.Length >= 2 && (q.name ?? "").StartsWith("Rail")).GroupBy(q => q.name).ToDictionary(g => g.Key, g => BrPts(g.First()));

    // rail nodes the Bridges step moved: how far from the deck, how much up / down, and any left in the air off the bridge
    string RailRampsNodes()
    {
        var fails = new List<string>(); var info = new List<string>();
        foreach (var g in BrLast.Where(b => b.Rail).GroupBy(b => b.Way))
        {
            var pd = _world.paths.FirstOrDefault(q => q.name == g.Key);
            if (pd == null || !_railRampsRails.TryGetValue(g.Key, out var before)) continue;
            var bc = BrCum(before); int moved = 0, air = 0; float far = 0f, up = 0f, down = 0f, airMax = 0f; Vector2 farAt = default, airAt = default;
            bool OnSpan(Vector2 u)
            {
                foreach (var b in g)
                {
                    var d = (b.B - b.A).Normalized(); float al = (u - b.A).Dot(d), len = b.A.DistanceTo(b.B);
                    if (al >= -BrExt - 1f && al <= len + BrExt + 1f && Mathf.Abs((u - b.A).Dot(new Vector2(d.Y, -d.X))) < b.DeckW) return true;
                    if (RailRampsSpans.TryGetValue(b, out var sp)) foreach (var (a, e, _, _) in sp) { var ab = e - a; float t = Mathf.Clamp((u - a).Dot(ab) / Mathf.Max(1e-4f, ab.LengthSquared()), 0, 1); if ((a + ab * t).DistanceTo(u) < b.DeckW) return true; }
                }
                return false;
            }
            foreach (var n in pd.nodes)
            {
                var u = new Vector2(n.x, n.z);
                float s = BrProj(before, bc, u); var o = BrAt(before, bc, s);
                float dy = n.y - o.Y, dxz = XZ(o).DistanceTo(u);
                if (Mathf.Abs(dy) < 0.05f && dxz < 0.05f) continue;
                moved++; up = Mathf.Max(up, dy); down = Mathf.Min(down, dy);
                float dd = g.Min(b => { var ab = b.B - b.A; float t = Mathf.Clamp((u - b.A).Dot(ab) / Mathf.Max(1e-4f, ab.LengthSquared()), 0, 1); return (b.A + ab * t).DistanceTo(u); });
                if (dd > far) { far = dd; farAt = u; }
                float hg = n.y - HeightAt(n.x, -n.z);
                if (hg > 1f && !OnSpan(u)) { air++; if (hg > airMax) { airMax = hg; airAt = u; } }
            }
            info.Add($"'{g.Key}' ({g.Count()} bridge(s)): {moved} nodes moved, farthest {far:0} m from a deck at ({farAt.X:0}, {farAt.Y:0}), height change {down:+0.0;-0.0} … {up:+0.0;-0.0} m, in the air off the bridge {air} (max {airMax:0.0} m at ({airAt.X:0}, {airAt.Y:0}))");
            if (air > 0) fails.Add($"'{g.Key}': {air} rail nodes up to {airMax:0.0} m in the air at ({airAt.X:0}, {airAt.Y:0})");
            if (far > 220f) fails.Add($"'{g.Key}': a node moved {far:0} m from the deck");
        }
        return (fails.Count == 0 ? "ok " : "FAIL " + string.Join(" || ", fails) + " | ") + string.Join(" | ", info);
    }

    Dictionary<string, List<Vector3>> _railRampsRails = new();

    string RailRampsEnds(float max)
    {
        var s = _b46s; if (s == null || _heightRaw == null) return "FAIL no build snapshot (DebugBridge46 gen, then build)";
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        var fails = new List<string>(); var info = new List<string>(); float worst = 0f;
        for (int bi = 0; bi < BrLast.Count; bi++)
        {
            var b = BrLast[bi]; var dir = (b.B - b.A).Normalized(); float hw = b.DeckW * 0.5f;
            var parts = new List<string>();
            foreach (var (e, sg, nm) in new[] { (b.A, -1f, "A"), (b.B, 1f, "B") })
            {
                float rad = hw + 20f, aMax = 0f, aWas = 0f, nat = 0f; Vector2 at = e;
                int c0 = System.Math.Max(2, (int)((e.X - rad + half) / mps)), c1 = System.Math.Min(res - 3, (int)((e.X + rad + half) / mps) + 1);
                int r0 = System.Math.Max(2, (int)((-e.Y - rad + half) / mps)), r1 = System.Math.Min(res - 3, (int)((-e.Y + rad + half) / mps) + 1);
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        var u = new Vector2(-half + c * mps, -(-half + r * mps));
                        if (u.DistanceTo(e) > rad) continue;
                        int i = r * res + c; float a1 = RailRampsSlope(_heightRaw, r, c);
                        bool ch = false; for (int dr = -1; dr <= 1 && !ch; dr++) for (int dc = -1; dc <= 1 && !ch; dc++) ch = System.Math.Abs(_heightRaw[i + dr * res + dc] - s.H[i + dr * res + dc]) * MaxH / 32766f > 0.05f;
                        if (!ch) { nat = Mathf.Max(nat, a1); continue; }
                        float a0 = RailRampsSlope(s.H, r, c);
                        if (a1 > aMax && a1 > a0 + 2f) { aMax = a1; aWas = a0; at = u; }
                    }
                worst = Mathf.Max(worst, aMax);
                var rel = at - e; float alng = rel.Dot(dir) * sg, lat = rel.Dot(new Vector2(dir.Y, -dir.X));
                float dhh = HeightAt(at.X, -at.Y) - BridgeGroundHeightIn(s.H, at.X, -at.Y);
                parts.Add($"{nm} {aMax:0}° (was {aWas:0}°, natural {nat:0}°) at ({at.X:0}, {at.Y:0}) [{alng:0.0} m out, {lat:0.0} m aside, dh {dhh:+0.0;-0.0}, ground {HeightAt(at.X, -at.Y):0.0}, deck {(nm == "A" ? b.YA : b.YB):0.0}, water {b.WaterY:0.0}]");
                if (b.Rail && aMax > max) fails.Add($"rail bridge {b.Way} end {nm}: {aMax:0}° at ({at.X:0}, {at.Y:0})");
            }
            info.Add($"#{bi} {(b.Rail ? "rail" : "road")} {b.Way} ({b.P.X:0}, {b.P.Y:0}) {b.A.DistanceTo(b.B):0} m{(RailRampsInfo.TryGetValue(b, out var ri) ? " " + ri : "")}: " + string.Join(", ", parts));
        }
        info.Insert(0, $"{BrLast.Count} bridges, steepest changed ground at an end {worst:0}°");
        return (fails.Count == 0 ? "ok " : "FAIL " + string.Join(" || ", fails) + " | ") + string.Join(" | ", info);
    }

    float RailRampsSlope(short[] h, int r, int c)
    {
        int res = _heightRes; float mps = _heightSize / (float)(res - 1);
        if (r <= 0 || c <= 0 || r >= res - 1 || c >= res - 1) return 0f;
        float dx = (h[r * res + c + 1] - h[r * res + c - 1]) / 32766f * MaxH / (2 * mps), dz = (h[(r + 1) * res + c] - h[(r - 1) * res + c]) / 32766f * MaxH / (2 * mps);
        return Mathf.RadToDeg(Mathf.Atan(Mathf.Sqrt(dx * dx + dz * dz)));
    }
}
