extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using WGen = wg::RustWorldGen;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// paths51: road ends that miss the road they meet, and a river that mangles a road (the user's bugs.map, 6000 m).
//   • Road ends: the game's road layout joins a side road / trail at a 7.5 m path-finder cell next to every 8th node of a
//     road; both roads are smoothed on their own afterwards, so the end lies up to ~12 m beside the other road (a square
//     end on the grass). Fixed in the generator (RustWorldGen RoadJoin: open ends moved onto the other road's centre line
//     before the road terrain, texture and topology are made). Maps made before: the editor moves an open end onto the
//     nearest road within 20 m (end height = that road's height, last 15–45 m eased), flattens / paints / marks the moved
//     stretch like the generator does (Double Check "road ends not joined", fixed with Check + fix all), and runs the same
//     pass after the editor's generators (bridges, tunnel roads, road clean-up).
//   • River over the road (bugs.map River 4 / Road 1 near (-1700, -2190)): the ring road ran down the river's wide lower
//     course (river and riverside cells cost the same, so the road took the valley floor inside the river); the Bridges
//     step then removed a rail siding across that river and restored its channel over a 36 m wide strip, digging out the
//     road's raised bed and clearing its Road topology; splitting the road at a bridge 200 m on re-heighted the WHOLE road to
//     the ground, so 70 m of it, with its power poles, ended up 3–6 m under the river.
//     Fixes: road and rail layouts cost river water (within 8 m) 4× more than its banks (they cross rivers instead of
//     running in them; RustWorldGen road.cost.river / rail.cost.river); a restored channel or a bridge's channel never digs
//     into another road / rail that runs in the river (protected like a kept rail spur); a road split at a bridge is
//     re-heighted only near the bridge; Rerun Generation Steps doesn't carve / paint / mark rivers again when the map has
//     rivers (unless the step that resets that layer runs too); power poles and road props standing in river water (or left
//     hanging over it) are moved to dry ground beside the road or removed.
public partial class Main
{
    public bool RoadEndsOn = true;
    public string RoadEndsLast = "";
    const float RoadEndsReach = 20f, RoadEndsTol = 0.3f;

    // ---------------------------------------------------------------- Rerun rule (RerunSteps.cs hook)
    // River Topology / Terrain / Texture on a map that has rivers: skipped (the rivers are in the ground), unless the step
    // that resets that layer (Topology Map / Height Map / Splat Map) runs too.
    bool RoadEndsRiverStep(string type, List<WGen.PipelineEntry> pipe, ICollection<int> ticked, out (string have, string action)? st)
    {
        st = null;
        string bas = type switch { "GenerateRiverTopology" => "GenerateTopology", "GenerateRiverTerrain" => "GenerateHeight", "GenerateRiverTexture" => "GenerateSplat", _ => null };
        if (bas == null || !RoadEndsOn) return false;
        int n = RerunStepsPaths("River");
        if (n == 0) return true;
        if (ticked != null && Enumerable.Range(0, pipe.Count).Any(k => pipe[k].Type == bas && ticked.Contains(k))) return true;
        st = ($"{n} river path(s)", "skipped, kept");
        return true;
    }

    // ---------------------------------------------------------------- roads / rails in a river channel the Bridges step digs
    List<(List<Vector3> p, float[] c, string name, float hw)> _roadEndsWays;
    // other roads / rails running in the plan's river near it (≥ 10 m inside its wet width) are protected like a kept rail spur
    void RoadEndsGuardWays(BrPlan plan, IEnumerable<PD> skip)
    {
        _roadEndsWays = null;
        if (!RoadEndsOn || _world?.paths == null) return;
        var x = plan.X; var rp = BrPts(x.River); var rc = BrCum(rp);
        var mid = (XZ(plan.A) + XZ(plan.B)) * 0.5f; float reach = plan.Len * 0.5f + plan.DeckW + 80f, wet = plan.Rw + 2f;
        var own = BrPts(x.Way); var e0 = XZ(own[0]); var e1 = XZ(own[^1]);
        var res = new List<(List<Vector3>, float[], string, float)>();
        foreach (var o in _world.paths)
        {
            string nm = o?.name ?? "";
            if (o == x.Way || o?.nodes == null || o.nodes.Length < 2 || (skip != null && skip.Contains(o))) continue;
            if (!nm.StartsWith("Road", System.StringComparison.OrdinalIgnoreCase) && !nm.StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase)) continue;
            var op = BrPts(o);
            var a = XZ(op[0]); var b = XZ(op[^1]);
            if (a.DistanceTo(e0) < 8f || a.DistanceTo(e1) < 8f || b.DistanceTo(e0) < 8f || b.DistanceTo(e1) < 8f) continue;   // the same line carried on
            float inWet = 0f;
            for (int i = 0; i + 1 < op.Count; i++)
            {
                var q = (XZ(op[i]) + XZ(op[i + 1])) * 0.5f;
                if (q.DistanceTo(mid) > reach) continue;
                if (Mathf.Abs(BrRiverOffset(rp, rc, q, out _)) <= wet) inWet += XZ(op[i]).DistanceTo(XZ(op[i + 1]));
            }
            if (inWet >= 10f) res.Add((op, BrCum(op), nm, Mathf.Max(2f, o.width * 0.5f)));
        }
        if (res.Count > 0) { _roadEndsWays = res; GD.Print($"[roadends] {x.Way.name} over {x.River.name}: kept clear of {string.Join(", ", res.Select(r => r.Item3))} (in the river there)"); }
    }
    void RoadEndsGuardEnd() => _roadEndsWays = null;
    float RoadEndsHard(Vector2 u, float w, ref string why)   // Hook (BridgeGroundHard)
    {
        if (_roadEndsWays == null) return w;
        foreach (var (p, c, name, hw) in _roadEndsWays)
        {
            float d = BrDist(p, c, u) - hw;
            if (d >= 2f + 6f) continue;
            float v = BridgeGroundS(d, 2f, 6f);
            if (v < w) { w = v; why = (name.StartsWith("Rail") ? "the rail " : "the road ") + name; }
        }
        return w;
    }
    float RoadEndsFree(Vector2 u, float best, ref string why, bool raise = false)   // Hook (BridgeGroundFree)
    {
        if (_roadEndsWays == null) return best;
        foreach (var (p, c, name, hw) in _roadEndsWays) { if (raise && BridgesOn && name.StartsWith("Road")) continue;   // bridge57: a fill under a road is no harm (the road follows the ground and is re-heighted)
            float d = BrDist(p, c, u) - hw - 2f; if (d < best) { best = d; why = (name.StartsWith("Rail") ? "the rail " : "the road ") + name; } }
        return best;
    }

    // a road split at a bridge: only the stretch the ramps / channel changed follows the ground (the rest keeps its height)
    void RoadEndsReheight(List<VD> l, bool atEnd, float ramp)   // Hook (BrPaths)
    {
        if (l.Count == 0) return;
        float reach = RoadEndsOn ? ramp * 1.5f + 30f : 1e9f, s = 0f;
        for (int k = 0; k < l.Count; k++)
        {
            int i = atEnd ? l.Count - 1 - k : k;
            if (k > 0) { int j = atEnd ? i + 1 : i - 1; s += new Vector2(l[i].x - l[j].x, l[i].z - l[j].z).Length(); }
            if (s > reach) break;
            l[i].y = HeightAt(l[i].x, -l[i].z);
        }
    }

    // ---------------------------------------------------------------- road ends
    sealed class RoadEnd { public PD Road, Other; public bool AtStart; public Vector3 At, To; public float Gap, Dy; }

    static float RoadEndsR(float v) => Mathf.Round(v * 10f) / 10f;
    static bool RoadEndsIsRoad(PD p) => p?.nodes != null && p.nodes.Length >= 2 && (p.name ?? "").StartsWith("Road", System.StringComparison.OrdinalIgnoreCase);

    // nearest point (Unity x/y/z) on another road's centre line
    static bool RoadEndsNearest(List<PD> roads, PD self, Vector3 u, float reach, out Vector3 at, out PD who)
    {
        at = u; who = null; float best = reach * reach;
        foreach (var r in roads)
        {
            if (r == self) continue;
            var n = r.nodes;
            for (int i = 0; i + 1 < n.Length; i++)
            {
                float dx = n[i + 1].x - n[i].x, dz = n[i + 1].z - n[i].z, l2 = dx * dx + dz * dz;
                float t = l2 > 1e-6f ? Mathf.Clamp(((u.X - n[i].x) * dx + (u.Z - n[i].z) * dz) / l2, 0f, 1f) : 0f;
                float qx = n[i].x + dx * t, qz = n[i].z + dz * t, d2 = (qx - u.X) * (qx - u.X) + (qz - u.Z) * (qz - u.Z);
                if (d2 < best) { best = d2; at = new Vector3(qx, n[i].y + (n[i + 1].y - n[i].y) * t, qz); who = r; }
            }
        }
        return who != null;
    }

    // open road ends (no monument cap) within reach of another road that are not on its centre line / at its height;
    // ends at a bridge deck (the road was split there) are left alone
    List<RoadEnd> RoadEnds()
    {
        var res = new List<RoadEnd>();
        if (_world?.paths == null) return res;
        var roads = _world.paths.Where(RoadEndsIsRoad).ToList();
        var deckEnds = new List<Vector2>();   // Unity x/z
        foreach (var b in BridgePropsFind()) foreach (float al in new[] { b.A0, b.A1 }) { var g = b.At(al, 0f); deckEnds.Add(new Vector2(g.X, -g.Y)); }
        foreach (var r in roads)
        {
            var n = r.nodes;
            if (new Vector2(n[0].x - n[^1].x, n[0].z - n[^1].z).Length() < 0.1f) continue;   // a loop
            for (int e = 0; e < 2; e++)
            {
                if (e == 0 ? r.start : r.end) continue;
                var v = e == 0 ? n[0] : n[^1]; var u = new Vector3(v.x, v.y, v.z);
                if (deckEnds.Any(d => d.DistanceTo(new Vector2(v.x, v.z)) < 15f)) continue;
                if (!RoadEndsNearest(roads, r, u, RoadEndsReach, out var at, out var who)) continue;
                var wn = who.nodes;   // at the other road's own open end: two pieces of one road (cut at a monument), not a junction
                if (new Vector2(wn[0].x - wn[^1].x, wn[0].z - wn[^1].z).Length() > 0.1f && ((!who.start && new Vector2(at.X - wn[0].x, at.Z - wn[0].z).Length() < 1f) || (!who.end && new Vector2(at.X - wn[^1].x, at.Z - wn[^1].z).Length() < 1f))) continue;
                if (RoadBigMapsStub(r, e == 0, who)) continue;   // road54: a short stub whose other end is on that road already (cut before a monument)
                float gap = new Vector2(at.X - u.X, at.Z - u.Z).Length(), dy = u.Y - at.Y;
                if (gap <= RoadEndsTol && Mathf.Abs(dy) <= RoadEndsTol) continue;
                res.Add(new RoadEnd { Road = r, Other = who, AtStart = e == 0, At = u, To = at, Gap = gap, Dy = dy });
            }
        }
        return res;
    }

    // moves each end onto the other road (last stretch eased), then flattens / paints / marks the moved stretch
    int RoadEndsJoinEnds(List<RoadEnd> ends, List<IUndoable> ops)
    {
        int done = 0;
        byte[] sBefore = null, sAfter = null;
        foreach (var grp in ends.GroupBy(e => e.Road))
        {
            var pd = grp.Key; var pv = _pathVizes.FirstOrDefault(v => v.Data == pd);
            if (pv == null) continue;
            var before = pd.nodes; var nodes = CloneNodes(before);
            var stretches = new List<(int a, int b)>();
            foreach (var e in grp)
            {
                int i0 = e.AtStart ? 0 : nodes.Length - 1, dir = e.AtStart ? 1 : -1;
                var o = nodes[i0];
                float ox = e.To.X - o.x, oz = e.To.Z - o.z, oy = e.To.Y - o.y;
                float len = Mathf.Clamp(e.Gap * 3f, 15f, 45f), lenY = Mathf.Clamp(Mathf.Abs(oy) * 20f, 10f, 45f), s = 0f;
                RoadBigMapsEaseCap(before, ref len, ref lenY); float L = Mathf.Max(len, lenY);   // road54: never past half the road (its other end stays put)
                int last = i0;
                for (int i = i0; i >= 0 && i < nodes.Length; i += dir)
                {
                    if (i != i0) s += new Vector2(before[i].x - before[i - dir].x, before[i].z - before[i - dir].z).Length();
                    if (s >= L) break;
                    float w = Mathf.Clamp(1f - s / len, 0f, 1f), wy = Mathf.Clamp(1f - s / lenY, 0f, 1f);
                    w = w * w * (3f - 2f * w); wy = wy * wy * (3f - 2f * wy);
                    nodes[i] = new VD(nodes[i].x + ox * w, nodes[i].y + oy * wy, nodes[i].z + oz * w);
                    last = i;
                }
                nodes[i0] = new VD(e.To.X, e.To.Y, e.To.Z);
                int a = System.Math.Min(i0, last + dir), b = System.Math.Max(i0, last + dir);
                stretches.Add((System.Math.Clamp(a, 0, nodes.Length - 1), System.Math.Clamp(b, 0, nodes.Length - 1)));
                done++;
            }
            var op = new PathNodesOp(this, pv, "join road end", before, nodes, pd.start, pd.end, pd.start, pd.end, -1, -1);
            op.DoRedo(); ops.Add(op);
            foreach (var (a, b) in stretches)
            {
                if (_splat != null && sBefore == null) { sBefore = (byte[])_splat.Clone(); sAfter = (byte[])_splat.Clone(); }
                RoadEndsApplyStretch(pd, nodes.Skip(a).Take(b - a + 1).ToArray(), ops, sAfter);
            }
        }
        if (sBefore != null)
        {
            var sop = BulkPaintOp.Create(this, 0, -1, "join road end", sBefore, sAfter, _splatRes);
            if (sop != null) { sop.DoRedo(); ops.Add(sop); }
        }
        return done;
    }

    // the generator's AdjustTerrainHeight / Texture / Topology for one stretch of a road (its own width, padding and fades)
    void RoadEndsApplyStretch(PD road, VD[] nodes, List<IUndoable> ops, byte[] splatAfter)
    {
        if (nodes.Length < 2 || _heightRaw == null) return;
        var pd = ClonePathProps(road); pd.nodes = nodes; pd.start = true; pd.end = true;
        var (w, ip, op, ifd, ofd, toff, splat, topo, _) = PathApplyParams(pd);
        if (w <= 0.01f) return;
        float r = w * 0.5f;
        SplinePolyline(pd, 2f, out var P, out var Y);
        int hres = _heightRes; float mpsH = _heightSize / (float)(hres - 1), half = _heightSize * 0.5f;
        var hi = new List<int>(); var ho = new List<short>(); var hn = new List<short>();
        int mi = int.MaxValue, ma = int.MinValue, mj = int.MaxValue, mb = int.MinValue;
        PathFootprint(P, Y, r, r + op + ofd, mpsH, hres, -half, (idx, d, y, opa) =>
        {
            float wgt = PtInvLerp(r + op + ofd, r + op, d) * opa;
            if (wgt <= 0f) return;
            float t = PtInvLerp(r - ip, r - ip - ifd, d);
            float tgt = y + toff * (t * t * (3f - 2f * t));
            float cur = YOff + _heightRaw[idx] / 32766f * MaxH;
            float nh = System.Math.Clamp(cur + (tgt - cur) * wgt, YOff, YOff + MaxH);
            short ns = (short)System.Math.Clamp((nh - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
            if (ns == _heightRaw[idx]) return;
            hi.Add(idx); ho.Add(_heightRaw[idx]); hn.Add(ns);
            int ri = idx / hres, cj = idx % hres; mi = System.Math.Min(mi, ri); ma = System.Math.Max(ma, ri); mj = System.Math.Min(mj, cj); mb = System.Math.Max(mb, cj);
        });
        if (hi.Count > 0)
        {
            int sc = Step * Chunk, m2 = 2 * Step;
            var sop = new SculptOp(this, hi.ToArray(), ho.ToArray(), hn.ToArray(), System.Math.Clamp((mi - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((ma + m2) / sc, 0, _chunksX - 1), System.Math.Clamp((mj - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((mb + m2) / sc, 0, _chunksX - 1));
            sop.DoRedo(); ops.Add(sop);
        }
        if (splatAfter != null && splat != 0 && _splatRes >= 2)
        {
            int sr = _splatRes, plane = sr * sr, ch = System.Math.Clamp(System.Numerics.BitOperations.TrailingZeroCount(splat), 0, 7);
            PathFootprint(P, Y, r, r + op, _splatSize / (float)sr, sr, -_splatSize * 0.5f, (idx, d, y, opa) =>
            {
                float v = PtInvLerp(r + op, r - ip, d) * opa, old = splatAfter[ch * plane + idx] / 255f;
                if (v <= old + 1e-3f) return;
                float sum = 0f; for (int j = 0; j < 8; j++) sum += splatAfter[j * plane + idx] / 255f;
                float other = sum - old, dlt = v - old;
                for (int j = 0; j < 8; j++)
                {
                    int abs = j * plane + idx; float wj = splatAfter[abs] / 255f;
                    float nw = j == ch ? v : (other > 1e-5f ? System.Math.Max(0f, wj - dlt * (wj / other)) : wj);
                    splatAfter[abs] = (byte)System.Math.Clamp(nw * 255f + 0.5f, 0f, 255f);
                }
            });
        }
        if (topo != 0 && _topo != null && _topoRes >= 2)
        {
            var ti = new List<int>(); var to = new List<int>(); var tn = new List<int>();
            PathFootprint(P, Y, r, r + op, _heightSize / (float)_topoRes, _topoRes, -half, (idx, d, y, opa) =>
            {
                if (PtInvLerp(r + op, r - ip, d) * opa <= 0.3f) return;
                int cur = _topo[idx], nv = cur | topo;
                if (nv != cur) { ti.Add(idx); to.Add(cur); tn.Add(nv); }
            });
            if (ti.Count > 0) { var top = new TopoPaintOp(this, ti.ToArray(), to.ToArray(), tn.ToArray()); top.DoRedo(); ops.Add(top); }
        }
    }

    // ---------------------------------------------------------------- roads / rails / poles in river water
    sealed class RoadRiver { public PD Pd; public List<Vector3> P; public float[] C; }
    List<RoadRiver> RoadEndsRivers() => (_world?.paths ?? new List<PD>()).Where(p => p?.nodes != null && p.nodes.Length >= 2 && (p.name ?? "").StartsWith("River", System.StringComparison.OrdinalIgnoreCase))
        .Select(p => { var pts = BrPts(p); return new RoadRiver { Pd = p, P = pts, C = BrCum(pts) }; }).ToList();

    // the river's water at Unity x/z: inside its mesh width (the generator's widening with length) → water surface (river
    // node height + the mesh offset −0.5 m); extra = metres added to the width
    bool _roadEndsNativeTried, _roadEndsNative;
    // the generator's river width (PathList.GetRadius: widening downstream, wider mouth, the game's noise); without the
    // game's native library the noise is left out (the widest it gets)
    float RoadEndsRadius(float s, float len, float half)
    {
        if (!_roadEndsNativeTried)
        {
            _roadEndsNativeTried = true;
            string native = GenNativeDll(_serverRoot, ClientRoot);
            if (native != null) { WGen.RustNativeLoader.DllPath = native; try { WGen.RustNativeLoader.EnsureLoaded(); _roadEndsNative = true; } catch (System.Exception) { _roadEndsNative = false; } }
        }
        if (_roadEndsNative) return wg::PathList.GetRadius(s, len, half, 0.75f, true);
        float t = Mathf.Clamp(Mathf.Sqrt(Mathf.Max(0f, len - s) / 100f), 0f, 1f);
        return half * Mathf.Lerp(1f, 8f, Mathf.Clamp(s / 1000f, 0f, 1f)) * (len > 0f ? Mathf.Lerp(3f, 1f, t) : 1f);
    }

    // inside: within the river's mesh width (+ extra), or on River topology (the editor draws its water there too) within
    // 80 m of the river's line; water = the nearest river point's surface
    bool RoadEndsInRiver(List<RoadRiver> rivers, Vector2 u, float extra, out float water, out RoadRiver which, out float edge)
    {
        water = float.NegativeInfinity; which = null; edge = 0f;
        float best = float.MaxValue, bestD = float.MaxValue, nearW = 0f; RoadRiver near = null;
        foreach (var rv in rivers)
        {
            var p = rv.P;
            for (int i = 0; i + 1 < p.Count; i++)
            {
                var a = XZ(p[i]); var b = XZ(p[i + 1]); var ab = b - a; float l2 = ab.LengthSquared();
                if (Mathf.Min(a.X, b.X) - u.X > 150f || u.X - Mathf.Max(a.X, b.X) > 150f || Mathf.Min(a.Y, b.Y) - u.Y > 150f || u.Y - Mathf.Max(a.Y, b.Y) > 150f) continue;
                float t = l2 < 1e-6f ? 0f : Mathf.Clamp((u - a).Dot(ab) / l2, 0f, 1f);
                float d = (a + ab * t - u).Length();
                if (d < bestD) { bestD = d; near = rv; nearW = Mathf.Lerp(p[i].Y, p[i + 1].Y, t) - 0.5f; }
                float s = rv.C[i] + t * Mathf.Sqrt(l2);
                float rad = RoadEndsRadius(s, rv.C[^1], rv.Pd.width * 0.5f) + extra;
                if (d > rad || d - rad >= best) continue;
                best = d - rad; edge = rad - d; which = rv;
                water = Mathf.Lerp(p[i].Y, p[i + 1].Y, t) - 0.5f;
            }
        }
        if (which == null && near != null && bestD < 80f && RoadEndsRiverTopo(u)) { which = near; water = nearW; edge = 0f; }
        return which != null;
    }
    bool RoadEndsRiverTopo(Vector2 u)
    {
        if (_topo == null || _topoRes < 2) return false;
        float half = _heightSize * 0.5f, tm = _heightSize / (float)_topoRes;
        int c = (int)((u.X + half) / tm), r = (int)((-u.Y + half) / tm);
        return c >= 0 && r >= 0 && c < _topoRes && r < _topoRes && (_topo[r * _topoRes + c] & 16384) != 0;
    }

    sealed class WetWay { public PD Way; public float Len, MaxDepth; public Vector3 At; public string River; }
    // road / rail lengths under river water (not over a bridge deck), per way and river
    List<WetWay> RoadEndsWetWays(List<RoadRiver> rivers)
    {
        var res = new Dictionary<(PD, string), WetWay>();
        var brs = BridgePropsFind();
        bool OnDeck(Vector2 u) { var g = new Vector2(u.X, -u.Y); foreach (var b in brs) { var d = g - b.O; float al = d.Dot(b.Dir); if (al >= b.A0 - 25f && al <= b.A1 + 25f && Mathf.Abs(d.Dot(b.Right)) <= b.Hw + 25f) return true; } return false; }
        foreach (var w in _world.paths)
        {
            string nm = w?.name ?? "";
            if (w?.nodes == null || w.nodes.Length < 2 || !(nm.StartsWith("Road") || nm.StartsWith("Rail"))) continue;
            var n = w.nodes;
            for (int i = 0; i + 1 < n.Length; i++)
            {
                float L = new Vector2(n[i + 1].x - n[i].x, n[i + 1].z - n[i].z).Length();
                int k = System.Math.Max(1, (int)(L / 2f));
                for (int j = 0; j < k; j++)
                {
                    float t = (j + 0.5f) / k;
                    var u = new Vector2(Mathf.Lerp(n[i].x, n[i + 1].x, t), Mathf.Lerp(n[i].z, n[i + 1].z, t)); float y = Mathf.Lerp(n[i].y, n[i + 1].y, t);
                    if (!RoadEndsInRiver(rivers, u, 0f, out float water, out var rv, out _) || y >= water - 0.1f || OnDeck(u)) continue;
                    var key = (w, rv.Pd.name);
                    if (!res.TryGetValue(key, out var e)) res[key] = e = new WetWay { Way = w, River = rv.Pd.name, At = new Vector3(u.X, y, -u.Y) };
                    e.Len += L / k; if (water - y > e.MaxDepth) { e.MaxDepth = water - y; e.At = new Vector3(u.X, y, -u.Y); }
                }
            }
        }
        return res.Values.ToList();
    }

    static bool RoadEndsIsPoleOrProp(string p)
    {
        if (p == null) return false;
        string l = p.ToLowerInvariant();
        return BridgeGroundIsEdgeProp(p) || l.Contains("/decor/roadside/") || l.Contains("/decor/busstop/") || l.Contains("powerline-pole");
    }

    sealed class RiverProp { public Inst Ins; public float Depth, Float; public Vector3 At; }
    // poles / road props in river water (base under the surface) or hanging over it (base above the ground by > 0.5 m)
    List<RiverProp> RoadEndsWetProps(List<RoadRiver> rivers)
    {
        var res = new List<RiverProp>();
        var brs = BridgePropsFind();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || ins.GroupId != 0 || !RoadEndsIsPoleOrProp(InstPath(ins))) continue;
            var g = ins.Node.GlobalPosition; var u = new Vector2(g.X, -g.Z);
            if (brs.Any(b => { var d = new Vector2(g.X, g.Z) - b.O; float al = d.Dot(b.Dir); return al >= b.A0 - 30f && al <= b.A1 + 30f && Mathf.Abs(d.Dot(b.Right)) <= b.Hw + 20f; })) continue;   // bridge50 handles them
            if (!RoadEndsInRiver(rivers, u, 1f, out float water, out _, out _)) continue;
            float ground = HeightAt(g.X, g.Z), depth = water - g.Y, fl = g.Y - ground;
            if (depth > 0.1f || (fl > 0.5f && water > ground + 0.1f)) res.Add(new RiverProp { Ins = ins, Depth = depth, Float = fl, At = g });
        }
        return res;
    }

    // a dry spot beside the road for a pole / prop: outside the river (+1.5 m), clear of road / rail surfaces, 3 m from poles
    int RoadEndsMoveProps(List<RiverProp> props, List<RoadRiver> rivers, List<IUndoable> ops, out int removed)
    {
        removed = 0; int moved = 0;
        var ways = _world.paths.Where(p => p?.nodes != null && p.nodes.Length >= 2 && ((p.name ?? "").StartsWith("Road") || (p.name ?? "").StartsWith("Rail"))).Select(p => (p: BrPts(p), hw: Mathf.Max(2f, p.width * 0.5f))).Select(t => (t.p, c: BrCum(t.p), t.hw)).ToList();
        var taken = new List<Vector2>();
        foreach (var pr in props)
        {
            var g = pr.At; var u0 = new Vector2(g.X, -g.Z);
            Vector2? best = null; float bestD = float.MaxValue;
            for (float rad = 2f; rad <= 40f && best == null; rad += 1.5f)
                for (int k = 0; k < 24; k++)
                {
                    float a = k * Mathf.Tau / 24f; var u = u0 + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * rad;
                    if (RoadEndsInRiver(rivers, u, 1.5f, out _, out _, out _)) continue;
                    if (ways.Any(w => BrDist(w.p, w.c, u) < w.hw + 1.5f)) continue;
                    if (taken.Any(t => t.DistanceTo(u) < 3f)) continue;
                    float hgt = HeightAt(u.X, -u.Y), slope = Mathf.Abs(HeightAt(u.X + 1f, -u.Y) - HeightAt(u.X - 1f, -u.Y)) + Mathf.Abs(HeightAt(u.X, -u.Y - 1f) - HeightAt(u.X, -u.Y + 1f));
                    if (slope > 1.4f || hgt < 0.5f) continue;   // ~35°, not in the sea
                    // the nearest way stays about as far as before (a pole keeps to its road side)
                    float d = rad;
                    if (d < bestD) { bestD = d; best = u; }
                }
            if (best is { } b)
            {
                var t0 = pr.Ins.Node.GlobalTransform; var t1 = t0; t1.Origin = new Vector3(b.X, HeightAt(b.X, -b.Y), -b.Y);
                pr.Ins.Node.GlobalTransform = t1; pr.Ins.Modified = true; ops.Add(new TransformOp(this, pr.Ins, t0, t1));
                taken.Add(b); moved++;
            }
            else { var dop = new DeleteOp(this, pr.Ins, pr.Ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop); removed++; }
        }
        return moved;
    }

    // ---------------------------------------------------------------- the pass (after the editor's generators) + Double Check
    string RoadEndsFix(List<IUndoable> ops)
    {
        var ends = RoadEnds(); int joined = RoadEndsJoinEnds(ends, ops);
        var rivers = RoadEndsRivers();
        var props = RoadEndsWetProps(rivers); int moved = RoadEndsMoveProps(props, rivers, ops, out int removed);
        var wet = RoadEndsWetWays(rivers);
        RoadEndsLast = $"road ends joined {joined}; poles / props out of river water {moved} moved, {removed} removed; road / rail in river water {wet.Sum(w => w.Len):0} m";
        GD.Print("[roadends] " + RoadEndsLast + (ends.Count > 0 ? " — " + string.Join(", ", ends.Take(12).Select(e => $"{e.Road.name} {(e.AtStart ? "start" : "end")} → {e.Other.name} {e.Gap:0.0} m / {RoadEndsR(e.Dy):+0.0;-0.0;0.0} m")) : ""));
        return RoadEndsLast;
    }

    string RoadEndsStep()   // Hook (GeneratorStepsRunGenerators, last)
    {
        if (!RoadEndsOn || _world == null || _heightRaw == null) return "";
        var ops = new List<IUndoable>();
        string r = RoadEndsFix(ops);
        if (ops.Count > 0) Push(new CompositeOp("road ends / river clean-up", ops));
        return ops.Count > 0 ? "paths: " + r : "";
    }

    void RoadEndsDoubleCheck(bool fix, ref int fixedN)   // Hook (DoubleCheck.DcRunAsync)
    {
        if (_world?.paths == null || _heightRaw == null) return;
        var ends = RoadEnds(); var rivers = RoadEndsRivers(); var props = RoadEndsWetProps(rivers); var wet = RoadEndsWetWays(rivers);
        var rows = new List<DcIssue>();
        foreach (var e in ends.Take(60))
            rows.Add(new DcIssue { Kind = "road end", Amount = Mathf.Max(e.Gap, Mathf.Abs(e.Dy)), At = new Vector3(e.At.X, e.At.Y, -e.At.Z), Name = $"road ends not joined: {e.Road.name} {(e.AtStart ? "start" : "end")} is {e.Gap:0.0} m beside / {RoadEndsR(e.Dy):+0.0;-0.0;0.0} m off {e.Other.name}" });
        foreach (var p in props.Take(60))
            rows.Add(new DcIssue { Kind = "river", Amount = Mathf.Max(p.Depth, p.Float), Ins = p.Ins, At = p.At, Name = $"{System.IO.Path.GetFileNameWithoutExtension(InstPath(p.Ins))} {(p.Depth > 0.1f ? "stands in river water" : "hangs over a river")}" });
        foreach (var w in wet.Where(w => w.Len >= 2f).Take(30))
            rows.Add(new DcIssue { Kind = "river", Amount = w.MaxDepth, At = w.At, Name = $"{w.Way.name}: {w.Len:0} m under the water of {w.River} (move the {(w.Way.name.StartsWith("Rail") ? "rail" : "road")} or the river, or let the Bridges step build a bridge)" });
        if (fix && (ends.Count > 0 || props.Count > 0))
        {
            var ops = new List<IUndoable>();
            int j = RoadEndsJoinEnds(ends, ops), m = RoadEndsMoveProps(props, rivers, ops, out int rm);
            if (ops.Count > 0) Push(new CompositeOp("road ends / river clean-up", ops));
            foreach (var r in rows.Where(r => r.Kind == "road end" || r.Ins != null)) r.Fixed = true;
            fixedN += j + m + rm;
        }
        _dcIssues.AddRange(rows);
    }
}
