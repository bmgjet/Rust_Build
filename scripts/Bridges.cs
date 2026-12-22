using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GQuat = Godot.Quaternion;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// gen28: Bridges, a generator step (New Procedural Map, Rerun Generation Steps on an open map). Finds where a River path
// crosses a Road or Rail path and replaces the dammed / dipping crossing with a bridge:
//   • span: along the road / rail from bank to bank (river half width + 6 m each side), straight between the two ends;
//   • deck height: water (river path height + 0.1, or the water layer) + clearance + deck depth, at least the ground at
//     the ends; the deck slopes linearly between its ends;
//   • the game has no procedural road or rail bridge set; the parts come from its monuments: deck = the launch site's
//     girder deck (range_bridge_d, 6.9 × 15.5 m) side by side and stretched to the road width, piers = the ferry
//     terminal's road bridge supports (scaled to the deck width and down to the river bed, none in the middle of the
//     channel), railings = road_safety_barrier_600. Style "Viaduct" uses the launch site's 33 m range_bridge_a / _b spans
//     with their own pillars;
//   • terrain: the river channel under the deck is cut back to the river's own cross-section (measured upstream and
//     downstream), ramps (embankments) lift the road / rail to the deck ends (roads ≤ 7 %, rails ≤ 3.5 %), River topology,
//     river-bed splat and the water layer restored under the deck, no alpha holes;
//   • roads are split at the deck ends (their meshes follow the terrain, so the road would dip into the river); rails keep
//     one path (trains run along it) and their nodes are re-heighted along the ramps and the deck (rail meshes follow
//     their nodes). Prefabs poking up through the deck are removed. One undo step.
public partial class Main
{
    const string BrDeckGirder = "assets/content/structures/launch_site/range_bridge_d.prefab";
    static readonly string[] BrDeckViaduct = { "assets/content/structures/launch_site/range_bridge_a.prefab", "assets/content/structures/launch_site/range_bridge_b.prefab" };
    const string BrPier = "assets/content/structures/ferry_road_bridge/ferry_road_bridge_supports.prefab";
    const string BrRail = "assets/content/props/road_safety_barrier/road_safety_barrier_600.prefab";
    public static readonly string[] BrStyles = { "Girder deck on piers", "Viaduct (launch site spans)" };
    const float BrBank = 6f, BrExt = 3f;

    sealed class BrSettings { public float Clear = 8f; public int Style; public bool Roads = true, Rails = true; }
    BrSettings BrCfg() => new BrSettings
    {
        Clear = Mathf.Clamp(GenF("x26.bridges.clear", 8f), 2f, 40f), Style = System.Math.Clamp(GeneratorStepsInt("x26.bridges.style", 0), 0, BrStyles.Length - 1),
        Roads = GenS("x26.bridges.roads") != "false", Rails = GenS("x26.bridges.rails") != "false",
    };

    sealed class BrCross { public PD Way, River; public bool Rail; public float SWay, SRiv; public Vector2 P; }
    public sealed class BrBuilt
    {
        public string Way, River; public bool Rail; public Vector2 P, A, B; public float WaterY, YA, YB, DeckW, Under, Clear, RiverHw, LrA, LrB, Bank;
        public List<Vector2> Piers = new(); public int Pieces, Settled; public float CentreGround;
        public readonly List<List<(Vector2 p, float g0)>> Ramps = new();   // per ramp: the path points and the ground there before the ramp
    }
    public readonly List<BrBuilt> BrLast = new();
    public readonly List<string> BrSkipped = new();

    // ---------------------------------------------------------------- polylines (Unity x / z, y)
    static List<Vector3> BrPts(PD p) => p.nodes.Select(n => new Vector3(n.x, n.y, n.z)).ToList();
    static float[] BrCum(List<Vector3> pts)
    {
        var c = new float[pts.Count];
        for (int i = 1; i < pts.Count; i++) c[i] = c[i - 1] + new Vector2(pts[i].X - pts[i - 1].X, pts[i].Z - pts[i - 1].Z).Length();
        return c;
    }
    static Vector3 BrAt(List<Vector3> pts, float[] cum, float s)
    {
        if (s <= 0) return pts[0];
        if (s >= cum[^1]) return pts[^1];
        int i = System.Array.BinarySearch(cum, s); if (i < 0) i = ~i - 1;
        i = System.Math.Clamp(i, 0, pts.Count - 2);
        float t = (s - cum[i]) / Mathf.Max(1e-4f, cum[i + 1] - cum[i]);
        return pts[i].Lerp(pts[i + 1], t);
    }
    static Vector2 BrTan(List<Vector3> pts, float[] cum, float s)
    {
        var a = BrAt(pts, cum, s - 2f); var b = BrAt(pts, cum, s + 2f);
        var d = new Vector2(b.X - a.X, b.Z - a.Z);
        return d.LengthSquared() < 1e-6f ? Vector2.Right : d.Normalized();
    }
    static Vector2 XZ(Vector3 v) => new(v.X, v.Z);

    // signed distance to a river polyline (left of travel = +) and its arclength there
    static float BrRiverOffset(List<Vector3> pts, float[] cum, Vector2 p, out float s)
    {
        float best = float.MaxValue, sign = 1; s = 0;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            var a = XZ(pts[i]); var b = XZ(pts[i + 1]); var ab = b - a; float l2 = ab.LengthSquared();
            float t = l2 < 1e-6f ? 0 : Mathf.Clamp((p - a).Dot(ab) / l2, 0, 1);
            float d = (a + ab * t - p).Length();
            if (d < best) { best = d; s = cum[i] + t * Mathf.Sqrt(l2); sign = ab.X * (p.Y - a.Y) - ab.Y * (p.X - a.X) >= 0 ? 1 : -1; }
        }
        return best * sign;
    }

    public static bool BridgesOn = true;   // bridge56: steep rivers, rail deck ends at a valley rim, no notch beside the deck ends
    // the rail's steepest grade for the bridges: the limit when it is on (Rails tab), else off (rails follow the land) → whenOff
    float BridgeRailGrade(float whenOff) => GenBool("rail.grade.on") ? Mathf.Clamp(GenF("rail.maxgrade", 8f) / 100f, 0.035f, 0.6f) : whenOff;
    // bridge56: the river's own level (path height) at its nearest point to u; so = signed offset from it
    static float BrRiverY(List<Vector3> pts, float[] cum, Vector2 u, out float so) { so = BrRiverOffset(pts, cum, u, out float s); return BrAt(pts, cum, s).Y; }
    // the water's level at u: the river's level there, raised by what the water layer added at the crossing (p.WaterY ≥ river + 0.1)
    static float BrWaterLocal(BrPlan p, List<Vector3> rp, float[] rc, Vector2 u, out float so)
        => BrRiverY(rp, rc, u, out so) + 0.1f + Mathf.Max(0f, p.WaterY - 0.1f - BrAt(rp, rc, p.X.SRiv).Y);

    // ---------------------------------------------------------------- crossings
    List<BrCross> BrCrossings(bool roads, bool rails)
    {
        var res = new List<BrCross>();
        if (_world?.paths == null) return res;
        var rivers = _world.paths.Where(p => p?.nodes != null && p.nodes.Length >= 2 && (p.name ?? "").StartsWith("River", System.StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var w in _world.paths.ToList())
        {
            string nm = w?.name ?? "";
            bool rail = nm.StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase), road = nm.StartsWith("Road", System.StringComparison.OrdinalIgnoreCase);
            if (w?.nodes == null || w.nodes.Length < 2 || !((road && roads) || (rail && rails))) continue;
            var wp = BrPts(w); var wc = BrCum(wp);
            var mine = new List<BrCross>();
            foreach (var r in rivers)
            {
                var rp = BrPts(r); var rc = BrCum(rp);
                for (int i = 0; i + 1 < wp.Count; i++)
                {
                    var a = XZ(wp[i]); var b = XZ(wp[i + 1]);
                    for (int j = 0; j + 1 < rp.Count; j++)
                    {
                        var c = XZ(rp[j]); var d = XZ(rp[j + 1]);
                        if (Mathf.Max(a.X, b.X) < Mathf.Min(c.X, d.X) || Mathf.Max(c.X, d.X) < Mathf.Min(a.X, b.X) || Mathf.Max(a.Y, b.Y) < Mathf.Min(c.Y, d.Y) || Mathf.Max(c.Y, d.Y) < Mathf.Min(a.Y, b.Y)) continue;
                        if (!RoadClearSegCross(a, b, c, d)) continue;
                        var e = b - a; var f = d - c; float den = e.X * f.Y - e.Y * f.X;
                        if (Mathf.Abs(den) < 1e-6f) continue;
                        float t = ((c.X - a.X) * f.Y - (c.Y - a.Y) * f.X) / den, u = ((c.X - a.X) * e.Y - (c.Y - a.Y) * e.X) / den;
                        mine.Add(new BrCross { Way = w, River = r, Rail = rail, SWay = wc[i] + t * e.Length(), SRiv = rc[j] + u * f.Length(), P = a + e * t });
                    }
                }
            }
            float last = -1e9f;
            foreach (var c in mine.OrderBy(c => c.SWay)) { if (c.SWay - last < 40f) continue; res.Add(c); last = c.SWay; }
        }
        return res;
    }


    // ---------------------------------------------------------------- one bridge
    sealed class BrPlan
    {
        public BrCross X; public Vector3 A, B; public Vector2 Dir, Right; public float Len, YA, YB, DeckW, Depth, WaterY, Rw, LrA, LrB, SA, SB, Bank, GrA, GrB; public bool NoRamps;   // gen39: channel only (removed siding)
        public List<DgItem> Items = new(); public BrBuilt Info;
        public float Steep = 1f, RampA, RampB; public bool Dry; public string Fail;   // bridge46: ramp grade factor, ramp lengths, dry run (nothing applied)
        public float ApA, ApB, PlA, PlB, PdA, PdB;   // rail46: approach spans beyond each rail deck end (m along the rail), rail ramp profile length / drop per end
    }

    (Vector3 lo, Vector3 hi) BrBoxU(string path)
    {
        var b = GeneratorRampsRocksPrefabBox(path);
        if (b == null) return (Vector3.Zero, Vector3.Zero);
        var g = b.Value;   // Godot → Unity: z negated
        return (new Vector3(g.Position.X, g.Position.Y, -g.End.Z), new Vector3(g.End.X, g.End.Y, -g.Position.Z));
    }

    float BrWaterAt(Vector2 u, float riverY)
    {
        float w = riverY + 0.1f;
        float s = WaterSurfaceAt(u.X, -u.Y, out bool wet);
        return wet ? Mathf.Max(w, s) : w;
    }

    string BrMakePlan(BrCross x, BrSettings st, out BrPlan plan, bool shortDeck = false)
    {
        plan = null;
        var wp = BrPts(x.Way); var wc = BrCum(wp); var rp = BrPts(x.River); var rc = BrCum(rp);
        float rw = Mathf.Max(2f, x.River.width * 0.5f), half = _heightSize * 0.5f;
        float riverY = BrAt(rp, rc, x.SRiv).Y;
        var sec = BrSection(x, rp, rc, BrWaterAt(x.P, riverY)); rw = sec.wet; float bank = sec.bank;   // gen35: the river's real width
        // banks: walk out along the way until clear of the river
        float endOff = BridgeGroundOn && (!shortDeck || (RoadBridgesOn && !x.Rail)) ?   // road47: a road deck always reaches out for the 1 : 1.5 abutment (no short road deck: it left a wall under each end)
                     Mathf.Max(bank + BrBank, rw + 1f + (st.Clear + 3f) * 1.5f) : bank + BrBank;   // bridge46: decks reach far enough out for a 1 : 1.5 abutment slope down to the water
        float Out(int sgn)
        {
            for (float e = 1f; e <= 260f; e += 1f)
            {
                float s = x.SWay + sgn * e;
                if (s <= 0.5f || s >= wc[^1] - 0.5f) return -1f;
                if (Mathf.Abs(BrRiverOffset(rp, rc, XZ(BrAt(wp, wc, s)), out _)) >= endOff) return e;
            }
            return -2f;
        }
        float eA = Out(-1), eB = Out(1);
        if (eA == -2f || eB == -2f) return "the river is too wide here";
        if (eA < 0 || eB < 0) return $"the {(x.Rail ? "rail" : "road")} ends at the river";
        float sA = x.SWay - eA, sB = x.SWay + eB;
        var A = BrAt(wp, wc, sA); var B = BrAt(wp, wc, sB);
        var dir = (XZ(B) - XZ(A)); float len = dir.Length(); dir /= len;
        // gen39: the deck is straight from bank to bank and the way is laid along it (a road is split at its ends, a rail
        // takes the deck's line), so a bend is fine while the way stays near the chord and meets it at a gentle angle
        float bendMax = RoadBridgesBendMax(x, len);   // road47: roads stay within the deck's clearing
        for (float s = sA; s <= sB; s += 2f)
        {
            var q = XZ(BrAt(wp, wc, s)); var ab = q - XZ(A);
            if (Mathf.Abs(ab.X * dir.Y - ab.Y * dir.X) > bendMax && !shortDeck && BridgeGroundOn) return BrMakePlan(x, st, out plan, true);   // bridge46: the longer deck bends off the way: try the short one
            if (Mathf.Abs(ab.X * dir.Y - ab.Y * dir.X) > bendMax) return $"the {(x.Rail ? "rail" : "road")} bends too much over the river ({Mathf.Abs(ab.X * dir.Y - ab.Y * dir.X):0} m off the straight line)";
        }
        { float po = RoadBridgesPOff(x, XZ(A), dir); if (po > 0f && !shortDeck && BridgeGroundOn) return BrMakePlan(x, st, out plan, true); if (po > 0f) return $"the road crosses the river {po:0} m away from the straight bridge line"; }   // road47: the old road's dam must be under the deck
        float kinkMax = x.Rail ? 20f : 45f;
        foreach (var (se, sg) in new[] { (sA, -1), (sB, 1) })
        {
            var tg = BrTan(wp, wc, se + sg * 4f) * sg;   // way direction just outside the deck end, pointing away from the river
            float ang = Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(tg.Dot(dir * sg), -1f, 1f)));
            if (!shortDeck && BridgeGroundOn && (ang > kinkMax || (x.Rail && ang > 8f))) return BrMakePlan(x, st, out plan, true);   // bridge46: a long straight deck leaves a curving rail (trains hit its railings) / turns off too much: the short deck
            if (ang > kinkMax) return $"the {(x.Rail ? "rail" : "road")} turns {ang:0}° where it meets the bridge";
        }
        var rt = BrTan(rp, rc, x.SRiv);
        float sin = Mathf.Abs(dir.X * rt.Y - dir.Y * rt.X);
        if (sin < 0.3f) return "it crosses the river at a very shallow angle";
        float water = BrWaterAt(x.P, riverY);
        if (Mathf.Abs(A.X) > half - 30 || Mathf.Abs(A.Z) > half - 30 || Mathf.Abs(B.X) > half - 30 || Mathf.Abs(B.Z) > half - 30) return "too close to the map edge";
        // deck piece and height
        var (dlo, dhi) = BrBoxU(st.Style == 1 ? BrDeckViaduct[0] : BrDeckGirder);
        if (dhi == dlo) return "bridge pieces not found in the game files";
        float depth = st.Style == 1 ? 2.0f : dhi.Y - dlo.Y;
        float need = water + st.Clear + depth;
        float gA = HeightAt(A.X, -A.Z), gB = HeightAt(B.X, -B.Z);
        float yA = Mathf.Max(gA, need), yB = Mathf.Max(gB, need);
        if (x.Rail && BridgesOn)
        {   // bridge56: a rail deck end no lower than the ground it runs on to (a valley rim just past the end), less the rail's
            // steepest grade (bridge57: was 1 %, which lifted the deck end of a rail running down to the river at 10 % by 3 m: the
            // level deck's other ramp then reached a junction and the rail bridge was skipped)
            float rg = BridgeRailGrade(0.6f);
            float Rim(float s0, int sg) { float m = -1e4f; for (float e = 0f; e <= 40f; e += 2f) { float s = s0 + sg * e; if (s < 0.5f || s > wc[^1] - 0.5f) break; var q = BrAt(wp, wc, s); m = Mathf.Max(m, HeightAt(q.X, -q.Z) - rg * e); } return m; }
            yA = Mathf.Max(yA, Rim(sA, -1)); yB = Mathf.Max(yB, Rim(sB, 1));
        }
        // a level deck: the ramps take the difference (bridge57: a rail deck may slope as steeply as the rail may climb, rail.maxgrade:
        // a rail running down to the river at 7 % got a level deck whose far ramp reached a junction, and no bridge)
        float deckMax = x.Rail ? (BridgesOn ? Mathf.Min(BridgeRailGrade(0.08f), 0.08f) : 0.035f) : 0.07f;
        if (Mathf.Abs(yA - yB) / len > deckMax) { float m = Mathf.Max(yA, yB); yA = yB = m; }
        float grade = x.Rail ? 0.035f : 0.07f;
        float LrA = Mathf.Clamp((yA - gA) / grade, 0f, 200f), LrB = Mathf.Clamp((yB - gB) / grade, 0f, 200f);
        // a path ending near the river (a junction, a monument): a shorter, steeper ramp (≤ 12 % roads, 6 % rails)
        float maxG = x.Rail ? 0.06f : 0.12f;
        if (x.Rail && RailRampsOn) { LrA = RailRampsLen(yA - gA, 1f); LrB = RailRampsLen(yB - gB, 1f); maxG = RailRampsGMax() / 1.5f; }   // rail46: short eased rail ramps (the rail generator's slope limit, vertical curves)
        if (sA - LrA < 1f) { LrA = Mathf.Max(0f, sA - 1f); if ((yA - gA) > 0.3f && (LrA < 1f || (yA - gA) / LrA > maxG)) return "no room for a ramp before the path ends"; }
        if (sB + LrB > wc[^1] - 1f) { LrB = Mathf.Max(0f, wc[^1] - 1f - sB); if ((yB - gB) > 0.3f && (LrB < 1f || (yB - gB) / LrB > maxG)) return "no room for a ramp before the path ends"; }
        float wayW = Mathf.Max(3f, x.Way.width);
        float deckW = Mathf.Max(wayW + (x.Rail ? 2.5f : 4f), x.Rail ? 6.9f : 10f);   // bridge46: road decks 2 m wider
        plan = new BrPlan { X = x, A = new Vector3(A.X, yA, A.Z), B = new Vector3(B.X, yB, B.Z), Dir = dir, Right = new Vector2(dir.Y, -dir.X), Len = len, YA = yA, YB = yB, DeckW = deckW, Depth = depth, WaterY = water, Rw = rw, LrA = LrA, LrB = LrB, SA = sA, SB = sB, Bank = bank };
        return null;
    }

    // Unity yaw (deg-free) + pitch quaternion: local +Z → (dir, rising by slope)
    static GQuat BrRot(Vector2 dir, float slope)
    {
        float yaw = Mathf.Atan2(dir.X, dir.Y), pitch = -Mathf.Atan(slope);
        var qy = new GQuat(0, Mathf.Sin(yaw * 0.5f), 0, Mathf.Cos(yaw * 0.5f));
        var qp = new GQuat(Mathf.Sin(pitch * 0.5f), 0, 0, Mathf.Cos(pitch * 0.5f));
        return qy * qp;
    }

    void BrPieces(BrPlan p, BrSettings st)
    {
        var info = new BrBuilt { Way = p.X.Way.name, River = p.X.River.name, Rail = p.X.Rail, P = p.X.P, A = XZ(p.A), B = XZ(p.B), WaterY = p.WaterY, YA = p.YA, YB = p.YB, DeckW = p.DeckW, Clear = st.Clear, RiverHw = p.Rw, LrA = p.LrA, LrB = p.LrB, Bank = p.Bank };
        if (p.Info != null) info.Ramps.AddRange(p.Info.Ramps);
        p.Info = info;
        float slope = (p.YB - p.YA) / p.Len;
        var q = BrRot(p.Dir, slope);
        var d3 = new Vector3(p.Dir.X, slope, p.Dir.Y).Normalized();
        var right = q * new Vector3(1, 0, 0);
        var a0 = new Vector3(p.A.X - p.Dir.X * BrExt, p.YA - slope * BrExt, p.A.Z - p.Dir.Y * BrExt);
        float L3 = (p.Len + 2 * BrExt) * Mathf.Sqrt(1 + slope * slope);
        float Top(float t) => p.YA + slope * (t - BrExt);   // t: horizontal metres from a0
        var paths = st.Style == 1 ? BrDeckViaduct : new[] { BrDeckGirder };
        var (lo, hi) = BrBoxU(paths[0]);
        float pw = hi.X - lo.X, pl = hi.Z - lo.Z;
        int m = System.Math.Max(1, Mathf.RoundToInt(p.DeckW / pw));
        float sx = p.DeckW / (m * pw);
        int n = System.Math.Max(1, Mathf.CeilToInt(L3 / pl - 0.15f));
        float seg = L3 / n, sz = seg / pl;
        var cl = new Vector3((lo.X + hi.X) * 0.5f * sx, hi.Y, (lo.Z + hi.Z) * 0.5f * sz);
        for (int k = 0; k < n; k++)
            for (int j = 0; j < m; j++)
            {
                var T = a0 + d3 * ((k + 0.5f) * seg) + right * ((j - (m - 1) * 0.5f) * (p.DeckW / m));
                string path = paths[(k + j) % paths.Length];
                p.Items.Add(new DgItem { Path = path, Pos = T - q * cl, URot = q, Scale = new Vector3(sx, 1, sz) });
                info.Pieces++;
            }
        info.Under = Mathf.Min(p.YA, p.YB) - p.Depth;
        // piers (girder style): at the deck joints and the ends, none in the boat channel
        if (st.Style == 0 && ResolveDataGo(BrPier) != null)
        {
            var (slo, shi) = BrBoxU(BrPier);
            float sw = shi.X - slo.X, sh = Mathf.Max(1f, shi.Y - slo.Y);
            var rp = BrPts(p.X.River); var rc = BrCum(rp);
            float hstep = seg / Mathf.Sqrt(1 + slope * slope);
            var stations = new List<float> { 2 * BrExt + 1.5f, p.Len - 1.5f };   // at the abutment faces (the ramps run under the deck ends)
            for (int k = 1; k < n; k++) stations.Add(k * hstep);
            float lastT = -99f;
            // bridge56: roads / rails passing under the deck (a 12 m road under a long rail deck had a pier in its lane)
            var under = new List<(List<Vector2> pts, float hw)>();
            if (BridgesOn && _world?.paths != null)
            {
                var blo = new Vector2(Mathf.Min(p.A.X, p.B.X), Mathf.Min(p.A.Z, p.B.Z)) - new Vector2(40, 40); var bhi = new Vector2(Mathf.Max(p.A.X, p.B.X), Mathf.Max(p.A.Z, p.B.Z)) + new Vector2(40, 40);
                foreach (var w in _world.paths)
                {
                    string nm = w?.name ?? "";
                    if (w == p.X.Way || w?.nodes == null || w.nodes.Length < 2 || !(nm.StartsWith("Road", System.StringComparison.OrdinalIgnoreCase) || nm.StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase))) continue;
                    var pts = BrPts(w).Select(XZ).ToList();
                    if (!pts.Any(q => q.X >= blo.X && q.X <= bhi.X && q.Y >= blo.Y && q.Y <= bhi.Y)) continue;
                    under.Add((pts, Mathf.Max(1.5f, w.width * 0.5f) + 1.5f + (shi.Z - slo.Z) * 0.5f));
                }
            }
            bool InWay(Vector2 g)
            {
                for (float s = -p.DeckW * 0.5f; s <= p.DeckW * 0.5f + 0.01f; s += 1f)
                {
                    var q = g + p.Right * s;
                    foreach (var (pts, hw2) in under)
                        for (int i = 0; i + 1 < pts.Count; i++)
                        {
                            var a = pts[i]; var ab = pts[i + 1] - a; float l2 = ab.LengthSquared();
                            float tt = l2 < 1e-6f ? 0f : Mathf.Clamp((q - a).Dot(ab) / l2, 0f, 1f);
                            if ((a + ab * tt - q).LengthSquared() < hw2 * hw2) return true;
                        }
                }
                return false;
            }
            foreach (float t0 in stations.OrderBy(v => v))
            {
                float t = t0;
                if (under.Count > 0 && InWay(XZ(a0) + p.Dir * t))
                {   // slide along the deck (up to 7 m) clear of it, else no pier here
                    float best = float.NaN;
                    for (float d = 1f; d <= 7f && float.IsNaN(best); d += 1f)
                        foreach (float c in new[] { t0 - d, t0 + d })
                            if (c >= 2 * BrExt + 1.5f && c <= p.Len - 1.5f && !InWay(XZ(a0) + p.Dir * c)) { best = c; break; }
                    if (float.IsNaN(best)) continue;
                    t = best;
                }
                var g2 = XZ(a0) + p.Dir * t;
                float off = Mathf.Abs(BrRiverOffset(rp, rc, g2, out _));
                if (off < BrPierClear(p.Rw)) continue;   // gen35: out of the water (very wide rivers: out of the boat lane)
                if (t - lastT < 9f) continue;
                float top = Top(t) - p.Depth, ground = HeightAt(g2.X, -g2.Y);
                if (top - ground < 0.8f) continue;
                float bottom = ground - 1.5f, hgt = top - bottom;
                var qy = BrRot(p.Dir, 0);
                var sc = new Vector3(p.DeckW * 0.92f / sw, hgt / sh, 1f);
                var cs = new Vector3((slo.X + shi.X) * 0.5f * sc.X, shi.Y * sc.Y, (slo.Z + shi.Z) * 0.5f);
                p.Items.Add(new DgItem { Path = BrPier, Pos = new Vector3(g2.X, top, g2.Y) - qy * cs, URot = qy, Scale = sc });
                info.Piers.Add(g2); lastT = t;
            }
        }
        // railings along both edges
        if (ResolveDataGo(BrRail) != null)
        {
            var (rlo, rhi) = BrBoxU(BrRail);
            float rl = Mathf.Max(1f, rhi.Z - rlo.Z);
            int nr = System.Math.Max(1, Mathf.CeilToInt(L3 / rl - 0.15f));
            float rseg = L3 / nr, rsz = rseg / rl;
            var q180 = q * new GQuat(0, 1, 0, 0);
            for (int k = 0; k < nr; k++)
                for (int side = -1; side <= 1; side += 2)
                {
                    var off = right * (side * (p.DeckW * 0.5f - 0.3f));
                    if (side < 0) p.Items.Add(new DgItem { Path = BrRail, Pos = a0 + d3 * (k * rseg) + off - q * new Vector3(0, rlo.Y, rlo.Z * rsz), URot = q, Scale = new Vector3(1, 1, rsz) });
                    else p.Items.Add(new DgItem { Path = BrRail, Pos = a0 + d3 * ((k + 1) * rseg) + off - q180 * new Vector3(0, rlo.Y, rlo.Z * rsz), URot = q180, Scale = new Vector3(1, 1, rsz) });
                }
        }
    }

    // ---------------------------------------------------------------- terrain: channel back under the deck, ramps up to its ends
    void BrTerrain(BrPlan p, List<IUndoable> ops)
    {
        var x = p.X;
        var rp = BrPts(x.River); var rc = BrCum(rp);
        var wp = BrPts(x.Way); var wc = BrCum(wp);
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        float H(int i) => YOff + _heightRaw[i] / 32766f * MaxH;
        var news = new Dictionary<int, float>();
        float Cur(int i) => news.TryGetValue(i, out var v) ? v : H(i);
        // river cross-section upstream and downstream (signed offset → ground)
        var rt = BrTan(rp, rc, x.SRiv);
        float sin = Mathf.Max(0.3f, Mathf.Abs(p.Dir.X * rt.Y - p.Dir.Y * rt.X));
        float R = Mathf.Max(p.Rw + 14f, p.Bank + 8f), off = Mathf.Min(140f, (p.DeckW * 0.5f + 16f) / sin + (p.Rw + BrBank) * Mathf.Sqrt(1 - sin * sin) / sin + 8f);
        int nP = (int)(2 * R) + 1; var prof = new float[nP]; var profN = new int[nP];
        var splatSrc = new Vector2[nP];
        foreach (int sg in new[] { -1, 1 })
        {
            float s = x.SRiv + sg * off;
            if (s < 2f || s > rc[^1] - 2f) continue;
            var c = XZ(BrAt(rp, rc, s)); var t = BrTan(rp, rc, s); var nrm = new Vector2(-t.Y, t.X);
            for (int k = 0; k < nP; k++)
            {
                var q = c + nrm * (k - R);
                float ry = BrRiverY(rp, rc, q, out float so);
                int kk = Mathf.Clamp(Mathf.RoundToInt(so + R), 0, nP - 1);
                float rel = HeightAt(q.X, -q.Y) - ry;   // bridge56: relative to the river there (a steep river fell 8 m between the two sections)
                if (profN[kk] == 0 || rel > prof[kk]) { prof[kk] = rel; splatSrc[kk] = q; }   // bridge57: the higher section (the other one can be out at the river mouth, at sea level)
                profN[kk]++;
            }
        }
        for (int k = 0; k < nP; k++) if (profN[k] == 0) prof[k] = float.NaN;
        // fill gaps by neighbours
        for (int k = 0; k < nP; k++) if (float.IsNaN(prof[k])) { int a = k - 1; while (a >= 0 && float.IsNaN(prof[a])) a--; int b = k + 1; while (b < nP && float.IsNaN(prof[b])) b++; prof[k] = a >= 0 && b < nP ? Mathf.Lerp(prof[a], prof[b], (k - a) / (float)(b - a)) : a >= 0 ? prof[a] : b < nP ? prof[b] : -1.9f; }
        float Prof(float so) { float f = Mathf.Clamp(so + R, 0, nP - 1.001f); int k = (int)f; return Mathf.Lerp(prof[k], prof[k + 1], f - k); }   // ground - river level
        bool anyProf = profN.Any(v => v > 0);
        var lowered = new HashSet<int>(); var raised = new HashSet<int>();
        // 1. channel under the deck (lower only)
        float hw = p.DeckW * 0.5f, a0 = -BrExt - 2f, a1 = p.Len + BrExt + 2f;
        var A2 = XZ(p.A);
        void Rect(float pad, System.Action<int, int, Vector2> f)
        {
            var corners = new[] { A2 + p.Dir * a0 + p.Right * (hw + pad), A2 + p.Dir * a0 - p.Right * (hw + pad), A2 + p.Dir * a1 + p.Right * (hw + pad), A2 + p.Dir * a1 - p.Right * (hw + pad) };
            int c0 = System.Math.Max(0, (int)((corners.Min(v => v.X) + half) / mps)), c1 = System.Math.Min(res - 1, (int)((corners.Max(v => v.X) + half) / mps) + 1);
            int r0 = System.Math.Max(0, (int)((-corners.Max(v => v.Y) + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-corners.Min(v => v.Y) + half) / mps) + 1);
            for (int r = r0; r <= r1; r++) for (int c = c0; c <= c1; c++) f(r, c, new Vector2(-half + c * mps, -(-half + r * mps)));
        }
        if (anyProf)
            Rect(20f, (r, c, u) =>
            {
                var d = u - A2; float al = d.Dot(p.Dir), ac = Mathf.Abs(d.Dot(p.Right));
                if (al < a0 || al > a1 || ac > hw + 20f) return;
                float wl = BrWaterLocal(p, rp, rc, u, out float so), ry = wl - 0.1f;
                if (Mathf.Abs(so) > R) return;
                float t = Mathf.Clamp((hw + 20f - ac) / 8f, 0, 1), w = t * t * (3 - 2 * t);   // gen35: past the old road's fill
                // bridge56: the section follows the river's own level here, not the crossing's one water height
                int i = r * res + c; float cur = Cur(i), target = Mathf.Min(ry + Prof(so), Mathf.Abs(so) < p.Rw ? wl - 0.5f : 9999f);
                float nv = Mathf.Lerp(cur, Mathf.Min(cur, target), w);
                if (nv < cur - 0.01f) { news[i] = nv; if (cur - nv > 0.3f) lowered.Add(i); }
            });
        if (!p.NoRamps) BridgeGroundLateral(p, news, Cur, lowered, rp, rc);   // bridge46: the road's fill under the deck back to the ground beside it
        var core = new HashSet<int>();   // bridge46: the road on the ramps and the deck ends (kept exact by the blend)
        // 2. ramps: raise the ground along the way from each deck end outwards
        // the ramp falls from the deck end at a steady grade until it meets the ground (raise only), so it is never
        // steeper than the grade where it is built up; the ground's own slope takes over beyond
        void Ramp(float s0, int sgn, float y, float Lr, float flatBack)
        {
            var samples = new List<(Vector2 p, float e, float g)>();
            float g0 = HeightAt(XZ(BrAt(wp, wc, s0)).X, -XZ(BrAt(wp, wc, s0)).Y);
            float grade = Mathf.Max(x.Rail ? 0.035f : 0.07f, Lr > 0.5f ? (y - g0) / Lr : 0f);
            if (p.Steep > 1f) grade = Mathf.Min(x.Rail ? 0.06f : RoadBridgesRoadGMax(), grade * p.Steep);   // bridge46: steeper to stay clear of a monument (road47: up to the road generator's slope limit)
            if (sgn < 0) p.GrA = grade; else p.GrB = grade;
            bool hasRamps = x.Rail ? RailRampsOn && !p.NoRamps && RailRampsProf(p, s0, sgn, y, wp, wc) > 0f : RoadBridgesProf(p, s0, sgn, y, grade, wp, wc) > 0f;   // rail46: the ramp follows the rail's eased profile (road47: steep road ramps too)
            for (float e = 0; e <= (hasRamps ? (sgn < 0 ? p.PlA : p.PlB) + 4f : Lr * 1.5f + 4f); e += 2f)
            {
                float s = s0 + sgn * e; if (s < 0 || s > wc[^1]) break;
                var q = XZ(BrAt(wp, wc, s));
                float g = HeightAt(q.X, -q.Y);
                samples.Add((q, e, g));
            }
            if (samples.Count < 2) return;
            // bridge46: still above the ground where the samples end (falling ground): taper the end down at the steepest grade (was a wall)
            float eEnd = samples[^1].e, taper = BridgeGroundOn && !hasRamps ? Mathf.Max(0f, (y - 0.08f - grade * eEnd - samples[^1].g) / (x.Rail ? 0.06f : 0.12f)) : 0f;
            p.Info?.Ramps.Add(samples.Select(t => (t.p, t.g)).ToList());
            float wayHw = Mathf.Max(1.5f, x.Way.width * 0.5f) + 1.5f;
            float rampSkip = x.Rail && !p.NoRamps ? RailRampsSkip(p, s0, sgn, y, grade, wp, wc, rp, rc, wayHw) : 0f;   // rail46: approach spans over a 1 : 1.5 cone, the exact fill starts beyond them
            float Hr(float e, float g)
            {   // bridge57: a road ramp stays at deck height out to the deck's outer end, then falls (it fell from the bank end, inside
                // the deck: a 0.3–0.4 m step up onto the deck end)
                float ee = !x.Rail && BridgesOn ? Mathf.Max(0f, e - BrExt) : e;
                return hasRamps ? RailRampsY(p, sgn, y, ee) - 0.08f : y - 0.08f - grade * ee;
            }
            float maxRise = samples.Max(s => Hr(s.e, s.g) - s.g);
            { float re = 0f; foreach (var sm in samples) if (Hr(sm.e, sm.g) - sm.g > 0.3f) re = sm.e; if (sgn < 0) p.RampA = re; else p.RampB = re; }
            float rise0 = Mathf.Max(0f, Hr(0, samples[0].g) - samples[0].g), abut = BridgeGroundOn ? Mathf.Max(2f, rise0 * 1.5f) * (RailRampsOn ? 1.5f : 1f) : 0f;   // bridge46: the abutment slopes down under the deck (rail46: its smooth taper no steeper than 1 : 1.5, was 1 : 1)
            float sideK = BridgeGroundOn ? 2.4f : 1.8f;
            float reach = wayHw + Mathf.Max(2f, maxRise * sideK) + 2f + abut;
            float bx0 = samples.Min(s => s.p.X) - reach, bx1 = samples.Max(s => s.p.X) + reach, bz0 = samples.Min(s => s.p.Y) - reach, bz1 = samples.Max(s => s.p.Y) + reach;
            int c0 = System.Math.Max(0, (int)((bx0 + half) / mps)), c1 = System.Math.Min(res - 1, (int)((bx1 + half) / mps) + 1);
            int r0 = System.Math.Max(0, (int)((-bz1 + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-bz0 + half) / mps) + 1);
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    var u = new Vector2(-half + c * mps, -(-half + r * mps));
                    float best = float.MaxValue, be = 0, bg = 0, wa = 1f; bool beyond = false;
                    for (int k = 0; k + 1 < samples.Count; k++)
                    {
                        var a = samples[k].p; var b = samples[k + 1].p; var ab = b - a; float l2 = ab.LengthSquared();
                        float t = l2 < 1e-6f ? 0 : (u - a).Dot(ab) / l2;
                        if (k == 0 && t < 0)
                        {   // the deck side: under the deck's overlap the ground stays at the deck end, further in is the channel
                            float len0 = Mathf.Sqrt(l2), back = -t * len0, lat = Mathf.Abs(ab.X * (u.Y - a.Y) - ab.Y * (u.X - a.X)) / Mathf.Max(1e-3f, len0), dd = (u - a).Length();
                            if (back <= flatBack) { if (lat < best) { best = lat; be = 0; bg = samples[0].g; beyond = false; wa = 1f; } }
                            else if (back <= flatBack + abut) { if (lat < best) { best = lat; be = 0; bg = samples[0].g; beyond = false; float ta = 1f - (back - flatBack) / abut; wa = ta * ta * (3 - 2 * ta); } }
                            else if (dd < best) { best = dd; beyond = true; }
                            continue;
                        }
                        t = Mathf.Clamp(t, 0, 1);
                        float d = (a + ab * t - u).Length();
                        if (d < best) { best = d; be = Mathf.Lerp(samples[k].e, samples[k + 1].e, t); bg = Mathf.Lerp(samples[k].g, samples[k + 1].g, t); beyond = false; wa = 1f; }
                    }
                    if (beyond) continue;   // the deck side: the channel / abutment
                    float hr = Hr(be, bg), rise = hr - bg;
                    if (rise <= 0.02f) continue;
                    float fall = Mathf.Max(BridgeGroundOn ? 3f : 2f, rise * sideK), w;
                    if (taper > 0f && be > eEnd - taper) { float tt = Mathf.Clamp((eEnd - be) / taper, 0, 1); hr = Mathf.Lerp(bg, hr, tt); rise = hr - bg; if (rise <= 0.02f) continue; fall = Mathf.Max(3f, rise * sideK); }
                    if (best <= wayHw) w = 1f; else { float tt = Mathf.Clamp(1f - (best - wayHw) / fall, 0, 1); w = tt * tt * (3 - 2 * tt); if (BridgeGroundOn) w *= BridgeGroundSoft(u); }
                    w *= wa;
                    bool inCore = best <= wayHw && wa >= 0.999f && be >= rampSkip;
                    if (be < rampSkip) { float u46 = Mathf.Clamp((rampSkip - be) / 6f, 0f, 1f); hr = Mathf.Min(hr, Hr(be, bg) - p.Depth * u46 * u46 * (3 - 2 * u46)); }   // rail46: under the approach girders (they sink into the fill over their last 6 m)
                    float rso = Mathf.Abs(BrRiverOffset(rp, rc, u, out _));
                    if (w > 0 && !BridgeGroundOn) w *= BrRampMask(rso, p.Rw, p.Bank);   // gen35: no fill in the channel
                    if (w <= 0 || (BridgeGroundOn && rso < p.Rw + 1f)) continue;
                    int i = r * res + c; float cur = Cur(i), nv = Mathf.Lerp(cur, Mathf.Max(cur, hr), w);
                    if (BridgeGroundOn && !inCore) nv = Mathf.Min(nv, Mathf.Max(cur, Mathf.Min(p.WaterY + 0.2f, cur) + (rso - p.Rw - 1f) / 1.5f));   // bridge46: the fill slopes down to the water at 1 : 1.5 at most
                    if (inCore) core.Add(i);
                    if (nv > cur + 0.01f) { news[i] = nv; if (nv > p.WaterY + 0.3f) raised.Add(i); }
                }
        }
        if (!p.NoRamps && x.Rail) BridgeRailRamps(p, (s0, sg, y, lr, fb) => Ramp(s0, sg, y, lr, fb));   // gen45 (BridgeRailRamps.cs): rail ramps start at the deck's outer ends
        else if (!p.NoRamps) { Ramp(p.SA, -1, p.YA, p.LrA, RoadBridgesOn ? 0.6f : BrExt + 0.6f);   // road47: the road's exact fill stops 0.6 m in under the deck, the abutment cone takes over
        Ramp(p.SB, 1, p.YB, p.LrB, RoadBridgesOn ? 0.6f : BrExt + 0.6f); }
        if (!BridgeGroundShape(p, news, core, rp, rc) || p.Dry) return;   // bridge46: blended into the ground round it, monuments untouched
        if (news.Count > 0)
        {
            var idx = news.Keys.ToArray();
            var olds = idx.Select(i => _heightRaw[i]).ToArray();
            var nv = idx.Select(i => (short)System.Math.Clamp((news[i] - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue)).ToArray();
            int mi = idx.Min(i => i / res), ma = idx.Max(i => i / res), mj = idx.Min(i => i % res), mb = idx.Max(i => i % res);
            int sc = Step * Chunk, m2 = 2 * Step;
            var op = new SculptOp(this, idx, olds, nv, System.Math.Clamp((mi - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((ma + m2) / sc, 0, _chunksX - 1), System.Math.Clamp((mj - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((mb + m2) / sc, 0, _chunksX - 1));
            op.DoRedo(); ops.Add(op);
            if (!BridgeGroundOn) GeneratorRampsRocksLiftOnRamps(idx, olds, nv, ops);   // GeneratorRampsRocks.cs: props / rocks on raised ground moved up with it (bridge46: no more, TsSettle re-seats them)
        }
        // 3. topology, splat, water layer, alpha under the deck
        float Over(Vector2 u) { var d = u - A2; float al = d.Dot(p.Dir), ac = Mathf.Abs(d.Dot(p.Right)); return al >= a0 && al <= a1 ? ac : 9999f; }
        if (_topo != null && _topoRes >= 2)
        {
            int n = _topoRes; float tm = _heightSize / (float)n;
            var idx = new List<int>(); var ol = new List<int>(); var nw = new List<int>();
            int cA = System.Math.Max(0, (int)((Mathf.Min(p.A.X, p.B.X) - 30 + half) / tm)), cB = System.Math.Min(n - 1, (int)((Mathf.Max(p.A.X, p.B.X) + 30 + half) / tm));
            int rA = System.Math.Max(0, (int)((-Mathf.Max(p.A.Z, p.B.Z) - 30 + half) / tm)), rB = System.Math.Min(n - 1, (int)((-Mathf.Min(p.A.Z, p.B.Z) + 30 + half) / tm));
            for (int r = rA; r <= rB; r++)
            {
                float uz = -(-half + (r + 0.5f) * tm);
                for (int c = cA; c <= cB; c++)
                {
                    var u = new Vector2(-half + (c + 0.5f) * tm, uz);
                    if (Over(u) > hw + 6f) continue;
                    float so = Mathf.Abs(BrRiverOffset(rp, rc, u, out _));
                    if (so > p.Rw + 2f || BridgeGroundHard(u) < 1f) continue;
                    int i = r * n + c, o = _topo[i], v = (o & ~(2048 | 4096 | 524288 | 1048576 | 32 | 64)) | 16384;   // bridge62: no Forest / Forestside (trees spawned on the bridge ends)
                    if (v == o) continue;
                    idx.Add(i); ol.Add(o); nw.Add(v);
                }
            }
            // ramps raised out of the river: no River / Lake / Swamp topology on them (the water would be drawn over them)
            var seen = new HashSet<int>(idx);
            foreach (int hi in raised)
            {
                float ux = -half + (hi % res) * mps, uz = -(-half + (hi / res) * mps);
                int c = Mathf.Clamp((int)((ux + half) / tm), 0, n - 1), r = Mathf.Clamp((int)((-uz + half) / tm), 0, n - 1);
                for (int dr = -1; dr <= 1; dr++) for (int dc = -1; dc <= 1; dc++)
                    {
                        int rr = r + dr, cc = c + dc; if (rr < 0 || cc < 0 || rr >= n || cc >= n) continue;
                        float cx = -half + (cc + 0.5f) * tm, cz = -(-half + (rr + 0.5f) * tm);
                        if (HeightAt(cx, -cz) < p.WaterY + 0.3f || BridgeGroundHard(new Vector2(cx, cz)) < 1f) continue;
                        int i = rr * n + cc, o = _topo[i], v = o & ~(16384 | 65536 | 8192 | 32 | 64);
                        if (v == o || !seen.Add(i)) continue;
                        idx.Add(i); ol.Add(o); nw.Add(v);
                    }
            }
            if (idx.Count > 0) { var op = new TopoPaintOp(this, idx.ToArray(), ol.ToArray(), nw.ToArray()); op.DoRedo(); ops.Add(op); }
        }
        if (_splat != null && _splatRes >= 2 && lowered.Count > 0 && anyProf)
        {
            int n = _splatRes, plane = n * n; float sm = _heightSize / (float)n;
            var before = (byte[])_splat.Clone(); var after = (byte[])_splat.Clone();
            foreach (int hi in lowered)
            {
                var u = new Vector2(-half + (hi % res) * mps, -(-half + (hi / res) * mps));
                float so = BrRiverOffset(rp, rc, u, out _);
                int kk = Mathf.Clamp(Mathf.RoundToInt(so + R), 0, nP - 1);
                if (profN[kk] == 0 || BridgeGroundHard(u) < 1f) continue;
                var src = splatSrc[kk];
                int sc2 = Mathf.Clamp((int)((src.X + half) / sm), 0, n - 1), sr2 = Mathf.Clamp((int)((-src.Y + half) / sm), 0, n - 1);
                int c0 = Mathf.Clamp((int)((u.X - mps * 0.5f + half) / sm), 0, n - 1), c1 = Mathf.Clamp((int)((u.X + mps * 0.5f + half) / sm), 0, n - 1);
                int r0 = Mathf.Clamp((int)((-u.Y - mps * 0.5f + half) / sm), 0, n - 1), r1 = Mathf.Clamp((int)((-u.Y + mps * 0.5f + half) / sm), 0, n - 1);
                for (int r = r0; r <= r1; r++) for (int c = c0; c <= c1; c++) for (int l = 0; l < 8; l++) after[l * plane + r * n + c] = before[l * plane + sr2 * n + sc2];
            }
            var op = BulkPaintOp.Create(this, 0, -1, "bridge river bed", before, after, n);
            if (op != null) { op.DoRedo(); ops.Add(op); }
        }
        BridgeGroundDeckGround(p, ops, rp, rc, u => { if (!anyProf) return null; int kk = Mathf.Clamp(Mathf.RoundToInt(BrRiverOffset(rp, rc, u, out _) + R), 0, nP - 1); return profN[kk] > 0 ? splatSrc[kk] : null; });   // bridge46: the road's gravel / Road topology under the deck
        var wb = PftWaterBlob();
        if (wb?.data != null && wb.data.Length >= 8)
        {
            int n = (int)System.Math.Round(System.Math.Sqrt(wb.data.Length / 2.0));
            if (n * n * 2 == wb.data.Length)
            {
                float wm = _heightSize / (float)(n - 1);
                var idx = new List<int>(); var ol = new List<byte>(); var nw = new List<byte>();
                int cA = System.Math.Max(0, (int)((Mathf.Min(p.A.X, p.B.X) - 30 + half) / wm)), cB = System.Math.Min(n - 1, (int)((Mathf.Max(p.A.X, p.B.X) + 30 + half) / wm) + 1);
                int rA = System.Math.Max(0, (int)((-Mathf.Max(p.A.Z, p.B.Z) - 30 + half) / wm)), rB = System.Math.Min(n - 1, (int)((-Mathf.Min(p.A.Z, p.B.Z) + 30 + half) / wm) + 1);
                for (int r = rA; r <= rB; r++)
                    for (int c = cA; c <= cB; c++)
                    {
                        var u = new Vector2(-half + c * wm, -(-half + r * wm));
                        float wwl = BrWaterLocal(p, rp, rc, u, out float wso);
                        if (Over(u) > hw + 4f || Mathf.Abs(wso) > p.Rw || BridgeGroundHard(u) < 1f) continue;
                        short ws = (short)System.Math.Clamp((wwl - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);   // bridge56: a steep river is not one flat sheet
                        int bi = (r * n + c) * 2;
                        short cur = System.BitConverter.ToInt16(wb.data, bi);
                        if (cur >= ws) continue;
                        idx.Add(bi); ol.Add(wb.data[bi]); nw.Add((byte)(ws & 0xff));
                        idx.Add(bi + 1); ol.Add(wb.data[bi + 1]); nw.Add((byte)((ws >> 8) & 0xff));
                    }
                if (idx.Count > 0) { var op = new PlanePaintOp(this, wb, "bridge water", idx.ToArray(), ol.ToArray(), nw.ToArray(), n); op.DoRedo(); ops.Add(op); }
            }
        }
        if (_alphaMap?.data != null && _alphaRes >= 2)
        {
            int n = _alphaRes; float am = _heightSize / (float)n;
            var idx = new List<int>(); var ol = new List<byte>();
            int cA = System.Math.Max(0, (int)((Mathf.Min(p.A.X, p.B.X) - 20 + half) / am)), cB = System.Math.Min(n - 1, (int)((Mathf.Max(p.A.X, p.B.X) + 20 + half) / am));
            int rA = System.Math.Max(0, (int)((-Mathf.Max(p.A.Z, p.B.Z) - 20 + half) / am)), rB = System.Math.Min(n - 1, (int)((-Mathf.Min(p.A.Z, p.B.Z) + 20 + half) / am));
            for (int r = rA; r <= rB; r++)
                for (int c = cA; c <= cB; c++)
                {
                    int i = r * n + c;
                    if (_alphaMap.data[i] >= 128) continue;
                    if (Over(new Vector2(-half + (c + 0.5f) * am, -(-half + (r + 0.5f) * am))) > hw + 6f || BridgeGroundHard(new Vector2(-half + (c + 0.5f) * am, -(-half + (r + 0.5f) * am))) < 1f) continue;
                    idx.Add(i); ol.Add(_alphaMap.data[i]);
                }
            if (idx.Count > 0) { var op = new PlanePaintOp(this, _alphaMap, "bridge alpha", idx.ToArray(), ol.ToArray(), Enumerable.Repeat((byte)255, idx.Count).ToArray(), n); op.DoRedo(); ops.Add(op); }
        }
        p.Info.CentreGround = HeightAt(x.P.X, -x.P.Y);
    }

    // ---------------------------------------------------------------- paths: roads split at the deck ends, rails re-heighted
    void BrPaths(BrPlan p, List<IUndoable> ops)
    {
        var pd = p.X.Way;
        var pv = _pathVizes.FirstOrDefault(v => v.Data == pd);
        if (pv == null) return;
        var wp = BrPts(pd); var wc = BrCum(wp);
        if (!p.X.Rail)
        {
            // bridge57: the road ends on the deck's outer ends (BrExt past the bank ends, over the ramp tops) at deck height: it
            // ended at the bank end, inside the deck, on the ground sloping down under it (the road mesh follows the ground, so
            // the road dipped under the deck end and cars met its end face)
            float ext = BridgesOn ? BrExt : 0f;
            var head = new List<VD>(); var tail = new List<VD>();
            for (int i = 0; i < wp.Count; i++)
            {
                if (wc[i] < p.SA - ext - 0.5f) head.Add(new VD(wp[i].X, wp[i].Y, wp[i].Z));
                else if (wc[i] > p.SB + ext + 0.5f) tail.Add(new VD(wp[i].X, wp[i].Y, wp[i].Z));
            }
            var oa = XZ(p.A) - p.Dir * ext; var ob = XZ(p.B) + p.Dir * ext;
            head.Add(new VD(oa.X, p.YA, oa.Y)); tail.Insert(0, new VD(ob.X, p.YB, ob.Y));
            RoadEndsReheight(head, true, p.LrA); RoadEndsReheight(tail, false, p.LrB);   // RoadEnds.cs: only near the bridge (was the whole road)
            if (BridgesOn) { head[^1] = new VD(oa.X, p.YA, oa.Y); tail[0] = new VD(ob.X, p.YB, ob.Y); }   // the deck end keeps the deck's height
            var op = new PathNodesOp(this, pv, "bridge: road split", pd.nodes, head.ToArray(), pd.start, pd.end, pd.start, false, -1, -1);
            op.DoRedo(); ops.Add(op);
            var npd = ClonePathProps(pd); npd.hierarchy = pd.hierarchy;
            npd.name = SplitPathName(pd.name); npd.nodes = tail.ToArray(); npd.start = false; npd.end = pd.end;
            int ix = _world.paths.IndexOf(pd) + 1; if (ix <= 0) ix = _world.paths.Count;
            _world.paths.Insert(ix, npd);
            var npv = MakePathViz(npd, ix);
            ops.Add(new PathAddOp(this, npv, ix, "bridge: road split (far side)"));
        }
        else if (BridgeRailRampsRailOn) BridgeRailRampsRailPath(p, pv, wp, wc, ops);   // gen45 (BridgeRailRamps.cs): rail meets the deck ends at deck height, ramp grade matched
        else
        {
            float s0 = p.SA - p.LrA, s1 = p.SB + p.LrB;
            var nodes = new List<VD>();
            for (int i = 0; i < wp.Count && wc[i] < s0 - 3f; i++) nodes.Add(new VD(wp[i].X, wp[i].Y, wp[i].Z));   // big53: no node within 3 m of a ramp sample (the track spline loops over a short gap)
            float off = 0f;   // the rail's own height above the ground just outside the ramps
            { var q = BrAt(wp, wc, Mathf.Max(0, s0)); off = Mathf.Clamp(q.Y - HeightAt(q.X, -q.Z), -1f, 1f); }
            float slope = (p.YB - p.YA) / p.Len;
            for (float s = Mathf.Max(0, s0); s <= Mathf.Min(wc[^1], s1) + 0.01f; s += 4f)
            {
                if (s > p.SA && s < p.SB) continue;
                var q = BrAt(wp, wc, s);
                nodes.Add(new VD(q.X, HeightAt(q.X, -q.Z) + off, q.Z));
            }
            // the deck: straight from A to B, every 4 m, on the deck top
            var deck = new List<VD>();
            int nd = System.Math.Max(1, Mathf.CeilToInt(p.Len / 4f));
            for (int k = 0; k <= nd; k++) { var g = XZ(p.A) + p.Dir * (p.Len * k / nd); deck.Add(new VD(g.X, p.YA + slope * p.Len * k / nd, g.Y)); }
            int ins = nodes.FindIndex(v => { var d = new Vector2(v.x, v.z) - XZ(p.A); return d.Dot(p.Dir) > 0; });
            if (ins < 0) ins = nodes.Count;
            nodes.InsertRange(ins, deck);
            for (int i = 0; i < wp.Count; i++) if (wc[i] > s1 + 3f) nodes.Add(new VD(wp[i].X, wp[i].Y, wp[i].Z));
            // order by distance along the original path (ramp samples / deck / rest are all monotone along it)
            var ordered = nodes.Select(v => (v, s: BrProj(wp, wc, new Vector2(v.x, v.z)))).OrderBy(t => t.s).Select(t => t.v).ToList();
            var op = new PathNodesOp(this, pv, "bridge: rail on the deck", pd.nodes, ordered.ToArray(), pd.start, pd.end, pd.start, pd.end, -1, -1);
            op.DoRedo(); ops.Add(op);
        }
    }

    static float BrProj(List<Vector3> pts, float[] cum, Vector2 p)
    {
        float best = float.MaxValue, s = 0;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            var a = XZ(pts[i]); var b = XZ(pts[i + 1]); var ab = b - a; float l2 = ab.LengthSquared();
            float t = l2 < 1e-6f ? 0 : Mathf.Clamp((p - a).Dot(ab) / l2, 0, 1);
            float d = (a + ab * t - p).Length();
            if (d < best) { best = d; s = cum[i] + t * Mathf.Sqrt(l2); }
        }
        return s;
    }

    // prefabs poking up through the deck / standing in its way
    void BrClearDeck(BrPlan p, List<IUndoable> ops, ICollection<Inst> skip = null)
    {
        float hw = p.DeckW * 0.5f + 0.5f;
        var A2 = XZ(p.A);
        foreach (var ins in instances.ToList())
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || (skip?.Contains(ins) ?? false)) continue;
            string path = InstPath(ins);
            if (RcKind(path) == 0) continue;
            if (!InstanceAabb(ins, out var g) || g.Size.X > 200f || g.Size.Z > 200f) continue;
            var c = new Vector2((g.Position.X + g.End.X) * 0.5f, -(g.Position.Z + g.End.Z) * 0.5f);
            var d = c - A2; float al = d.Dot(p.Dir), ac = Mathf.Abs(d.Dot(p.Right)), rad = new Vector2(g.Size.X, g.Size.Z).Length() * 0.5f;
            if (al < -BrExt - rad || al > p.Len + BrExt + rad || ac > hw + rad) continue;
            float top = Mathf.Min(p.YA, p.YB) - p.Depth - 0.3f;
            if (g.End.Y < top) continue;
            var dop = new DeleteOp(this, ins, ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop);
        }
    }

    // ---------------------------------------------------------------- the step
    public async Task<string> BridgesAsync()
    {
        BrLast.Clear(); BrSkipped.Clear();
        if (_world == null || bundles == null || _heightRaw == null) return "bridges: no map";
        var st = BrCfg();
        if (!st.Roads && !st.Rails) return "bridges: roads and rails both off";
        var ops = new List<IUndoable>();
        var b = BusyBegin("Bridges", true);
        int built = 0;
        try
        {
            BridgeGroundPrepare();   // bridge46: monuments / ice the bridges keep clear of
            BridgePropsBegin();   // bridge50: heights / rocks before the bridges
            RailBigMapsBridgesBegin();   // rail54 (RailBigMaps.cs): bridges already on the map (Rerun)
            if (st.Rails) RailSidingsAtRiversRemoveSidings(ops);   // gen35 / gen39: only the main line gets a bridge (whole sidings removed, ground cleaned)
            var done = new List<Vector2>();
            for (int guard = 0; guard < 400; guard++)
            {
                if (b?.Cancelled ?? false) break;
                var cs = RoadBridgesPending(st, done);   // road47: rails first, only the same way's crossings merged
                if (cs.Count == 0) break;
                var x = cs[0];
                done.Add(x.P); RoadBridgesHandled(x);
                if (RailBigMapsBridged(x)) continue;   // rail54: a crossing under an existing deck keeps its bridge
                BusyReport(b, Mathf.Min(0.95f, guard / 40f), $"{x.Way.name} over {x.River.name}");
                await BusyYield(b);
                string why = BrMakePlan(x, st, out var plan);
                if (why != null) { BrSkipped.Add($"{x.Way.name} at ({x.P.X:0}, {x.P.Y:0}): {why}"); continue; }
                RoadEndsGuardWays(plan, null);   // RoadEnds.cs: roads / rails running in this river kept (until the bridge is built)
                why = RoadBridgesOverlap(plan) ?? BridgeGroundFit(plan);   // road47: not over another bridge; bridge46: a ramp reaching a monument gets steeper, or the bridge is skipped
                if (why != null) { BrSkipped.Add($"{x.Way.name} at ({x.P.X:0}, {x.P.Y:0}): {why}"); continue; }
                var bops = new List<IUndoable>();
                var bridgesMoved = BridgeGroundProps(plan, bops);   // bridge46: road signs / power poles to the outside of the deck
                BrClearDeck(plan, bops, bridgesMoved);
                plan.Info = new BrBuilt();
                var rampSnap = BridgeRailRampsSnap(plan);   // gen45 (BridgeRailRamps.cs)
                BridgePropsSnap(rampSnap);   // bridge50
                BrTerrain(plan, bops); RoadEndsGuardEnd();
                RoadBridgesRecord(plan);   // road47: later bridges keep clear of this one
                BridgeGroundReseat(bridgesMoved, bops);
                BrPieces(plan, st);
                RailRampsApproach(plan, st, bops);   // rail46: approach spans at curving rail bridge ends
                plan.Info.CentreGround = HeightAt(x.P.X, -x.P.Y);
                BrPaths(plan, bops);
                RailTrackBedAfterBridge(plan, bops);   // track52 (RailTrackBed.cs): ramp slopes eased, rail bed cleared
                var made = new List<Inst>();
                await DgPlaceItems(plan.Items, 0, null, false, bops, made);
                plan.Info.Settled = TsSettle(rampSnap, made.Concat(bridgesMoved).ToHashSet(), bops).deleted;   // gen45: rocks the ramps / channel left floating or buried
                ops.AddRange(bops);
                BrLast.Add(plan.Info); built++;
                GD.Print($"[bridges] {x.Way.name} over {x.River.name} at ({x.P.X:0}, {x.P.Y:0}): {plan.Len:0} m, deck {plan.YA:0.0}/{plan.YB:0.0} (water {plan.WaterY:0.0}), {plan.Info.Pieces} deck pieces, {plan.Info.Piers.Count} piers, ramps {plan.LrA:0}/{plan.LrB:0} m");
            }
            RoadEndsGuardEnd();
            if (BridgesOn) BridgeRoadsUnderDeck(ops);   // bridge57 (BridgeRoadsUnderDeck.cs): a road's second pass under a road deck uses the bridge too
            BridgePropsFinal(ops);   // bridge50: signs / poles / boxes / rocks round every bridge
        }
        finally { BusyEnd(b); }
        if (ops.Count > 0) Push(new CompositeOp($"bridges ({built})", ops));
        foreach (var s in BrSkipped) GD.Print("[bridges] skipped " + s);
        string r = $"bridges: {built} built" + RailBigMapsKeptNote() + (_brSidingNote.Length > 0 && st.Rails ? $", {_brSidingNote}" : "") + (BrSkipped.Count > 0 ? $", {BrSkipped.Count} crossings left ({string.Join("; ", BrSkipped.Take(3))})" : "");
        return r;
    }
}
