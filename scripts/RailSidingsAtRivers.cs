using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using PD = RustBuild.MapIO.PathData;

namespace RustBuild;

// gen39: rail sidings / loops across rivers removed whole (Bridges step, replaces gen35's single-piece removal).
//   • A siding can be several rail paths joined end to end: from the piece that crosses a river it is followed through
//     every piece joined end to end (hierarchy ≥ 1) until each end meets another rail (a junction on the line it leaves).
//     If an end leads nowhere (a spur to a station) the siding is the only way there: it is kept and gets a bridge.
//   • All its paths and rail prefabs go; the line it joined is untouched.
//   • Ground along the whole old route: Rail / Railside topology off, the rail-bed texture replaced by the ground beside
//     the corridor, the bed / embankment smoothed back (heights across the corridor rebuilt from the ground 40 m either
//     side, faded out near other roads / rails, rivers and monuments), then the river channel restored where it crossed.
public partial class Main
{
    const float RailSidingsAtRiversCorr = 40f, RailSidingsAtRiversJoin = 6f;
    public readonly List<string> RailSidingsAtRiversLog = new();

    void RailSidingsAtRiversRemoveSidings(List<IUndoable> ops)
    {
        _brSidingNote = ""; BrRemovedSidings = new List<string>(); GeneratorRampsRocksRestored.Clear(); RailSidingsAtRiversLog.Clear();
        if (_world?.paths == null) return;
        bool IsRail(PD p) => p?.nodes != null && p.nodes.Length >= 2 && (p.name ?? "").StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase);
        var rails = _world.paths.Where(IsRail).ToList();
        var rivers = _world.paths.Where(p => p?.nodes != null && p.nodes.Length >= 2 && (p.name ?? "").StartsWith("River", System.StringComparison.OrdinalIgnoreCase)).ToList();
        if (rails.Count < 2 || rivers.Count == 0) return;
        var geo = rails.ToDictionary(r => r, r => { var p = BrPts(r); return (p: p, c: BrCum(p)); });
        bool Crosses(PD w)
        {
            var wp = geo[w].p;
            foreach (var r in rivers)
                for (int i = 0; i + 1 < wp.Count; i++)
                    for (int j = 0; j + 1 < r.nodes.Length; j++)
                        if (RoadClearSegCross(XZ(wp[i]), XZ(wp[i + 1]), new Vector2(r.nodes[j].x, r.nodes[j].z), new Vector2(r.nodes[j + 1].x, r.nodes[j + 1].z))) return true;
            return false;
        }
        var gone = new HashSet<PD>(); var kept = new List<string>(); int prefabs = 0, pieces = 0;
        var nearRails = BridgeGroundNearRails(rails);   // bridge46: sidings / parallel tracks within reach of a rail bridge go whole too
        foreach (var w0 in rails.Where(r => r.hierarchy >= 1).OrderByDescending(r => r.hierarchy).ToList())
        {
            if (gone.Contains(w0) || (!Crosses(w0) && !nearRails.Contains(w0))) continue;
            // follow the siding through the pieces joined end to end
            var chain = new List<PD> { w0 }; var open = new Queue<(PD p, Vector2 e)>();
            open.Enqueue((w0, XZ(geo[w0].p[0]))); open.Enqueue((w0, XZ(geo[w0].p[^1])));
            bool spur = false; var joins = new List<Vector2>();
            while (open.Count > 0 && !spur)
            {
                var (self, e) = open.Dequeue();
                var conn = rails.Where(o => o != self && !gone.Contains(o) && !chain.Contains(o) && BrDist(geo[o].p, geo[o].c, e) < RailSidingsAtRiversJoin).ToList();
                if (conn.Count == 0)
                {   // an end of a chain piece that touches another piece of the same chain is no dead end
                    if (chain.Any(o => o != self && BrDist(geo[o].p, geo[o].c, e) < RailSidingsAtRiversJoin)) continue;
                    spur = true; GD.Print($"[bridges] {self.name} ends at ({e.X:0}, {e.Y:0}) with no rail within {RailSidingsAtRiversJoin} m"); break;
                }
                PD next = null;
                if (conn.Count == 1 && conn[0].hierarchy >= 1)
                {
                    var o = conn[0]; var op = geo[o].p;
                    bool atEnd = XZ(op[0]).DistanceTo(e) < RailSidingsAtRiversJoin + 2f || XZ(op[^1]).DistanceTo(e) < RailSidingsAtRiversJoin + 2f;
                    // joined end to end with no other rail there: the same siding carries on
                    if (atEnd && !rails.Any(x => x != o && x != self && !gone.Contains(x) && !chain.Contains(x) && BrDist(geo[x].p, geo[x].c, e) < RailSidingsAtRiversJoin)) next = o;
                }
                if (next == null) { joins.Add(e); continue; }
                chain.Add(next);
                var np = geo[next].p;
                var far = XZ(np[0]).DistanceTo(e) < XZ(np[^1]).DistanceTo(e) ? XZ(np[^1]) : XZ(np[0]);
                open.Enqueue((next, far));
                if (chain.Count > 40) { spur = true; break; }
            }
            // pieces hanging only on the siding (another siding joined to its middle) would be left as dead ends: they go with it
            for (bool grew = !spur; grew && !spur; )
            {
                grew = false;
                foreach (var o in rails)
                {
                    if (spur || gone.Contains(o) || chain.Contains(o) || o.hierarchy < 1) continue;
                    var op = geo[o].p;
                    foreach (var (e, far) in new[] { (XZ(op[0]), XZ(op[^1])), (XZ(op[^1]), XZ(op[0])) })
                    {
                        if (!chain.Any(c => BrDist(geo[c].p, geo[c].c, e) < RailSidingsAtRiversJoin)) continue;
                        if (rails.Any(x => x != o && !gone.Contains(x) && !chain.Contains(x) && BrDist(geo[x].p, geo[x].c, e) < RailSidingsAtRiversJoin)) continue;
                        chain.Add(o); grew = true;
                        // its other end: on the chain too, on another rail (a join), or nowhere (a spur: the siding is kept)
                        if (chain.Any(c => c != o && BrDist(geo[c].p, geo[c].c, far) < RailSidingsAtRiversJoin)) { }
                        else if (rails.Any(x => x != o && !gone.Contains(x) && !chain.Contains(x) && BrDist(geo[x].p, geo[x].c, far) < RailSidingsAtRiversJoin)) joins.Add(far);
                        else { spur = true; GD.Print($"[bridges] {o.name} (on {w0.name}) ends at ({far.X:0}, {far.Y:0}) with no rail within {RailSidingsAtRiversJoin} m"); }
                        break;
                    }
                }
            }
            if (spur || joins.Count < 2) { if (nearRails.Contains(w0)) foreach (var kc in chain) BridgeGroundKeep(kc, nearRails); kept.Add(w0.name); GD.Print($"[bridges] siding {w0.name} kept: chain {string.Join("+", chain.Select(c => c.name))}, {(spur ? "an end leads nowhere" : $"{joins.Count} join(s)")}"); continue; }
            // remove every piece, its rail prefabs and the ground marks along it
            foreach (var w in chain)
            {
                var pv = _pathVizes.FirstOrDefault(v => v.Data == w);
                if (pv == null) continue;
                gone.Add(w); pieces++;
                var op = new DeletePathOp(this, pv, 0, _world.paths.IndexOf(w)); op.DoRedo(); ops.Add(op);
            }
            var keepRails = rails.Where(o => !gone.Contains(o)).ToList();
            bool NearKept(Vector2 q, float d) => keepRails.Any(o => BrDist(geo[o].p, geo[o].c, q) < d);
            bool Own(Vector2 q) => chain.Any(w => BrDist(geo[w].p, geo[w].c, q) < 5f) && !NearKept(q, 7f);
            foreach (var ins in instances.ToList())
            {
                if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
                string p = (InstPath(ins) ?? "").ToLowerInvariant();
                if (p.Contains("/monument/") || !(p.Contains("/train/") || p.Contains("train_") || p.Contains("railroad") || p.Contains("railway") || p.Contains("/rail/"))) continue;
                var gp = ins.Node.GlobalPosition;
                if (!Own(new Vector2(gp.X, -gp.Z))) continue;
                var dop = new DeleteOp(this, ins, ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop); prefabs++;
            }
            RailSidingsAtRiversCleanGround(chain.Select(w => geo[w]).ToList(), keepRails.Select(o => geo[o]).ToList(), rivers, ops);
            foreach (var w in chain) GeneratorRampsRocksRestoreChannel(w, rivers, ops);
            string msg = $"removed rail siding {string.Join(" + ", chain.Select(c => c.name))} ({chain.Sum(c => geo[c].c[^1]):0} m, {chain.Count} path{(chain.Count == 1 ? "" : "s")}) crossing a river; joined the line at " + string.Join(", ", joins.Select(j => $"({j.X:0}, {j.Y:0})"));
            RailSidingsAtRiversLog.Add(msg); GD.Print("[bridges] " + msg);
        }
        if (gone.Count > 0) _brSidingNote = $"{RailSidingsAtRiversLog.Count} rail siding{(RailSidingsAtRiversLog.Count == 1 ? "" : "s")} across rivers removed ({string.Join(", ", gone.Select(g => g.name))}{(prefabs > 0 ? $", {prefabs} rail prefabs" : "")}; ground, texture and river channel restored)";
        if (kept.Count > 0) _brSidingNote += (_brSidingNote.Length > 0 ? "; " : "") + $"kept {string.Join(", ", kept)} (the only rail to somewhere: bridged)";
        BrRemovedSidings = gone.Select(g => g.name).ToList();
        RailSidingsAtRiversRemoved = gone.Select(g => (g.name, geo[g].p)).ToList();
    }
    public List<(string name, List<Vector3> pts)> RailSidingsAtRiversRemoved = new();

    // signed offset from a polyline set (nearest one), its distance, and the normal there
    static float RailSidingsAtRiversNear(List<(List<Vector3> p, float[] c)> lines, Vector2 q, out Vector2 foot, out Vector2 nrm)
    {
        float best = float.MaxValue; foot = q; nrm = Vector2.Right;
        foreach (var (p, _) in lines)
            for (int i = 0; i + 1 < p.Count; i++)
            {
                var a = XZ(p[i]); var b = XZ(p[i + 1]); var ab = b - a; float l2 = ab.LengthSquared(); if (l2 < 1e-6f) continue;
                float t = Mathf.Clamp((q - a).Dot(ab) / l2, 0, 1); var f = a + ab * t; float d = (q - f).Length();
                if (d < best) { best = d; foot = f; var dir = ab / Mathf.Sqrt(l2); nrm = new Vector2(-dir.Y, dir.X); }
            }
        return best;
    }

    void RailSidingsAtRiversCleanGround(List<(List<Vector3> p, float[] c)> chain, List<(List<Vector3> p, float[] c)> keep, List<PD> rivers, List<IUndoable> ops)
    {
        float half = _heightSize * 0.5f;
        var rv = rivers.Select(r => { var p = BrPts(r); return (p, BrCum(p), hw: Mathf.Max(4f, r.width * 0.5f)); }).ToList();
        var roads = _world.paths.Where(p => p?.nodes != null && p.nodes.Length >= 2 && (p.name ?? "").StartsWith("Road", System.StringComparison.OrdinalIgnoreCase)).Select(p => { var q = BrPts(p); return (q, BrCum(q), hw: Mathf.Max(2f, p.width * 0.5f)); }).ToList();
        float xMin = chain.SelectMany(l => l.p).Min(v => v.X) - RailSidingsAtRiversCorr - 4, xMax = chain.SelectMany(l => l.p).Max(v => v.X) + RailSidingsAtRiversCorr + 4;
        float zMin = chain.SelectMany(l => l.p).Min(v => v.Z) - RailSidingsAtRiversCorr - 4, zMax = chain.SelectMany(l => l.p).Max(v => v.Z) + RailSidingsAtRiversCorr + 4;
        // how much of the clean-up a spot may take: none on / beside kept rails, roads, rivers (their own channel step) and monuments
        float Protect(Vector2 u, bool tex = false)
        {
            float w = BridgeGroundHard(u);   // bridge46: monuments untouched
            if (w <= 0) return 0;
            float S(float d, float a, float b) { float t = Mathf.Clamp((d - a) / (b - a), 0, 1); return t * t * (3 - 2 * t); }
            // ground: their embankments (fade ~16–32 m); texture: only their painted strip
            foreach (var (p, c) in keep) { w = Mathf.Min(w, tex ? S(BrDist(p, c, u), 4f, 8f) : S(BrDist(p, c, u), 6f, 24f)); if (w <= 0) return 0; }
            foreach (var (p, c, hw) in roads) { w = Mathf.Min(w, tex ? S(BrDist(p, c, u) - hw, 1.5f, 5f) : S(BrDist(p, c, u) - hw, 3f, 16f)); if (w <= 0) return 0; }
            foreach (var (p, c, hw) in rv) { w = Mathf.Min(w, S(BrDist(p, c, u) - hw, 4f, 20f)); if (w <= 0) return 0; }
            if (_topo != null && _topoRes >= 2)
            {
                int tc = Mathf.Clamp((int)((u.X + half) / _heightSize * _topoRes), 0, _topoRes - 1), tr = Mathf.Clamp((int)((-u.Y + half) / _heightSize * _topoRes), 0, _topoRes - 1);
                if ((_topo[tr * _topoRes + tc] & 0x400) != 0) return 0;   // monument
            }
            return w;
        }
        // 1. heights: across the corridor from the ground 40 m either side
        if (RailRampsOn) RailRampsSidingGround(chain, keep, rv, roads, xMin, xMax, zMin, zMax, ops);   // rail46: limited near protected strips and blurred
        int res = _heightRes; float mps = _heightSize / (float)(res - 1);
        float H(int i) => YOff + _heightRaw[i] / 32766f * MaxH;
        var idx = new List<int>(); var olds = new List<short>(); var news = new List<short>();
        int c0 = System.Math.Max(0, (int)((xMin + half) / mps)), c1 = System.Math.Min(res - 1, (int)((xMax + half) / mps) + 1);
        int r0 = System.Math.Max(0, (int)((-zMax + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-zMin + half) / mps) + 1);
        for (int r = r0; r <= r1 && !RailRampsOn; r++)
            for (int c = c0; c <= c1; c++)
            {
                var u = new Vector2(-half + c * mps, -(-half + r * mps));
                float d = RailSidingsAtRiversNear(chain, u, out var foot, out var nrm);
                if (d > RailSidingsAtRiversCorr - 1f) continue;
                float pr = Protect(u); if (pr <= 0) continue;
                var L = foot + nrm * RailSidingsAtRiversCorr; var R = foot - nrm * RailSidingsAtRiversCorr;
                float hL = HeightAt(L.X, -L.Y), hR = HeightAt(R.X, -R.Y);
                float so = (u - foot).Dot(nrm), lin = Mathf.Lerp(hR, hL, (so + RailSidingsAtRiversCorr) / (2f * RailSidingsAtRiversCorr));
                float t = Mathf.Clamp(1f - d / RailSidingsAtRiversCorr, 0, 1), w = t * t * (3 - 2 * t) * pr;
                int i = r * res + c; float cur = H(i), nv = Mathf.Lerp(cur, lin, w);
                if (Mathf.Abs(nv - cur) < 0.02f) continue;
                idx.Add(i); olds.Add(_heightRaw[i]); news.Add((short)System.Math.Clamp((nv - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue));
            }
        if (idx.Count > 0)
        {
            int mi = idx.Min(i => i / res), ma = idx.Max(i => i / res), mj = idx.Min(i => i % res), mb = idx.Max(i => i % res), sc = Step * Chunk, m2 = 2 * Step;
            var op = new SculptOp(this, idx.ToArray(), olds.ToArray(), news.ToArray(), System.Math.Clamp((mi - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((ma + m2) / sc, 0, _chunksX - 1), System.Math.Clamp((mj - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((mb + m2) / sc, 0, _chunksX - 1));
            op.DoRedo(); ops.Add(op);
            if (BridgeGroundOn) TsSettle(TsSnapFromChange(idx, olds), null, ops);   // bridge46: rocks the rebuilt ground leaves floating or buried
        }
        // 2. topology: no Rail / Railside along it (unless a kept rail is there)
        if (_topo != null && _topoRes >= 2)
        {
            int n = _topoRes; float tm = _heightSize / (float)n;
            var ti = new List<int>(); var to = new List<int>(); var tn = new List<int>(); int rampSkip = 0;
            int a0 = System.Math.Max(0, (int)((xMin + half) / tm)), a1 = System.Math.Min(n - 1, (int)((xMax + half) / tm));
            int b0 = System.Math.Max(0, (int)((-zMax + half) / tm)), b1 = System.Math.Min(n - 1, (int)((-zMin + half) / tm));
            for (int r = b0; r <= b1; r++)
                for (int c = a0; c <= a1; c++)
                {
                    int i = r * n + c; if ((_topo[i] & (524288 | 1048576)) == 0) continue;
                    var u = new Vector2(-half + (c + 0.5f) * tm, -(-half + (r + 0.5f) * tm));
                    if (RailSidingsAtRiversNear(chain, u, out _, out _) > 16f || keep.Any(k => BrDist(k.p, k.c, u) < 20f) ) continue;
                    if (BridgeGroundHard(u) < 1f) { rampSkip++; continue; }
                    ti.Add(i); to.Add(_topo[i]); tn.Add(_topo[i] & ~(524288 | 1048576));
                }
            GD.Print($"[bridges] siding ground: {idx.Count} height points, {ti.Count} topology cells ({rampSkip} by monuments left)");
            if (ti.Count > 0) { var op = new TopoPaintOp(this, ti.ToArray(), to.ToArray(), tn.ToArray()); op.DoRedo(); ops.Add(op); }
        }
        // 3. splat: the rail bed's texture replaced by the ground beside the corridor
        if (_splat != null && _splatRes >= 2)
        {
            int n = _splatRes, plane = n * n; float sm = _heightSize / (float)n;
            var before = (byte[])_splat.Clone(); var after = (byte[])_splat.Clone(); int changed = 0;
            int a0 = System.Math.Max(0, (int)((xMin + half) / sm)), a1 = System.Math.Min(n - 1, (int)((xMax + half) / sm));
            int b0 = System.Math.Max(0, (int)((-zMax + half) / sm)), b1 = System.Math.Min(n - 1, (int)((-zMin + half) / sm));
            for (int r = b0; r <= b1; r++)
                for (int c = a0; c <= a1; c++)
                {
                    var u = new Vector2(-half + (c + 0.5f) * sm, -(-half + (r + 0.5f) * sm));
                    float d = RailSidingsAtRiversNear(chain, u, out var foot, out var nrm);
                    if (d > 12f) continue;
                    float pr = Protect(u, true); if (pr <= 0) continue;
                    float w = (d <= 8f ? 1f : 1f - (d - 8f) / 4f) * pr;
                    // source: the side whose spot 18 m out is further from other ways / rivers
                    // source: the spot beside the corridor (14–30 m out, either side) with the least gravel, clear of other ways
                    int k = r * n + c, ks = -1; float bestScore = float.MaxValue;
                    foreach (float off in new[] { 14f, -14f, 20f, -20f, 30f, -30f })
                    {
                        var q = foot + nrm * off;
                        int qc = Mathf.Clamp((int)((q.X + half) / sm), 0, n - 1), qr = Mathf.Clamp((int)((-q.Y + half) / sm), 0, n - 1), kq = qr * n + qc;
                        float score = before[7 * plane + kq] / 255f + (1f - Protect(q, true)) + Mathf.Abs(off) * 0.002f;
                        if (score < bestScore) { bestScore = score; ks = kq; }
                    }
                    for (int l = 0; l < 8; l++) after[l * plane + k] = (byte)Mathf.RoundToInt(Mathf.Lerp(before[l * plane + k], before[l * plane + ks], w));
                    changed++;
                }
            GD.Print($"[bridges] siding ground: {changed} splat texels");
            if (changed > 0) { var op = BulkPaintOp.Create(this, 0, -1, "siding ground", before, after, n); if (op != null) { op.DoRedo(); ops.Add(op); } }
        }
    }
}
