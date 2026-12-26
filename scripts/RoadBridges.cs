using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using PD = RustBuild.MapIO.PathData;
using System.Threading.Tasks;

namespace RustBuild;

// road47: road bridges (Bridges.cs / BridgeGround.cs hooks).
//   • Crossings: a crossing within 25 m of one already handled was dropped without a reason, whatever way it was on (seed
//     777: the main rail line crossing 22 m from a road crossing never got a bridge). Now only the same way's crossings
//     are merged, a crossing under a deck already built is covered by it, and a deck that would overlap
//     another bridge is skipped with that reason. Built bridges (deck and ramps) are protected from later bridges'
//     ground changes like other rail lines.
//   • Road bends: a road deck is a straight chord from bank to bank and the road between its ends is dropped; roads were
//     allowed to bend as far off that chord as the deck was long (seed 777: a 261 m deck 60 m away from where the road
//     crossed the river, the old road's dam left in the river). Now the road must stay within the deck's clearing (its
//     half width + 4 m) on the long deck or the short one, else it is skipped ("bends off the bridge line").
//   • Under the deck: Road topology and gravel were kept wherever another rail line's protection reached (it protects the
//     rail's ground, not road texture): only monuments keep them now, and topology cells that reach in under the deck ends
//     (3 m cells on 6000 m maps) are cleared too, also along the stretch of road the deck replaces.
//   • Road bridge ends: the road's exact fill reached 3.6 m in under the deck at deck height while the 1 : 1.5 cone from the
//     water's edge and the blur dropped the ground beside it, and the slope limiter could only lower raised ground: faces of
//     45–60° under the deck ends. Now the exact fill stops 0.6 m in, the ground round the exact road strip is filled up to a
//     1 : 1.45 cone from it (never into the wet channel or past a monument's taper), and road decks always reach out far
//     enough for the cone (the short road deck fallback left a wall under each end).
//   • Near monuments a road ramp may get steeper than 12 %: up to the road generator's slope limit (road.cost.maxslope), as an
//     eased S curve; the deck itself only has to stay 8 m from a monument (was 14 m; nothing within 6 m changes anyway), and
//     the Monument topology distance is interpolated (its 4 m cells made 2.7 m steps in the 1 : 1.5 taper beside monuments).
public partial class Main
{
    readonly List<(Vector2 p, PD way)> _roadBridgesDone = new();
    readonly List<(List<Vector3> p, float[] c, string name, float hw)> _roadBridgesBuilt = new();
    readonly List<(Vector2 a, Vector2 b, float hw, string name, float ya, float yb, bool rail)> _roadBridgesDecks = new();

    void RoadBridgesReset() { _roadBridgesDone.Clear(); _roadBridgesBuilt.Clear(); _roadBridgesDecks.Clear(); }

    // the crossings still to handle (the same way's crossing near one already handled, or one under a built deck, is done)
    List<BrCross> RoadBridgesPending(BrSettings st, List<Vector2> done)
    {
        var cs = BrCrossings(st.Roads, st.Rails);
        if (_mcpOnlyPaths != null) cs = cs.Where(c => _mcpOnlyPaths.Contains(c.Way.name)).ToList();   // McpToolsSteps.cs
        if (!RoadBridgesOn) return cs.Where(c => !done.Any(dp => dp.DistanceTo(c.P) < 25f)).ToList();
        return cs.Where(c => !_roadBridgesDone.Any(d => d.way == c.Way && d.p.DistanceTo(c.P) < 25f) && !_roadBridgesDecks.Any(d => RoadBridgesInRect(c.P, d.a, d.b, d.hw))).ToList();
    }
    void RoadBridgesHandled(BrCross x) => _roadBridgesDone.Add((x.P, x.Way));

    static bool RoadBridgesInRect(Vector2 u, Vector2 a, Vector2 b, float hw)
    {
        var ab = b - a; float l = ab.Length(); if (l < 1e-3f) return u.DistanceTo(a) <= hw;
        var d = ab / l; float al = (u - a).Dot(d), ac = Mathf.Abs((u - a).Dot(new Vector2(d.Y, -d.X)));
        return al >= 0f && al <= l && ac <= hw;
    }

    // road decks: how far the road may stray off the straight deck (its clearing reaches the deck's half width + 6 m, the road's own half width beyond)
    float RoadBridgesBendMax(BrCross x, float len)
    {
        if (!RoadBridgesOn || x.Rail) return Mathf.Max(4f, len * (x.Rail ? 0.3f : 1f));
        float wayW = Mathf.Max(3f, x.Way.width), deckW = Mathf.Max(wayW + 4f, 10f);
        return Mathf.Max(deckW * 0.5f + 4f, Mathf.Min(len * (BridgesOn ? 0.3f : 0.16f), 40f));   // the old road under the deck goes and the ground beside it is rebuilt out to its furthest point (RoadBridgesBendOff): a road 24 m off a 100 m deck's line had no bridge
    }

    // road decks: the crossing point (the old road's dam) must lie under the deck's channel cut
    float RoadBridgesPOff(BrCross x, Vector2 a, Vector2 dir)
    {
        if (!RoadBridgesOn || x.Rail) return 0f;
        float wayW = Mathf.Max(3f, x.Way.width), hw = Mathf.Max(wayW + 4f, 10f) * 0.5f;
        var d = x.P - a; float off = Mathf.Abs(d.X * dir.Y - d.Y * dir.X);
        if (BridgesOn) return off > 40f ? off : 0f;   // bridge57: the ground under the deck is rebuilt out to the road's furthest point (RoadBridgesBendOff), so the old line need not be under the channel cut
        return off > hw + 6f ? off : 0f;
    }

    // steep road ramps (a monument / junction near): the road generator's own slope limit, eased in and out
    float RoadBridgesRoadGMax() => RoadBridgesOn ? Mathf.Tan(Mathf.DegToRad(Mathf.Clamp(GenF("road.cost.maxslope", 20f), 7f, 30f))) : 0.12f;
    const float RoadBridgesVR = 35f;
    float RoadBridgesProf(BrPlan p, float s0, int sgn, float y, float grade, List<Vector3> wp, float[] wc)
    {
        if (!RoadBridgesOn || p.X.Rail || p.NoRamps || grade <= 0.121f) return 0f;   // up to 12 % the steady ramp (unchanged)
        float room = sgn < 0 ? s0 - 1f : wc[^1] - 1f - s0, L = 0f, D;
        float G(float e) { var q = BrAt(wp, wc, Mathf.Clamp(s0 + sgn * e, 0f, wc[^1])); return HeightAt(q.X, -q.Z); }
        D = y - G(0f);
        for (int it = 0; it < 5 && D > 0.3f; it++) { L = Mathf.Min(Mathf.Clamp(Mathf.Max(Mathf.Sqrt(6f * D * RoadBridgesVR), 1.5f * D / grade), 4f, 200f), Mathf.Max(4f, room)); D = y - G(L); }
        if (D <= 0.3f || room < 4f) { L = 0f; D = 0f; }
        if (sgn < 0) { p.PlA = L; p.PdA = D; } else { p.PlB = L; p.PdB = D; }
        return L;
    }

    // a new deck that would overlap a bridge already built
    string RoadBridgesOverlap(BrPlan p)
    {
        if (!RoadBridgesOn) return null;
        var a = XZ(p.A) - p.Dir * (BrExt + 1f); var b = XZ(p.B) + p.Dir * (BrExt + 1f); float hw = p.DeckW * 0.5f + 1f;
        foreach (var d in _roadBridgesDecks)
        {
            // sample both rectangles' outlines and centre lines against each other
            for (float t = 0f; t <= 1.0001f; t += 0.02f)
                foreach (float s in new[] { -1f, 0f, 1f })
                {
                    var q = a.Lerp(b, t) + p.Right * (s * hw);
                    if (RoadBridgesInRect(q, d.a, d.b, d.hw)) return $"it would overlap the bridge on {d.name}";
                    var dd = (d.b - d.a).Normalized(); var r = d.a.Lerp(d.b, t) + new Vector2(dd.Y, -dd.X) * (s * d.hw);
                    if (RoadBridgesInRect(r, a, b, hw)) return $"it would overlap the bridge on {d.name}";
                }
        }
        return null;
    }

    // after a bridge's ground is built (before its way is split / re-laid): its deck and ramp cores are protected from later bridges
    void RoadBridgesRecord(BrPlan p)
    {
        if (!RoadBridgesOn) return;
        var A2 = XZ(p.A) - p.Dir * BrExt; var B2 = XZ(p.B) + p.Dir * BrExt; float hw = p.DeckW * 0.5f;
        _roadBridgesDecks.Add((A2, B2, hw, p.X.Way.name, p.YA, p.YB, p.X.Rail));
        var deck = new List<Vector3> { new(A2.X, p.YA, A2.Y), new(B2.X, p.YB, B2.Y) };
        _roadBridgesBuilt.Add((deck, BrCum(deck), p.X.Way.name, hw));
        var wp = BrPts(p.X.Way); var wc = BrCum(wp); float wayHw = Mathf.Max(1.5f, p.X.Way.width * 0.5f) + 1.5f;
        foreach (var (s0, sg, len) in new[] { (p.SA, -1, p.RampA), (p.SB, 1, p.RampB) })
        {
            if (len < 2f) continue;
            var pts = new List<Vector3>();
            for (float e = 0f; e <= len + 0.01f; e += 2f) pts.Add(BrAt(wp, wc, Mathf.Clamp(s0 + sg * e, 0f, wc[^1])));
            if (pts.Count >= 2) _roadBridgesBuilt.Add((pts, BrCum(pts), p.X.Way.name, wayHw));
        }
    }

    // protection of built bridges (BridgeGroundHard / BridgeGroundFree hooks): no change within 2 m of a built deck / ramp core strip, 1 : 1.5 taper beyond
    float RoadBridgesBuiltHard(Vector2 u, float w, ref string why)
    {
        foreach (var (p, c, name, hw) in _roadBridgesBuilt)
        {
            float d = BrDist(p, c, u) - hw;
            if (d >= 2f + BridgeGroundRailFade) continue;
            float v = BridgeGroundS(d, 2f, BridgeGroundRailFade);
            if (v < w) { w = v; why = "the bridge on " + name; }
        }
        return w;
    }
    float RoadBridgesBuiltFree(Vector2 u, float best, ref string why)
    {
        foreach (var (p, c, name, hw) in _roadBridgesBuilt) { float d = BrDist(p, c, u) - hw - 2f; if (d < best) { best = d; why = "the bridge on " + name; } }
        return best;
    }

    // road bridges: ground next to the exact road strip (ramp / deck end) that the caps and the blur left more than ~1 : 1.45 under
    // it is filled up to that slope (a cone round the strip), never into the wet channel, never past a protected area's 1 : 1.5 taper
    void RoadBridgesFillUp(BrPlan p, Dictionary<int, float> news, HashSet<int> core, int r0, int c0, int w, int h, List<Vector3> rp, float[] rc)
    {
        if (!RoadBridgesOn || (p.X.Rail && !RoadBigMapsOn) || p.NoRamps || core.Count == 0) return;   // road54: rail decks too (a rail bridge end beside a road bridge end left a wall)
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1), step = mps / 1.45f, d2 = step * 1.41421f;
        var req = new float[w * h]; var cur = new float[w * h]; var fixd = new bool[w * h];
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
            {
                int k = r * w + c, i = (r0 + r) * res + c0 + c;
                cur[k] = news.TryGetValue(i, out var v) ? v : YOff + _heightRaw[i] / 32766f * MaxH;
                req[k] = float.MinValue;
                if (core.Contains(i)) { req[k] = cur[k]; fixd[k] = true; }
            }
        // required height: the strip's height falling at 1 : 1.45 (chamfer, two passes, repeated for diagonal paths)
        for (int it = 0; it < 2; it++)
        {
            for (int r = 0; r < h; r++)
                for (int c = 0; c < w; c++)
                {
                    int k = r * w + c; if (fixd[k]) continue; float v = req[k];
                    if (c > 0) v = Mathf.Max(v, req[k - 1] - step);
                    if (r > 0) { v = Mathf.Max(v, req[k - w] - step); if (c > 0) v = Mathf.Max(v, req[k - w - 1] - d2); if (c < w - 1) v = Mathf.Max(v, req[k - w + 1] - d2); }
                    req[k] = v;
                }
            for (int r = h - 1; r >= 0; r--)
                for (int c = w - 1; c >= 0; c--)
                {
                    int k = r * w + c; if (fixd[k]) continue; float v = req[k];
                    if (c < w - 1) v = Mathf.Max(v, req[k + 1] - step);
                    if (r < h - 1) { v = Mathf.Max(v, req[k + w] - step); if (c < w - 1) v = Mathf.Max(v, req[k + w + 1] - d2); if (c > 0) v = Mathf.Max(v, req[k + w - 1] - d2); }
                    req[k] = v;
                }
        }
        int n = 0; float most = 0f;
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
            {
                int k = r * w + c, i = (r0 + r) * res + c0 + c; if (fixd[k] || req[k] <= cur[k] + 0.01f) continue;
                var u = new Vector2(-half + (c0 + c) * mps, -(-half + (r0 + r) * mps));
                float rso = Mathf.Abs(BrRiverOffset(rp, rc, u, out _));
                if (rso < p.Rw + 1f) continue;   // the wet channel stays cut
                float h0 = YOff + _heightRaw[i] / 32766f * MaxH, lim = Mathf.Max(0f, BridgeGroundFree(u, out _)) / 1.5f;
                float nv = Mathf.Min(req[k], h0 + lim);
                if (RoadBigMapsOn) nv = Mathf.Min(nv, Mathf.Max(cur[k], Mathf.Min(p.WaterY + 0.2f, h0) + (rso - p.Rw - 1f) / 1.45f));   // road54: no higher than a 1 : 1.45 slope up from the water's edge (a wall beside the wet channel)
                if (nv <= cur[k] + 0.01f) continue;
                most = Mathf.Max(most, nv - cur[k]); news[i] = nv; n++;
            }
        if (n > 0) GD.Print($"[bridges] road47: {p.X.Way.name}: {n} height points filled up to the road strip (up to {most:0.0} m)");
    }

    // the stretch of road between the deck ends (dropped when the road is split): its points, and how far out from the deck line it reaches
    List<Vector3> _roadBridgesAb; float[] _roadBridgesAbC;
    float RoadBridgesAbandSet(BrPlan p, float wayHw)
    {
        _roadBridgesAb = null; if (!RoadBridgesOn || p.X.Rail) return 0f;
        var wp = BrPts(p.X.Way); var wc = BrCum(wp); var pts = new List<Vector3>(); float far = 0f;
        for (float s = p.SA; s <= p.SB + 0.01f; s += 2f) { var q = BrAt(wp, wc, s); pts.Add(q); far = Mathf.Max(far, Mathf.Abs((XZ(q) - XZ(p.A)).Dot(p.Right))); }
        if (pts.Count < 2) return 0f;
        _roadBridgesAb = pts; _roadBridgesAbC = BrCum(pts);
        return far + wayHw + 4f;
    }
    // how far the road strays off the deck line between the deck ends (BridgeGroundLateral widens the rebuilt strip by it)
    float RoadBridgesBendOff(BrPlan p)
    {
        if (!RoadBridgesOn || p.X.Rail) return 0f;
        var wp = BrPts(p.X.Way); var wc = BrCum(wp); float far = 0f;
        for (float s = p.SA; s <= p.SB + 0.01f; s += 2f) far = Mathf.Max(far, Mathf.Abs((XZ(BrAt(wp, wc, s)) - XZ(p.A)).Dot(p.Right)));
        return far;
    }
    float RoadBridgesAbandDist(Vector2 u) => _roadBridgesAb == null ? 1e9f : BrDist(_roadBridgesAb, _roadBridgesAbC, u);

    // under a road deck: how much the gravel / Road topology may change (only monuments keep theirs; old: every protected area)
    float RoadBridgesDeckHard(Vector2 u)
    {
        if (!RoadBridgesOn) return BridgeGroundHard(u);
        float md = BridgeGroundMonDistAt(u, out _);
        return BridgeGroundS(md, BridgeGroundMonHard, BridgeGroundMonFade);
    }

    public bool RoadBridgesOn = true;

    string RoadBridgesReport()
    {
        var sb = new List<string>();
        int roads = BrLast.Count(b => !b.Rail), rails = BrLast.Count(b => b.Rail);
        var skR = BrSkipped.Where(s => s.StartsWith("Road")).ToList(); var skL = BrSkipped.Where(s => s.StartsWith("Rail")).ToList();
        string Hist(List<string> l) => string.Join(", ", l.GroupBy(RoadBridgesReason).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()}× {g.Key}"));
        sb.Add($"built road {roads} rail {rails}; skipped road {skR.Count} [{Hist(skR)}] rail {skL.Count} [{Hist(skL)}]");
        sb.Add("skips: " + string.Join("; ", BrSkipped));
        var ends = RailRampsEnds(35f);
        // road bridge end faces (RailRampsEnds only fails rails): pull the road numbers out
        float roadWorst = 0f;
        foreach (var part in ends.Split(" | ").Where(x => x.StartsWith("#") && x.Contains(" road ")))
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(part, @"\b[AB] (\d+)°")) roadWorst = Mathf.Max(roadWorst, float.Parse(m.Groups[1].Value));
            sb.Add(part);
        }
        sb.Add($"ROAD END WORST {roadWorst:0}°");
        // profile round each steep road end point (before > after, 1 texel steps)
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(string.Join(" | ", ends.Split(" | ").Where(x => x.StartsWith("#") && x.Contains(" road "))), @"\b[AB] (\d+)° \(was[^)]*\) at \((-?\d+), (-?\d+)\)"))
        {
            if (float.Parse(m.Groups[1].Value) <= 38f || _b46s == null) continue;
            float x = float.Parse(m.Groups[2].Value), z = float.Parse(m.Groups[3].Value), mps = _heightSize / (_heightRes - 1f);
            var g = new System.Text.StringBuilder($"PROF ({x},{z}) step {mps:0.00}: ");
            for (int j = 3; j >= -3; j--) { for (int i = -3; i <= 3; i++) { float ux = x + i * mps, uz = z + j * mps; g.Append($"{BridgeGroundHeightIn(_b46s.H, ux, -uz):0.0}>{HeightAt(ux, -uz):0.0} "); } g.Append("/ "); }
            sb.Add(g.ToString());
        }
        foreach (var part in ends.Split(" | ").Where(x => x.StartsWith("#") && x.Contains(" rail "))) sb.Add(part);
        sb.Add("CHECK " + BridgeGroundCheck());
        sb.Add("NODES " + RailRampsNodes());
        sb.Add("TOPO " + RoadBridgesTopo());
        return string.Join(" | ", sb);
    }

    // Road topology cells left under each road deck (the DebugBridgeGround sample area) and why the clearing kept them
    string RoadBridgesTopo()
    {
        if (_topo == null) return "no topology";
        var res = new List<string>(); int n = _topoRes; float half = _heightSize * 0.5f, tm = _heightSize / (float)n;
        foreach (var b in BrLast.Where(b => !b.Rail))
        {
            var dir = (b.B - b.A).Normalized(); var right = new Vector2(dir.Y, -dir.X); float len = b.A.DistanceTo(b.B), hw = b.DeckW * 0.5f;
            var cells = new HashSet<int>();
            for (float t = 1; t <= len - 1; t += tm * 0.5f) for (float a = -hw; a <= hw; a += tm * 0.5f)
                {
                    var u = b.A + dir * t + right * a; int k = Mathf.Clamp((int)((-u.Y + half) / tm), 0, n - 1) * n + Mathf.Clamp((int)((u.X + half) / tm), 0, n - 1);
                    if ((_topo[k] & 2048) != 0) cells.Add(k);
                }
            if (cells.Count == 0) continue;
            var ds = cells.Take(6).Select(k =>
            {
                var u = new Vector2(-half + (k % n + 0.5f) * tm, -(-half + (k / n + 0.5f) * tm)); var d = u - b.A;
                float hard = BridgeGroundHard(u, out var why);
                bool other = _world.paths.Any(q => (q.name ?? "").StartsWith("Road") && q.name != b.Way && !q.name.StartsWith(b.Way + " ") && q.nodes != null && q.nodes.Length > 1 && BrDist(BrPts(q), BrCum(BrPts(q)), u) < q.width * 0.5f + 3f);
                var nr = _world.paths.Where(q => (q.name ?? "").StartsWith("Rail") && q.nodes != null && q.nodes.Length > 1).Select(q => (q.name, d: BrDist(BrPts(q), BrCum(BrPts(q)), u))).OrderBy(t => t.d).FirstOrDefault();
                return $"({u.X:0},{u.Y:0}) al {d.Dot(dir):0.0}/{len:0} ac {d.Dot(right):0.0} hard {hard:0.00} {why} {(other ? "other road" : "")} rail {nr.name} {nr.d:0}m mon {BridgeGroundMonDistAt(u, out var mn):0} {mn}";
            });
            res.Add($"{b.Way} ({b.P.X:0},{b.P.Y:0}) {cells.Count} cells: {string.Join("; ", ds)}");
        }
        return res.Count == 0 ? "none" : string.Join(" ; ", res);
    }

    static string RoadBridgesReason(string s)
    {
        int k = s.IndexOf("): "); string r = k >= 0 ? s[(k + 3)..] : s;
        r = System.Text.RegularExpressions.Regex.Replace(r, @"\(at [^)]*\)", "");
        r = System.Text.RegularExpressions.Regex.Replace(r, @"-?\d+(\.\d+)?", "#");
        return r.Trim();
    }
}
