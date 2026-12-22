using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Specialized;
using ASM = AssetStudio.Mesh;
using UTransform = AssetStudio.Transform;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GQuat = Godot.Quaternion;

namespace RustBuild;

// Road tunnel portals, second pass (tunnel24). The exit piece is a solid concrete block from outside: headwall at local
// z 0 (38 m wide, arch up to 11 m), hump shell back to z -30, box to -36; two TerrainCollisionTrigger volumes fill it.
//   • only the rear half (z < RtlSplitZ - 3) is buried; the front half stands exposed (side walls held in the ground,
//     ground under the road carved below the floor), so players are inside the piece's terrain triggers long before
//     any terrain could reach them;
//   • over the middle a slab of terrain-blend cubes lies on the hump (each strip rolled to the arch, top flush with the
//     buried part's cover) with quarry rocks in front of it and at its ends — solid prefabs, nothing hollow;
//   • terrain holes only where the ground under the slab still crosses the road opening (hidden by the slab);
//   • placements are checked against the map: monuments / structures / other tunnels / rails refuse a route, trees,
//     bushes, rocks and clutter in a portal cutting or on a new road are removed (same undo step);
//   • optional road from each portal to the nearest existing road (grid search over the terrain: slope limit, no water,
//     monuments or structures, rails discouraged), smoothed, applied to the terrain like a road path, joining a road node.
public partial class Main
{
    const float RtlSplitZ = -18f, RtlCoverP = 1.5f, RtlBlockBack = 5f, RtlBlockFront = 3f;
    static readonly string[] RtlQuarry = { "assets/content/nature/rocks/v2/rock_quarry_a.prefab", "assets/content/nature/rocks/v2/rock_quarry_small_a.prefab", "assets/content/nature/rocks/v2/rock_quarry_small_b.prefab" };
    static readonly string[] RtlCubes = { "assets/bundled/prefabs/modding/cubes/terrain_blend_cube.prefab", "assets/bundled/prefabs/modding/cubes/concrete_cube.prefab" };

    // ---- exit piece measurements ----
    // TerrainCollisionTrigger boxes (EnvironmentVolume Center/Size, Unity local) and the underside of the road opening
    void RtlMeasureTriggers(GameObject root, RtlPiece pc)
    {
        void Walk(GameObject g, Transform3D parent, int d)
        {
            if (g == null || d > 4) return;
            g.EnsureLinks();
            var t = g.m_Transform; var xf = d > 0 && t != null ? parent * CvUnityXf(t) : parent;
            bool trig = false; OrderedDictionary vol = null;
            foreach (var cp in g.m_Components)
            {
                if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                if (ms.m_ClassName == "TerrainCollisionTrigger") trig = true;
                else if (ms.m_ClassName == "EnvironmentVolume") { try { vol = mb.ToType(); } catch { } }
            }
            if (trig && vol != null && vol.Contains("Center") && vol.Contains("Size"))
            {
                var c = xf * VolVec3(vol["Center"]); var s = VolVec3(vol["Size"]).Abs() * xf.Basis.Scale.Abs();
                pc.Trig.Add(new Aabb(c - s * 0.5f, s));
            }
            if (g.m_MeshFilter?.m_Mesh != null && g.m_MeshFilter.m_Mesh.TryGet(out ASM m) && m.m_Name.StartsWith("road_tunnel") && m.m_Vertices != null && m.m_Indices != null)
            {
                var v = m.m_Vertices; int n = m.m_VertexCount;
                Vector3 V(int i) => xf * new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]);
                for (int i = 0; i + 2 < m.m_Indices.Count; i += 3)
                {
                    int i0 = (int)m.m_Indices[i], i1 = (int)m.m_Indices[i + 1], i2 = (int)m.m_Indices[i + 2];
                    if (i0 >= n || i1 >= n || i2 >= n) continue;
                    var a = V(i0); var b = V(i1); var cc = V(i2);
                    float len = Mathf.Max((b - a).Length(), Mathf.Max((cc - a).Length(), (cc - b).Length()));
                    int k = System.Math.Clamp((int)Mathf.Ceil(len / 0.6f), 1, 200);
                    for (int u = 0; u <= k; u++)
                        for (int w = 0; w <= k - u; w++)
                        {
                            var p = a + (b - a) * (u / (float)k) + (cc - a) * (w / (float)k);
                            if (p.Y < 3f || Mathf.Abs(p.X) > 7f) continue;
                            var key = ((int)Mathf.Floor(p.X), (int)Mathf.Floor(p.Z));
                            if (!pc.CeilMap.TryGetValue(key, out float y) || p.Y < y) pc.CeilMap[key] = p.Y;
                        }
                }
            }
            if (t != null) foreach (var cr in t.m_Children) if (cr.TryGet(out UTransform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, xf, d + 1);
        }
        Walk(root, Transform3D.Identity, 0);
    }

    // exterior roof height of a piece at a local point (-1 = no roof there); min / max over a local rectangle
    static float RtlRoofAt(RtlPiece pc, float lx, float lz) => pc.RoofMap.TryGetValue(((int)Mathf.Floor(lx), (int)Mathf.Floor(lz)), out var y) ? y : -1f;
    static float RtlRoofMin(RtlPiece pc, float x0, float x1, float z0, float z1, bool max = false)
    {
        float r = max ? -1f : float.MaxValue; bool any = false;
        for (int x = (int)Mathf.Floor(x0); x <= (int)Mathf.Floor(x1 - 1e-3f); x++)
            for (int z = (int)Mathf.Floor(z0); z <= (int)Mathf.Floor(z1 - 1e-3f); z++)
                if (pc.RoofMap.TryGetValue((x, z), out var y)) { r = max ? Mathf.Max(r, y) : Mathf.Min(r, y); any = true; }
        return any ? r : -1f;
    }
    // the arch profile across the hump (max over the hump length behind the headwall)
    static float RtlArch(RtlPiece pc, float lx) => RtlRoofMin(pc, lx - 0.5f, lx + 0.5f, -28f, -3f, true);

    static Vector3 RtlLocal(RtlPlaced it, float wx, float wz) => RtlRot(new Vector3(wx - it.Pos.X, 0, wz - it.Pos.Z), -it.Yaw);
    static Vector3 RtlWorld(RtlPlaced it, Vector3 l) => it.Pos + RtlRot(l, it.Yaw);

    // approach in front of a portal: 18 m at floor height, then a 12 % ramp up out of a cutting or down an embankment
    // until it meets the natural ground (never below 2 m above the sea)
    void RtlApron(RtlPlaced it, RtlSettings s)
    {
        float floor = it.Pos.Y - 0.15f;
        var o = it.Pos; var fo = RtlRot(new Vector3(0, 0, 1), it.Yaw);
        float zEnd = 18f, dir = RtlGround(o.X + fo.X * 22f, o.Z + fo.Z * 22f) >= floor ? 1f : -1f;
        while (zEnd < 18f + s.MaxCut / 0.12f + 12f && dir * (RtlGround(o.X + fo.X * zEnd, o.Z + fo.Z * zEnd) - (floor + dir * (zEnd - 18f) * 0.12f)) > 0
               && floor + dir * (zEnd - 18f) * 0.12f > 2f) zEnd += 2f;
        it.ApronEnd = zEnd; it.ApronDir = dir;
    }

    // front half of a portal (not raised by the cover cones): the road opening from the slab forward, beside it from the
    // slab's front edge
    static bool RtlFrontZone(RtlPlaced it, float wx, float wz)
    {
        var l = RtlLocal(it, wx, wz); float ax = Mathf.Abs(l.X);
        if (l.Z >= 0.3f || ax > 27f) return false;
        return ax <= 19.6f ? l.Z > RtlSplitZ - 1f : l.Z > RtlSplitZ + RtlBlockFront;
    }

    // front-half ground: road opening carved under the floor, under the wings below the hump, beside the side walls
    // between the wall foot and a 45° cutting from the wall top
    void RtlFrontFit(List<RtlPlaced> portals, Dictionary<int, float> want, System.Func<int, float> cur)
    {
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        foreach (var it in portals)
        {
            float F = it.Pos.Y, reach = 46f;
            int c0 = System.Math.Max(0, (int)((it.Pos.X - reach + half) / mps)), c1 = System.Math.Min(res - 1, (int)((it.Pos.X + reach + half) / mps) + 1);
            int r0 = System.Math.Max(0, (int)((-it.Pos.Z - reach + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-it.Pos.Z + reach + half) / mps) + 1);
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    float wx = -half + c * mps, wz = -(-half + r * mps);
                    var l = RtlLocal(it, wx, wz); float ax = Mathf.Abs(l.X);
                    if (l.Z >= 0.3f || l.Z < RtlSplitZ - RtlBlockBack || ax > 27f) continue;
                    int i = r * res + c;
                    float have = want.TryGetValue(i, out var hv) ? hv : cur(i), target = have, wgt = 1f;
                    if (ax <= 19.6f)
                    {
                        if (ax < 9.5f && l.Z >= RtlSplitZ - 1f) target = Mathf.Min(have, F - 0.4f);   // road opening (walls at ±7)
                        else if (l.Z < RtlSplitZ + RtlBlockFront) target = Mathf.Min(have, F + RtlArch(it.P, l.X) + RtlCoverP - 0.3f);   // under the slab
                        else if (ax >= 9.5f) { float rf = RtlRoofMin(it.P, l.X - 1f, l.X + 1f, l.Z - 1f, l.Z + 1f); target = Mathf.Min(have, F + (rf < 0 ? 0 : rf) - 0.6f); }
                    }
                    else
                    {
                        float lo = F + 0.6f - Mathf.Max(0, ax - 21.5f), hi = F + 4.2f + Mathf.Max(0, ax - 19.6f);
                        target = l.Z >= RtlSplitZ + RtlBlockFront ? Mathf.Clamp(have, lo, hi) : Mathf.Max(have, lo);   // beside the slab: only the wall foot
                        if (ax > 23f) { float t = Mathf.Clamp((ax - 23f) / 4f, 0, 1); wgt = 1f - t * t * (3 - 2 * t); }
                        if (l.Z > -1.5f) wgt *= Mathf.Clamp((0.3f - l.Z) / 1.8f, 0, 1);   // the apron pass shapes the headwall front
                    }
                    if (target == have || wgt <= 0) continue;
                    want[i] = Mathf.Lerp(have, target, wgt);
                }
        }
    }

    // terrain holes: texels of the road opening (|x| < 8) where the ground reaches above the road but not wholly above the hump
    PlanePaintOp RtlAlphaPaintOp(List<RtlPlan> plans, out int holes, List<(RtlPlaced it, Vector3 l, bool seam)> list = null)
    {
        holes = 0;
        if (_alphaMap?.data == null || _alphaRes < 2) return null;
        int res = _alphaRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)res;
        var idx = new List<int>(); var olds = new List<byte>(); var news = new List<byte>(); var seen = new HashSet<int>();
        foreach (var pl in plans)
            foreach (var it in pl.Items.Where(t => t.Kind == "exit"))
            {
                bool any = false; float reach = 42f, F = it.Pos.Y;
                int c0 = System.Math.Max(0, (int)((it.Pos.X - reach + half) / mps)), c1 = System.Math.Min(res - 1, (int)((it.Pos.X + reach + half) / mps));
                int r0 = System.Math.Max(0, (int)((-it.Pos.Z - reach + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-it.Pos.Z + reach + half) / mps));
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        float x0 = -half + c * mps, gz0 = -half + r * mps;
                        var l = RtlLocal(it, x0 + mps * 0.5f, -(gz0 + mps * 0.5f));
                        if (Mathf.Abs(l.X) - mps * 0.71f > 7f || l.Z - mps * 0.71f > 0.3f || l.Z < -36.5f) continue;   // texels touching the road opening (walls at ±7 m)
                        float lo = float.MaxValue, hi = float.MinValue;
                        foreach (var (dx, dz) in new[] { (0f, 0f), (mps, 0f), (0f, mps), (mps, mps), (mps * 0.5f, mps * 0.5f) })
                        { float h = HeightAt(x0 + dx, gz0 + dz); lo = Mathf.Min(lo, h); hi = Mathf.Max(hi, h); }
                        if (hi <= F - 0.25f) continue;   // under the road
                        float rf = RtlRoofMin(it.P, l.X - mps * 0.75f, l.X + mps * 0.75f, l.Z - mps * 0.75f, l.Z + mps * 0.75f, true);
                        if (rf >= 0 && lo >= F + rf + 0.05f) continue;   // wholly above the hump: the cover
                        int i = r * res + c;
                        list?.Add((it, l, rf < 0 || hi > F + rf - 0.05f));
                        if (_alphaMap.data[i] == 0 || !seen.Add(i)) continue;
                        idx.Add(i); olds.Add(_alphaMap.data[i]); news.Add(0); any = true;
                    }
                if (any) holes++;
            }
        return idx.Count == 0 ? null : new PlanePaintOp(this, _alphaMap, "road tunnel mouths", idx.ToArray(), olds.ToArray(), news.ToArray(), res);
    }

    // ---- covers: slab of rolled cubes over the middle, quarry rocks ----
    sealed class RtlCover { public string Path; public Vector3 Pos, Scale = Vector3.One; public GQuat Rot = GQuat.Identity; public Aabb Box; public RtlPlaced Portal; }
    readonly Dictionary<string, Aabb?> _rtlBoxCache = new();
    Aabb? RtlUnitBox(string path)
    {
        if (_rtlBoxCache.TryGetValue(path, out var have)) return have;
        Aabb? r = null;
        var go = ResolveDataGo(path);
        if (go != null)
        {
            var node = PlacePrefabXf(go, path, Transform3D.Identity);
            if (node != null)
            {
                var b = LocalBounds(node);
                if (b.Size.X > 0.01f && b.Size.Y > 0.01f && b.Size.Z > 0.01f) r = new Aabb(new Vector3(b.Position.X, b.Position.Y, -b.End.Z), b.Size);   // Unity space
                node.QueueFree();
            }
        }
        _rtlBoxCache[path] = r;
        return r;
    }
    string RtlCubePath() => RtlCubes.FirstOrDefault(p => RtlUnitBox(p) != null);

    // the piece's own terrain triggers are ±6 m wide; one more (no environment change) spans the whole opening between
    // the walls, so the strip along the walls under the slab is passable too (unit box: the scale is the size)
    const string RtlTrigPath = "assets/bundled/prefabs/modding/volumes_and_triggers/terrain_trigger_noenv.prefab";
    static readonly Aabb RtlTrigBox = new(new Vector3(-7.4f, -0.5f, -36.5f), new Vector3(14.8f, 10f, 37.5f));
    List<RtlCover> RtlTriggerItems(List<RtlPlan> plans) => plans.SelectMany(p => p.Items.Where(t => t.Kind == "exit"))
        .Select(it => new RtlCover { Path = RtlTrigPath, Pos = RtlWorld(it, RtlTrigBox.GetCenter()), Rot = RtlYawRoll(it.Yaw, 0), Scale = RtlTrigBox.Size, Box = RtlTrigBox, Portal = it }).ToList();

    static GQuat RtlYawRoll(float yaw, float roll)
    {
        float h = Mathf.DegToRad(yaw) * 0.5f, k = Mathf.DegToRad(roll) * 0.5f;
        return new GQuat(0, Mathf.Sin(h), 0, Mathf.Cos(h)) * new GQuat(0, 0, Mathf.Sin(k), Mathf.Cos(k));
    }

    List<RtlCover> RtlCoverItems(List<RtlPlan> plans, RtlSettings s)
    {
        var res = new List<RtlCover>();
        string cube = RtlCubePath();
        var rnd = new System.Random(s.Seed * 7919 + 17);
        foreach (var pl in plans)
            foreach (var it in pl.Items.Where(t => t.Kind == "exit"))
            {
                float F = it.Pos.Y, zb = RtlSplitZ - RtlBlockBack, zf = RtlSplitZ + RtlBlockFront, depth = zf - zb, zc = (zb + zf) * 0.5f;
                if (cube != null)
                {
                    var ub = RtlUnitBox(cube).Value;
                    void Cube(Vector3 lc, Vector3 size, float roll)
                    {
                        var sc = new Vector3(size.X / ub.Size.X, size.Y / ub.Size.Y, size.Z / ub.Size.Z);
                        var q = RtlYawRoll(it.Yaw, roll);
                        var wc = RtlWorld(it, lc);
                        var pos = wc - q * (ub.GetCenter() * sc);
                        res.Add(new RtlCover { Path = cube, Pos = pos, Rot = q, Scale = sc, Box = new Aabb(lc - size * 0.5f, size), Portal = it });
                    }
                    // strips across the hump, each rolled to the chord of the arch, top RtlCoverP above it
                    float[] xs = { -19.2f, -17f, -15f, -13f, -11f, -9.5f, -8f, -6.5f, -5f, -3.5f, -2f, -0.7f, 0.7f, 2f, 3.5f, 5f, 6.5f, 8f, 9.5f, 11f, 13f, 15f, 17f, 19.2f };
                    for (int k = 0; k + 1 < xs.Length; k++)
                    {
                        float xa = xs[k], xb = xs[k + 1];
                        float ya = RtlArch(it.P, Mathf.Clamp(xa, -18.5f, 18.5f)), yb = RtlArch(it.P, Mathf.Clamp(xb, -18.5f, 18.5f));
                        if (ya < 0 || yb < 0) continue;
                        var a = new Vector2(xa, ya); var b = new Vector2(xb, yb); var d = b - a; float len = d.Length();
                        var nrm = new Vector2(-d.Y, d.X).Normalized(); if (nrm.Y < 0) nrm = -nrm;
                        // sagitta: highest arch point above the chord inside the strip
                        float sag = 0;
                        for (float x = xa; x <= xb; x += 0.25f) { float y = RtlArch(it.P, x), t = (x - xa) / (xb - xa); sag = Mathf.Max(sag, y - Mathf.Lerp(ya, yb, t)); }
                        float thick = RtlCoverP + sag + 0.3f, sink = 0.3f;
                        var mid = (a + b) * 0.5f + nrm * (thick * 0.5f - sink);
                        float roll = Mathf.RadToDeg(Mathf.Atan2(d.Y, d.X));
                        Cube(new Vector3(mid.X, mid.Y, zc), new Vector3(len + 0.35f, thick, depth), roll);
                    }
                    // outer ends beside the side walls, down into the ground
                    foreach (int sd in new[] { -1, 1 })
                    {
                        float x0 = 18.6f, x1 = 22.4f, gmin = float.MaxValue;
                        for (float x = x0; x <= x1; x += 1f) for (float z = zb; z <= zf; z += 2f) { var w = RtlWorld(it, new Vector3(sd * x, 0, z)); gmin = Mathf.Min(gmin, RtlGround(w.X, w.Z)); }
                        float top = F + RtlArch(it.P, sd * 18.5f) + RtlCoverP, bot = Mathf.Min(gmin, F + 1f) - 0.6f;
                        if (top - bot < 0.5f) continue;
                        Cube(new Vector3(sd * (x0 + x1) * 0.5f, (top + bot) * 0.5f - F, zc), new Vector3(x1 - x0, top - bot, depth), 0f);
                    }
                }
                // quarry rocks: along the slab front on the hump, on its corners, at the wing ends of the headwall
                var spots = new List<(float x, float z, bool onRoof, float size)>();
                foreach (float x in new[] { -15f, -9.5f, -4f, 1.5f, 7f, 12.5f, 17f }) spots.Add((x + (float)rnd.NextDouble() - 0.5f, zf + 2.2f, true, 4.8f));
                foreach (float x in new[] { -21.5f, 21.5f }) { spots.Add((x * 1.08f, zf + 1.5f, false, 6f)); spots.Add((x * 1.08f, zb + 1f, false, 6f)); }
                foreach (float x in new[] { -22f, 22f }) spots.Add((x * 1.05f, -3f, false, 5f));
                foreach (var (x, z, onRoof, size) in spots)
                {
                    string path = RtlQuarry[rnd.Next(RtlQuarry.Length)];
                    var bb = CvPrefabBox(path) ?? new Aabb(new Vector3(-1, -1, -1), new Vector3(2, 2, 2));
                    float ext = Mathf.Max(bb.Size.X, bb.Size.Z);
                    float sc = Mathf.Clamp(size / Mathf.Max(0.5f, ext), 0.6f, 4f), syaw = (float)rnd.NextDouble() * 360f;
                    var scale = new Vector3(sc, sc * (0.9f + 0.4f * (float)rnd.NextDouble()), sc);
                    float rad = Mathf.Sqrt(bb.Size.X * bb.Size.X + bb.Size.Z * bb.Size.Z) * 0.5f * sc;
                    float baseY;
                    if (onRoof) baseY = F + Mathf.Max(0, RtlRoofMin(it.P, x - rad, x + rad, z - rad, z + rad, true));   // rests on the hump's highest point under it
                    else
                    {
                        if (Mathf.Abs(x) - rad < 19.7f) continue;   // never into the side wall
                        float g = float.MaxValue; for (float a = 0; a < 6.28f; a += 0.8f) { var w = RtlWorld(it, new Vector3(x + Mathf.Cos(a) * rad * 0.6f, 0, z + Mathf.Sin(a) * rad * 0.6f)); g = Mathf.Min(g, RtlGround(w.X, w.Z)); }
                        baseY = g;
                    }
                    float sink = bb.Size.Y * scale.Y * 0.25f;
                    var wpos = RtlWorld(it, new Vector3(x, 0, z)); wpos.Y = baseY - bb.Position.Y * scale.Y - sink;
                    var q = RtlYawRoll(it.Yaw + syaw, 0);
                    res.Add(new RtlCover { Path = path, Pos = wpos, Rot = q, Scale = scale, Box = new Aabb(new Vector3(x - rad, baseY - sink - F, z - rad), new Vector3(rad * 2, bb.Size.Y * scale.Y, rad * 2)), Portal = it });
                }
            }
        return res;
    }

    // cover pieces that would reach into the road opening (below the ceiling over |x| < 7) or onto the apron
    string RtlCoverClip(RtlCover c)
    {
        var it = c.Portal; float F = it.Pos.Y;
        var bx = c.Box;
        if (bx.End.Z > 0.2f && bx.Position.Z < 30f && bx.Position.X < 8f && bx.End.X > -8f) return "on the road in front of the portal";
        if (c.Path.Contains("/cubes/"))
        {
            // bottom face of the rolled cube (its 4 lower corners and edge mid points) against the hump
            var ub = RtlUnitBox(c.Path).Value;
            for (int k = 0; k < 9; k++)
            {
                float fx = (k % 3) * 0.5f, fz = (k / 3) * 0.5f;
                var lp = new Vector3(ub.Position.X + ub.Size.X * fx, ub.Position.Y, ub.Position.Z + ub.Size.Z * fz) * c.Scale;
                var w = c.Pos + c.Rot * lp; var l = RtlRot(w - it.Pos, -it.Yaw);
                if (Mathf.Abs(l.X) < 7f && l.Z < 0 && l.Z > -36f)
                {
                    float ceil = it.P.CeilMap.TryGetValue(((int)Mathf.Floor(l.X), (int)Mathf.Floor(l.Z)), out var cy) ? cy : RtlRoofAt(it.P, l.X, l.Z) - 0.5f;
                    if (l.Y < ceil + 0.1f) return $"cube reaches into the opening at x {l.X:0.0} (bottom {l.Y:0.00} m, ceiling {ceil:0.00} m)";
                }
            }
        }
        else if (c.Path == RtlCliff) return RtlCliffClip(c);   // RoadTunnelPortalFit.cs
        else if (Mathf.Abs(bx.GetCenter().X) < 19.6f)
        {
            float top = RtlRoofMin(it.P, bx.Position.X, bx.End.X, bx.Position.Z, bx.End.Z, true);
            if (top >= 0 && bx.Position.Y < top - bx.Size.Y * 0.5f) return "rock sunk into the hump";
        }
        return null;
    }

    // ---- what the map already has: blockers (refuse) and decor (removed) ----
    sealed class RtlObs { public Vector3 Min, Max; public bool Decor; public Inst Ins; public string Name; }
    List<RtlObs> _rtlObs;
    Dictionary<(int, int), List<int>> _rtlObsGrid;
    List<(Vector2 a, Vector2 b, bool river)> _rtlRails;
    const float RtlObsCell = 32f;

    static bool RtlIsDecor(string p)
    {
        if (p == null) return false;
        p = p.ToLowerInvariant();
        return p.Contains("/autospawn/resource/") || p.Contains("/autospawn/decor/") || p.Contains("/autospawn/collectable/") || p.Contains("/content/nature/")
            || p.Contains("/foliage/") || p.Contains("bush") || p.Contains("/trees/") || p.Contains("clutter");
    }

    // snapshot of instance boxes + rail lines (main thread; the searches read it from the worker)
    void RtlPrepObstacles(IEnumerable<Inst> skip = null)
    {
        var sk = skip == null ? null : new HashSet<Inst>(skip);
        var list = new List<RtlObs>(); var grid = new Dictionary<(int, int), List<int>>();
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !GodotObject.IsInstanceValid(ins.Node) || !ins.Node.IsInsideTree() || (sk != null && sk.Contains(ins))) continue;
            if (!InstanceAabb(ins, out var g)) continue;
            if (g.Size.X > 1500f || g.Size.Z > 1500f) continue;
            var o = new RtlObs { Min = new Vector3(g.Position.X, g.Position.Y, -g.End.Z), Max = new Vector3(g.End.X, g.End.Y, -g.Position.Z), Ins = ins, Name = InstPath(ins) ?? "?" };
            o.Decor = RtlIsDecor(o.Name);
            int k = list.Count; list.Add(o);
            for (int cx = (int)Mathf.Floor(o.Min.X / RtlObsCell); cx <= (int)Mathf.Floor(o.Max.X / RtlObsCell); cx++)
                for (int cz = (int)Mathf.Floor(o.Min.Z / RtlObsCell); cz <= (int)Mathf.Floor(o.Max.Z / RtlObsCell); cz++)
                { if (!grid.TryGetValue((cx, cz), out var l)) grid[(cx, cz)] = l = new List<int>(); l.Add(k); }
        }
        var rails = new List<(Vector2, Vector2, bool)>();
        foreach (var pd in _world?.paths ?? new List<RustBuild.MapIO.PathData>())
        {
            string nm = pd?.name ?? "";
            bool rail = nm.StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase), river = nm.StartsWith("River", System.StringComparison.OrdinalIgnoreCase);
            if (pd?.nodes == null || !(rail || river)) continue;
            for (int k = 0; k + 1 < pd.nodes.Length; k++) rails.Add((new Vector2(pd.nodes[k].x, pd.nodes[k].z), new Vector2(pd.nodes[k + 1].x, pd.nodes[k + 1].z), river));
        }
        _rtlObs = list; _rtlObsGrid = grid; _rtlRails = rails;
        ManholeClearanceRtlPrep();   // clear50 (ManholeClearance.cs)
    }

    IEnumerable<RtlObs> RtlObsNear(float x0, float z0, float x1, float z1)
    {
        if (_rtlObs == null) yield break;
        var seen = new HashSet<int>();
        for (int cx = (int)Mathf.Floor(x0 / RtlObsCell); cx <= (int)Mathf.Floor(x1 / RtlObsCell); cx++)
            for (int cz = (int)Mathf.Floor(z0 / RtlObsCell); cz <= (int)Mathf.Floor(z1 / RtlObsCell); cz++)
                if (_rtlObsGrid.TryGetValue((cx, cz), out var l))
                    foreach (int k in l) if (seen.Add(k)) yield return _rtlObs[k];
    }

    // obstacles overlapping a box in a piece's local frame (lmin..lmax, y relative to the piece)
    IEnumerable<RtlObs> RtlObsInBox(RtlPlaced it, Vector3 lmin, Vector3 lmax)
    {
        Vector3 wmn = new(1e9f, 0, 1e9f), wmx = new(-1e9f, 0, -1e9f);
        for (int c = 0; c < 4; c++) { var w = RtlWorld(it, new Vector3((c & 1) == 0 ? lmin.X : lmax.X, 0, (c & 2) == 0 ? lmin.Z : lmax.Z)); wmn = wmn.Min(w); wmx = wmx.Max(w); }
        foreach (var o in RtlObsNear(wmn.X, wmn.Z, wmx.X, wmx.Z))
        {
            if (o.Max.Y < it.Pos.Y + lmin.Y || o.Min.Y > it.Pos.Y + lmax.Y) continue;
            if (o.Max.X < wmn.X || o.Min.X > wmx.X || o.Max.Z < wmn.Z || o.Min.Z > wmx.Z) continue;
            // obstacle box corners into the local frame: overlap of the local bounds (conservative for turned boxes)
            Vector3 mn = new(1e9f, 0, 1e9f), mx = new(-1e9f, 0, -1e9f);
            for (int c = 0; c < 4; c++) { var l = RtlLocal(it, (c & 1) == 0 ? o.Min.X : o.Max.X, (c & 2) == 0 ? o.Min.Z : o.Max.Z); mn = mn.Min(l); mx = mx.Max(l); }
            if (mx.X < lmin.X || mn.X > lmax.X || mx.Z < lmin.Z || mn.Z > lmax.Z) continue;
            // the turned box test is coarse for big boxes: the obstacle's centre must be near too unless it is small
            yield return o;
        }
    }

    // portal zone in the local frame: the piece, its cover, the apron and cutting
    static (Vector3 mn, Vector3 mx) RtlPortalZone(RtlPlaced it) => (new Vector3(-23.5f, -2f, -37f), new Vector3(23.5f, 15f, Mathf.Max(18f, it.ApronEnd) + 4f));

    // why a solved plan cannot be built here (null = fine); decor in the portal zones is collected for removal
    string RtlClipWhy(RtlPlan pl, List<RtlObs> decor = null, bool topo = true)
    {
        if (_rtlObs == null) return null;
        foreach (var it in pl.Items)
        {
            bool exit = it.Kind == "exit";
            var (mn, mx) = exit ? RtlPortalZone(it) : (it.P.Bb.Position - new Vector3(1, 1, 1), it.P.Bb.End + new Vector3(1, 1, 1));
            if (ManholeClearanceRtlWhy(it, mn, mx) is string cw) return cw;   // clear50: 20 m from caves, sewers, dungeons, labs
            foreach (var o in RtlObsInBox(it, mn, mx))
            {
                if (o.Decor) { if (exit) decor?.Add(o); continue; }
                return $"it would clip {System.IO.Path.GetFileNameWithoutExtension(o.Name)}";
            }
            if (!exit) continue;
            // monument ground and rail lines at the portal
            if (topo && _topo != null && _topoRes > 1)
            {
                float half = _heightSize * 0.5f, mps = _heightSize / (float)_topoRes;
                for (float x = mn.X; x <= mx.X; x += 4f)
                    for (float z = mn.Z; z <= mx.Z; z += 4f)
                    {
                        var w = RtlWorld(it, new Vector3(x, 0, z));
                        int c = (int)((w.X + half) / mps), r = (int)((-w.Z + half) / mps);
                        if (c < 0 || r < 0 || c >= _topoRes || r >= _topoRes) continue;
                        int t = _topo[r * _topoRes + c];
                        if ((t & 1024) != 0) return "a portal would sit on monument ground";
                        if ((t & (128 | 16384 | 65536)) != 0) return "a portal would open into water";
                    }
            }
            if (_rtlRails != null)
                foreach (var (a, b, river) in _rtlRails)
                {
                    var la = RtlLocal(it, a.X, a.Y); var lb = RtlLocal(it, b.X, b.Y);
                    for (int k = 0; k <= 8; k++) { var p = la.Lerp(lb, k / 8f); if (p.X > mn.X - 4 && p.X < mx.X + 4 && p.Z > mn.Z - 4 && p.Z < mx.Z + 4) return river ? "a portal would open onto a river" : "a portal would cut a rail line"; }
                }
        }
        return null;
    }
}
