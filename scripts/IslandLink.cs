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

// Island Link (Tools ▸ Generation ▸ Island Link…): joins two islands across the strait between them the way the NZ map
// does it by hand (rail at X −77 / Z +600): a straight trench in the seabed carrying a rail, deep enough that the strait
// stays open for the cargo ship and boats, plus power line platforms with zip lines over the water.
//   • Profile: floor at −Depth in the middle; wherever the axis is under the sea the roof top (floor + 10 m clearance +
//     3 m slab) stays ≤ max(seabed, −8 m) (the game's ocean patrol path needs 8 m of water); ramps at the slope setting
//     up to the first land on each side (the portal, where the rail meets the ground).
//   • Terrain: inside the walls the ground is the rail floor (−0.125 m, as a rail path sinks it); the step to the natural
//     ground happens inside the 4 m walls. No alpha holes: it is an open trench, covered by prefabs.
//   • Prefabs, per ≤ 20 m segment pitched along the floor: terrain_blend_cube roof slab (top flush with the natural
//     ground or seabed when that is higher), terrain_blend_cube walls (retaining walls in the open cut), water_trigger
//     inside wherever the floor is below the sea (WaterVisibilityTrigger: the trench stays dry under the sea).
//   • Rail: one new rail path junction → portal → trench → portal → junction. Its ends sit exactly on interior nodes of
//     each island's rails with the first / last segment on that rail's tangent (CollateTrainTracks: < 0.1 m, < 10°), so
//     the server splits them into junctions. Land parts follow the ground within the slope; the ground is fitted to them.
//   • Zip lines (IslandLinkZiplines.cs): a powerlineplatform on each shore, turned so each one's launch point picks the
//     other's dismount target by the game's ZiplineLaunchPoint rules (Ziplines.cs).
public partial class Main
{
    sealed class NzSettings
    {
        public int Mode = 2;   // 0 rail tunnel, 1 zip lines, 2 both
        public float Width = 16f, Depth = 30f, Slope = 25f;   // m, m below sea level, % ramp slope
        public int IslandA = -1, IslandB = -1;   // -1 = closest pair
        public bool Group = true;
        public NzSettings Clone() => (NzSettings)MemberwiseClone();
        public bool Rail => Mode != 1;
        public bool Zip => Mode != 0;
    }

    sealed class NzIsland { public int Index, Raw; public float Area; public Vector2 Centre; public List<Vector2> Shore = new(); public int Rails; public bool Edge; }
    sealed class NzJunc { public PD Path; public int Node; public Vector3 Pos, Tan; }
    sealed class NzBox { public string Path; public Vector3 Pos; public GQuat Rot; public Vector3 Scale; public string Kind; }

    sealed class NzPlan
    {
        public int A, B; public Vector2 M, Dir; public float U0, U1;   // axis: point M (strait centre), unit direction A→B; trench from U0 (portal A) to U1 (portal B)
        public float[] Us, Ys, NatC, NatTop, NatMin, NatSideMax; public float Du;
        public List<Vector3> Rail = new(); public NzJunc JA, JB; public float TrenchLen, ConnLen, Cost;
        public List<NzBox> Boxes = new();
        public List<Vector3> ConnA = new(), ConnB = new();   // junction → portal (Unity)
        public float MinWater = float.MaxValue, MinWaterBefore = float.MaxValue, Covered, PortalPenalty;
        public string Why;
        public NzZip Zip;
        public bool Ok => Why == null;
    }

    const float NzClear = 10f, NzRoof = 3f, NzWall = 4f, NzShip = 8f, NzSeg = 20f, NzRmin = 35f;
    const string NzCube = "assets/bundled/prefabs/modding/cubes/terrain_blend_cube.prefab", NzWater = "assets/bundled/prefabs/modding/volumes_and_triggers/water_trigger.prefab";

    // ---------------------------------------------------------------- islands
    int[] _nzComp; int _nzRes; float _nzCell;
    List<NzIsland> NzFindIslands() => IslandLinkNzFindIslands();   // gen35: IslandLinkDetection.cs (necks, beaches, ~4 m grid)

    // island under a Unity point (−1 = water / small island)
    int NzIslandAt(float x, float z)
    {
        if (_nzComp == null) return -1;
        float half = _heightSize * 0.5f;
        int j = (int)((x + half) / _nzCell), i = (int)((-z + half) / _nzCell);
        if (i < 0 || j < 0 || i >= _nzRes || j >= _nzRes) return -1;
        return _nzComp[i * _nzRes + j];
    }

    IEnumerable<PD> NzRailPaths() => (_world?.paths ?? new List<PD>()).Where(p => p?.nodes != null && p.nodes.Length >= 4 && (p.name ?? "").StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase));

    // interior rail nodes on an island (junction candidates; the game splits a rail at an interior node)
    List<NzJunc> NzJunctions(int island, PD skip = null)
    {
        var res = new List<NzJunc>();
        foreach (var pd in NzRailPaths())
        {
            if (pd == skip) continue;
            var n = pd.nodes;
            for (int k = 1; k + 1 < n.Length; k++)
            {
                if (NzIslandAt(n[k].x, n[k].z) != island) continue;
                var t = new Vector3(n[k + 1].x - n[k - 1].x, n[k + 1].y - n[k - 1].y, n[k + 1].z - n[k - 1].z);
                if (t.LengthSquared() < 1e-4f) continue;
                res.Add(new NzJunc { Path = pd, Node = k, Pos = new Vector3(n[k].x, n[k].y, n[k].z), Tan = t.Normalized() });
            }
        }
        return res;
    }

    static (Vector2 a, Vector2 b, float d) NzClosest(NzIsland x, NzIsland y)
    {
        float bd = float.MaxValue; Vector2 ba = default, bb = default;
        var xs = x.Shore.Count > 2000 ? x.Shore.Where((_, k) => k % (x.Shore.Count / 2000 + 1) == 0).ToList() : x.Shore;
        var ys = y.Shore.Count > 2000 ? y.Shore.Where((_, k) => k % (y.Shore.Count / 2000 + 1) == 0).ToList() : y.Shore;
        foreach (var a in xs) foreach (var b in ys) { float d = a.DistanceSquaredTo(b); if (d < bd) { bd = d; ba = a; bb = b; } }
        return (ba, bb, Mathf.Sqrt(bd));
    }

    // the two islands to join: chosen ones, or the closest pair (with rails on both when the rail is wanted)
    (NzIsland a, NzIsland b, string why) NzPickPair(List<NzIsland> isl, NzSettings s)
    {
        if (isl.Count < 2) return (null, null, $"only {isl.Count} island found (land above the sea, at least 2 ha; land joined by a neck wider than {_nzNeck:0} m counts as one island: lower Split at necks)");
        NzIsland A = s.IslandA >= 0 && s.IslandA < isl.Count ? isl[s.IslandA] : null, B = s.IslandB >= 0 && s.IslandB < isl.Count ? isl[s.IslandB] : null;
        if (A != null && B != null) return A == B ? (null, null, "pick two different islands") : (A, B, null);
        bool need = s.Rail;
        var cands = isl.Where(i => !need || i.Rails > 0).ToList();
        if (A != null) { var o = cands.Where(i => i != A).OrderBy(i => NzClosest(A, i).d).FirstOrDefault(); return o == null ? (null, null, "no other island" + (need ? " with a rail" : "")) : (A, o, null); }
        if (B != null) { var o = cands.Where(i => i != B).OrderBy(i => NzClosest(B, i).d).FirstOrDefault(); return o == null ? (null, null, "no other island" + (need ? " with a rail" : "")) : (o, B, null); }
        if (cands.Count < 2) return (null, null, need ? $"only {cands.Count} island{(cands.Count == 1 ? " has" : "s have")} a rail (zip lines alone need no rail)" : "fewer than 2 islands");
        float bd = float.MaxValue; NzIsland ba = null, bb = null;
        for (int i = 0; i < cands.Count; i++) for (int j = i + 1; j < cands.Count; j++)
        {
            float d = NzClosest(cands[i], cands[j]).d;
            if (d < bd) { bd = d; ba = cands[i]; bb = cands[j]; }
        }
        return (ba, bb, null);
    }

    // candidate crossings: closest shore pairs spread ≥ 80 m apart, each straight and turned ±12° / ±24°
    static List<(Vector2 m, Vector2 dir, float d)> NzCrossings(NzIsland a, NzIsland b)
    {
        var bs = b.Shore.Count > 3000 ? b.Shore.Where((_, k) => k % (b.Shore.Count / 3000 + 1) == 0).ToList() : b.Shore;
        var pairs = new List<(Vector2 a, Vector2 b, float d)>();
        foreach (var p in a.Shore.Count > 3000 ? a.Shore.Where((_, k) => k % (a.Shore.Count / 3000 + 1) == 0) : a.Shore)
        {
            float bd = float.MaxValue; Vector2 bq = default;
            foreach (var q in bs) { float d = p.DistanceSquaredTo(q); if (d < bd) { bd = d; bq = q; } }
            pairs.Add((p, bq, Mathf.Sqrt(bd)));
        }
        if (pairs.Count == 0) return new();
        float dmin = pairs.Min(p => p.d);
        var picked = new List<(Vector2 a, Vector2 b, float d)>();
        foreach (var p in pairs.Where(p => p.d <= dmin + IslandLinkBeachesWider(dmin)).OrderBy(p => p.d))   // gen45: wider (IslandLinkBeaches.cs)
        {
            if (picked.Any(o => o.a.DistanceTo(p.a) < 80f || o.b.DistanceTo(p.b) < 80f)) continue;
            picked.Add(p);
            if (picked.Count >= IslandLinkBeachesPicks) break;
        }
        var res = new List<(Vector2, Vector2, float)>();
        foreach (var p in picked)
        {
            var m = (p.a + p.b) * 0.5f; var d0 = (p.b - p.a).Normalized();
            foreach (float ang in new[] { 0f, 12f, -12f, 24f, -24f }) res.Add((m, d0.Rotated(Mathf.DegToRad(ang)), p.d));
        }
        return res;
    }

    // ---------------------------------------------------------------- the trench along one axis
    float NzG(float x, float z) => RtlGround(x, z);

    NzPlan NzProfile(NzIsland A, NzIsland B, Vector2 m, Vector2 dir, NzSettings s)
    {
        var pl = new NzPlan { A = A.Index, B = B.Index, M = m, Dir = dir };
        float g = s.Slope / 100f, hw = s.Width * 0.5f, du = 2f, reach = 900f;
        int n = (int)(2 * reach / du) + 1;
        pl.Du = du; pl.Us = new float[n]; pl.Ys = new float[n]; pl.NatC = new float[n]; pl.NatTop = new float[n]; pl.NatMin = new float[n]; pl.NatSideMax = new float[n];
        var side = new Vector2(-dir.Y, dir.X);
        var need = new float[n];
        for (int i = 0; i < n; i++)
        {
            float u = -reach + i * du; pl.Us[i] = u;
            var c = m + dir * u;
            float c0 = NzG(c.X, c.Y), mn = c0, mx = c0, smx = float.MinValue;
            foreach (float v in new[] { -hw - NzWall, -hw, hw, hw + NzWall })
            {
                var p = c + side * v; float h = NzG(p.X, p.Y);
                mn = Mathf.Min(mn, h); mx = Mathf.Max(mx, h);
                if (Mathf.Abs(v) > hw) smx = Mathf.Max(smx, h);
            }
            pl.NatC[i] = c0; pl.NatMin[i] = mn; pl.NatTop[i] = mx; pl.NatSideMax[i] = smx;
            need[i] = mn < 0f ? Mathf.Max(mn, -NzShip) - NzClear - NzRoof : 1e9f;
        }
        int i0 = n / 2;
        if (pl.NatC[i0] >= 0f) { pl.Why = "the axis does not cross water"; return pl; }
        // Lipschitz upper envelopes (slope g): U of the roof constraints, V of the floor at −Depth under the ship lane
        // (water ≥ 8 m deep; the centre when the strait is shallower); the rail follows the lower of the two
        var U = (float[])need.Clone();
        var V = new float[n];
        bool lane = false;
        for (int i = 0; i < n; i++) { V[i] = pl.NatMin[i] < -NzShip && System.Math.Abs(i - i0) * du < reach * 0.5f ? -s.Depth : 1e9f; lane |= V[i] < 0f; }
        if (!lane) V[i0] = -s.Depth;
        foreach (var E in new[] { U, V })
        {
            for (int i = 1; i < n; i++) E[i] = Mathf.Min(E[i], E[i - 1] + g * du);
            for (int i = n - 2; i >= 0; i--) E[i] = Mathf.Min(E[i], E[i + 1] + g * du);
        }
        for (int i = 0; i < n; i++) pl.Ys[i] = Mathf.Min(U[i], V[i]);
        // portals: going out from the strait centre, the first land where the rail meets the ground
        int Portal(int step)
        {
            for (int i = i0; i >= 0 && i < n; i += step)
            {
                if (pl.NatC[i] < 1f || pl.Ys[i] < pl.NatC[i] - 0.2f) continue;
                bool firm = true;   // 10 m of land beyond it
                for (int k = 1; k <= 5; k++) { int j = i + step * k; if (j < 0 || j >= n || pl.NatC[j] < 1f) { firm = false; break; } }
                if (firm) return i;
            }
            return -1;
        }
        int ia = Portal(-1), ib = Portal(1);
        if (ia < 0 || ib < 0) { pl.Why = "the ramps do not reach land within 900 m of the strait"; return pl; }
        pl.U0 = pl.Us[ia]; pl.U1 = pl.Us[ib];
        var pa = m + dir * pl.U0; var pb = m + dir * pl.U1;
        if (NzIslandAt(pa.X, pa.Y) != A.Index || NzIslandAt(pb.X, pb.Y) != B.Index) { pl.Why = "a ramp comes up on another island or a sandbank"; return pl; }
        pl.TrenchLen = pl.U1 - pl.U0;
        // strait stays open: water over the roof vs the water there before
        for (int i = ia; i <= ib; i++)
            if (pl.NatMin[i] < 0f)
            {
                float top = NzRoofTop(pl, i);
                pl.MinWater = Mathf.Min(pl.MinWater, -top); pl.MinWaterBefore = Mathf.Min(pl.MinWaterBefore, -pl.NatMin[i]);
            }
        return pl;
    }

    int NzIdx(NzPlan pl, float u) => System.Math.Clamp((int)Mathf.Round((u - pl.Us[0]) / pl.Du), 0, pl.Us.Length - 1);
    float NzY(NzPlan pl, float u)
    {
        float f = Mathf.Clamp((u - pl.Us[0]) / pl.Du, 0, pl.Us.Length - 1.001f); int i = (int)f;
        return Mathf.Lerp(pl.Ys[i], pl.Ys[i + 1], f - i);
    }
    static bool NzCovered(NzPlan pl, int i) => pl.Ys[i] + NzClear + NzRoof <= Mathf.Max(pl.NatTop[i], 1.5f);
    // roof slab top: flush with the ground on land; under the sea never above the deepest seabed across it (or 8 m below the sea)
    static float NzRoofTop(NzPlan pl, int i) => Mathf.Max(pl.Ys[i] + NzClear + NzRoof, pl.NatMin[i] < 0f ? pl.NatMin[i] : pl.NatTop[i]);
    Vector3 NzAxis3(NzPlan pl, float u) { var p = pl.M + pl.Dir * u; return new Vector3(p.X, NzY(pl, u), p.Y); }

    // obstacles and crossing paths in the trench footprint; null = clear
    string NzTrenchClip(NzPlan pl, NzSettings s, List<RtlObs> decor)
    {
        float hw = s.Width * 0.5f + NzWall + 3f;
        var side = new Vector2(-pl.Dir.Y, pl.Dir.X);
        var a = pl.M + pl.Dir * pl.U0; var b = pl.M + pl.Dir * pl.U1;
        var corners = new[] { a + side * hw, a - side * hw, b + side * hw, b - side * hw };
        float x0 = corners.Min(c => c.X), x1 = corners.Max(c => c.X), z0 = corners.Min(c => c.Y), z1 = corners.Max(c => c.Y);
        bool Inside(Vector2 p) { var l = p - pl.M; float u = l.Dot(pl.Dir), v = l.Dot(side); return u >= pl.U0 - 3f && u <= pl.U1 + 3f && Mathf.Abs(v) <= hw; }
        foreach (var o in RtlObsNear(x0, z0, x1, z1))
        {
            if (o.Ins.Deleted) continue;
            var c = new Vector2((o.Min.X + o.Max.X) * 0.5f, (o.Min.Z + o.Max.Z) * 0.5f);
            bool hit = Inside(c) || Inside(new Vector2(o.Min.X, o.Min.Z)) || Inside(new Vector2(o.Max.X, o.Max.Z)) || Inside(new Vector2(o.Min.X, o.Max.Z)) || Inside(new Vector2(o.Max.X, o.Min.Z));
            if (!hit) continue;
            if (o.Decor) { decor?.Add(o); continue; }
            if (o.Name.Contains("/modding/volumes", System.StringComparison.OrdinalIgnoreCase)) continue;
            return "a prefab is in the way (" + System.IO.Path.GetFileNameWithoutExtension(o.Name) + ")";
        }
        foreach (var pd in _world?.paths ?? new List<PD>())
        {
            string nm = pd?.name ?? "";
            if (pd?.nodes == null || nm.StartsWith("Powerline", System.StringComparison.OrdinalIgnoreCase)) continue;
            bool river = nm.StartsWith("River", System.StringComparison.OrdinalIgnoreCase);
            for (int k = 0; k < pd.nodes.Length; k++)
            {
                var q = new Vector2(pd.nodes[k].x, pd.nodes[k].z);
                if (!Inside(q)) continue;
                int i = NzIdx(pl, (q - pl.M).Dot(pl.Dir));   // roads and rails may cross over the covered part (its roof is flush with the ground)
                if (!river && NzCovered(pl, i) && pl.NatMin[i] >= 0.5f && NzRoofTop(pl, i) <= pl.NatTop[i] + 0.5f) continue;
                return $"crosses {nm.Split(' ')[0].ToLowerInvariant()} '{nm}' over the open cut";
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- land connectors
    sealed class NzConn { public List<Vector3> Pts; public float Len; public NzJunc J; }

    static Vector2 Hermite(Vector2 p0, Vector2 m0, Vector2 p1, Vector2 m1, float t)
    {
        float t2 = t * t, t3 = t2 * t;
        return (2 * t3 - 3 * t2 + 1) * p0 + (t3 - 2 * t2 + t) * m0 + (-2 * t3 + 3 * t2) * p1 + (t3 - t2) * m1;
    }

    // rail from junction J (leaving along ±its tangent) to portal P (arriving along dir), on the ground within the slope
    NzConn NzConnect(NzJunc J, Vector3 P, Vector2 dir, NzSettings s, int island, string[] why)
    {
        float g = s.Slope / 100f;
        NzConn best = null;
        foreach (int sign in new[] { 1, -1 })
        {
            var e3 = J.Tan * sign; var e = new Vector2(e3.X, e3.Z);
            if (e.LengthSquared() < 1e-4f) continue;
            float el = e.Length(); e /= el;
            var j0 = new Vector2(J.Pos.X, J.Pos.Z);
            var j1 = j0 + e * 7.5f;
            var p = new Vector2(P.X, P.Z);
            float chord = j1.DistanceTo(p);
            if (chord < 15f || (p - j0).Dot(e) < 0f) continue;
            foreach (float sc in new[] { 0.7f, 1.0f, 1.4f })
            {
                // dense samples, arc length, curvature
                const int N = 80;
                var pts = new Vector2[N + 1];
                for (int k = 0; k <= N; k++) pts[k] = Hermite(j1, e * chord * sc, p, dir * chord * sc, k / (float)N);
                float len = 0, minR = float.MaxValue; bool bad = false;
                var all = new List<Vector2> { j0 }; all.AddRange(pts);
                for (int k = 1; k < all.Count; k++) len += all[k].DistanceTo(all[k - 1]);
                for (int k = 1; k + 1 < all.Count; k++)
                {
                    var a = all[k] - all[k - 1]; var b = all[k + 1] - all[k];
                    float ang = Mathf.Abs(a.AngleTo(b)), ds = (a.Length() + b.Length()) * 0.5f;
                    if (ang > 1e-4f) minR = Mathf.Min(minR, ds / ang);
                }
                if (minR < NzRmin) { why[0] ??= $"curve tighter than {NzRmin:0} m"; continue; }
                if (best != null && len >= best.Len) continue;
                // ground: on this island, no water
                for (int k = 0; k <= N && !bad; k++)
                {
                    float h = NzG(pts[k].X, pts[k].Y);
                    if (h < 0.5f && k < N - 3) { bad = true; why[0] ??= "a land route would cross water"; }
                    else if (k < N - 3 && NzIslandAt(pts[k].X, pts[k].Y) != island && h >= 0.5f) { bad = true; why[0] ??= "a land route leaves the island"; }
                }
                if (bad) continue;
                // resample every ~7.5 m, heights on the ground within the slope (ends fixed)
                int m = System.Math.Max(2, Mathf.CeilToInt((len - 7.5f) / 7.5f));
                var cum = new float[all.Count]; for (int k = 1; k < all.Count; k++) cum[k] = cum[k - 1] + all[k].DistanceTo(all[k - 1]);
                var res = new List<Vector2> { j0, j1 };
                float rest = len - 7.5f;
                for (int q = 1; q <= m; q++)
                {
                    float target = 7.5f + rest * q / m;
                    int k = 1; while (k < cum.Length - 1 && cum[k] < target) k++;
                    float f = (target - cum[k - 1]) / Mathf.Max(1e-4f, cum[k] - cum[k - 1]);
                    res.Add(all[k - 1].Lerp(all[k], Mathf.Clamp(f, 0, 1)));
                }
                res[^1] = p;
                int c = res.Count;
                var ys = new float[c];
                for (int k = 0; k < c; k++) ys[k] = NzG(res[k].X, res[k].Y) + 0.125f;
                ys[0] = J.Pos.Y; ys[1] = J.Pos.Y + e3.Y / el * 7.5f; ys[c - 1] = P.Y;
                var dist = new float[c]; for (int k = 1; k < c; k++) dist[k] = res[k].DistanceTo(res[k - 1]);
                var lo = new float[c]; var hi = new float[c];
                // reachable band from both ends
                lo[1] = hi[1] = ys[1]; lo[0] = hi[0] = ys[0];
                for (int k = 2; k < c; k++) { lo[k] = lo[k - 1] - g * dist[k]; hi[k] = hi[k - 1] + g * dist[k]; }
                float blo = P.Y, bhi = P.Y;
                bool feasible = true;
                for (int k = c - 1; k >= 1; k--)
                {
                    if (k < c - 1) { blo -= g * dist[k + 1]; bhi += g * dist[k + 1]; }
                    lo[k] = Mathf.Max(lo[k], blo); hi[k] = Mathf.Min(hi[k], bhi);
                    if (lo[k] > hi[k] + 0.01f) { feasible = false; break; }
                }
                if (!feasible) { why[0] ??= "a land route would be steeper than the slope"; continue; }
                for (int k = 2; k < c - 1; k++)
                {
                    float a0 = ys[k - 1] - g * dist[k], a1 = ys[k - 1] + g * dist[k];
                    ys[k] = Mathf.Clamp(Mathf.Clamp(ys[k], lo[k], hi[k]), a0, a1);
                }
                if (Mathf.Abs(ys[c - 1] - ys[c - 2]) > g * dist[c - 1] + 0.05f) { why[0] ??= "a land route would be steeper than the slope"; continue; }
                if (!IslandLinkBeachesLevel(res, ys, g, why)) continue;   // gen45 (IslandLinkBeaches.cs): one straight grade from the beach to the rail
                var p3 = new List<Vector3>(); for (int k = 0; k < c; k++) p3.Add(new Vector3(res[k].X, ys[k], res[k].Y));
                best = new NzConn { Pts = p3, Len = len, J = J };
            }
        }
        return best;
    }

    // footprint check of a connector (prefabs, other rails / rivers away from the junction); decor collected
    string NzConnClip(NzConn c, List<RtlObs> decor)
    {
        const float hw = 6f;
        for (int k = 0; k + 1 < c.Pts.Count; k++)
        {
            var a = new Vector2(c.Pts[k].X, c.Pts[k].Z); var b = new Vector2(c.Pts[k + 1].X, c.Pts[k + 1].Z);
            foreach (var o in RtlObsNear(Mathf.Min(a.X, b.X) - hw, Mathf.Min(a.Y, b.Y) - hw, Mathf.Max(a.X, b.X) + hw, Mathf.Max(a.Y, b.Y) + hw))
            {
                if (o.Ins.Deleted) continue;
                var cc = new Vector2((o.Min.X + o.Max.X) * 0.5f, (o.Min.Z + o.Max.Z) * 0.5f);
                var ab = b - a; float t = Mathf.Clamp((cc - a).Dot(ab) / Mathf.Max(1e-4f, ab.LengthSquared()), 0, 1);
                float r = Mathf.Min(o.Max.X - o.Min.X, o.Max.Z - o.Min.Z) * 0.4f;
                if ((a + ab * t - cc).Length() >= hw + r) continue;
                if (o.Decor) { decor?.Add(o); continue; }
                if (o.Name.Contains("/modding/volumes", System.StringComparison.OrdinalIgnoreCase) || o.Name.Contains("powerline", System.StringComparison.OrdinalIgnoreCase)) continue;
                return "a prefab is in the way of a land route (" + System.IO.Path.GetFileNameWithoutExtension(o.Name) + ")";
            }
        }
        // other rails and rivers (not within 30 m of the junction)
        var j = new Vector2(c.J.Pos.X, c.J.Pos.Z);
        foreach (var (ra, rb, river) in _rtlRails ?? new())
        {
            if (!river && (ra.DistanceTo(j) < 30f || rb.DistanceTo(j) < 30f)) continue;
            for (int k = 0; k + 1 < c.Pts.Count; k++)
            {
                var a = new Vector2(c.Pts[k].X, c.Pts[k].Z); var b = new Vector2(c.Pts[k + 1].X, c.Pts[k + 1].Z);
                if (a.DistanceTo(j) < 30f) continue;
                if (Geometry2D.SegmentIntersectsSegment(a, b, ra, rb).VariantType != Variant.Type.Nil) return river ? "a land route would cross a river" : "a land route would cross another rail";
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- search
    string _nzLog = "";
    List<NzIsland> _nzIslands = new();

    NzPlan NzSearch(NzSettings s, System.Func<bool> cancelled, System.Action<float, string> progress)
    {
        var isl = _nzIslands;
        var (A, B, why) = NzPickPair(isl, s);
        if (why != null) return new NzPlan { Why = why };
        var cr = NzCrossings(A, B);
        if (cr.Count == 0) return new NzPlan { Why = "no shore found between the islands", A = A.Index, B = B.Index };
        NzPlan best = null; var reasons = new Dictionary<string, int>();
        void Fail(string w) { reasons[w] = reasons.GetValueOrDefault(w) + 1; }
        var ja = s.Rail ? NzJunctions(A.Index) : null; var jb = s.Rail ? NzJunctions(B.Index) : null;
        if (s.Rail && (ja.Count == 0 || jb.Count == 0)) return new NzPlan { Why = $"island {(ja.Count == 0 ? A.Index + 1 : B.Index + 1)} has no rail to join (zip lines alone need no rail)", A = A.Index, B = B.Index };
        int done = 0;
        foreach (var (m, dir, d) in cr)
        {
            if (cancelled()) break;
            progress?.Invoke(done++ / (float)cr.Count, $"crossing {done} of {cr.Count}");
            if (!s.Rail)
            {
                var zp = new NzPlan { A = A.Index, B = B.Index, M = m, Dir = dir, Cost = d };
                if (best == null || zp.Cost < best.Cost) best = zp;
                continue;
            }
            var pl = NzProfile(A, B, m, dir, s);
            if (!pl.Ok) { Fail(pl.Why); continue; }
            if (IslandLinkBeachesBeach(pl) is string bw) { Fail(bw); continue; }   // gen45 (IslandLinkBeaches.cs): ramps out on a beach / low coast
            if (best != null && pl.TrenchLen * 1.5f >= best.Cost) { Fail("longer than the best"); continue; }
            var decor = new List<RtlObs>();
            var w = NzTrenchClip(pl, s, decor);
            if (w != null) { Fail(w); continue; }
            var PA = NzAxis3(pl, pl.U0); var PB = NzAxis3(pl, pl.U1);
            NzConn Side(List<NzJunc> js, Vector3 P, Vector2 arrive, int island)
            {
                NzConn bc = null; var why1 = new string[1];
                var near = js.Where(j => new Vector2(j.Pos.X - P.X, j.Pos.Z - P.Z).Length() <= 1200f).OrderBy(j => new Vector2(j.Pos.X - P.X, j.Pos.Z - P.Z).Length()).ToList();
                var tried = new List<NzConn>();
                for (int k = 0; k < near.Count; k += near.Count > 200 ? 2 : 1)
                {
                    var c = NzConnect(near[k], P, arrive, s, island, why1);
                    if (c != null) tried.Add(c);
                }
                foreach (var c in tried.OrderBy(c => c.Len).Take(8))
                {
                    var cw = NzConnClip(c, null);
                    if (cw == null) { bc = c; break; }
                    why1[0] ??= cw;
                }
                if (bc == null) Fail(why1[0] ?? "no rail within 1.2 km of a portal");
                return bc;
            }
            var ca = Side(ja, PA, pl.Dir, A.Index);
            if (ca == null) continue;
            var cb = Side(jb, PB, -pl.Dir, B.Index);
            if (cb == null) continue;
            pl.JA = ca.J; pl.JB = cb.J; pl.ConnA = ca.Pts; pl.ConnB = cb.Pts;
            pl.ConnLen = ca.Len + cb.Len;
            pl.Cost = pl.TrenchLen * 1.5f + pl.ConnLen + pl.PortalPenalty;
            if (best == null || pl.Cost < best.Cost) best = pl;
        }
        if (best == null)
            return new NzPlan { A = A.Index, B = B.Index, Why = $"no way across between islands {A.Index + 1} and {B.Index + 1}: " + string.Join("; ", reasons.OrderByDescending(k => k.Value).Take(3).Select(k => $"{k.Key} ({k.Value}×)")) };
        if (s.Rail) NzFinish(best, s);
        _nzLog = $"islands {A.Index + 1}+{B.Index + 1}: {cr.Count} crossings tried" + (reasons.Count > 0 ? "; refused: " + string.Join("; ", reasons.OrderByDescending(k => k.Value).Take(3).Select(k => $"{k.Key} ({k.Value}×)")) : "");
        return best;
    }

    // rail nodes + prefab boxes of the chosen plan
    void NzFinish(NzPlan pl, NzSettings s)
    {
        pl.Rail.Clear();
        pl.Rail.AddRange(pl.ConnA);
        int nseg = System.Math.Max(1, Mathf.CeilToInt(pl.TrenchLen / 7.5f));
        for (int k = 1; k < nseg; k++) pl.Rail.Add(NzAxis3(pl, pl.U0 + pl.TrenchLen * k / nseg));
        for (int k = pl.ConnB.Count - 1; k >= 0; k--) pl.Rail.Add(pl.ConnB[k]);
        IslandLinkRailCurvesSmooth(pl, s);   // IslandLinkRailCurves.cs: vertical curves, trench profile and land routes follow
        // segments
        float hw = s.Width * 0.5f;
        int ia = NzIdx(pl, pl.U0), ib = NzIdx(pl, pl.U1);
        float yaw = Mathf.RadToDeg(Mathf.Atan2(-pl.Dir.Y, pl.Dir.X));
        var side = new Vector2(-pl.Dir.Y, pl.Dir.X);
        pl.Boxes.Clear(); pl.Covered = 0;
        int nb = System.Math.Max(1, Mathf.CeilToInt((pl.U1 - pl.U0) / NzSeg));
        for (int k = 0; k < nb; k++)
        {
            float ua = pl.U0 + (pl.U1 - pl.U0) * k / nb, ub = pl.U0 + (pl.U1 - pl.U0) * (k + 1) / nb;
            int ja = NzIdx(pl, ua), jb = NzIdx(pl, ub);
            float ya = NzY(pl, ua), yb = NzY(pl, ub), hl = ub - ua;
            float slope = (yb - ya) / hl, alpha = Mathf.Atan(slope), ca = Mathf.Cos(alpha);
            float len = hl / ca + 1.2f;   // overlap with the neighbours
            bool cov = false; float topRel = 0f, sideRel = 0f, botRel = 2f, minY = float.MaxValue, ylMax = 0f;
            for (int i = ja; i <= jb; i++)
            {
                float yl = pl.Ys[i] - Mathf.Lerp(ya, yb, Mathf.Clamp((pl.Us[i] - ua) / hl, 0, 1));   // ≈ 0: the profile is straight within a segment
                if (NzCovered(pl, i)) { cov = true; topRel = Mathf.Max(topRel, NzRoofTop(pl, i) - pl.Ys[i] + yl); }
                ylMax = Mathf.Max(ylMax, yl);   // link42: floor above the chord (crest) lifts the roof, no pinch
                sideRel = Mathf.Max(sideRel, pl.NatSideMax[i] - pl.Ys[i] + yl);
                botRel = Mathf.Max(botRel, pl.Ys[i] - pl.NatMin[i] + 1f);
                minY = Mathf.Min(minY, pl.Ys[i]);
            }
            float laneRel = float.MaxValue;   // link42: a slab over the edge of the ship lane stays under −8 m where the sea is deeper (ends + overlap included)
            for (int i = System.Math.Max(0, ja - 1); i <= System.Math.Min(pl.Us.Length - 1, jb + 1); i++)
                if (pl.NatMin[i] < -NzShip) laneRel = Mathf.Min(laneRel, -NzShip - (ya + slope * (pl.Us[i] - ua)) - Mathf.Abs(slope) * 0.6f);
            var mid2 = pl.M + pl.Dir * ((ua + ub) * 0.5f);
            var mid = new Vector3(mid2.X, (ya + yb) * 0.5f, mid2.Y);
            var rot = RtlYawRoll(yaw, Mathf.RadToDeg(alpha));
            // local frame: X along the slope, Y perpendicular (≈ up), Z across; vertical heights → ×cos(α)
            Vector3 L(float y, float z) => mid + new Vector3(0, y / ca, 0) + new Vector3(side.X, 0, side.Y) * z;
            if (cov)
            {
                float rb = NzClear + ylMax, t = Mathf.Max(NzRoof, Mathf.Min(topRel, laneRel) - rb);
                pl.Boxes.Add(new NzBox { Kind = "roof", Path = NzCube, Pos = L(rb + t * 0.5f, 0), Rot = rot, Scale = new Vector3(len, t * ca, s.Width + 2 * NzWall) });
                pl.Covered += hl;
                topRel = rb + t;
            }
            else topRel = Mathf.Max(sideRel + 0.5f, 0f);
            if (cov || sideRel > 0.8f)
            {
                float h = topRel + botRel;
                foreach (float sg in new[] { -1f, 1f })
                    pl.Boxes.Add(new NzBox { Kind = "wall", Path = NzCube, Pos = L((topRel - botRel) * 0.5f, sg * (hw + NzWall * 0.5f)), Rot = rot, Scale = new Vector3(len, h * ca, NzWall) });
            }
            if (minY < 1.5f)
            {
                float top = cov ? NzClear + NzRoof * 0.5f : Mathf.Max(1.5f - minY, 2f);
                pl.Boxes.Add(new NzBox { Kind = "water", Path = NzWater, Pos = L((top - 1f) * 0.5f, 0), Rot = rot, Scale = new Vector3(len, (top + 1f) * ca, s.Width + 2f) });
            }
        }
    }

    // ---------------------------------------------------------------- terrain
    SculptOp NzHeightOp(NzPlan pl, NzSettings s)
    {
        if (_heightRaw == null) return null;
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        var want = new Dictionary<int, float>(); var near = new Dictionary<int, float>();   // texel → target, distance to the rail it follows
        float Cur(int i) => YOff + _heightRaw[i] / 32766f * MaxH;
        var side = new Vector2(-pl.Dir.Y, pl.Dir.X);
        float hw = s.Width * 0.5f + NzWall - 1.5f;   // link42: floor carried under the walls (was +1 m): the Train Test's 4-texel terrain saw the natural ground 4 m off the rail
        // connectors first (the trench overrides where they meet): 3 m flat, faded out to 15 m, nearest segment wins
        void Conn(List<Vector3> pts)
        {
            const float rin = 3f, rout = 15f;
            for (int k = 0; k + 1 < pts.Count; k++)
            {
                var a = pts[k]; var b = pts[k + 1];
                float x0 = Mathf.Min(a.X, b.X) - rout, x1 = Mathf.Max(a.X, b.X) + rout, z0 = Mathf.Min(a.Z, b.Z) - rout, z1 = Mathf.Max(a.Z, b.Z) + rout;
                int c0 = System.Math.Max(0, (int)((x0 + half) / mps)), c1 = System.Math.Min(res - 1, (int)((x1 + half) / mps) + 1);
                int r0 = System.Math.Max(0, (int)((-z1 + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-z0 + half) / mps) + 1);
                var a2 = new Vector2(a.X, a.Z); var ab = new Vector2(b.X - a.X, b.Z - a.Z);
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        var w = new Vector2(-half + c * mps, half - r * mps);
                        float t = Mathf.Clamp((w - a2).Dot(ab) / Mathf.Max(1e-4f, ab.LengthSquared()), 0, 1);
                        float d = (a2 + ab * t - w).Length();
                        if (d > rout) continue;
                        float y = Mathf.Lerp(a.Y, b.Y, t) - 0.125f;
                        int i = r * res + c;
                        float nat = Cur(i), wgt = d <= rin ? 1f : 1f - Mathf.SmoothStep(0f, 1f, (d - rin) / (rout - rin));
                        float tgt = Mathf.Lerp(nat, y, wgt);
                        if (near.TryGetValue(i, out var nd) && nd <= d) continue;   // the nearest stretch of rail decides
                        want[i] = tgt; near[i] = d;
                    }
            }
        }
        Conn(pl.ConnA); Conn(pl.ConnB);
        {
            var a = pl.M + pl.Dir * pl.U0; var b = pl.M + pl.Dir * pl.U1;
            var cs = new[] { a + side * hw, a - side * hw, b + side * hw, b - side * hw };
            int c0 = System.Math.Max(0, (int)((cs.Min(p => p.X) + half) / mps) - 1), c1 = System.Math.Min(res - 1, (int)((cs.Max(p => p.X) + half) / mps) + 1);
            int r0 = System.Math.Max(0, (int)((-cs.Max(p => p.Y) + half) / mps) - 1), r1 = System.Math.Min(res - 1, (int)((-cs.Min(p => p.Y) + half) / mps) + 1);
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    var w = new Vector2(-half + c * mps, half - r * mps) - pl.M;
                    float u = w.Dot(pl.Dir), v = w.Dot(side);
                    if (u < pl.U0 || u > pl.U1 || Mathf.Abs(v) > hw) continue;
                    want[r * res + c] = NzY(pl, u) - 0.125f;
                }
        }
        var idx = new List<int>(); var olds = new List<short>(); var news = new List<short>();
        int mi = int.MaxValue, ma = int.MinValue, mj = int.MaxValue, mb = int.MinValue;
        foreach (var kv in want)
        {
            short nv = (short)System.Math.Clamp((kv.Value - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
            if (nv == _heightRaw[kv.Key]) continue;
            idx.Add(kv.Key); olds.Add(_heightRaw[kv.Key]); news.Add(nv);
            int r = kv.Key / res, c = kv.Key % res;
            mi = System.Math.Min(mi, r); ma = System.Math.Max(ma, r); mj = System.Math.Min(mj, c); mb = System.Math.Max(mb, c);
        }
        if (idx.Count == 0) return null;
        int sc = Step * Chunk, m2 = 2 * Step;
        return new SculptOp(this, idx.ToArray(), olds.ToArray(), news.ToArray(),
            System.Math.Clamp((mi - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((ma + m2) / sc, 0, _chunksX - 1),
            System.Math.Clamp((mj - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((mb + m2) / sc, 0, _chunksX - 1));
    }

    // ---------------------------------------------------------------- build (one undo step)
    List<Inst> _nzLastBuilt = new(); PD _nzLastPath; NzPlan _nzLastPlan;

    async Task<string> NzBuild(NzPlan pl, NzSettings s, bool ui)
    {
        if (world == null || bundles == null || _world == null) return "no map";
        if (pl == null || !pl.Ok) return "nothing to build";
        var ops = new List<IUndoable>(); var made = new List<Inst>();
        int gid = s.Group ? ++_groupCounter : 0;
        var notes = new List<string>();
        Busy b = ui ? BusyBegin("Building island link", true) : null;
        PD rail = null; int removed = 0; TsSnap snapNz = null;
        try
        {
            RtlPrepObstacles();
            var decor = new List<RtlObs>();
            if (s.Rail && pl.Rail.Count >= 2)
            {
                var clip = NzTrenchClip(pl, s, decor);
                if (clip != null) return "not built: " + clip;
                foreach (var c in new[] { new NzConn { Pts = pl.ConnA, J = pl.JA }, new NzConn { Pts = pl.ConnB, J = pl.JB } }) { var cw = NzConnClip(c, decor); if (cw != null) return "not built: " + cw; }
                var hop = NzHeightOp(pl, s);
                if (hop != null) { snapNz = TsBeginAround(pl.Rail, s.Width + 30f); hop.DoRedo(); ops.Add(hop); }
                if (ui) { BusyReport(b, 0.2f, "rail"); await BusyYield(b); }
                // the rail path (after the ground so its mesh lies on the new floor)
                rail = PedDefaultPath("Rail");
                rail.name = PedNextName("Rail"); rail.hierarchy = 1; rail.start = false; rail.end = false;
                rail.nodes = pl.Rail.Select(p => new VD(p.X, p.Y, p.Z)).ToArray();
                _world.paths.Add(rail);
                var pv = MakePathViz(rail, _world.paths.Count - 1);
                ops.Add(new NewPathOp(this, pv));
                var lastBefore = _undoTop > 0 ? _undoStack[_undoTop - 1] : null;
                ApplyPathToTerrain(pv, false, true, true, true);   // splat + Rail topology like a rail path
                if (_undoTop > 0 && _undoStack[_undoTop - 1] != lastBefore) { var op = _undoStack[_undoTop - 1]; _undoStack.RemoveAt(_undoTop - 1); _undoTop--; ops.Add(op); }
                if (ui) { BusyReport(b, 0.4f, "roof, walls, water"); await BusyYield(b); }
                var items = pl.Boxes.Select(x => (x.Path, x.Pos, x.Rot, x.Scale)).ToList();
                if (!await RtlPlaceItemsQ(items, gid, null, false, ops, made)) return "cancelled";
            }
            if (s.Zip)
            {
                if (pl.Zip == null || pl.Zip.Why != null) notes.Add("zip lines: " + (pl.Zip?.Why ?? "not planned"));
                else
                {
                    var zi = new List<(string, Vector3, GQuat, Vector3)> { (pl.Zip.PathA, pl.Zip.PosA, RtlYawRoll(pl.Zip.YawA, 0), Vector3.One), (pl.Zip.PathB, pl.Zip.PosB, RtlYawRoll(pl.Zip.YawB, 0), Vector3.One) };
                    var zm = new List<Inst>();
                    if (await RtlPlaceItemsQ(zi, gid, null, false, ops, zm)) { made.AddRange(zm); _nzZipInsts = zm; }
                    foreach (var p in new[] { pl.Zip.PosA, pl.Zip.PosB })
                        foreach (var o in RtlObsNear(p.X - 8, p.Z - 8, p.X + 8, p.Z + 8)) if (o.Decor) decor.Add(o);
                }
            }
            foreach (var o in decor.Distinct())
            {
                if (o.Ins.Deleted || o.Ins.Node == null || made.Contains(o.Ins)) continue;
                var parent = o.Ins.Node.GetParent() as Node3D ?? world;
                var dop = new DeleteOp(this, o.Ins, parent); dop.DoRedo(); ops.Add(dop); removed++;
            }
            if (snapNz != null) removed += TsSettle(snapNz, made.ToHashSet(), ops).deleted;   // gen41: left floating / buried by the trench
            if (gid != 0 && made.Count > 1) _customGroupNames[gid] = "island link";
            if (ops.Count == 0) return "nothing built" + (notes.Count > 0 ? ": " + string.Join("; ", notes) : "");
            Push(new CompositeOp($"island link ({made.Count} prefabs)", ops));
            _nzLastBuilt = made; _nzLastPath = rail; _nzLastPlan = pl;
        }
        finally { if (ui) BusyEnd(b); }
        var parts = new List<string>();
        if (rail != null)
            parts.Add($"rail '{rail.name}' {pl.TrenchLen + pl.ConnLen:0} m ({pl.TrenchLen:0} m trench, {pl.Covered:0} m covered, floor {-pl.Ys.Where((y, i) => pl.Us[i] >= pl.U0 && pl.Us[i] <= pl.U1).Min():0} m below the sea) joining '{pl.JA.Path.name}' and '{pl.JB.Path.name}'; at least {pl.MinWater:0.#} m of water over the roof (was {pl.MinWaterBefore:0.#} m)");
        if (s.Zip && pl.Zip != null && pl.Zip.Why == null) parts.Add($"zip lines: 2 power line platforms {pl.Zip.Span:0} m apart");
        if (removed > 0) parts.Add($"{removed} trees / rocks removed");
        string r = $"island link {pl.A + 1}–{pl.B + 1}: " + string.Join(", ", parts) + (notes.Count > 0 ? ". " + string.Join(". ", notes) : "");
        GD.Print("[islandlink] " + r);
        return r;
    }

    // whole run: islands, search (worker), zip spots, build
    async Task<string> NzRun(NzSettings s, bool ui, bool build)
    {
        if (world == null || bundles == null || _heightRaw == null) return "no map";
        _nzIslands = NzFindIslands();
        RtlPrepObstacles();
        if (s.Zip) NzZipPrep();
        Busy b = ui ? BusyBegin("Island link: searching", true) : null;
        NzPlan pl;
        try { pl = await Task.Run(() => NzSearch(s, () => b?.Cancelled ?? false, (f, t) => { if (b != null) BusyReport(b, f, t); })); }
        finally { if (ui) BusyEnd(b); }
        if (!pl.Ok) { _nzPreview = pl; return "not possible: " + pl.Why; }
        if (s.Zip) pl.Zip = NzZipPlan(pl, s);
        _nzPreview = pl;
        if (!s.Rail && pl.Zip?.Why != null) return "not possible: zip lines: " + pl.Zip.Why;
        if (!build)
            return $"found: islands {pl.A + 1}–{pl.B + 1}" + (s.Rail ? $", trench {pl.TrenchLen:0} m ({pl.Covered:0} m covered), land rails {pl.ConnLen:0} m to '{pl.JA.Path.name}' and '{pl.JB.Path.name}', {pl.MinWater:0.#} m of water left over the roof" : "")
                + (s.Zip ? (pl.Zip?.Why == null ? $", zip line {pl.Zip.Span:0} m" : ", zip lines: " + pl.Zip.Why) : "");
        return await NzBuild(pl, s, ui);
    }
    NzPlan _nzPreview;
}
