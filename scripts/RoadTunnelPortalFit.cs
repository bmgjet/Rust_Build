using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GQuat = Godot.Quaternion;

namespace RustBuild;

// Road tunnel portals, third pass (tunnel25), measured from a portal the user fixed by hand:
//   • the cube slab covers the whole hump, from just behind the headwall (z -3.4) to near its back (z -34.6); on a side
//     where the hill is higher the strips beside the opening and the end block are thickened so the slab meets the hill;
//   • one big cliff rock (cliff_hills_mid_b, 29 × 6 × 24 m, pivot at its base) on each shoulder, turned to face the
//     portal and rolled down the shoulder (outer edge in the ground); two or three small quarry rocks on the crown;
//   • a concrete ramp (concrete_d_cube 20 × 1 × 10 m) from the road up to the portal floor, its top flush with the floor
//     at the mouth and its far end just under the road;
//   • terrain holes over the whole road opening from behind the slab front to the mouth (hidden by the piece and the
//     slab) and in front of the headwall only under the ramp.
public partial class Main
{
    const float RtlSlabBack = -34.6f, RtlSlabFront = -3.4f, RtlHoleBack = -24.5f, RtlRampZ0 = -0.4f;
    const string RtlCliff = "assets/content/nature/rocks/v4/cliff_hills_mid_b.prefab", RtlRampCube = "assets/bundled/prefabs/modding/cubes/concrete_d_cube.prefab";
    static readonly Vector3 RtlRampSize = new(20f, 1f, 10f);

    // Unity Quaternion.Euler(pitch, yaw, roll): z, then x, then y
    static GQuat RtlEuler(float yaw, float pitch, float roll)
    {
        float h = Mathf.DegToRad(yaw) * 0.5f, p = Mathf.DegToRad(pitch) * 0.5f, k = Mathf.DegToRad(roll) * 0.5f;
        return new GQuat(0, Mathf.Sin(h), 0, Mathf.Cos(h)) * new GQuat(Mathf.Sin(p), 0, 0, Mathf.Cos(p)) * new GQuat(0, 0, Mathf.Sin(k), Mathf.Cos(k));
    }

    // how much higher the hill beside the slab is than the slab's outer edge (0..2.5 m: the extra slab height there)
    float RtlSideRaise(RtlPlaced it, int sd)
    {
        float sum = 0; int n = 0;
        for (float x = 22f; x <= 30f; x += 2f)
            for (float z = -30f; z <= -8f; z += 2f) { var w = RtlWorld(it, new Vector3(sd * x, 0, z)); sum += RtlGround(w.X, w.Z); n++; }
        float high = sum / n - it.Pos.Y, edge = RtlArch(it.P, sd * 18.5f) + RtlCoverP;
        return Mathf.Clamp(high - edge - 1.5f, 0f, 2.5f);
    }
    static float RtlStripExtra(float x, float raise) => Mathf.Abs(x) < 7f ? 0f : raise * Mathf.Clamp((Mathf.Abs(x) - 5.5f) / 7f, 0.5f, 1f);

    // corners of a placed prefab's box in the portal frame (y relative to the floor)
    static IEnumerable<Vector3> RtlBoxCorners(RtlPlaced it, Aabb ub, Vector3 pos, GQuat q, Vector3 sc)
    {
        for (int c = 0; c < 8; c++)
        {
            var lp = new Vector3((c & 1) == 0 ? ub.Position.X : ub.End.X, (c & 2) == 0 ? ub.Position.Y : ub.End.Y, (c & 4) == 0 ? ub.Position.Z : ub.End.Z) * sc;
            var w = pos + q * lp;
            yield return RtlRot(w - it.Pos, -it.Yaw);
        }
    }
    static Aabb RtlLocalBox(IEnumerable<Vector3> pts) { var l = pts.ToList(); var mn = l.Aggregate((a, b) => a.Min(b)); var mx = l.Aggregate((a, b) => a.Max(b)); return new Aabb(mn, mx - mn); }

    // a point of the portal frame inside the road opening below its ceiling
    bool RtlInOpening(RtlPlaced it, Vector3 l, float margin = 0.1f)
    {
        if (Mathf.Abs(l.X) >= 7f || l.Z >= 0 || l.Z <= -36f) return false;
        float ceil = it.P.CeilMap.TryGetValue(((int)Mathf.Floor(l.X), (int)Mathf.Floor(l.Z)), out var cy) ? cy : RtlRoofAt(it.P, l.X, l.Z) - 0.5f;
        return l.Y < ceil + margin;
    }

    List<RtlCover> _rtlLastRamps = new();

    // the cliff's base (a grid over its box bottom) and its box corners must stay out of the opening and off the apron
    string RtlCliffClip(RtlCover c)
    {
        var it = c.Portal; var cb = CvPrefabBox(c.Path);
        if (cb == null) return "no cliff box";
        var ub = cb.Value;
        for (int i = 0; i <= 6; i++)
            for (int j = 0; j <= 6; j++)
                foreach (float fy in new[] { 0f, 0.5f })
                {
                    var lp = new Vector3(ub.Position.X + ub.Size.X * i / 6f, ub.Position.Y + ub.Size.Y * fy, ub.Position.Z + ub.Size.Z * j / 6f) * c.Scale;
                    var l = RtlRot(c.Pos + c.Rot * lp - it.Pos, -it.Yaw);
                    if (RtlInOpening(it, l, 0.3f)) return $"cliff reaches into the opening at x {l.X:0.0} z {l.Z:0.0} (y {l.Y:0.0})";
                    if (l.Z > 0.2f && Mathf.Abs(l.X) < 21f && l.Y < 12f) return "cliff over the mouth";
                }
        return null;
    }

    List<RtlCover> RoadTunnelsRtlCoverItems(List<RtlPlan> plans, RtlSettings s)
    {
        var res = new List<RtlCover>();
        string cube = RtlCubePath();
        var rnd = new System.Random(s.Seed * 7919 + 17);
        foreach (var pl in plans)
            foreach (var it in pl.Items.Where(t => t.Kind == "exit"))
            {
                float F = it.Pos.Y, zb = RtlSlabBack, zf = RtlSlabFront, depth = zf - zb, zc = (zb + zf) * 0.5f;
                float[] raise = { RtlSideRaise(it, -1), RtlSideRaise(it, 1) };
                float Raise(float x) => raise[x < 0 ? 0 : 1];
                var extraAt = new Dictionary<float, float>();
                if (cube != null)
                {
                    var ub = RtlUnitBox(cube).Value;
                    RtlCover Cube(Vector3 lc, Vector3 size, float roll)
                    {
                        var sc = new Vector3(size.X / ub.Size.X, size.Y / ub.Size.Y, size.Z / ub.Size.Z);
                        var q = RtlYawRoll(it.Yaw, roll);
                        var pos = RtlWorld(it, lc) - q * (ub.GetCenter() * sc);
                        return new RtlCover { Path = cube, Pos = pos, Rot = q, Scale = sc, Box = new Aabb(lc - size * 0.5f, size), Portal = it };
                    }
                    // strips across the hump, each rolled to the chord of the arch, top RtlCoverP above it (+ the side extra,
                    // half of it down into the hump, as long as nothing reaches into the opening)
                    float[] xs = { -19.2f, -17f, -15f, -13f, -11f, -9.5f, -8f, -6.5f, -5f, -3.5f, -2f, -0.7f, 0.7f, 2f, 3.5f, 5f, 6.5f, 8f, 9.5f, 11f, 13f, 15f, 17f, 19.2f };
                    for (int k = 0; k + 1 < xs.Length; k++)
                    {
                        float xa = xs[k], xb = xs[k + 1];
                        float ya = RtlArch(it.P, Mathf.Clamp(xa, -18.5f, 18.5f)), yb = RtlArch(it.P, Mathf.Clamp(xb, -18.5f, 18.5f));
                        if (ya < 0 || yb < 0) continue;
                        var a = new Vector2(xa, ya); var b = new Vector2(xb, yb); var d = b - a; float len = d.Length();
                        var nrm = new Vector2(-d.Y, d.X).Normalized(); if (nrm.Y < 0) nrm = -nrm;
                        float sag = 0;
                        for (float x = xa; x <= xb; x += 0.25f) { float y = RtlArch(it.P, x), t = (x - xa) / (xb - xa); sag = Mathf.Max(sag, y - Mathf.Lerp(ya, yb, t)); }
                        float roll = Mathf.RadToDeg(Mathf.Atan2(d.Y, d.X)), xm = (xa + xb) * 0.5f;
                        RtlCover made = null;
                        foreach (float f in new[] { 1f, 0.5f, 0f })
                        {
                            float e = RtlStripExtra(xm, Raise(xm)) * f;
                            float thick = RtlCoverP + sag + 0.3f + e * 2f, sink = 0.3f + e;
                            var mid = (a + b) * 0.5f + nrm * (thick * 0.5f - sink);
                            var c = Cube(new Vector3(mid.X, mid.Y, zc), new Vector3(len + 0.35f, thick, depth), roll);
                            if (RtlCoverClip(c) == null || f == 0f) { made = c; extraAt[xm] = e; break; }
                        }
                        res.Add(made);
                    }
                    // outer ends beside the side walls, down into the ground
                    foreach (int sd in new[] { -1, 1 })
                    {
                        float x0 = 18.6f, x1 = 22.4f, gmin = float.MaxValue, r = raise[sd < 0 ? 0 : 1];
                        for (float x = x0; x <= x1; x += 1f) for (float z = zb; z <= zf; z += 2f) { var w = RtlWorld(it, new Vector3(sd * x, 0, z)); gmin = Mathf.Min(gmin, RtlGround(w.X, w.Z)); }
                        float top = F + RtlArch(it.P, sd * 18.5f) + RtlCoverP + r, bot = Mathf.Min(gmin, F + 1f) - 0.6f - r * 0.5f;
                        if (top - bot < 0.5f) continue;
                        res.Add(Cube(new Vector3(sd * (x0 + x1) * 0.5f, (top + bot) * 0.5f - F, zc), new Vector3(x1 - x0, top - bot, depth), 0f));
                    }
                }
                float SlabTop(float x) { float e = 0; float best = 99; foreach (var kv in extraAt) if (Mathf.Abs(kv.Key - x) < best) { best = Mathf.Abs(kv.Key - x); e = kv.Value; } return RtlArch(it.P, Mathf.Clamp(x, -18.5f, 18.5f)) + RtlCoverP + e; }
                // a cliff rock on each shoulder: base sunk 1.6 m under the slab top at |x| 14, rolled down the shoulder
                // (at least so its outer bottom edge is in the ground, its inner edge clear of the opening)
                var cb = CvPrefabBox(RtlCliff);
                if (cb != null && pool.TryGetId(RtlCliff) != null)
                    foreach (int sd in new[] { -1, 1 })
                    {
                        float topIn = SlabTop(sd * 8f), topOut = RtlArch(it.P, sd * 18.5f) + RtlCoverP + raise[sd < 0 ? 0 : 1];
                        float roll0 = Mathf.RadToDeg(Mathf.Atan2(topIn - topOut, 12f)) + 5f;
                        float yawJ = (float)(rnd.NextDouble() * 6 - 3), pitch = (float)(rnd.NextDouble() * 12 - 6);
                        var lpos = new Vector3(sd * 14.2f, SlabTop(sd * 14f) - 1.6f, RtlSplitZ + 0.3f);
                        var pos = RtlWorld(it, lpos);
                        RtlCover pick = null, fallback = null;
                        for (float roll = roll0; roll <= 40f; roll += 2f)
                        {
                            var q = RtlEuler(it.Yaw + 180f + yawJ, pitch, sd * roll);
                            var cs = RtlBoxCorners(it, cb.Value, pos, q, Vector3.One).ToList();
                            var c = new RtlCover { Path = RtlCliff, Pos = pos, Rot = q, Box = RtlLocalBox(cs), Portal = it };
                            if (RtlCoverClip(c) != null) continue;
                            fallback ??= c;
                            bool buried = cs.Where(p => Mathf.Abs(p.X) > 21f).All(p => { if (p.Y > c.Box.Position.Y + 1.5f) return true; var w = RtlWorld(it, p); return p.Y <= RtlGround(w.X, w.Z) - F + 0.3f; });
                            if (buried) { pick = c; break; }
                        }
                        if ((pick ?? fallback) != null) res.Add(pick ?? fallback);
                    }
                // small quarry rocks on the crown between the cliffs
                foreach (float x0 in new[] { -4f, -0.5f, 3.5f })
                {
                    if (rnd.NextDouble() < 0.25 || RoadTunnelRocksDensity(s) > 0) continue;   // RoadTunnelRocks.cs places the crest rocks instead
                    float x = x0 + (float)rnd.NextDouble() - 0.5f, z = -12.8f + (float)rnd.NextDouble() * 2f - 1f;
                    string path = RtlQuarry[1 + rnd.Next(RtlQuarry.Length - 1)];
                    var bb = CvPrefabBox(path) ?? new Aabb(new Vector3(-1, -1, -1), new Vector3(2, 2, 2));
                    float sc = Mathf.Clamp(3.2f / Mathf.Max(0.5f, Mathf.Max(bb.Size.X, bb.Size.Z)), 0.6f, 2f), syaw = (float)rnd.NextDouble() * 360f;
                    var scale = new Vector3(sc, sc * (0.9f + 0.4f * (float)rnd.NextDouble()), sc);
                    float rad = Mathf.Sqrt(bb.Size.X * bb.Size.X + bb.Size.Z * bb.Size.Z) * 0.5f * sc;
                    float baseY = F + SlabTop(x) - 0.5f;
                    var wpos = RtlWorld(it, new Vector3(x, 0, z)); wpos.Y = baseY - bb.Position.Y * scale.Y;
                    res.Add(new RtlCover { Path = path, Pos = wpos, Rot = RtlYawRoll(it.Yaw + syaw, 0), Scale = scale, Box = new Aabb(new Vector3(x - rad, baseY - F, z - rad), new Vector3(rad * 2, bb.Size.Y * scale.Y, rad * 2)), Portal = it });
                }
            }
        return res;
    }

    // concrete ramp in front of each mouth (placed after the roads so it meets the final ground)
    List<RtlCover> RtlRampItems(List<RtlPlan> plans)
    {
        var res = new List<RtlCover>();
        if (pool.TryGetId(RtlRampCube) == null || RtlUnitBox(RtlRampCube) == null) return res;
        var ub = RtlUnitBox(RtlRampCube).Value;
        foreach (var it in plans.SelectMany(p => p.Items.Where(t => t.Kind == "exit")))
        {
            float F = it.Pos.Y, z1 = RtlRampZ0 + RtlRampSize.Z, g = float.MaxValue;
            foreach (float x in new[] { -6f, 0f, 6f }) { var w = RtlWorld(it, new Vector3(x, 0, z1)); g = Mathf.Min(g, RtlGround(w.X, w.Z)); }
            float topIn = F + 0.02f, topOut = Mathf.Clamp(g - 0.25f, F - 1.2f, F - 0.1f);
            float a = Mathf.Atan2(topIn - topOut, RtlRampSize.Z);
            var q = RtlEuler(it.Yaw + 180f, -Mathf.RadToDeg(a), 0);
            float zc = RtlRampZ0 + RtlRampSize.Z * 0.5f, yc = (topIn + topOut) * 0.5f - RtlRampSize.Y * 0.5f / Mathf.Cos(a);
            var sc = new Vector3(RtlRampSize.X / ub.Size.X, RtlRampSize.Y / ub.Size.Y, RtlRampSize.Z / ub.Size.Z);
            var pos = RtlWorld(it, new Vector3(0, yc - F, zc)) - q * (ub.GetCenter() * sc);
            res.Add(new RtlCover { Path = RtlRampCube, Pos = pos, Rot = q, Scale = sc, Box = new Aabb(new Vector3(-RtlRampSize.X * 0.5f, topOut - F - 1f, RtlRampZ0), new Vector3(RtlRampSize.X, topIn - topOut + 1f, RtlRampSize.Z)), Portal = it });
        }
        return res;
    }

    // terrain holes: the whole road opening (walls at ±7 m) from RtlHoleBack to the mouth, in front of the headwall only
    // where the ramp lies over them; further back (buried part) only where the ground still crosses the opening
    // highest top of the cube covers (slab, end blocks, ramp) over a world point (Unity), -inf where none
    float RtlCubeTop(List<RtlCover> covers, float wx, float wz)
    {
        float best = float.NegativeInfinity;
        if (covers == null) return best;
        foreach (var c in covers)
        {
            if (!c.Path.Contains("/cubes/")) continue;
            var ub = RtlUnitBox(c.Path); if (ub == null) continue;
            // vertical line (wx, t, wz) in the cube's unit frame: A + t·B; slab test per axis
            var inv = c.Rot.Inverse();
            var A = inv * (new Vector3(wx, 0, wz) - c.Pos); var B = inv * Vector3.Up;
            A /= c.Scale; B /= c.Scale;
            float t0 = float.NegativeInfinity, t1 = float.PositiveInfinity; bool hit = true;
            for (int k = 0; k < 3 && hit; k++)
            {
                float a = A[k], bb = B[k], lo = ub.Value.Position[k], hi = ub.Value.End[k];
                if (Mathf.Abs(bb) < 1e-6f) { if (a < lo || a > hi) hit = false; continue; }
                float u = (lo - a) / bb, v = (hi - a) / bb; if (u > v) (u, v) = (v, u);
                t0 = Mathf.Max(t0, u); t1 = Mathf.Min(t1, v); if (t0 > t1) hit = false;
            }
            if (hit) best = Mathf.Max(best, t1);
        }
        return best;
    }

    // a terrain point with its hole hidden: under the piece's roof (inside the concrete) or under a cube cover's top
    bool RtlHoleHidden(RtlPlaced it, List<RtlCover> covers, float wx, float wz, float g, float tol = 0.05f)
    {
        var l = RtlLocal(it, wx, wz);
        float rf = RtlRoofAt(it.P, l.X, l.Z);
        if (rf >= 0 && g <= it.Pos.Y + rf - 0.05f) return true;
        return g <= RtlCubeTop(covers, wx, wz) + tol;
    }

    PlanePaintOp RtlAlphaOp(List<RtlPlan> plans, out int holes, List<RtlCover> covers, List<(RtlPlaced it, Vector3 l, bool front)> list = null)
    {
        holes = 0;
        if (_alphaMap?.data == null || _alphaRes < 2) return null;
        int res = _alphaRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)res;
        var idx = new List<int>(); var olds = new List<byte>(); var news = new List<byte>(); var seen = new HashSet<int>();
        foreach (var pl in plans)
            foreach (var it in pl.Items.Where(t => t.Kind == "exit"))
            {
                bool any = false; float reach = 42f, F = it.Pos.Y;
                float yr = Mathf.DegToRad(it.Yaw), e = mps * 0.5f * (Mathf.Abs(Mathf.Cos(yr)) + Mathf.Abs(Mathf.Sin(yr))) + 0.02f;   // tunnel46: the texel's half extent across the portal frame (was the half diagonal: holes up to 0.25 m wider)
                int c0 = System.Math.Max(0, (int)((it.Pos.X - reach + half) / mps)), c1 = System.Math.Min(res - 1, (int)((it.Pos.X + reach + half) / mps));
                int r0 = System.Math.Max(0, (int)((-it.Pos.Z - reach + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-it.Pos.Z + reach + half) / mps));
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        float x0 = -half + c * mps, gz0 = -half + r * mps;
                        var l = RtlLocal(it, x0 + mps * 0.5f, -(gz0 + mps * 0.5f));
                        if (Mathf.Abs(l.X) - e > 7f || l.Z - e > 0.3f || l.Z < RtlSlabBack + e) continue;
                        bool front = l.Z + e > 0.3f;
                        if (front && (Mathf.Abs(l.X) + e > RtlRampSize.X * 0.5f || l.Z + e > RtlRampZ0 + RtlRampSize.Z - 0.5f)) continue;   // not under the ramp
                        if (l.Z < RtlHoleBack)
                        {
                            float lo = float.MaxValue, hi = float.MinValue;
                            foreach (var (dx, dz) in new[] { (0f, 0f), (mps, 0f), (0f, mps), (mps, mps), (mps * 0.5f, mps * 0.5f) })
                            { float h = HeightAt(x0 + dx, gz0 + dz); lo = Mathf.Min(lo, h); hi = Mathf.Max(hi, h); }
                            if (hi <= F - 0.25f) continue;
                            float rf = RtlRoofMin(it.P, l.X - mps * 0.75f, l.X + mps * 0.75f, l.Z - mps * 0.75f, l.Z + mps * 0.75f, true);
                            if (rf >= 0 && lo >= F + rf + 0.05f) continue;
                        }
                        // only where the terrain over the whole texel is hidden (under the roof or a cube top): on a hill the
                        // ground can stand far above the slab, a hole there would be an open pit in the hillside
                        bool hidden = true;
                        foreach (var (dx, dz) in new[] { (0f, 0f), (mps, 0f), (0f, mps), (mps, mps), (mps * 0.5f, mps * 0.5f) })
                            if (!RtlHoleHidden(it, covers, x0 + dx, -(gz0 + dz), HeightAt(x0 + dx, gz0 + dz), front ? 0.2f : 0.05f)) { hidden = false; break; }
                        if (!hidden) continue;
                        int i = r * res + c;
                        list?.Add((it, l, front));
                        if (_alphaMap.data[i] == 0 || !seen.Add(i)) continue;
                        idx.Add(i); olds.Add(_alphaMap.data[i]); news.Add(0); any = true;
                    }
                if (any) holes++;
            }
        return idx.Count == 0 ? null : new PlanePaintOp(this, _alphaMap, "road tunnel mouths", idx.ToArray(), olds.ToArray(), news.ToArray(), res);
    }

    List<RtlPlaced> RtlMapPortals()
    {
        var pc = RtlGet("exit"); var res = new List<RtlPlaced>();
        if (pc == null) return res;
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !GodotObject.IsInstanceValid(ins.Node) || !(InstPath(ins) ?? "").Contains("road_tunnel_double_exit")) continue;
            var g = ins.Node.GlobalTransform; var bz = g.Basis.Z;
            res.Add(new RtlPlaced { P = pc, Pos = new Vector3(g.Origin.X, g.Origin.Y, -g.Origin.Z), Yaw = Mathf.RadToDeg(Mathf.Atan2(-bz.X, bz.Z)), Kind = "exit" });
        }
        return res;
    }
}
