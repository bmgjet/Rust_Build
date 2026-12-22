using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using ASM = AssetStudio.Mesh;
using UTransform = AssetStudio.Transform;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GQuat = Godot.Quaternion;

namespace RustBuild;

// Road tunnel generator (Tools ▸ Generation ▸ Road Tunnel Generator). Joins two places (or the biggest islands) with an
// underground road built from the game's road tunnel pieces (assets/content/structures/road_tunnels, double = 2 lanes):
//   • str_a_36m straight, slope_a_72m (+6 m), slope_b_72m (+9 m), bend_a_36m (90° bend, 36 m radius: 36 m on, 36 m
//     to the side), exit_a_36m (portal: headwall + wing walls at its pivot, 36 m of buried hump roof behind it).
//     Pivot = one end at local z 0 facing +z; the far end is at z -36 / -72 (bend: x -36, z -36 facing -x). The pieces
//     carry no socket components; the ends were measured from the meshes (13 m wide, ceiling 7.5 m; exit roof up to 11 m).
//   • the roofs are single sided (drawn from inside only), so a piece above the ground is a see-through hole players
//     can fall into: every piece's roof (rasterised from its mesh) must stay under the ground by the minimum cover.
// Layout: entry portal → straight runs (36 m cells) with 90° bends → exit portal. Horizontal positions are fixed by the
// route shape (slopes are 2 cells long), the floor heights come from a DP over the cells (flat / ±6 / ±9 m per slope)
// that keeps every roof under the terrain or seabed. Near the portals the ground is fitted: a road apron at floor height
// in front of the headwall, the buried hump (and the cells next to the portals, up to "max raise") covered, terrain holes
// (alpha) only under the cover slab, cubes and quarry rocks over the middle, Road / Roadside topology, roads (RoadTunnelPortals*.cs).
// Maths in Unity space (x east, y up, z north); Godot z = -Unity z.
public partial class Main
{
    const string RtlRoot = "assets/content/structures/road_tunnels/road_tunnel_double_";
    const float RtlCell = 36f, RtlExitLen = 36f;

    sealed class RtlEnd { public Vector3 P, N; }
    sealed class RtlPiece { public string Key, Path; public RtlEnd A, B; public List<Vector3> Roof = new(), Coarse = new(); public Dictionary<(int, int), float> RoofMap = new(), CeilMap = new(); public List<Aabb> Trig = new(); public Aabb Bb; }
    sealed class RtlPlaced { public RtlPiece P; public Vector3 Pos; public float Yaw; public string Kind; public int Cell = -1; public float ApronEnd = 18f, ApronDir = 1f; public Dictionary<int, (short old, short cut)> ApronCut; }
    public sealed class RtlSettings
    {
        public int Islands = 2, PerPair = 1, Seed = 1;
        public float Cover = 4f, MaxRaise = 12f, MaxCut = 12f, MaxLen = 4000f;
        public bool Rocks = true, Terrain = true, Topology = true, Group = true, Roads = true;
        public float RockDensity = 1f; public int RockStyle;   // RoadTunnelRocks.cs
        public RtlSettings Clone() => (RtlSettings)MemberwiseClone();
    }
    // a solved tunnel: entry outer point A (y = floor), heading into the tunnel Psi, route tokens (0 straight cell,
    // +1 right bend, -1 left bend) and the pieces
    sealed class RtlPlan
    {
        public Vector3 A, B; public float Psi, ExitPsi; public List<int> Tokens = new();
        public readonly List<RtlPlaced> Items = new();
        public float Cost, Raise, MinCover = float.MaxValue; public int Slopes; public string Why;
        public bool Ok => Why == null;
    }

    readonly Dictionary<string, RtlPiece> _rtlPieces = new();

    RtlPiece RtlGet(string key)
    {
        if (_rtlPieces.TryGetValue(key, out var have)) return have;
        string path = key switch { "str" => RtlRoot + "str_a_36m.prefab", "slope_a" => RtlRoot + "slope_a_72m.prefab", "slope_b" => RtlRoot + "slope_b_72m.prefab",
                                   "bend" => RtlRoot + "bend_a_36m.prefab", _ => RtlRoot + "exit_a_36m.prefab" };
        var go = ResolveDataGo(path);
        if (go == null) return null;
        var z = new Vector3(0, 0, 1);
        var pc = new RtlPiece { Key = key, Path = path, A = new RtlEnd { P = Vector3.Zero, N = z } };
        pc.B = key switch
        {
            "slope_a" => new RtlEnd { P = new Vector3(0, 6, -72), N = -z }, "slope_b" => new RtlEnd { P = new Vector3(0, 9, -72), N = -z },
            "bend" => new RtlEnd { P = new Vector3(-36, 0, -36), N = new Vector3(-1, 0, 0) }, _ => new RtlEnd { P = new Vector3(0, 0, -36), N = -z },
        };
        RtlMeasureRoof(go, pc);
        if (pc.Roof.Count == 0) { GD.PrintErr($"[roadtunnel] {path}: no mesh to measure"); return null; }
        if (key == "exit") RtlMeasureTriggers(go, pc);   // RoadTunnelPortals.cs
        _rtlPieces[key] = pc;
        return pc;
    }

    // Top surface of the piece: every triangle of its road_tunnel_* LOD0 mesh rasterised into 1 m cells (highest point);
    // Coarse = 3 m cells for the route search.
    void RtlMeasureRoof(GameObject root, RtlPiece pc)
    {
        var top = pc.RoofMap;
        Vector3 mn = new(1e9f, 1e9f, 1e9f), mx = -mn;
        void Walk(GameObject g, Transform3D parent, int d)
        {
            if (g == null || d > 4) return;
            g.EnsureLinks();
            var t = g.m_Transform; var xf = parent;
            if (d > 0 && t != null)
            {
                var q = t.m_LocalRotation; var p = t.m_LocalPosition; var s = t.m_LocalScale;
                xf = parent * new Transform3D(new Basis(new GQuat(q.X, q.Y, q.Z, q.W).Normalized()).ScaledLocal(new Vector3(s.X, s.Y, s.Z)), new Vector3(p.X, p.Y, p.Z));
            }
            if (!g.m_IsActive && d > 0) return;
            if (GoMesh(g, out ASM m) && m.m_Name.StartsWith("road_tunnel") && m.m_Vertices != null && m.m_Indices != null)
            {
                var v = m.m_Vertices; int n = m.m_VertexCount;
                Vector3 V(int i) => xf * new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]);
                for (int i = 0; i + 2 < m.m_Indices.Count; i += 3)
                {
                    int i0 = (int)m.m_Indices[i], i1 = (int)m.m_Indices[i + 1], i2 = (int)m.m_Indices[i + 2];
                    if (i0 >= n || i1 >= n || i2 >= n) continue;
                    var a = V(i0); var b = V(i1); var c = V(i2);
                    mn = mn.Min(a).Min(b).Min(c); mx = mx.Max(a).Max(b).Max(c);
                    float len = Mathf.Max((b - a).Length(), Mathf.Max((c - a).Length(), (c - b).Length()));
                    int k = System.Math.Clamp((int)Mathf.Ceil(len / 0.6f), 1, 200);
                    for (int u = 0; u <= k; u++)
                        for (int w = 0; w <= k - u; w++)
                        {
                            var p = a + (b - a) * (u / (float)k) + (c - a) * (w / (float)k);
                            var key = ((int)Mathf.Floor(p.X), (int)Mathf.Floor(p.Z));
                            if (!top.TryGetValue(key, out float y) || p.Y > y) top[key] = p.Y;
                        }
                }
            }
            if (t != null)
                foreach (var cr in t.m_Children)
                    if (cr.TryGet(out UTransform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, xf, d + 1);
        }
        Walk(root, Transform3D.Identity, 0);
        pc.Bb = new Aabb(mn, mx - mn);
        foreach (var kv in top) pc.Roof.Add(new Vector3(kv.Key.Item1 + 0.5f, kv.Value, kv.Key.Item2 + 0.5f));
        var coarse = new Dictionary<(int, int), Vector3>();
        foreach (var p in pc.Roof)
        {
            var key = ((int)Mathf.Floor(p.X / 3f), (int)Mathf.Floor(p.Z / 3f));
            if (!coarse.TryGetValue(key, out var have) || p.Y > have.Y) coarse[key] = new Vector3(key.Item1 * 3 + 1.5f, p.Y, key.Item2 * 3 + 1.5f);
        }
        pc.Coarse = coarse.Values.ToList();
    }

    static float RtlPhi(Vector3 n) => Mathf.RadToDeg(Mathf.Atan2(n.X, n.Z));
    static Vector3 RtlRot(Vector3 v, float deg) { float r = Mathf.DegToRad(deg), c = Mathf.Cos(r), s = Mathf.Sin(r); return new Vector3(v.X * c + v.Z * s, v.Y, -v.X * s + v.Z * c); }
    static Vector3 RtlDir(float psi) { float r = Mathf.DegToRad(psi); return new Vector3(Mathf.Sin(r), 0, Mathf.Cos(r)); }

    // joins a piece at point p travelling along f, entering through end A (inB false) or B; returns the far end + heading
    static RtlPlaced RtlAttach(RtlPiece pc, bool inB, Vector3 p, Vector3 f, out Vector3 np, out Vector3 nf, string kind)
    {
        var ein = inB ? pc.B : pc.A; var eout = inB ? pc.A : pc.B;
        float yaw = RtlPhi(-f) - RtlPhi(ein.N);
        var pos = p - RtlRot(ein.P, yaw);
        np = pos + RtlRot(eout.P, yaw); nf = RtlRot(eout.N, yaw).Normalized();
        return new RtlPlaced { P = pc, Pos = pos, Yaw = yaw, Kind = kind };
    }

    // ground (terrain / seabed) at a Unity point; far below outside the map so nothing is routed there
    float RtlGround(float x, float z)
    {
        float half = _heightSize * 0.5f - 4f;
        if (_heightRaw == null || Mathf.Abs(x) > half || Mathf.Abs(z) > half) return -1e5f;
        return HeightAt(x, -z);
    }

    // minimum over the piece's roof of (ground - roof height)
    float RtlClear(RtlPlaced it, bool full = false)
    {
        float m = float.MaxValue;
        foreach (var r in full ? it.P.Roof : it.P.Coarse)
        {
            if (it.Kind == "exit" && r.Z > RtlSplitZ - RtlBlockBack + 1.5f) continue;   // the front half stands in the open, the middle under the cover slab (RoadTunnelPortals.cs)
            var w = it.Pos + RtlRot(r, it.Yaw);
            float g = RtlGround(w.X, w.Z);
            if (!full)   // 3 m cell: lowest ground of its corners too
                foreach (var (dx, dz) in new[] { (-1.5f, -1.5f), (1.5f, -1.5f), (-1.5f, 1.5f), (1.5f, 1.5f) })
                { var q = it.Pos + RtlRot(r + new Vector3(dx, 0, dz), it.Yaw); g = Mathf.Min(g, RtlGround(q.X, q.Z)); }
            m = Mathf.Min(m, g - w.Y);
        }
        return m;
    }

    // ---- route solving ----
    // tokens: 0 = straight 36 m cell, +1 right bend, -1 left bend. Returns a plan (Why set when no valid profile exists).
    RtlPlan RtlSolve(Vector3 A, float psi, List<int> tokens, RtlSettings s)
    {
        var plan = new RtlPlan { A = A, Psi = psi, Tokens = tokens };
        var pStr = RtlGet("str"); var pA = RtlGet("slope_a"); var pB = RtlGet("slope_b"); var pBend = RtlGet("bend"); var pExit = RtlGet("exit");
        if (pStr == null || pA == null || pB == null || pBend == null || pExit == null) { plan.Why = "road tunnel pieces not found in the game files"; return plan; }
        float floorA = A.Y;   // ground at the entrance; the portal floor may be cut up to MaxCut below it (approach ramp)
        var f0 = RtlDir(psi);
        var entry = RtlAttach(pExit, false, new Vector3(A.X, 0, A.Z), f0, out var p, out var f, "exit");
        int N = tokens.Count;
        // horizontal pass: in-point and heading of every cell; option clearances (in-end at height 0)
        var inP = new Vector3[N + 1]; var inF = new Vector3[N + 1];
        var M = new float[N, 5];   // 0 flat, 1 slope_a up, 2 slope_a down, 3 slope_b up, 4 slope_b down
        for (int i = 0; i < N; i++)
        {
            inP[i] = p; inF[i] = f;
            if (tokens[i] == 0)
            {
                M[i, 0] = RtlClear(RtlAttach(pStr, false, p, f, out _, out _, ""));
                if (i + 1 < N && tokens[i + 1] == 0)
                {
                    M[i, 1] = RtlClear(RtlAttach(pA, false, p, f, out _, out _, "")); M[i, 2] = RtlClear(RtlAttach(pA, true, p, f, out _, out _, ""));
                    M[i, 3] = RtlClear(RtlAttach(pB, false, p, f, out _, out _, "")); M[i, 4] = RtlClear(RtlAttach(pB, true, p, f, out _, out _, ""));
                }
                else M[i, 1] = M[i, 2] = M[i, 3] = M[i, 4] = float.NaN;
                RtlAttach(pStr, false, p, f, out p, out f, "");
            }
            else
            {
                M[i, 0] = RtlClear(RtlAttach(pBend, tokens[i] < 0, p, f, out _, out _, ""));
                M[i, 1] = M[i, 2] = M[i, 3] = M[i, 4] = float.NaN;
                RtlAttach(pBend, tokens[i] < 0, p, f, out p, out f, "");
            }
        }
        inP[N] = p; inF[N] = f;
        var exitIt = RtlAttach(pExit, true, p, f, out var bOut, out var g, "exit");
        plan.B = new Vector3(bOut.X, 0, bOut.Z); plan.ExitPsi = RtlPhi(g);
        float groundB = RtlGround(bOut.X, bOut.Z);
        if (groundB < RtlSeaFloor || floorA < RtlSeaFloor) { plan.Why = "an entrance would be at or below sea level"; return plan; }   // RoadTunnelSeaLevel.cs
        // DP over (cell, level): floor = floorA + 3·level
        const int Lmin = -160, Lmax = 80, LN = Lmax - Lmin + 1;
        var cost = new float[N + 1, LN]; var from = new int[N + 1, LN]; var opt = new byte[N + 1, LN];
        for (int i = 0; i <= N; i++) for (int l = 0; l < LN; l++) cost[i, l] = float.MaxValue;
        for (int d = 0; d * 3f <= s.MaxCut + 0.01f && floorA - d * 3f >= RtlSeaFloor; d++) cost[0, -Lmin - d] = d * 3f * 0.35f;   // portal floors stay above the sea
        // a cell next to a portal may lack cover (the build raises the ground over it, up to MaxRaise); others may not
        bool Allowed(int i, float clear, out float pen)
        {
            pen = 0;
            float deficit = s.Cover - clear;
            if (deficit <= 0) return true;
            bool nearPortal = i <= 1 || i >= N - 2;
            if (!nearPortal || deficit > s.MaxRaise) return false;
            pen = deficit * 0.25f;
            return true;
        }
        int[] dyOf = { 0, 2, -2, 3, -3 };
        for (int i = 0; i < N; i++)
            for (int l = 0; l < LN; l++)
            {
                float c0 = cost[i, l];
                if (c0 == float.MaxValue) continue;
                float floor = floorA + 3f * (l + Lmin);
                for (int o = 0; o < 5; o++)
                {
                    float mm = M[i, o];
                    if (float.IsNaN(mm)) continue;
                    if (!Allowed(o == 0 ? i : (i <= 1 ? i : i + 1), mm - floor, out float pen)) continue;
                    int ni = o == 0 ? i + 1 : i + 2, nl = l + dyOf[o];
                    if (nl < 0 || nl >= LN) continue;
                    float nc = c0 + (o == 0 ? 1f : 2.3f) + pen;
                    if (nc < cost[ni, nl]) { cost[ni, nl] = nc; from[ni, nl] = l; opt[ni, nl] = (byte)o; }
                }
            }
        int best = -1; float bc = float.MaxValue;
        for (int l = 0; l < LN; l++)
        {
            if (cost[N, l] == float.MaxValue) continue;
            float fb = floorA + 3f * (l + Lmin);
            if (fb > groundB + 2.01f || fb < groundB - s.MaxCut - 1.51f || fb < RtlSeaFloor) continue;
            float c = cost[N, l] + Mathf.Max(0, groundB - fb) * 0.35f + Mathf.Max(0, fb - groundB) * 0.6f;
            if (c < bc) { bc = c; best = l; }
        }
        if (best < 0)
        {
            bool anyEnd = Enumerable.Range(0, LN).Any(l => cost[N, l] < float.MaxValue);
            plan.Why = anyEnd ? "the exit is too high or too low for whole slope pieces" : "no way to keep the tunnel under the ground (sea or ground too shallow, or too short to get deep enough)";
            return plan;
        }
        var steps = new List<(int i, int o, int l)>();
        for (int i = N, l = best; i > 0;)
        {
            int o = opt[i, l], pl = from[i, l];
            int pi = o == 0 ? i - 1 : i - 2;
            steps.Add((pi, o, pl)); i = pi; l = pl;
        }
        steps.Reverse();
        plan.Cost = bc;
        float portalA = floorA + 3f * ((steps.Count > 0 ? steps[0].l : best) + Lmin);
        entry.Pos.Y = portalA; plan.A = new Vector3(A.X, portalA, A.Z);
        plan.Items.Add(entry);
        foreach (var (i, o, l) in steps)
        {
            float floor = floorA + 3f * (l + Lmin);
            var pp = new Vector3(inP[i].X, floor, inP[i].Z);
            RtlPlaced it;
            if (tokens[i] != 0) it = RtlAttach(pBend, tokens[i] < 0, pp, inF[i], out _, out _, "bend");
            else if (o == 0) it = RtlAttach(pStr, false, pp, inF[i], out _, out _, "straight");
            else { it = RtlAttach(o <= 2 ? pA : pB, o == 2 || o == 4, pp, inF[i], out _, out _, "slope"); plan.Slopes++; }
            it.Cell = i;
            plan.Items.Add(it);
        }
        float floorB = floorA + 3f * (best + Lmin);
        exitIt.Pos.Y = floorB; exitIt.Cell = N;
        RtlApron(entry, s); RtlApron(exitIt, s);   // RoadTunnelPortals.cs: the approach length counts for the clip check
        plan.Items.Add(exitIt);
        plan.B = new Vector3(bOut.X, floorB, bOut.Z);
        foreach (var it in plan.Items)
        {
            float c = RtlClear(it);
            if (it.Kind != "exit") plan.MinCover = Mathf.Min(plan.MinCover, c);
            float need = it.Kind == "exit" ? RtlCoverP : s.Cover;
            if (c < need) plan.Raise += need - c;
        }
        plan.Why = RtlSeaWhy(plan) ?? RtlClipWhy(plan);   // RoadTunnelSeaLevel.cs: never at or below sea level; RoadTunnelPortals.cs: monuments, structures, other tunnels, rails
        return plan;
    }

    // ---- route shapes in the entry frame (cells of 36 m): exit outer point = A + u·f0 + v·r (r = right of f0) ----
    //   straight: v = 0, u = 36(n + 2); one bend (exit faces sideways): u = 36(n1 + 2), |v| = 36(n2 + 2);
    //   two bends (exit faces on): u = 36(n1 + n3 + 4), |v| = 36(n2 + 2)
    static List<int> RtlTokens(int shape, int side, int n1, int n2, int n3)
    {
        var t = new List<int>();
        t.AddRange(Enumerable.Repeat(0, System.Math.Max(0, n1)));
        if (shape == 0) return t;
        t.Add(side); t.AddRange(Enumerable.Repeat(0, System.Math.Max(0, n2)));
        if (shape == 2) { t.Add(-side); t.AddRange(Enumerable.Repeat(0, System.Math.Max(0, n3))); }
        return t;
    }

    // route ending at lattice point (i, j) of the entry frame; faceOn: exit facing the way in (else sideways). null = none.
    RtlPlan RtlSolveLattice(Vector3 A, float psi, int i, int j, bool faceOn, RtlSettings s)
    {
        if (j == 0) return i < 2 ? null : RtlSolve(A, psi, RtlTokens(0, 0, i - 2, 0, 0), s);
        int side = j > 0 ? 1 : -1, aj = System.Math.Abs(j);
        if (aj < 2) return null;
        if (!faceOn) return i < 2 ? null : RtlSolve(A, psi, RtlTokens(1, side, i - 2, aj - 2, 0), s);
        if (i < 4) return null;
        int tot = i - 4;
        RtlPlan best = null;
        foreach (int n1 in new SortedSet<int> { tot / 2, 0, tot, tot / 4, 3 * tot / 4 })
        {
            var pl = RtlSolve(A, psi, RtlTokens(2, side, n1, aj - 2, tot - n1), s);
            if (best == null || (pl.Ok && (!best.Ok || pl.Cost < best.Cost))) best = pl;
        }
        return best;
    }

    // ---- terrain fitting at the portals + cover over the pieces that need it ----
    // Raise (cones of ~40° from every roof cell that lacks cover), then the road apron in front of each headwall.
    SculptOp RtlHeightOp(List<RtlPlan> plans, RtlSettings s)
    {
        if (_heightRaw == null) return null;
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        var want = new Dictionary<int, float>();   // texel → height (Unity y)
        float Cur(int i) => YOff + _heightRaw[i] / 32766f * MaxH;
        var portals = plans.SelectMany(p => p.Items.Where(t => t.Kind == "exit")).ToList();
        void Raise(float x, float z, float t, float rad)
        {
            int c0 = System.Math.Max(0, (int)((x - rad + half) / mps)), c1 = System.Math.Min(res - 1, (int)((x + rad + half) / mps) + 1);
            int r0 = System.Math.Max(0, (int)((-z - rad + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-z + rad + half) / mps) + 1);
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    float wx = -half + c * mps, wz = -(-half + r * mps);
                    float d = Mathf.Sqrt((wx - x) * (wx - x) + (wz - z) * (wz - z));
                    float h = t - Mathf.Max(0, d - 0.75f) * 0.85f;
                    if (InFront(wx, wz) || portals.Any(p => RtlFrontZone(p, wx, wz))) continue;   // the approach and the open front half are shaped below
                    int i = r * res + c;
                    float have = want.TryGetValue(i, out var hv) ? hv : Cur(i);
                    if (h > have) want[i] = h;
                }
        }
        bool InFront(float x, float z)
        {
            foreach (var it in portals)
            {
                var l = RtlRot(new Vector3(x - it.Pos.X, 0, z - it.Pos.Z), -it.Yaw);
                if (l.Z > 0.3f && l.Z < 120f && Mathf.Abs(l.X) < 19f + l.Z) return true;
            }
            return false;
        }
        foreach (var pl in plans)
            foreach (var it in pl.Items)
            {
                bool exit = it.Kind == "exit";
                float cover = exit ? RtlCoverP : s.Cover;
                if (RtlClear(it, true) >= cover) continue;
                foreach (var rf in it.P.Roof)
                {
                    if (exit && rf.Z > RtlSplitZ - 3f) continue;   // front half: in the open, slab over the middle
                    var w = it.Pos + RtlRot(rf, it.Yaw);
                    float t = w.Y + cover + 0.15f, g = RtlGround(w.X, w.Z);   // margin: the cell centre lies between texels
                    if (g >= t) continue;
                    Raise(w.X, w.Z, t, Mathf.Min(25f, (t - g) / 0.85f + 1.5f));
                }
            }
        RtlFrontFit(portals, want, Cur);   // RoadTunnelPortals.cs
        // approach in front of each headwall: 18 m of road at floor height, then a 12 % ramp up to the natural ground
        // (a cutting when the portal floor is below the ground); beside the road the ground is held between a 45° cutting
        // wall and a 45° embankment (wing-wall height 3.5 m at ±19 m right at the face), blended out beyond the ramp
        foreach (var pl in plans)
            foreach (var it in pl.Items.Where(t => t.Kind == "exit"))
            {
                float floor = it.Pos.Y - 0.15f;
                var o = it.Pos; var fo = RtlRot(new Vector3(0, 0, 1), it.Yaw);
                RtlApron(it, s);
                float zEnd = it.ApronEnd, dir = it.ApronDir;
                float RoadY(float z) => floor + dir * Mathf.Max(0, Mathf.Min(z, zEnd) - 18f) * 0.12f;
                float reach = zEnd + 45f;
                int c0 = System.Math.Max(0, (int)((o.X - reach + half) / mps)), c1 = System.Math.Min(res - 1, (int)((o.X + reach + half) / mps) + 1);
                int r0 = System.Math.Max(0, (int)((-o.Z - reach + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-o.Z + reach + half) / mps) + 1);
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        float wx = -half + c * mps, wz = -(-half + r * mps);
                        var l = RtlRot(new Vector3(wx - o.X, 0, wz - o.Z), -it.Yaw);   // piece local: +z out of the portal
                        if (l.Z < -0.3f || l.Z > reach) continue;
                        float ax = Mathf.Abs(l.X);
                        int i = r * res + c;
                        float have = want.TryGetValue(i, out var hv) ? hv : Cur(i);
                        float ry = RoadY(l.Z), side = Mathf.Max(0, ax - (s.Terrain && l.Z < RtlRampZ0 + RtlRampSize.Z + 1f ? RtlRampSize.X * 0.5f + 0.5f : 7.5f));   // the concrete ramp (RoadTunnelPortalFit.cs) lies on level ground
                        float up = l.Z < 4f ? Mathf.Lerp(Mathf.Min(side / 11.5f, 1f) * 3.5f + Mathf.Max(0, ax - 19f), side, Mathf.Clamp(l.Z / 4f, 0, 1)) : side;
                        float target = Mathf.Clamp(have, ry - side, ry + up);
                        float wgt = 1f;
                        if (l.Z > zEnd) { float t = Mathf.Clamp((l.Z - zEnd) / 14f, 0, 1); wgt = 1f - t * t * (3 - 2 * t); }
                        if (ax > 19f && l.Z < 2f) wgt *= Mathf.Clamp(l.Z / 2f, 0, 1);   // beside the wing ends: keep the cover
                        if (wgt <= 0 || target == have) continue;
                        want[i] = Mathf.Lerp(have, target, wgt);
                        if (l.Z > 18f) (it.ApronCut ??= new())[i] = (_heightRaw[i], 0);   // gen60: the ramp's cells (the road may turn off it)
                    }
            }
        RtlWallFeet(portals, want, Cur);   // RoadTunnelWallFoot.cs: side-wall feet never float
        foreach (var it in portals)
            if (it.ApronCut != null)
                foreach (var k in it.ApronCut.Keys.ToList())
                    it.ApronCut[k] = (it.ApronCut[k].old, want.TryGetValue(k, out var wv) ? (short)System.Math.Clamp((wv - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue) : _heightRaw[k]);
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
        int imin = System.Math.Clamp((mi - m2) / sc, 0, _chunksX - 1), imax = System.Math.Clamp((ma + m2) / sc, 0, _chunksX - 1);
        int jmin = System.Math.Clamp((mj - m2) / sc, 0, _chunksX - 1), jmax = System.Math.Clamp((mb + m2) / sc, 0, _chunksX - 1);
        return new SculptOp(this, idx.ToArray(), olds.ToArray(), news.ToArray(), imin, imax, jmin, jmax);
    }

    // Road over each portal + apron, Roadside around it (like the game's roads)
    TopoPaintOp RtlTopoOp(List<RtlPlan> plans)
    {
        if (_topo == null || _topoRes < 2) return null;
        int res = _topoRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)res;
        const int Road = 1 << 11, Roadside = 1 << 12;
        var idx = new List<int>(); var olds = new List<int>(); var news = new List<int>(); var seen = new HashSet<int>();
        foreach (var pl in plans)
            foreach (var it in pl.Items.Where(t => t.Kind == "exit"))
            {
                float reach = 50f;
                int c0 = System.Math.Max(0, (int)((it.Pos.X - reach + half) / mps)), c1 = System.Math.Min(res - 1, (int)((it.Pos.X + reach + half) / mps));
                int r0 = System.Math.Max(0, (int)((-it.Pos.Z - reach + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-it.Pos.Z + reach + half) / mps));
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        float cx = -half + (c + 0.5f) * mps, cz = -(-half + (r + 0.5f) * mps);
                        var l = RtlRot(new Vector3(cx - it.Pos.X, 0, cz - it.Pos.Z), -it.Yaw);
                        int add = 0;
                        if (Mathf.Abs(l.X) <= 7.5f && l.Z <= 24f && l.Z >= -RtlExitLen) add = Road;
                        else if (Mathf.Abs(l.X) <= 14f && l.Z <= 30f && l.Z >= -RtlExitLen) add = Roadside;
                        if (add == 0) continue;
                        int i = r * res + c;
                        if (!seen.Add(i)) continue;
                        int nv = _topo[i] | add;
                        if (nv == _topo[i]) continue;
                        idx.Add(i); olds.Add(_topo[i]); news.Add(nv);
                    }
            }
        return idx.Count == 0 ? null : new TopoPaintOp(this, idx.ToArray(), olds.ToArray(), news.ToArray());
    }

    // exposure check (full roofs, current ground): pieces with a roof point above the ground / under the min cover
    (int exposed, int thin, float minCover) RtlCheck(List<RtlPlan> plans, RtlSettings s)
    {
        int exposed = 0, thin = 0; float mc = float.MaxValue;
        foreach (var pl in plans)
            foreach (var it in pl.Items)
            {
                float c = RtlClear(it, true);
                if (it.Kind != "exit") mc = Mathf.Min(mc, c);
                if (c < 0.05f) exposed++;
                else if (it.Kind != "exit" && c < s.Cover - 0.05f) thin++;
            }
        return (exposed, thin, mc);
    }

    Task<bool> RtlPlaceItems(List<(string path, Vector3 pos, float yaw, Vector3 scale)> items, int gid, Busy b, bool ui, List<IUndoable> ops, List<Inst> made)
        => RtlPlaceItemsQ(items.Select(i => (i.path, i.pos, RtlYawRoll(i.yaw, 0), i.scale)).ToList(), gid, b, ui, ops, made);

    // rot = Unity rotation
    async Task<bool> RtlPlaceItemsQ(List<(string path, Vector3 pos, GQuat rot, Vector3 scale)> items, int gid, Busy b, bool ui, List<IUndoable> ops, List<Inst> made)
    {
        if (ui) { await BusyFrames(2); await GridWarmAsync(b, items.Select(i => i.path).Distinct().ToList(), 0, items.Count); }
        int done = 0;
        foreach (var (path, pos, rot, scale) in items)
        {
            if (b?.Cancelled ?? false) break;
            done++;
            var go = ResolveDataGo(path);
            if (go == null) continue;
            var xf = UnityToGodotXf(pos, rot);
            if (scale != Vector3.One) xf.Basis = xf.Basis.ScaledLocal(scale);
            var node = PlacePrefabXf(go, path, xf);
            if (node == null) continue;
            world.AddChild(node);
            uint id = pathToId.TryGetValue(path, out var pid) ? pid : (pool.TryGetId(path) ?? 0u);
            var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = path, Modified = true, GroupId = gid };
            instances.Add(ins); _newPlacements.Add(path); made.Add(ins);
            ops.Add(new PlaceOp(this, ins, world));
            if (ui && (done & 3) == 0) { BusyReport(b, done / (float)items.Count, $"{done} / {items.Count}"); await BusyYield(b); }
        }
        if (!(b?.Cancelled ?? false)) return true;
        foreach (var ins in made)
        {
            instances.Remove(ins); _newPlacements.Remove(ins.NewPath);
            if (GodotObject.IsInstanceValid(ins.Node)) { ins.Node.GetParent()?.RemoveChild(ins.Node); ins.Node.QueueFree(); }
        }
        made.Clear(); ops.Clear();
        return false;
    }

    List<Inst> _rtlLastBuilt = new();
    List<RtlPlan> _rtlLastPlans = new();
    List<RtlCover> _rtlLastCovers = new();
    List<RtlRoad> _rtlLastRoads = new();
    List<Inst> _rtlLastRemoved = new();
    string _rtlLastCheck = "";

    // builds solved tunnels: pieces, fitted ground, mouth holes, topology, covers, roads, decor removal — one undo step
    async Task<string> RtlBuild(List<RtlPlan> plans, RtlSettings s, bool ui)
    {
        if (world == null || bundles == null) return "no map";
        plans = plans.Where(p => p != null && p.Ok).ToList();
        if (plans.Count == 0) return "nothing to build";
        // the map may have changed since the search: check again
        RtlPrepObstacles();
        var decor = new List<RtlObs>();
        foreach (var pl in plans) { var why = RtlClipWhy(pl, decor); if (why != null) return "not built: " + why; }
        var ops = new List<IUndoable>(); var made = new List<Inst>();
        int gid = s.Group ? ++_groupCounter : 0;
        int nPieces = plans.Sum(p => p.Items.Count);
        Busy b = ui ? BusyBegin($"Building road tunnel ({nPieces} pieces)", true) : null;
        int holes = 0, covers = 0, dropped = 0, trigs = 0; var notes = new List<string>(); List<RtlCover> cv = null;
        _rtlLastCovers = new(); _rtlLastRoads = new(); _rtlLastRemoved = new(); _rtlLastRamps = new();
        try
        {
            var items = plans.SelectMany(p => p.Items).Select(it => (it.P.Path, it.Pos, it.Yaw, Vector3.One)).ToList();
            if (!await RtlPlaceItems(items, gid, b, ui, ops, made)) return "cancelled — nothing placed";
            RoadTunnelEntrancesSnapBegin(plans);   // RoadTunnelEntrances.cs: heights before the cut / fill and the roads (old prefabs settled at the end)
            if (s.Terrain)
            {
                var hop = RtlHeightOp(plans, s);
                if (hop != null) { hop.DoRedo(); ops.Add(hop); }
                if (s.Rocks) { cv = RoadTunnelsRtlCoverItems(plans, s); dropped = cv.RemoveAll(c => RtlCoverClip(c) != null); }
                var aop = s.Rocks ? RtlAlphaOp(plans, out holes, cv.Concat(RtlRampItems(plans)).ToList()) : RtlAlphaPaintOp(plans, out holes);   // RoadTunnelPortalFit.cs: holes only where the slab, ramp or piece hides them
                if (aop != null) { aop.DoRedo(); ops.Add(aop); }
                var tops = new List<IUndoable>(); var tmade = new List<Inst>();
                if (await RtlPlaceItemsQ(RtlTriggerItems(plans).Select(c => (c.Path, c.Pos, c.Rot, c.Scale)).ToList(), gid, null, false, tops, tmade)) { made.AddRange(tmade); ops.AddRange(tops); }
            }
            {   // terrain + water triggers along the whole tunnel (RoadTunnelTriggers.cs), with or without the ground fit
                var tops = new List<IUndoable>(); var tmade = new List<Inst>();
                if (await RtlPlaceItemsQ(RttItems(RttPlanBoxes(plans)), gid, null, false, tops, tmade)) { made.AddRange(tmade); ops.AddRange(tops); trigs = tmade.Count / 2; }
            }
            if (s.Topology) { var top = RtlTopoOp(plans); if (top != null) { top.DoRedo(); ops.Add(top); } }
            if (s.Rocks)
            {
                if (cv == null) { cv = RoadTunnelsRtlCoverItems(plans, s); dropped = cv.RemoveAll(c => RtlCoverClip(c) != null); }
                if (dropped > 0) notes.Add($"{dropped} cover piece{(dropped == 1 ? "" : "s")} left out (would reach into the tunnel)");
                var cops = new List<IUndoable>(); var cmade = new List<Inst>();
                if (await RtlPlaceItemsQ(cv.Select(c => (c.Path, c.Pos, c.Rot, c.Scale)).ToList(), gid, null, false, cops, cmade)) { made.AddRange(cmade); ops.AddRange(cops); covers = cmade.Count; _rtlLastCovers = cv; }
            }
            if (s.Roads)
            {
                var portals = plans.SelectMany(p => p.Items.Where(t => t.Kind == "exit")).ToList();
                var mine = new List<RustBuild.MapIO.PathData>();
                foreach (var it in portals)
                {
                    var rd = RtlRoute(it, plans.SelectMany(p => p.Items).ToList(), mine);
                    _rtlLastRoads.Add(rd);
                    if (rd.Why != null) { notes.Add("portal at " + new Vector2(it.Pos.X, it.Pos.Z).ToString("0") + ": " + rd.Why); continue; }
                    int before = _world.paths.Count;
                    RoadTunnelEntrancesSnapRoad(rd);
                    ops.AddRange(RtlBuildRoads(new List<RtlRoad> { rd }, decor));
                    mine.AddRange(_world.paths.Skip(before));
                }
            }
            if (s.Terrain)   // concrete ramp up to each mouth, on the final ground (RoadTunnelPortalFit.cs)
            {
                var rp = RtlRampItems(plans); var rops = new List<IUndoable>(); var rmade = new List<Inst>();
                if (await RtlPlaceItemsQ(rp.Select(c => (c.Path, c.Pos, c.Rot, c.Scale)).ToList(), gid, null, false, rops, rmade)) { made.AddRange(rmade); ops.AddRange(rops); _rtlLastRamps = rp; }
                await RoadTunnelEntrancesPlaceSideCubes(plans, gid, ops, made);   // RoadTunnelEntrances.cs: cubes under the wing-wall ends
            }
            covers += await RtlPlaceRocks(plans, s, cv, gid, ops, made);   // RoadTunnelRocks.cs: rocks over and around the portals
            // trees, bushes, rocks and clutter in the portal cuttings and on the new roads
            foreach (var o in decor.Distinct())
            {
                if (o.Ins.Deleted || o.Ins.Node == null) continue;
                var parent = o.Ins.Node.GetParent() as Node3D ?? world;
                var dop = new DeleteOp(this, o.Ins, parent); dop.DoRedo(); ops.Add(dop); _rtlLastRemoved.Add(o.Ins);
            }
            RoadTunnelEntrancesFinish(made.ToHashSet(), ops);   // RoadTunnelEntrances.cs: portal rocks on the final ground, old prefabs settled
            if (gid != 0 && made.Count > 1) _customGroupNames[gid] = "road tunnel";
            if (ops.Count > 0) Push(new CompositeOp($"road tunnel ({made.Count} prefabs)", ops));
            _rtlLastBuilt = made; _rtlLastPlans = plans;
        }
        finally { if (ui) { PerfWarmDone(); BusyEnd(b); } }
        var (exp, thin, mc) = RtlCheck(plans, s);
        _rtlLastCheck = $"exposed={exp} thin={thin} minCover={mc:0.0}";
        float len = plans.Sum(p => p.Items.Sum(it => it.P.Key.StartsWith("slope") ? 72f : 36f));
        var okRoads = _rtlLastRoads.Where(r => r.Why == null).ToList();
        string r = $"placed {plans.Count} tunnel{(plans.Count == 1 ? "" : "s")}: {nPieces} pieces ({len:0} m, {plans.Sum(p => p.Slopes)} slopes), {covers} cover pieces, {trigs} terrain + {trigs} water triggers, {holes} portal{(holes == 1 ? "" : "s")} with terrain holes"
                 + (s.Roads ? $", {okRoads.Count} road{(okRoads.Count == 1 ? "" : "s")} to the nearest road ({okRoads.Sum(x => x.Len):0} m)" : "")
                 + (_rtlLastRemoved.Count > 0 ? $", {_rtlLastRemoved.Count} trees / rocks / bushes removed" : "") + "; "
                 + (exp > 0 ? $"{exp} pieces still reach the surface!" : $"no piece exposed, least cover {mc:0.#} m")
                 + (notes.Count > 0 ? ". " + string.Join(". ", notes) : "");
        GD.Print("[roadtunnel] " + r);
        return r;
    }
}
