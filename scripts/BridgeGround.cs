using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;
using PD = RustBuild.MapIO.PathData;

namespace RustBuild;

// bridge46: the ground round road / rail bridges (Bridges.cs hooks).
//   • Under the deck the road's own embankment (its fill reaches ~16 m from the road line) stayed in the river valley: the
//     channel cut only covered the river's cross-section. Now the ground under the deck is also rebuilt from the ground
//     beside the road (lower only, never below the water outside the river), the road's gravel is replaced by the ground
//     beside it (the river's own texture in the channel) and Road / Roadside topology is cleared under the deck.
//   • Road decks are 2 m wider. Road signs and power poles on the deck or its ramps move just outside the deck's edge,
//     onto the ground (along to the dry bank when the edge is over the water); the poles keep their order, so wires stay.
//   • Ramps fall away sideways at about 1 : 2.4 (was 1 : 1.8) and slope down under the deck ends instead of a sheer face;
//     the change is blurred into the ground round it (the road on the ramp stays exact).
//   • Monuments: no height / splat / topology / alpha / water change within 6 m of a monument (its bounds or its Monument
//     topology), faded in over 12 m. A ramp that would reach a monument is made steeper (up to 12 % roads / 6 % rails);
//     if it still does, the bridge is skipped with the reason. Kept rail spurs near a bridge are protected the same way.
//   • Prefabs are no longer lifted with the ramp ground (ice shelves and cliffs floated on its edges); the TerrainSettle41
//     pass moves small decor with the ground and removes rocks the new ground left floating or buried.
//   • Sidings: every siding / parallel track within reach of a rail bridge's ramps is removed whole too (Gen39Siding).
public partial class Main
{
    const float BridgeGroundMonHard = 6f, BridgeGroundMonFade = 8f, BridgeGroundRailHard = 3f, BridgeGroundRailFade = 6f;
    sealed class BridgeMonument { public Transform3D Inv; public Vector3 C, E; public float Y; public string Name; }
    List<BridgeMonument> _bridgeGroundMons = new();
    float[] _bridgeGroundMonDist; int _bridgeGroundMonN; float _bridgeGroundMonCell = 4f;
    List<(List<Vector3> p, float[] c, string name)> _bridgeGroundKeptRails = new();
    readonly HashSet<string> _bridgeGroundRide = new();   // bridge57: rails joining the planned bridge's line on its ramps (not protected from it)
    List<GAABB> _bridgeGroundSoft = new();
    List<(List<Vector3> p, float[] c, string name, float hw)> _bridgeGroundPlanRails = new();   // other rail lines near the bridge being built (fill would bury them)
    public bool BridgeGroundOn = true;   // the verifier can compare with the old behaviour

    // ---------------------------------------------------------------- protected areas (monuments, kept rail spurs, ice)
    void BridgeGroundPrepare()
    {
        _bridgeGroundMons = new(); _bridgeGroundKeptRails = new(); _bridgeGroundSoft = new(); _bridgeGroundMonDist = null; _bridgeGroundMoved.Clear(); _bridgeGroundPlanRails = new(); _bridgeGroundRide.Clear(); RoadBridgesReset();
        if (!BridgeGroundOn || _heightRaw == null) return;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins); if (p == null) continue;
            string l = p.ToLowerInvariant();
            if (l.Contains("/monument/"))
            {
                if (BsMonBounds(p) is not { } bb) continue;
                _bridgeGroundMons.Add(new BridgeMonument { Inv = ins.Node.GlobalTransform.AffineInverse(), C = bb.c, E = bb.e, Y = ins.Node.GlobalPosition.Y, Name = System.IO.Path.GetFileNameWithoutExtension(p) });
            }
            else if ((l.Contains("ice_sheet") || l.Contains("ice_shelf") || l.Contains("iceberg") || l.Contains("ice_cliff") || l.Contains("/unique_environment/")) && DcWorldAabb(ins, out var box) && Mathf.Max(box.Size.X, box.Size.Z) > 3f)
                _bridgeGroundSoft.Add(box);
        }
        // Monument topology → distance (m) on a coarse grid
        if (_topo != null && _topoRes >= 2)
        {
            float half = _heightSize * 0.5f, cell = _bridgeGroundMonCell; int n = Mathf.CeilToInt(_heightSize / cell), tr = _topoRes; float tm = _heightSize / (float)tr;
            var d = new float[n * n]; const float Big = 1e9f;
            for (int i = 0; i < d.Length; i++) d[i] = Big;
            bool any = false;
            for (int r = 0; r < tr; r++)
                for (int c = 0; c < tr; c++)
                {
                    if ((_topo[r * tr + c] & 0x400) == 0) continue;
                    int gc = System.Math.Min(n - 1, (int)((c + 0.5f) * tm / cell)), gr = System.Math.Min(n - 1, (int)((r + 0.5f) * tm / cell));
                    d[gr * n + gc] = 0; any = true;
                }
            if (any)
            {
                const float D1 = 1f, D2 = 1.4142f;
                for (int r = 0; r < n; r++) for (int c = 0; c < n; c++)
                {
                    int i = r * n + c; float v = d[i];
                    if (c > 0) v = Mathf.Min(v, d[i - 1] + D1);
                    if (r > 0) { v = Mathf.Min(v, d[i - n] + D1); if (c > 0) v = Mathf.Min(v, d[i - n - 1] + D2); if (c < n - 1) v = Mathf.Min(v, d[i - n + 1] + D2); }
                    d[i] = v;
                }
                for (int r = n - 1; r >= 0; r--) for (int c = n - 1; c >= 0; c--)
                {
                    int i = r * n + c; float v = d[i];
                    if (c < n - 1) v = Mathf.Min(v, d[i + 1] + D1);
                    if (r < n - 1) { v = Mathf.Min(v, d[i + n] + D1); if (c < n - 1) v = Mathf.Min(v, d[i + n + 1] + D2); if (c > 0) v = Mathf.Min(v, d[i + n - 1] + D2); }
                    d[i] = v;
                }
                _bridgeGroundMonDist = d; _bridgeGroundMonN = n;
            }
        }
        GD.Print($"[bridges] keep-clear: {_bridgeGroundMons.Count} monuments, Monument topology {(_bridgeGroundMonDist != null ? "yes" : "none")}, {_bridgeGroundSoft.Count} ice / unique pieces");
    }

    // distance (m) from a Unity-space point to the nearest monument (bounds or Monument topology); name of the nearest
    float BridgeGroundMonDistAt(Vector2 u, out string name)
    {
        name = null; float best = 1e9f;
        foreach (var m in _bridgeGroundMons)
        {
            var l = m.Inv * new Vector3(u.X, m.Y, -u.Y) - m.C;
            float dx = Mathf.Max(0f, Mathf.Abs(l.X) - m.E.X), dz = Mathf.Max(0f, Mathf.Abs(l.Z) - m.E.Z), d = Mathf.Sqrt(dx * dx + dz * dz);
            if (d < best) { best = d; name = m.Name; }
        }
        if (_bridgeGroundMonDist != null)
        {
            float half = _heightSize * 0.5f; int n = _bridgeGroundMonN;
            int c = Mathf.Clamp((int)((u.X + half) / _bridgeGroundMonCell), 0, n - 1), r = Mathf.Clamp((int)((-u.Y + half) / _bridgeGroundMonCell), 0, n - 1);
            float g = _bridgeGroundMonDist[r * n + c];
            if (RoadBridgesOn && g > 0f)
            {   // road47: bilinear between cell centres (the 4 m steps made 2.7 m steps in the 1 : 1.5 taper beside monuments)
                float fx = Mathf.Clamp((u.X + half) / _bridgeGroundMonCell - 0.5f, 0f, n - 1.001f), fy = Mathf.Clamp((-u.Y + half) / _bridgeGroundMonCell - 0.5f, 0f, n - 1.001f);
                int x0 = (int)fx, y0 = (int)fy; float tx = fx - x0, ty = fy - y0;
                float bl = Mathf.Lerp(Mathf.Lerp(_bridgeGroundMonDist[y0 * n + x0], _bridgeGroundMonDist[y0 * n + x0 + 1], tx), Mathf.Lerp(_bridgeGroundMonDist[(y0 + 1) * n + x0], _bridgeGroundMonDist[(y0 + 1) * n + x0 + 1], tx), ty);
                g = Mathf.Max(0f, bl - 0.71f);   // never more than the cell value allows (1 m / m distance field)
            }
            float d = Mathf.Max(0f, g * _bridgeGroundMonCell - _bridgeGroundMonCell * 0.75f);
            if (d < best) { best = d; name = d < 60f ? BridgeGroundNearestMonName(u) : "a monument"; }
        }
        return best;
    }
    string BridgeGroundNearestMonName(Vector2 u)
    {
        string n = "a monument"; float b = 400f;
        foreach (var m in _bridgeGroundMons) { var o = m.Inv.AffineInverse().Origin; float d = new Vector2(o.X, -o.Z).DistanceTo(u); if (d < b) { b = d; n = m.Name; } }
        return n;
    }

    static float BridgeGroundS(float d, float a, float f) { float t = Mathf.Clamp((d - a) / f, 0f, 1f); return t * t * (3 - 2 * t); }

    // how much a bridge may change the ground here: 0 inside a monument (+ margin) or on a kept rail spur, 1 clear of them
    float BridgeGroundHard(Vector2 u) => BridgeGroundHard(u, out _);
    float BridgeGroundHard(Vector2 u, out string why)
    {
        why = null;
        if (!BridgeGroundOn) return 1f;
        float w = 1f, md = BridgeGroundMonDistAt(u, out var mn);
        if (md < BridgeGroundMonHard + BridgeGroundMonFade) { w = BridgeGroundS(md, BridgeGroundMonHard, BridgeGroundMonFade); why = mn; }
        foreach (var (p, c, name) in _bridgeGroundKeptRails)
        {
            if (_bridgeGroundRide.Contains(name)) continue;   // bridge57: a spur joining this bridge's line on a ramp rides up with it
            float d = BrDist(p, c, u);
            if (d >= BridgeGroundRailHard + BridgeGroundRailFade) continue;
            float v = BridgeGroundS(d, BridgeGroundRailHard, BridgeGroundRailFade);
            if (v < w) { w = v; why = "the rail spur " + name; }
        }
        foreach (var (p, c, name, hw) in _bridgeGroundPlanRails)
        {
            float d = BrDist(p, c, u) - hw;
            if (d >= 2f + BridgeGroundRailFade) continue;
            float v = BridgeGroundS(d, 2f, BridgeGroundRailFade);
            if (v < w) { w = v; why = "the rail line " + name; }
        }
        if (RoadBridgesOn) w = RoadBridgesBuiltHard(u, w, ref why);   // road47: bridges already built
        w = RoadEndsHard(u, w, ref why);   // RoadEnds.cs: other roads / rails running in the river
        return w;
    }

    // free distance (m) past the hard margin of the nearest protected area (monument, kept spur, other rail line)
    // newH: the ground height planned there (a ramp's fill that stays under a rail line beside it is no threat to it)
    float BridgeGroundFree(Vector2 u, out string why, float newH = float.NaN, bool raise = false)
    {
        why = null; if (!BridgeGroundOn) return 1e9f;
        float best = BridgeGroundMonDistAt(u, out var mn) - BridgeGroundMonHard; why = mn;
        foreach (var (p, c, name) in _bridgeGroundKeptRails) { if (_bridgeGroundRide.Contains(name)) continue; float d = BrDist(p, c, u) - BridgeGroundRailHard; if (d < best) { best = d; why = "the rail spur " + name; } }
        foreach (var (p, c, name, hw) in _bridgeGroundPlanRails)
        {
            float dd = BrDist(p, c, u) - hw;
            if (BridgesOn && !float.IsNaN(newH) && dd > 1f) { BrRiverOffset(p, c, u, out float rs); if (newH <= BrAt(p, c, rs).Y - 0.3f) continue; }   // bridge57: a road ramp beside a rail, under it (road and rail crossing a river side by side)
            float d = dd - 2f; if (d < best) { best = d; why = "the rail line " + name; }
        }
        if (RoadBridgesOn) best = RoadBridgesBuiltFree(u, best, ref why);   // road47
        best = RoadEndsFree(u, best, ref why, raise);   // RoadEnds.cs
        return best;
    }

    // side fill only: also not under ice shelves / icebergs (they can't be re-seated)
    float BridgeGroundSoft(Vector2 u)
    {
        float w = 1f;
        foreach (var b in _bridgeGroundSoft)
        {
            float dx = Mathf.Max(0f, Mathf.Max(b.Position.X - u.X, u.X - b.End.X)), dz = Mathf.Max(0f, Mathf.Max(b.Position.Z - (-u.Y), -u.Y - b.End.Z));
            w = Mathf.Min(w, BridgeGroundS(Mathf.Sqrt(dx * dx + dz * dz), 2f, 6f));
        }
        return w;
    }

    // ---------------------------------------------------------------- 1. under the deck: the road's fill back to the ground beside it
    void BridgeGroundLateral(BrPlan p, Dictionary<int, float> news, System.Func<int, float> cur, HashSet<int> lowered, List<Vector3> rp, float[] rc)
    {
        if (!BridgeGroundOn) return;
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        float hw = p.DeckW * 0.5f, wayHw = Mathf.Max(1.5f, p.X.Way.width * 0.5f), D = Mathf.Max(hw, wayHw) + 14f + RoadBridgesBendOff(p);   // road47: wider where the road bends off the deck
        float a0 = -BrExt - 2f, a1 = p.Len + BrExt + 2f;
        var A2 = XZ(p.A);
        var corners = new[] { A2 + p.Dir * a0 + p.Right * D, A2 + p.Dir * a0 - p.Right * D, A2 + p.Dir * a1 + p.Right * D, A2 + p.Dir * a1 - p.Right * D };
        int c0 = System.Math.Max(0, (int)((corners.Min(v => v.X) + half) / mps)), c1 = System.Math.Min(res - 1, (int)((corners.Max(v => v.X) + half) / mps) + 1);
        int r0 = System.Math.Max(0, (int)((-corners.Max(v => v.Y) + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-corners.Min(v => v.Y) + half) / mps) + 1);
        // the ground beside the road at each station along the deck (two samples a side, outside the fill)
        var side = new Dictionary<int, (float l, float r)>();
        (float l, float r) Side(float al)
        {
            int k = Mathf.RoundToInt(al);
            if (side.TryGetValue(k, out var v)) return v;
            var f = A2 + p.Dir * k;
            float S(int sg) { var q1 = f + p.Right * (sg * D); var q2 = f + p.Right * (sg * (D + 6f)); return (HeightAt(q1.X, -q1.Y) + HeightAt(q2.X, -q2.Y)) * 0.5f; }
            return side[k] = (S(1), S(-1));
        }
        for (int r = r0; r <= r1; r++)
            for (int c = c0; c <= c1; c++)
            {
                var u = new Vector2(-half + c * mps, -(-half + r * mps));
                var d = u - A2; float al = d.Dot(p.Dir), sc = d.Dot(p.Right), ac = Mathf.Abs(sc);
                if (al < a0 || al > a1 || ac > D) continue;
                float w = 1f - BridgeGroundS(ac, D - 7f, 7f);
                if (w <= 0f) continue;
                var (hl, hr) = Side(al);
                float target = Mathf.Lerp(hr, hl, (sc + D) / (2f * D));
                float wl = BrWaterLocal(p, rp, rc, u, out float sso), so = Mathf.Abs(sso);
                if (so <= p.Rw + 1f) continue;   // bridge56: the wet channel is the section cut's (the ground beside the road there is the river further down a steep river)
                target = Mathf.Max(target, wl + 0.4f);   // dry ground stays dry (bridge56: at the river's level there)
                if (BridgesOn)
                {   // bridge56: never under a 1 : 1.5 slope down from the deck's ends (the ground beside a deck end over a valley wall
                    // was cut to the low ground further out: a notch, a gap between the land and the bridge)
                    float sd = Mathf.Max(0f, ac - hw);
                    float cA = p.YA - p.Depth - new Vector2(Mathf.Max(0f, al + BrExt), sd).Length() / 1.5f;
                    float cB = p.YB - p.Depth - new Vector2(Mathf.Max(0f, p.Len + BrExt - al), sd).Length() / 1.5f;
                    target = Mathf.Max(target, Mathf.Max(cA, cB));
                }
                int i = r * res + c; float cv = cur(i), nv = Mathf.Lerp(cv, Mathf.Min(cv, target), w);
                if (nv < cv - 0.01f) { news[i] = nv; if (cv - nv > 0.3f) lowered.Add(i); }
            }
    }

    // ---------------------------------------------------------------- blend + protect the bridge's height change before it is applied
    bool BridgeGroundShape(BrPlan p, Dictionary<int, float> news, HashSet<int> core, List<Vector3> rp, float[] rc)
    {
        if (!BridgeGroundOn || news.Count == 0) return true;
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        float H(int i) => YOff + _heightRaw[i] / 32766f * MaxH;
        const int Pad = 5;
        int r0 = int.MaxValue, r1 = int.MinValue, c0 = int.MaxValue, c1 = int.MinValue;
        foreach (int i in news.Keys) { int r = i / res, c = i % res; r0 = System.Math.Min(r0, r); r1 = System.Math.Max(r1, r); c0 = System.Math.Min(c0, c); c1 = System.Math.Max(c1, c); }
        r0 = System.Math.Max(0, r0 - Pad); c0 = System.Math.Max(0, c0 - Pad); r1 = System.Math.Min(res - 1, r1 + Pad); c1 = System.Math.Min(res - 1, c1 + Pad);
        int w = c1 - c0 + 1, h = r1 - r0 + 1;
        var D = new float[w * h];
        foreach (var kv in news) { int r = kv.Key / res - r0, c = kv.Key % res - c0; D[r * w + c] = kv.Value - H(kv.Key); }
        // two box passes (radius 2 texels) for a gentle blend into the ground round it
        float[] Blur(float[] src)
        {
            var tmp = new float[src.Length]; var o = new float[src.Length];
            for (int r = 0; r < h; r++) for (int c = 0; c < w; c++) { float s = 0; int n = 0; for (int k = -2; k <= 2; k++) { int cc = c + k; if (cc < 0 || cc >= w) continue; s += src[r * w + cc]; n++; } tmp[r * w + c] = s / n; }
            for (int r = 0; r < h; r++) for (int c = 0; c < w; c++) { float s = 0; int n = 0; for (int k = -2; k <= 2; k++) { int rr = r + k; if (rr < 0 || rr >= h) continue; s += tmp[rr * w + c]; n++; } o[r * w + c] = s / n; }
            return o;
        }
        var B = Blur(Blur(D));
        string conflict = null;
        news.Clear();
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
            {
                int k = r * w + c, i = (r0 + r) * res + c0 + c;
                bool isCore = core.Contains(i);
                float f = isCore ? D[k] : B[k];
                if (f > 0.01f && !isCore)
                {   // fill (also what the blur spread) stays under a 1 : 1.5 slope up from the water's edge
                    var u0 = new Vector2(-half + (c0 + c) * mps, -(-half + (r0 + r) * mps));
                    float cap = Mathf.Min(p.WaterY + 0.2f, H(i)) + Mathf.Max(0f, Mathf.Abs(BrRiverOffset(rp, rc, u0, out _)) - p.Rw - 1f) / 1.5f;
                    f = Mathf.Max(Mathf.Min(0f, D[k]), Mathf.Min(f, cap - H(i)));
                }
                if (Mathf.Abs(f) < 0.01f && Mathf.Abs(D[k]) < 0.01f) continue;
                var u = new Vector2(-half + (c0 + c) * mps, -(-half + (r0 + r) * mps));
                // near a protected area the change tapers at 1 : 1.5 at most, to nothing at its hard margin
                float lim = Mathf.Max(0f, BridgeGroundFree(u, out var why, H(i) + (isCore ? D[k] : f), (isCore ? D[k] : f) > 0f)) / 1.5f;
                if (isCore && Mathf.Abs(D[k]) > lim + 0.3f && conflict == null) conflict = $"{why ?? "a monument"} (at {u.X:0}, {u.Y:0})";
                f = Mathf.Clamp(f, -lim, lim);
                if (Mathf.Abs(f) < 0.01f) continue;
                news[i] = H(i) + f;
            }
        RailRampsLimitSlope(p, news, core, r0, c0, w, h, rp, rc);   // rail46: no new slope steeper than ~1 : 1.45 (exact strip and wet channel kept)
        RoadBridgesFillUp(p, news, core, r0, c0, w, h, rp, rc);   // road47: fill up to the road's exact strip at ~1 : 1.45 (no face under road deck ends)
        // the deck itself over a protected area
        if (conflict == null && !p.NoRamps)
            for (float t = -BrExt; t <= p.Len + BrExt && conflict == null; t += 2f)
                for (int sg = -1; sg <= 1; sg++)
                {
                    var q = XZ(p.A) + p.Dir * t + p.Right * (sg * p.DeckW * 0.5f);
                    if (BridgeGroundMonDistAt(q, out var why) < BridgeGroundMonHard + (RoadBridgesOn ? 2f : BridgeGroundMonFade)) { p.Fail = $"the bridge would cross {why ?? "a monument"}"; return false; }
                }
        if (conflict != null) { p.Fail = $"its ramp would reach {conflict}"; return false; }
        return true;
    }

    // dry runs (nothing applied): a ramp that reaches a monument gets steeper, else the bridge is skipped
    string BridgeGroundFit(BrPlan plan)
    {
        if (!BridgeGroundOn) return null;
        string fail = null;
        // other rail lines (not this way, nor pieces joined to it) are kept clear: the ramp's fill would bury them
        _bridgeGroundPlanRails = new(); _bridgeGroundRide.Clear();
        var way = plan.X.Way; var wpp = BrPts(way); var wcc = BrCum(wpp);
        var mid = (XZ(plan.A) + XZ(plan.B)) * 0.5f; float reach = plan.Len * 0.5f + (plan.LrA + plan.LrB) * 1.5f + 80f;
        foreach (var o in _world.paths)
        {
            if (o == way || o?.nodes == null || o.nodes.Length < 2 || !(o.name ?? "").StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase)) continue;
            if (!o.nodes.Any(n => new Vector2(n.x, n.z).DistanceTo(mid) < reach)) continue;
            // a piece carrying the line on from one of its ends is part of it; a branch joining it on the ramp is not
            bool Cont(Vector2 e) => XZ(wpp[0]).DistanceTo(e) < 8f || XZ(wpp[^1]).DistanceTo(e) < 8f;
            if (plan.X.Rail && (Cont(new Vector2(o.nodes[0].x, o.nodes[0].z)) || Cont(new Vector2(o.nodes[^1].x, o.nodes[^1].z)))) continue;
            // bridge57: a branch joining the line on a ramp (not on the deck) rides up with it (BridgeRailJunctionsFollow): its junction stays
            if (plan.X.Rail && BridgesOn && BridgeGroundJoinS(o, wpp, wcc) is float js && (js < plan.SA - BrExt - 2f || js > plan.SB + BrExt + 2f)) { _bridgeGroundRide.Add(o.name); continue; }
            var op = BrPts(o); _bridgeGroundPlanRails.Add((op, BrCum(op), o.name, Mathf.Max(2f, o.width * 0.5f)));
        }
        float baseG = plan.X.Rail ? 0.035f : 0.07f, maxG = plan.X.Rail ? 0.06f : RoadBridgesRoadGMax();
        foreach (float s in RoadBridgesOn && !plan.X.Rail ? new[] { 1f, 1.3f, 1.7f, 2.2f, 3.4f, 5.2f } : new[] { 1f, 1.3f, 1.7f, 2.2f, 3.4f })   // road47: road ramps up to the road generator's slope limit
        {
            if (s > 1f && baseG * s > maxG * 1.01f && plan.Steep * baseG >= maxG * 0.99f) break;
            plan.Steep = s; plan.Dry = true; plan.Fail = null; plan.Info = new BrBuilt();
            BrTerrain(plan, null);
            plan.Dry = false;
            if (plan.Fail == null) { plan.Info = new BrBuilt(); return null; }
            fail = plan.Fail;
            if (fail.StartsWith("the bridge would cross")) break;
        }
        plan.Info = new BrBuilt();
        return fail;
    }

    // ---------------------------------------------------------------- 2. road signs / power poles to the outside of the deck
    static bool BridgeGroundIsEdgeProp(string p)
    {
        if (p == null) return false;
        string l = p.ToLowerInvariant();
        return (l.Contains("roadsign") && l.Contains("spawner")) || (l.Contains("/powerline") && !l.Contains("platform")) || l.Contains("power_pole") || l.Contains("powerpole");
    }

    readonly List<Inst> _bridgeGroundMoved = new();
    HashSet<Inst> BridgeGroundProps(BrPlan p, List<IUndoable> ops)
    {
        var moved = new HashSet<Inst>();
        if (!BridgeGroundOn) return moved;
        var wp = BrPts(p.X.Way); var wc = BrCum(wp); var rp = BrPts(p.X.River); var rc = BrCum(rp);
        float hw = p.DeckW * 0.5f, edge = hw + 1.5f;
        var A2 = XZ(p.A);
        float sLo = p.SA - BrExt - Mathf.Max(0f, p.RampA), sHi = p.SB + BrExt + Mathf.Max(0f, p.RampB);
        foreach (var ins in instances.ToList())
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || ins.GroupId != 0) continue;
            string path = InstPath(ins);
            if (!BridgeGroundIsEdgeProp(path)) continue;
            var gp = ins.Node.GlobalPosition; var u = new Vector2(gp.X, -gp.Z);
            if (u.DistanceTo((XZ(p.A) + XZ(p.B)) * 0.5f) > p.Len * 0.5f + p.RampA + p.RampB + 60f) continue;
            var d = u - A2; float al = d.Dot(p.Dir), sc = d.Dot(p.Right);
            Vector2 to;
            if (al >= -BrExt - 1f && al <= p.Len + BrExt + 1f)
            {
                if (Mathf.Abs(sc) >= hw + 0.8f) continue;
                int sg = sc >= 0 ? 1 : -1;
                // over the water: along to the nearer bank
                float a = al, step = al < p.Len * 0.5f ? -2f : 2f;
                for (int g = 0; g < 200; g++)
                {
                    var q = A2 + p.Dir * a + p.Right * (sg * edge);
                    if (Mathf.Abs(BrRiverOffset(rp, rc, q, out _)) >= p.Rw + 3f || a < -BrExt - 2f || a > p.Len + BrExt + 2f) break;
                    a += step;
                }
                to = A2 + p.Dir * a + p.Right * (sg * edge);
            }
            else
            {
                float s = BrProj(wp, wc, u);
                if (s < sLo || s > sHi) continue;
                var f = XZ(BrAt(wp, wc, s)); var t = BrTan(wp, wc, s); var nrm = new Vector2(t.Y, -t.X);
                float lat = (u - f).Dot(nrm);
                if (Mathf.Abs(lat) >= hw + 0.8f) continue;
                to = f + nrm * ((lat >= 0 ? 1 : -1) * edge);
            }
            var before = ins.Node.GlobalTransform; var after = before; after.Origin = new Vector3(to.X, before.Origin.Y, -to.Y);
            var op = new TransformOp(this, ins, before, after); op.DoRedo(); ops.Add(op);
            moved.Add(ins); _bridgeGroundMoved.Add(ins);
        }
        return moved;
    }

    // after the terrain change: the moved props on the ground
    void BridgeGroundReseat(IEnumerable<Inst> moved, List<IUndoable> ops)
    {
        foreach (var ins in moved)
        {
            if (!InstAlive(ins)) continue;
            var before = ins.Node.GlobalTransform; var after = before;
            after.Origin = new Vector3(before.Origin.X, HeightAt(before.Origin.X, before.Origin.Z), before.Origin.Z);
            if (Mathf.Abs(after.Origin.Y - before.Origin.Y) < 0.01f) continue;
            var op = new TransformOp(this, ins, before, after); op.DoRedo(); ops.Add(op);
        }
    }

    // ---------------------------------------------------------------- 3. under the deck: splat from beside the road, no Road topology
    void BridgeGroundDeckGround(BrPlan p, List<IUndoable> ops, List<Vector3> rp, float[] rc, System.Func<Vector2, Vector2?> riverSrc)
    {
        if (!BridgeGroundOn || p.NoRamps) return;
        float half = _heightSize * 0.5f, hw = p.DeckW * 0.5f, wayHw = Mathf.Max(1.5f, p.X.Way.width * 0.5f), paint = Mathf.Max(hw, wayHw + 3f), D = Mathf.Max(hw, wayHw) + 14f;
        var A2 = XZ(p.A);
        float abPad = RoadBridgesAbandSet(p, wayHw);   // road47: the stretch of road the deck replaces (where it bends off the deck) is cleaned too
        bool Under(Vector2 u, float pad, out float al, out float ac) { var d = u - A2; al = d.Dot(p.Dir); ac = Mathf.Abs(d.Dot(p.Right)); return al >= 0f && al <= p.Len && ac <= pad; }
        bool BridgeGroundUnderTopo(Vector2 u, float pad, float cell) { var d = u - A2; float al = d.Dot(p.Dir); return al >= -cell * 0.75f && al <= p.Len + cell * 0.75f && Mathf.Abs(d.Dot(p.Right)) <= pad; }
        (int c0, int c1, int r0, int r1) Box(float cell, float pad)
        {
            var cs = new[] { A2 - p.Dir * cell + p.Right * pad, A2 - p.Dir * cell - p.Right * pad, XZ(p.B) + p.Dir * cell + p.Right * pad, XZ(p.B) + p.Dir * cell - p.Right * pad };   // road47: one cell past the ends
            int n = (int)Mathf.Round(_heightSize / cell);
            return (System.Math.Max(0, (int)((cs.Min(v => v.X) + half) / cell)), System.Math.Min(n - 1, (int)((cs.Max(v => v.X) + half) / cell) + 1),
                    System.Math.Max(0, (int)((-cs.Max(v => v.Y) + half) / cell)), System.Math.Min(n - 1, (int)((-cs.Min(v => v.Y) + half) / cell) + 1));
        }
        if (_splat != null && _splatRes >= 2)
        {
            int n = _splatRes, plane = n * n; float sm = _heightSize / (float)n;
            var before = (byte[])_splat.Clone(); var after = (byte[])_splat.Clone(); int changed = 0;
            var (c0, c1, r0, r1) = Box(sm, Mathf.Max(paint + 3f, abPad));
            int Cell(Vector2 q) => Mathf.Clamp((int)((-q.Y + half) / sm), 0, n - 1) * n + Mathf.Clamp((int)((q.X + half) / sm), 0, n - 1);
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    var u = new Vector2(-half + (c + 0.5f) * sm, -(-half + (r + 0.5f) * sm));
                    bool inU = Under(u, paint + 3f, out float al, out float ac); float da = abPad > 0f ? RoadBridgesAbandDist(u) : 1e9f;
                    if (!inU && da > wayHw + 3f) continue;
                    float a = RoadBridgesDeckHard(u); if (a <= 0f) continue;   // road47: only monuments keep their texture
                    float w = Mathf.Max(inU ? 1f - BridgeGroundS(ac, paint, 3f) : 0f, 1f - BridgeGroundS(da, wayHw + 1.5f, 1.5f)) * a;
                    int k = r * n + c, ks = -1;
                    float so = Mathf.Abs(BrRiverOffset(rp, rc, u, out _));
                    if (so < p.Rw + 2f && riverSrc(u) is { } rs) ks = Cell(rs);
                    else
                    {   // the spot beside the road (either side, outside its fill) with the least gravel / no road
                        float best = float.MaxValue; var f = A2 + p.Dir * al;
                        foreach (float off in new[] { D + 2f, -(D + 2f), D + 8f, -(D + 8f) })
                        {
                            var q = f + p.Right * off; int kq = Cell(q);
                            float score = before[7 * plane + kq] / 255f + Mathf.Abs(off) * 0.002f;
                            if (_topo != null && _topoRes == n && (_topo[kq] & (2048 | 524288)) != 0) score += 1f;
                            if (score < best) { best = score; ks = kq; }
                        }
                    }
                    if (ks < 0) continue;
                    for (int l = 0; l < 8; l++) after[l * plane + k] = (byte)Mathf.RoundToInt(Mathf.Lerp(before[l * plane + k], before[l * plane + ks], w));
                    changed++;
                }
            if (changed > 0) { var op = BulkPaintOp.Create(this, 0, -1, "bridge deck ground", before, after, n); if (op != null) { op.DoRedo(); ops.Add(op); } }
        }
        if (_topo != null && _topoRes >= 2)
        {   // bridge62: road bridges lose Road / Roadside under the deck (road47); every bridge loses Forest / Forestside there, the server
            // spawned trees on the ends of the deck where the road's own topology was gone
            int clear = p.X.Rail ? (32 | 64) : (2048 | 4096 | 32 | 64);
            int n = _topoRes; float tm = _heightSize / (float)n;
            var idx = new List<int>(); var ol = new List<int>(); var nw = new List<int>();
            var (c0, c1, r0, r1) = Box(tm, Mathf.Max(hw + 6f, abPad));
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    var u = new Vector2(-half + (c + 0.5f) * tm, -(-half + (r + 0.5f) * tm));
                    if (RoadBridgesOn ? !(BridgeGroundUnderTopo(u, hw + 6f, tm) || (abPad > 0f && RoadBridgesAbandDist(u) <= wayHw + 3f)) || RoadBridgesDeckHard(u) < 0.2f : !Under(u, hw + 6f, out _, out _) || BridgeGroundHard(u) < 1f) continue;   // road47: cells reaching in under the deck ends too; only monuments keep theirs
                    int i = r * n + c, o = _topo[i], v = o & ~clear;
                    if (v == o) continue;
                    idx.Add(i); ol.Add(o); nw.Add(v);
                }
            if (idx.Count > 0) { var op = new TopoPaintOp(this, idx.ToArray(), ol.ToArray(), nw.ToArray()); op.DoRedo(); ops.Add(op); }
        }
    }

    // ---------------------------------------------------------------- 5. sidings near rail bridges
    // rails (hierarchy ≥ 1, not the bridged line) that come within reach of a main-line rail bridge's deck or ramps
    HashSet<PD> BridgeGroundNearRails(List<PD> rails)
    {
        var near = new HashSet<PD>();
        if (!BridgeGroundOn) return near;
        var st = BrCfg();
        foreach (var x in BrCrossings(false, true))
        {
            if (x.Way.hierarchy >= 1) continue;   // a siding's own crossing: Gen39 removes or bridges it
            if (BrMakePlan(x, st, out var plan) != null) continue;
            var wp = BrPts(x.Way); var wc = BrCum(wp);
            float rise = Mathf.Max(0f, Mathf.Max(plan.YA - HeightAt(plan.A.X, -plan.A.Z), plan.YB - HeightAt(plan.B.X, -plan.B.Z)));
            float lat = Mathf.Max(1.5f, x.Way.width * 0.5f) + 4f + rise * 2.4f + 6f;
            float s0 = Mathf.Max(0f, plan.SA - plan.LrA * 1.5f - 10f), s1 = Mathf.Min(wc[^1], plan.SB + plan.LrB * 1.5f + 10f);
            var corr = new List<Vector3>(); for (float s = s0; s <= s1; s += 4f) corr.Add(BrAt(wp, wc, s));
            if (corr.Count < 2) continue;
            var cc = BrCum(corr);
            foreach (var o in rails)
            {
                if (o == x.Way || o.hierarchy < 1 || near.Contains(o)) continue;
                foreach (var n in o.nodes)
                    if (BrDist(corr, cc, new Vector2(n.x, n.z)) < lat) { near.Add(o); GD.Print($"[bridges] {o.name} comes within {lat:0} m of the rail bridge on {x.Way.name} at ({x.P.X:0}, {x.P.Y:0})"); break; }
            }
        }
        return near;
    }

    // a kept siding near a bridge: protected (the ramp shortens or the bridge is skipped, the siding stays whole)
    void BridgeGroundKeep(PD w, HashSet<PD> near)
    {
        if (!BridgeGroundOn || near == null) return;
        var p = BrPts(w); _bridgeGroundKeptRails.Add((p, BrCum(p), w.name));
    }

    bool BridgeGroundJoined(PD w, Vector2 e) => _world.paths.Any(o => o != w && o?.nodes != null && o.nodes.Length >= 2 && (o.name ?? "").StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase) && BrDist(BrPts(o), BrCum(BrPts(o)), e) < 6f);

    BridgeGroundSnap _b46s;

    sealed class BridgeGroundSnap
    {
        public short[] H; public byte[] Splat, Alpha; public int[] Topo;
        public Dictionary<Inst, Vector3> Pos = new(); public HashSet<Inst> BadBefore = new();
        public Dictionary<PD, (bool a, bool b)> RailEnds = new();
        public List<(Transform3D inv, Vector3 c, Vector3 e, float y, string n)> Mons = new();
    }

    string BridgeGroundCheck()
    {
        var s = _b46s;
        if (s == null || _heightRaw == null) return "FAIL no build snapshot (gen, then build)";
        var fails = new List<string>(); var info = new List<string>();
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        info.Add($"{BrLast.Count} bridges ({BrLast.Count(b => b.Rail)} rail), skipped {BrSkipped.Count}" + (BrSkipped.Count > 0 ? ": " + string.Join("; ", BrSkipped.Take(6)) : "") + (_brSidingNote.Length > 0 ? " | sidings: " + _brSidingNote : ""));
        bool InMon(Vector2 u)
        {
            foreach (var m in s.Mons) { var l = m.inv * new Vector3(u.X, m.y, -u.Y) - m.c; if (Mathf.Abs(l.X) <= m.e.X && Mathf.Abs(l.Z) <= m.e.Z) return true; }
            if (s.Topo != null) { int tr = _topoRes; int c = Mathf.Clamp((int)((u.X + half) / _heightSize * tr), 0, tr - 1), r = Mathf.Clamp((int)((-u.Y + half) / _heightSize * tr), 0, tr - 1); if ((s.Topo[r * tr + c] & 0x400) != 0) return true; }
            return false;
        }
        // monument texels
        int mh = 0, ms = 0, mt = 0, ma = 0; var monHit = new HashSet<string>();
        for (int i = 0; i < _heightRaw.Length; i++) if (_heightRaw[i] != s.H[i]) { var u = new Vector2(-half + (i % res) * mps, -(-half + (i / res) * mps)); if (InMon(u)) { mh++; if (monHit.Count < 4) monHit.Add($"h({u.X:0},{u.Y:0})"); } }
        if (s.Splat != null && _splat != null) { int n = _splatRes, pl = n * n; float sm = _heightSize / (float)n; for (int k = 0; k < pl; k++) { bool ch = false; for (int l = 0; l < 8 && !ch; l++) ch = _splat[l * pl + k] != s.Splat[l * pl + k]; var uu = new Vector2(-half + (k % n + 0.5f) * sm, -(-half + (k / n + 0.5f) * sm)); if (ch && InMon(uu)) { ms++; if (monHit.Count < 8) monHit.Add($"s({uu.X:0},{uu.Y:0} allow {BridgeGroundHard(uu):0.00})"); } } }
        if (s.Topo != null && _topo != null) { int n = _topoRes; float tm = _heightSize / (float)n; for (int k = 0; k < _topo.Length; k++) { var uu = new Vector2(-half + (k % n + 0.5f) * tm, -(-half + (k / n + 0.5f) * tm)); if (_topo[k] != s.Topo[k] && InMon(uu)) { mt++; if (monHit.Count < 12) monHit.Add($"t({uu.X:0},{uu.Y:0} {s.Topo[k]:X}->{_topo[k]:X} allow {BridgeGroundHard(uu):0.00})"); } } }
        if (s.Alpha != null && _alphaMap?.data != null) { int n = _alphaRes; float am = _heightSize / (float)n; for (int k = 0; k < s.Alpha.Length; k++) if (_alphaMap.data[k] != s.Alpha[k] && InMon(new Vector2(-half + (k % n + 0.5f) * am, -(-half + (k / n + 0.5f) * am)))) ma++; }
        info.Add($"monument texels changed: height {mh}, splat {ms}, topology {mt}, alpha {ma} ({s.Mons.Count} monuments)");
        if (mh + ms + mt + ma > 0) fails.Add($"monument texels changed: h {mh} s {ms} t {mt} a {ma} {string.Join(",", monHit)}");
        // slope at the edges of the change (changed texels next to unchanged ones)
        float Slope(short[] h, int r, int c)
        {
            if (r <= 0 || c <= 0 || r >= res - 1 || c >= res - 1) return 0f;
            float dx = (h[r * res + c + 1] - h[r * res + c - 1]) / 32766f * MaxH / (2 * mps), dz = (h[(r + 1) * res + c] - h[(r - 1) * res + c]) / 32766f * MaxH / (2 * mps);
            return Mathf.RadToDeg(Mathf.Atan(Mathf.Sqrt(dx * dx + dz * dz)));
        }
        var tops = new List<(float inc, Vector2 at, float dh)>();
        float edgeMax = 0f, incMax = 0f, sidMax = 0f, abMax = 0f; int edges = 0, steep = 0; Vector2 incAt = default, sidAt = default;
        bool NearBridge(Vector2 u) => BrLast.Any(b =>
        {
            if (u.DistanceTo((b.A + b.B) * 0.5f) < b.A.DistanceTo(b.B) * 0.5f + b.DeckW + 30f) return true;
            foreach (var r in b.Ramps) foreach (var q in r) if (q.p.DistanceTo(u) < b.DeckW * 0.5f + 35f) return true;
            return false;
        });
        for (int r = 2; r < res - 2; r++)
            for (int c = 2; c < res - 2; c++)
            {
                int i = r * res + c; if (System.Math.Abs(_heightRaw[i] - s.H[i]) < 2) continue;
                bool edge = false;
                for (int dr = -2; dr <= 2 && !edge; dr++) for (int dc = -2; dc <= 2 && !edge; dc++) { int j = i + dr * res + dc; edge = System.Math.Abs(_heightRaw[j] - s.H[j]) < 2; }
                if (!edge) continue;
                edges++;
                float a1 = Slope(_heightRaw, r, c), a0 = Slope(s.H, r, c);
                var uq = new Vector2(-half + c * mps, -(-half + r * mps));
                if (!NearBridge(uq)) { if (a1 - a0 > sidMax) { sidMax = a1 - a0; sidAt = uq; } continue; }
                if (BrLast.Any(b => Mathf.Min(b.A.DistanceTo(uq), b.B.DistanceTo(uq)) < b.DeckW * 0.5f + 20f)) { abMax = Mathf.Max(abMax, a1 - a0); continue; }   // the abutment under each deck end
                edgeMax = Mathf.Max(edgeMax, a1);
                if (a1 - a0 > incMax) { incMax = a1 - a0; incAt = new Vector2(-half + c * mps, -(-half + r * mps)); }
                if (a1 - a0 > 20f) { steep++; if (a1 - a0 > 30f) tops.Add((a1 - a0, uq, (_heightRaw[i] - s.H[i]) / 32766f * MaxH)); }
            }
        info.Add($"abutments (within 20 m of the deck ends, 1 : 1.5 cones down to the water): max slope increase {abMax:0}°");
        info.Add($"siding / channel clean-up away from bridges: max slope increase {sidMax:0}° at ({sidAt.X:0}, {sidAt.Y:0})");
        info.Add($"edge of the bridge changes: {edges} texels, max slope {edgeMax:0}°, max slope increase {incMax:0}° at ({incAt.X:0}, {incAt.Y:0}), {steep} texels steeper by > 20°");
        if (tops.Count > 0) info.Add("steepest: " + string.Join(", ", tops.OrderByDescending(t => t.inc).Where((t, k) => k % 7 == 0).Take(8).Select(t => $"+{t.inc:0}° ({t.at.X:0}, {t.at.Y:0}) dh {t.dh:+0.0;-0.0}")));
        if (incMax > 35f) fails.Add($"slope step at the edge of a bridge change: +{incMax:0}° at ({incAt.X:0}, {incAt.Y:0})");
        // per bridge
        var edgeProps = instances.Where(i => InstAlive(i) && BridgeGroundIsEdgeProp(InstPath(i))).ToList();
        foreach (var b in BrLast)
        {
            var pd = _world.paths.FirstOrDefault(q => q.name == b.River); var wpd = _world.paths.FirstOrDefault(q => q.name == b.Way);
            if (pd == null) continue;
            var rp = BrPts(pd); var rc = BrCum(rp);
            var dir = (b.B - b.A).Normalized(); var right = new Vector2(dir.Y, -dir.X); float len = b.A.DistanceTo(b.B), hw = b.DeckW * 0.5f;
            float wayHw = Mathf.Max(1.5f, (wpd?.width ?? 8f) * 0.5f);
            string tag = $"{(b.Rail ? "rail" : "road")} bridge {b.Way} at ({b.P.X:0}, {b.P.Y:0})";
            // river bed (road bridges)
            int wet = 0, low = 0, wet0 = 0, low0 = 0;
            for (float t = 0; t <= len; t += 1f) for (float a = -hw; a <= hw; a += 1f)
                {
                    var u = b.A + dir * t + right * a;
                    if (Mathf.Abs(BrRiverOffset(rp, rc, u, out _)) > b.RiverHw * 0.6f) continue;
                    wet++; if (HeightAt(u.X, -u.Y) < b.WaterY - 0.2f) low++;
                    wet0++; if (BridgeGroundHeightIn(s.H, u.X, -u.Y) < b.WaterY - 0.2f) low0++;
                }
            float bed = HeightAt(b.P.X, -b.P.Y) - b.WaterY, bed0 = BridgeGroundHeightIn(s.H, b.P.X, -b.P.Y) - b.WaterY;
            string bedS = $"bed at the crossing {bed0:+0.0;-0.0} → {bed:+0.0;-0.0} m vs water, channel under the deck below the water {(wet0 > 0 ? 100f * low0 / wet0 : 0):0} → {(wet > 0 ? 100f * low / wet : 0):0} %";
            if (!b.Rail && (bed > -0.25f || (wet > 0 && low < wet * 0.85f))) fails.Add($"{tag}: river bed not cut back ({bedS})");
            // gravel + Road topology under the deck (outside the river)
            float gU = 0, gU0 = 0, gR = 0; int nU = 0, nR = 0, roadT = 0;
            if (_splat != null)
            {
                int n = _splatRes, pl = n * n; float sm = _heightSize / (float)n;
                int K(Vector2 q) => Mathf.Clamp((int)((-q.Y + half) / sm), 0, n - 1) * n + Mathf.Clamp((int)((q.X + half) / sm), 0, n - 1);
                for (float t = 1; t <= len - 1; t += 0.7f) for (float a = -(wayHw + 1f); a <= wayHw + 1f; a += 0.7f)
                    {
                        var u = b.A + dir * t + right * a;
                        if (Mathf.Abs(BrRiverOffset(rp, rc, u, out _)) < b.RiverHw + 2f) continue;
                        int k = K(u); gU += _splat[7 * pl + k] / 255f; gU0 += s.Splat[7 * pl + k] / 255f; nU++;
                    }
                float D = Mathf.Max(hw, wayHw) + 16f;
                for (float t = 1; t <= len - 1; t += 2f) foreach (float a in new[] { D, -D, D + 6f, -(D + 6f) }) { var u = b.A + dir * t + right * a; if (Mathf.Abs(BrRiverOffset(rp, rc, u, out _)) < b.RiverHw + 2f) continue; gR += _splat[7 * pl + K(u)] / 255f; nR++; }
            }
            if (_topo != null && !b.Rail)
            {
                int n = _topoRes; float tm = _heightSize / (float)n;
                for (float t = 1; t <= len - 1; t += tm * 0.5f) for (float a = -hw; a <= hw; a += tm * 0.5f) { var u = b.A + dir * t + right * a; int k = Mathf.Clamp((int)((-u.Y + half) / tm), 0, n - 1) * n + Mathf.Clamp((int)((u.X + half) / tm), 0, n - 1); if ((_topo[k] & 2048) != 0) roadT++; }
            }
            float gu = nU > 0 ? gU / nU : 0, gu0 = nU > 0 ? gU0 / nU : 0, gr = nR > 0 ? gR / nR : 0;
            string gS = $"gravel under the deck {gu0 * 100:0} → {gu * 100:0} % (ground beside {gr * 100:0} %), Road topology samples {roadT}";
            if (!b.Rail && nU > 0 && gu > gr + 0.15f && gu > 0.2f) fails.Add($"{tag}: gravel under the deck ({gS})");
            if (roadT > 0) fails.Add($"{tag}: Road topology under the deck ({roadT})");
            // road signs / poles
            int onDeck = 0, air = 0; var pl2 = new List<string>();
            foreach (var e in edgeProps)
            {
                var gp = e.Node.GlobalPosition; var u = new Vector2(gp.X, -gp.Z); var d = u - b.A; float al = d.Dot(dir), ac = Mathf.Abs(d.Dot(right));
                if (u.DistanceTo((b.A + b.B) * 0.5f) > len * 0.5f + 80f) continue;
                if (al >= -BrExt && al <= len + BrExt && ac < hw + 0.3f) { onDeck++; pl2.Add($"{System.IO.Path.GetFileNameWithoutExtension(InstPath(e))} on the deck at {al:0} m"); }
                else if (_bridgeGroundMoved.Contains(e) && Mathf.Abs(gp.Y - HeightAt(gp.X, gp.Z)) > 0.4f) { air++; pl2.Add($"{System.IO.Path.GetFileNameWithoutExtension(InstPath(e))} {gp.Y - HeightAt(gp.X, gp.Z):+0.0;-0.0} m off the ground"); }
            }
            if (onDeck + air > 0) fails.Add($"{tag}: props {string.Join("; ", pl2.Take(4))}");
            info.Add($"{tag}: {len:0} m, deck {b.DeckW:0.0} m, ramps {b.LrA:0}/{b.LrB:0} m; {(b.Rail ? "" : bedS + "; ")}{gS}; settled {b.Settled}");
        }
        info.Add($"road signs / poles moved off decks: {_bridgeGroundMoved.Count}");
        // floating / buried / lifted prefabs round the bridges
        var areas = BrLast.Select(b => { var pts = new List<Vector3> { new(b.A.X, 0, b.A.Y), new(b.B.X, 0, b.B.Y) }; foreach (var r in b.Ramps) foreach (var q in r) pts.Add(new Vector3(q.p.X, 0, q.p.Y)); return TsBeginAround(pts, b.DeckW * 0.5f + 40f); }).Where(a => a != null).ToList();
        var newBad = new List<string>(); var lifted = new List<string>();
        foreach (var a in areas)
            foreach (var kv in TsCheckArea(a, 0f, null))
                if (s.Pos.ContainsKey(kv.Key) && !s.BadBefore.Contains(kv.Key) && !newBad.Contains(kv.Value)) newBad.Add(kv.Value);
        foreach (var kv in s.Pos)
        {
            var ins = kv.Key; if (!InstAlive(ins) || ins.Node == null || !ins.Node.IsInsideTree()) continue;
            var gp = ins.Node.GlobalPosition; if (gp.Y - kv.Value.Y < 0.1f) continue;
            string pth = InstPath(ins) ?? ""; if (_bridgeGroundMoved.Contains(ins) || _roadBigMapsMoved.Contains(ins)) continue;   // road54: poles / signs bridge50 moves on purpose
            bool small = TsTouchable(pth) && !DcIsRock(pth.ToLowerInvariant()) && DcWorldAabb(ins, out var bx) && Mathf.Max(bx.Size.X, bx.Size.Z) <= 16f && Mathf.Abs(gp.Y - HeightAt(gp.X, gp.Z)) < 0.6f;
            if (!small) lifted.Add($"{System.IO.Path.GetFileNameWithoutExtension(pth)} +{gp.Y - kv.Value.Y:0.0} m at ({gp.X:0}, {-gp.Z:0})");
        }
        info.Add($"new floating / buried prefabs round bridges {newBad.Count}, prefabs lifted (not decor following the ground) {lifted.Count}");
        if (newBad.Count > 0) fails.Add("floating / buried: " + string.Join("; ", newBad.Take(5)));
        if (lifted.Count > 0) fails.Add("lifted: " + string.Join("; ", lifted.Take(5)));
        // half sidings / buried rails
        var half2 = new List<string>(); int buried = 0; var bl = new List<string>();
        foreach (var kv in s.RailEnds)
        {
            var w = kv.Key; if (!_world.paths.Contains(w) || w.nodes == null || w.nodes.Length < 2) continue;
            bool a = BridgeGroundJoined(w, new Vector2(w.nodes[0].x, w.nodes[0].z)), bb = BridgeGroundJoined(w, new Vector2(w.nodes[^1].x, w.nodes[^1].z));
            if ((kv.Value.a && !a) || (kv.Value.b && !bb)) half2.Add($"{w.name} ({(kv.Value.a && !a ? "start" : "end")} lost its join)");
            foreach (var nd in w.nodes)
            {
                float g1 = HeightAt(nd.x, -nd.z), g0 = BridgeGroundHeightIn(s.H, nd.x, -nd.z);
                if (g1 > nd.y + 0.6f && g0 <= nd.y + 0.6f) { buried++; if (bl.Count < 4) bl.Add($"{w.name} at ({nd.x:0}, {nd.z:0}) {g1 - nd.y:0.0} m under"); }
            }
        }
        info.Add($"rails: {s.RailEnds.Count(kv => !_world.paths.Contains(kv.Key))} removed whole, half sidings {half2.Count}, rail nodes newly buried {buried}");
        if (half2.Count > 0) fails.Add("half sidings: " + string.Join("; ", half2.Take(5)));
        if (buried > 0) fails.Add("buried rail: " + string.Join("; ", bl));
        foreach (var g in BrLast.Where(b => b.Rail).GroupBy(b => b.Way))
        {
            var pd = _world.paths.FirstOrDefault(q => q.name == g.Key);
            if (pd == null) { fails.Add($"rail {g.Key} gone"); continue; }
            var (h, n2, l) = EntranceClearanceTrain(pd, g.Select(b => (b.A, b.B, 60f)).ToList());
            info.Add($"train over {g.Count()} bridge(s) on '{g.Key}': hits {h}, near {n2}" + (l.Length > 0 ? ": " + l : ""));
            if (h != 0) fails.Add($"train on '{g.Key}': {(h < 0 ? l : $"{h} hits: {l}")}");
        }
        return (fails.Count == 0 ? "ok " : "FAIL " + string.Join(" || ", fails) + " | ") + string.Join(" | ", info);
    }

    float BridgeGroundHeightIn(short[] h, float x, float zg)
    {
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        float fj = Mathf.Clamp((x + half) / mps, 0f, res - 1.001f), fi = Mathf.Clamp((zg + half) / mps, 0f, res - 1.001f);
        int j = (int)fj, i = (int)fi; float u = fj - j, v = fi - i;
        float H(int ii, int jj) => YOff + h[ii * res + jj] / 32766f * MaxH;
        return Mathf.Lerp(Mathf.Lerp(H(i, j), H(i, j + 1), u), Mathf.Lerp(H(i + 1, j), H(i + 1, j + 1), u), v);
    }
}
