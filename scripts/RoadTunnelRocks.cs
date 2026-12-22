using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GQuat = Godot.Quaternion;

namespace RustBuild;

// tunnel36: rocks over and around each road tunnel portal so the cube slab and the cube ends disappear into the hill.
// Placed after the roads and the ramp, on the final ground, in the exit piece's frame (x across, z out of the mouth,
// y over the floor), each from the game's rock / cliff prefabs, stretched per axis and turned:
//   • crest: big rocks on the slab just behind the headwall, the front overhanging the headwall top (never lower than the
//     headwall top in front of the slab, never into the clearance over the road);
//   • crown: flat rocks over the rest of the slab; shoulders: big rocks over the cube ends beside the hump;
//   • banks: medium rocks on the cutting sides along the approach (tilted to the slope); foot: small rocks in front of
//     the wing walls and around their ends.
// Every rock sits on the support under it (terrain, slab / ramp cube tops, the piece's roof): its whole base under the
// support except a crest's front, which may hang over the headwall. Rocks reaching into the road opening, over the
// road / ramp below 8.8 m, onto a map road, into the headwall face or into another prefab are tried smaller / moved,
// then left out. Deterministic per seed and portal position.
public partial class Main
{
    const string RoadTunnelRocksV2 = "assets/content/nature/rock_formations_v2/rock_formation_", RoadTunnelRocksV4 = "assets/content/nature/rocks/v4/cliff_hills_", RoadTunnelRocksQ = "assets/content/nature/rocks/v2/rock_quarry_";
    public static readonly string[] RtlRockStyles = { "Rock formations", "Grassy cliffs", "Mixed" };
    const float RoadTunnelRocksClear = 8.8f, RoadTunnelRocksClearX = 10.5f, RoadTunnelRocksBase = 0.3f, RoadTunnelRocksShrink = 0.8f;

    // rock sets per style: 0 big (crest, shoulders), 1 flat (crown), 2 medium (banks), 3 small (foot)
    static string[][] RtlRockSet(int style, bool old = false)
    {
        string V(string n) => RoadTunnelRocksV2 + n + ".prefab"; string C(string n) => RoadTunnelRocksV4 + n + ".prefab"; string Q(string n) => RoadTunnelRocksQ + n + ".prefab";
        // never rock_formation_mid_a / mid_d / mid_e / large_a / large_c / large_d: their hollow underside shows from below / the side
        // (tunnel50: nor large_b, its open underside is left standing over the ground; old = the set before tunnel50, for the verifier)
        var rocks = new[] { new[] { V("huge_a"), V("huge_b"), V("huge_c"), V("large_b") }, new[] { V("huge_d"), V("huge_e"), V("huge_c") },
                            new[] { V("mid_c"), V("large_b"), Q("a") }, new[] { V("small_a"), V("small_b"), V("small_d"), V("mid_c"), Q("small_a"), Q("small_b") } };
        var cliffs = new[] { new[] { C("mid_a"), C("mid_c"), V("large_b"), V("huge_b") }, new[] { C("mid_a"), C("mid_b"), C("mid_c"), C("mid_d"), C("large_a"), C("large_c") },
                             new[] { C("mid_a"), C("mid_c"), C("mid_d"), V("mid_c") }, new[] { Q("small_a"), Q("small_b"), Q("a"), V("small_b"), V("small_d") } };
        var set = style switch { 1 => cliffs, 2 => rocks.Zip(cliffs, (a, b) => a.Concat(b).Distinct().ToArray()).ToArray(), _ => rocks };
        return old ? set : set.Select(l => l.Where(p => !p.EndsWith("_large_b.prefab")).ToArray()).ToArray();
    }

    List<RtlCover> _rtlLastRocks = new();
    readonly Dictionary<RtlCover, string> _rtlRockRole = new();
    string _roadTunnelRocksLog = ""; Vector3 _roadTunnelRocksAt;
    float _roadTunnelRocksDbgDensity = -1f; int _roadTunnelRocksDbgStyle = -1;
    float RoadTunnelRocksDensity(RtlSettings s) => _roadTunnelRocksDbgDensity >= 0 ? _roadTunnelRocksDbgDensity : s.RockDensity;
    int RoadTunnelRocksStyle(RtlSettings s) => _roadTunnelRocksDbgStyle >= 0 ? _roadTunnelRocksDbgStyle : s.RockStyle;

    static GQuat RoadTunnelRocksQ3(Vector3 axis, float deg) { float h = Mathf.DegToRad(deg) * 0.5f, sn = Mathf.Sin(h); return new GQuat(axis.X * sn, axis.Y * sn, axis.Z * sn, Mathf.Cos(h)); }
    // rotation in the portal frame: lean (pitch about x, roll about z) after the rock's own turn about y
    static GQuat RoadTunnelRocksRot(float yaw, float pitch, float roll) => RoadTunnelRocksQ3(Vector3.Right, pitch) * RoadTunnelRocksQ3(Vector3.Back, roll) * RoadTunnelRocksQ3(Vector3.Up, yaw);

    // support height (over the floor) at a point of the portal frame: terrain, cube tops (slab, ends, ramp), the roof
    float RoadTunnelRocksSup(RtlPlaced it, List<RtlCover> cubes, float lx, float lz)
    {
        var w = RtlWorld(it, new Vector3(lx, 0, lz));
        float s = Mathf.Max(RtlGround(w.X, w.Z), RtlCubeTop(cubes, w.X, w.Z));
        float rf = RtlRoofAt(it.P, lx, lz);
        if (rf >= 0) s = Mathf.Max(s, it.Pos.Y + rf);
        return s - it.Pos.Y;
    }

    List<(Vector2 a, Vector2 b, float hw)> RoadTunnelRocksRoads(RtlPlaced it)
    {
        var res = new List<(Vector2, Vector2, float)>();
        var o = new Vector2(it.Pos.X, it.Pos.Z);
        foreach (var pd in _world?.paths ?? new List<RustBuild.MapIO.PathData>())
        {
            if (pd?.nodes == null || !(pd.name ?? "").StartsWith("Road", System.StringComparison.OrdinalIgnoreCase)) continue;
            float hw = pd.width * 0.5f + 1.5f;
            for (int k = 0; k + 1 < pd.nodes.Length; k++)
            {
                var a = new Vector2(pd.nodes[k].x, pd.nodes[k].z); var b = new Vector2(pd.nodes[k + 1].x, pd.nodes[k + 1].z);
                if ((a - o).Length() < 140f || (b - o).Length() < 140f) res.Add((a, b, hw));
            }
        }
        return res;
    }

    static float RoadTunnelRocksSegDist(Vector2 p, Vector2 a, Vector2 b) { var ab = b - a; float t = Mathf.Clamp((p - a).Dot(ab) / Mathf.Max(1e-4f, ab.LengthSquared()), 0, 1); return (a + ab * t - p).Length(); }

    // why a point of a rock (portal frame) is in the way (null = fine)
    string RoadTunnelRocksWhy(RtlPlaced it, Vector3 l, List<(Vector2 a, Vector2 b, float hw)> roads)
    {
        if (RtlInOpening(it, l, 0.5f)) return "opening";
        var w = RtlWorld(it, l); float g = RtlGround(w.X, w.Z);
        if (l.Z > -0.05f && l.Z < it.ApronEnd + 30f && Mathf.Abs(l.X) < RoadTunnelRocksClearX && (l.Y < RoadTunnelRocksClear || w.Y < g + 7f)) return "over the road";
        if (l.Z > 0f && l.Z < 1.5f && Mathf.Abs(l.X) < 19.3f) { float ht = RtlRoofMin(it.P, l.X - 0.5f, l.X + 0.5f, -3f, 0f, true); if (ht >= 0 && l.Y < ht - 0.6f) return "headwall"; }   // hanging down the headwall face
        if (w.Y < g + 5f) foreach (var (a, b, hw) in roads) if (RoadTunnelRocksSegDist(new Vector2(w.X, w.Z), a, b) < hw) return "road";
        return null;
    }

    // places one rock: pivot over (lx, lz) of the portal frame, lowered until its base (bottom of the mesh box) is under the
    // support everywhere (except beyond ohz: a crest's front), then sunk by sinkFrac of its height; null + why when it
    // would be buried or in the way
    RtlCover RoadTunnelRocksPlace(RtlPlaced it, List<RtlCover> cubes, List<(Vector2, Vector2, float)> roads, string path, Vector3 sc, GQuat qL, float lx, float lz, float sink, float ohz, out string why)
    {
        why = null;
        var ub = CvPrefabBox(path).Value;
        var ds = new List<float>(); var dm = new List<float>();
        var und = RoadTunnelEntrancesOff || ohz < 1e8f || PortalRocksOpenBottomOpen(path) ? null : RoadTunnelEntrancesRkUnderside(path, sc, qL);   // tunnel46: the mesh's own underside (the box bottom left most rocks hanging); a crest keeps the box rule (it overhangs the headwall by design); tunnel50: an open rock has no underside, its rim rule is below
        if (und != null)
        {
            foreach (var p in und) if (lz + p.Z <= ohz) dm.Add(RoadTunnelRocksSup(it, cubes, lx + p.X, lz + p.Z) - p.Y);
            if (dm.Count < System.Math.Max(6, und.Count * 0.4f)) { why = "overhangs"; return null; }
            dm.Sort();
        }
        for (int i = 0; i <= 4; i++)
            for (int j = 0; j <= 4; j++)
            {
                var p = qL * (new Vector3(ub.Position.X + ub.Size.X * i / 4f, ub.Position.Y, ub.Position.Z + ub.Size.Z * j / 4f) * sc);
                if (lz + p.Z > ohz) continue;
                ds.Add(RoadTunnelRocksSup(it, cubes, lx + p.X, lz + p.Z) - p.Y);
            }
        if (ds.Count < 10) { why = "overhangs"; return null; }
        // base under the support over 70 % of the box bottom (the mesh rarely fills the box corners)
        ds.Sort();
        float h = ub.Size.Y * sc.Y, ly = ds[(int)(RoadTunnelRocksBase * (ds.Count - 1))] - sink;
        if (dm.Count > 0) ly = Mathf.Min(ly, dm[(int)(0.25f * (dm.Count - 1))] - sink);   // the box rule and the mesh rule (3/4 of the underside on the support)
        if (!PortalRocksOpenBottomRimFits(it, cubes, path, sc, qL, lx, lz, ref ly, h, out why)) return null;   // tunnel50: the open underside's rim at / under the support
        float vis = float.MinValue;
        for (int i = 0; i <= 2; i++)
            for (int j = 0; j <= 2; j++)
            {
                var tp = qL * (new Vector3(ub.Position.X + ub.Size.X * (0.2f + 0.3f * i), ub.End.Y, ub.Position.Z + ub.Size.Z * (0.2f + 0.3f * j)) * sc);
                vis = Mathf.Max(vis, ly + tp.Y - RoadTunnelRocksSup(it, cubes, lx + tp.X, lz + tp.Z));
            }
        if (vis < 0.3f * h) { why = "buried"; return null; }
        var lpos = new Vector3(lx, ly, lz);
        Vector3 mn = new(1e9f, 1e9f, 1e9f), mx = -mn, wmn = mn, wmx = mx;
        int nx = System.Math.Clamp((int)Mathf.Ceil(ub.Size.X * sc.X / 1.2f), 2, 16), ny = System.Math.Clamp((int)Mathf.Ceil(ub.Size.Y * sc.Y / 1.2f), 2, 10), nz = System.Math.Clamp((int)Mathf.Ceil(ub.Size.Z * sc.Z / 1.2f), 2, 16);
        for (int i = 0; i <= nx; i++)
            for (int k = 0; k <= ny; k++)
                for (int j = 0; j <= nz; j++)
                {
                    var l = lpos + qL * (new Vector3(ub.Position.X + ub.Size.X * i / nx, ub.Position.Y + ub.Size.Y * k / ny, ub.Position.Z + ub.Size.Z * j / nz) * sc);
                    var r = RoadTunnelRocksWhy(it, l, roads);
                    if (r != null) { why = r; _roadTunnelRocksAt = l; return null; }
                    mn = mn.Min(l); mx = mx.Max(l); var w = RtlWorld(it, l); wmn = wmn.Min(w); wmx = wmx.Max(w);
                }
        foreach (var o in RtlObsNear(wmn.X, wmn.Z, wmx.X, wmx.Z))
            if (!o.Decor && o.Max.X > wmn.X && o.Min.X < wmx.X && o.Max.Z > wmn.Z && o.Min.Z < wmx.Z && o.Max.Y > wmn.Y && o.Min.Y < wmx.Y) { why = "prefab"; return null; }
        return new RtlCover { Path = path, Pos = RtlWorld(it, lpos), Rot = RoadTunnelRocksQ3(Vector3.Up, it.Yaw) * qL, Scale = sc, Box = new Aabb(mn, mx - mn), Portal = it };
    }

    // cube faces a player could see (portal frame, y over the floor): 0 slab front over the headwall, 1 slab top,
    // 2 / -2 outer faces of the cube ends (+x / -x), 3 back face; only where the ground does not hide them
    List<(Vector3 l, int kind)> RoadTunnelRocksTargets(RtlPlaced it, List<RtlCover> cubes)
    {
        var res = new List<(Vector3, int)>(); float F = it.Pos.Y;
        float G(float x, float z) { var w = RtlWorld(it, new Vector3(x, 0, z)); return RtlGround(w.X, w.Z) - F; }
        float Top(float x, float z) { var w = RtlWorld(it, new Vector3(x, 0, z)); float t = RtlCubeTop(cubes, w.X, w.Z); return float.IsNegativeInfinity(t) ? t : t - F; }
        for (float x = -18f; x <= 18.01f; x += 1.5f) { float y = RtlArch(it.P, x) + RtlCoverP * 0.5f; if (G(x, -3.2f) < y) res.Add((new Vector3(x, y, -3.2f), 0)); }
        for (float x = -20f; x <= 20.01f; x += 2f)
            for (float z = -34f; z <= -4f; z += 2f) { float t = Top(x, z); if (!float.IsNegativeInfinity(t) && G(x, z) < t + 0.2f) res.Add((new Vector3(x, t + 0.4f, z), 1)); }
        foreach (int sd in new[] { -1, 1 })
            for (float z = -34f; z <= -4f; z += 2f)
            {
                float t = Top(sd * 22f, z), g = G(sd * 22.7f, z);
                for (float y = g + 0.3f; y < t; y += 1f) res.Add((new Vector3(sd * 22.7f, y, z), 2 * sd));
            }
        for (float x = -22f; x <= 22.01f; x += 2f)
        {
            float t = Top(x, -34f), g = G(x, -34.9f);
            for (float y = g + 0.3f; y < t; y += 1f) res.Add((new Vector3(x, y, -34.9f), 3));
        }
        return res;
    }

    static Vector3 RoadTunnelRocksCorner(Aabb ub, int c) => new((c & 1) == 0 ? ub.Position.X : ub.End.X, (c & 2) == 0 ? ub.Position.Y : ub.End.Y, (c & 4) == 0 ? ub.Position.Z : ub.End.Z);

    List<RtlCover> RtlRockItems(List<RtlPlan> plans, RtlSettings s, List<RtlCover> cubes)
    {
        var res = new List<RtlCover>();
        _rtlRockRole.Clear();
        float dens = Mathf.Clamp(RoadTunnelRocksDensity(s), 0f, 2f);
        if (dens <= 0f) { _roadTunnelRocksLog = "rocks off"; return res; }
        var set = RtlRockSet(RoadTunnelRocksStyle(s), PortalRocksOpenBottomOff).Select(l => l.Where(p => pool.TryGetId(p) != null && CvPrefabBox(p) != null).ToArray()).ToArray();
        if (set.Any(l => l.Length == 0)) { _roadTunnelRocksLog = "rock prefabs not found"; return res; }
        var whys = new Dictionary<string, int>(); var where = new Dictionary<string, Vector3>(); int tried = 0; var cov = new List<string>();
        foreach (var it in plans.SelectMany(p => p.Items.Where(t => t.Kind == "exit")))
        {
            var rnd = new System.Random(s.Seed * 7919 + (int)Mathf.Round(it.Pos.X) * 31 + (int)Mathf.Round(it.Pos.Z) * 17 + 36);
            float R(float a, float b) => a + (float)rnd.NextDouble() * (b - a);
            var roads = RoadTunnelRocksRoads(it);
            float Gnd(float x, float z) { var w = RtlWorld(it, new Vector3(x, 0, z)); return RtlGround(w.X, w.Z) - it.Pos.Y; }
            // one rock for a role near (x0, z0) (side sd): up to 6 tries, smaller and moved each time
            RtlCover Rock(string role, float x0, float z0, int sd)
            {
                int si = role switch { "crest" or "shoulder" or "back" => 0, "crown" => z0 > -12f ? 0 : 1, "bank" => 2, _ => 3 };
                bool bigFoot = role == "foot" && rnd.NextDouble() < 0.3;
                if (bigFoot) si = 2;
                string path = set[si][rnd.Next(set[si].Length)];
                var ub = CvPrefabBox(path).Value; float ext = Mathf.Max(0.5f, Mathf.Max(ub.Size.X, ub.Size.Z));
                float foot = role switch { "crest" => R(10f, 15f), "crown" => R(12f, 19f), "shoulder" or "back" => R(9f, 14f), "bank" => R(4f, 7.5f), _ => bigFoot ? R(3.5f, 5f) : R(1.6f, 3.4f) };
                float hMul = role switch { "crest" => R(0.55f, 0.85f), "crown" => R(0.45f, 0.85f), "shoulder" or "back" => R(0.6f, 1f), "foot" => R(1f, 1.5f), _ => R(0.7f, 1.25f) };
                var stretch = new Vector3(R(0.85f, 1.35f), hMul, R(0.8f, 1.25f));
                float yaw = role == "crest" ? (ub.Size.X >= ub.Size.Z ? 0f : 90f) + R(-15f, 15f) + (rnd.NextDouble() < 0.5 ? 180f : 0f) : R(0f, 360f);
                float pitch = role == "crest" ? R(-2f, 3f) : R(-6f, 6f), roll = R(-6f, 6f);
                float jx = R(-1.5f, 1.5f), jz = R(-1.5f, 1.5f), zFront = R(0.3f, 2f), off = R(0f, 2f);
                string last = null;
                for (int a = 0; a < 6; a++)
                {
                    tried++;
                    var sc = stretch * (foot * (1f - 0.1f * a) / ext);
                    var q = RoadTunnelRocksRot(yaw, pitch, roll);
                    float lx = x0 + jx, lz = z0 + jz, sink = 0.3f, ohz = 1e9f;
                    switch (role)
                    {
                        case "crest":
                        {   // front just over the headwall: the headwall top carries it, the rest of the front hangs out
                            float zr = float.MinValue;
                            for (int c = 0; c < 8; c++) zr = Mathf.Max(zr, (q * (RoadTunnelRocksCorner(ub, c) * sc)).Z);
                            lz = PortalRocksOpenBottomCrestZ(path, sc, q, zFront - 0.7f * a - zr); sink = 0.25f; ohz = 0f;
                            break;
                        }
                        case "crown": lx = x0 + jx * (1 + a); lz = z0 + jz * (1 + a); sink = 0.1f * ub.Size.Y * sc.Y + 0.2f; break;
                        case "shoulder": lx = sd * (21.5f + foot * 0.2f + off + a); break;
                        case "back": lz = -35.5f - foot * 0.2f - off - a; break;
                        case "bank":
                        {
                            lz = z0 + jz; float g0 = Gnd(0, lz), xb = 13f;
                            for (float x = 11f; x <= 27f; x += 1f) if (Gnd(sd * x, lz) - g0 > 1.2f) { xb = x; break; }
                            lx = sd * (xb + foot * 0.35f + 1.2f * a);
                            float gx = (Gnd(lx + 2f, lz) - Gnd(lx - 2f, lz)) / 4f, gz = (Gnd(lx, lz + 2f) - Gnd(lx, lz - 2f)) / 4f;
                            q = RoadTunnelRocksRot(yaw, Mathf.Clamp(-Mathf.RadToDeg(Mathf.Atan(gz)) * 0.6f, -25f, 25f) + pitch * 0.5f, Mathf.Clamp(Mathf.RadToDeg(Mathf.Atan(gx)) * 0.6f, -25f, 25f) + roll * 0.5f);
                            sink = 0.2f;
                            break;
                        }
                        default:
                        {
                            lx = x0 + sd * 0.8f * a; lz = z0; sink = 0.15f;
                            if (Mathf.Abs(lx) < 19.3f)
                            {   // in front of the wing wall: whole box in front of the headwall
                                float zr = float.MaxValue;
                                for (int c = 0; c < 8; c++) zr = Mathf.Min(zr, (q * (RoadTunnelRocksCorner(ub, c) * sc)).Z);
                                lz = Mathf.Max(lz, 0.3f - zr);
                            }
                            break;
                        }
                    }
                    if (role != "bank") q = PortalRocksOpenBottomTilt(it, cubes, path, sc, q, yaw, pitch, roll, lx, ref lz, role == "crest");   // tunnel50: an open rock leans with the support under its rim
                    var made = RoadTunnelRocksPlace(it, cubes, roads, path, sc, q, lx, lz, sink, ohz, out last);
                    if (made != null) { res.Add(made); _rtlRockRole[made] = role; return made; }
                }
                whys[role + ": " + last] = whys.GetValueOrDefault(role + ": " + last) + 1; where.TryAdd(role + ": " + last, _roadTunnelRocksAt);
                return null;
            }
            // cover the visible cube faces: front first (crest), then the ends / back (shoulder, back), then the top
            // (crown), each until the share the density asks for is hidden
            var tg = RoadTunnelRocksTargets(it, cubes);
            var hidden = new bool[tg.Count]; var tried1 = new bool[tg.Count];
            float goal = Mathf.Clamp(0.45f + 0.3f * dens, 0.4f, 0.95f); int hid = 0;
            int[] gMax = { (int)(5 + 3 * dens), (int)(4 + 4 * dens), (int)(6 + 8 * dens) }, gN = new int[3];
            static int Grp(int kind) => kind == 0 ? 0 : kind == 1 ? 2 : 1;
            var order = Enumerable.Range(0, tg.Count).Select(i => (i, k: Grp(tg[i].kind) * 1000 + rnd.Next(1000))).OrderBy(t => t.k).Select(t => t.i).ToList();
            int[] gTot = new int[3], gHid = new int[3];
            foreach (var t in tg) gTot[Grp(t.kind)]++;
            foreach (int i in order)
            {
                int gi = Grp(tg[i].kind);
                if (hidden[i] || tried1[i] || gN[gi] >= gMax[gi] || gHid[gi] >= goal * gTot[gi]) continue;
                tried1[i] = true;
                var (l, kind) = tg[i];
                var r = kind switch { 0 => Rock("crest", l.X, l.Z, 0), 1 => Rock("crown", l.X, l.Z, 0), 3 => Rock("back", l.X, l.Z, 0), _ => Rock("shoulder", l.X, l.Z, System.Math.Sign(kind)) };
                if (r == null) continue;
                gN[gi]++;
                var rb = CvPrefabBox(r.Path).Value;
                for (int j = 0; j < tg.Count; j++)
                    if (!hidden[j] && RoadTunnelRocksInside(RtlWorld(it, tg[j].l), r.Pos, r.Rot, r.Scale, rb, RoadTunnelRocksShrink)) { hidden[j] = true; hid++; gHid[Grp(tg[j].kind)]++; }
            }
            cov.Add($"{hid}/{tg.Count}");
            // the approach: banks of the cutting and small rocks at the foot of the wing walls
            int nBank = Mathf.RoundToInt(2.5f * dens), nFoot = Mathf.RoundToInt(3f * dens);
            foreach (int sd in new[] { -1, 1 })
            {
                float zEnd = Mathf.Min(it.ApronEnd + 8f, 34f);
                for (int k = 0; k < nBank; k++) Rock("bank", 0, Mathf.Lerp(3f, zEnd, (k + 0.5f) / nBank), sd);
                for (int k = 0; k < nFoot; k++) { bool front = k % 2 == 0; Rock("foot", sd * (front ? R(11.5f, 18.5f) : R(19.5f, 24f)), front ? R(0.8f, 4f) : R(-3f, 3f), sd); }
            }
        }
        _roadTunnelRocksLog = $"{res.Count} rocks ({tried} tries), cube faces hidden {string.Join(", ", cov)}" + (whys.Count > 0 ? "; left out " + string.Join(", ", whys.OrderByDescending(w => w.Value).Select(w => $"{w.Value}x {w.Key} (first at {where.GetValueOrDefault(w.Key).ToString("0")})")) : "");
        return res;
    }

    // Hook (RtlBuild, after the ramp): rocks on the final ground, same group / undo step
    async Task<int> RtlPlaceRocks(List<RtlPlan> plans, RtlSettings s, List<RtlCover> cv, int gid, List<IUndoable> ops, List<Inst> made)
    {
        _rtlLastRocks = new();
        if (!s.Rocks) return 0;
        var rk = RtlRockItems(plans, s, (cv ?? new()).Where(c => c.Path.Contains("/cubes/")).Concat(_rtlLastRamps).Concat(_rtlLastSide).ToList());
        if (rk.Count == 0) return 0;
        var rops = new List<IUndoable>(); var rmade = new List<Inst>();
        if (!await RtlPlaceItemsQ(rk.Select(c => (c.Path, c.Pos, c.Rot, c.Scale)).ToList(), gid, null, false, rops, rmade)) return 0;
        made.AddRange(rmade); ops.AddRange(rops); _rtlLastRocks = rk;
        GD.Print("[roadtunnel] " + _roadTunnelRocksLog);
        return rmade.Count;
    }

    static bool RoadTunnelRocksInside(Vector3 w, Vector3 pos, GQuat rot, Vector3 sc, Aabb ub, float shrink = 1f)
    {
        var lp = rot.Inverse() * (w - pos); lp = new Vector3(lp.X / sc.X, lp.Y / sc.Y, lp.Z / sc.Z);
        var c = ub.GetCenter(); var e = ub.Size * 0.5f;
        return Mathf.Abs(lp.X - c.X) <= e.X * shrink && Mathf.Abs(lp.Z - c.Z) <= e.Z * shrink && lp.Y >= ub.Position.Y && lp.Y <= ub.End.Y;
    }
}
