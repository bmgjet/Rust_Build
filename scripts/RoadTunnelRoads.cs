extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Road tunnel generator: a road from each portal to the nearest existing road. Grid search (Dijkstra, 8 directions) from
// the end of the portal's approach ramp over the terrain: ground above the sea, no water / monument topology, no structure
// boxes, steep (over 18 % very costly, over 30 % impassable) and cliff ground and rail crossings cost more; goal = any node of an existing road (main
// roads first, trails if no main road can be reached). The cells are smoothed and resampled, heights smoothed, then the
// path is applied to the terrain like a road path (height / splat / topology); decor on the road is removed.
public partial class Main
{
    sealed class RtlRoad { public List<Vector3> Pts = new(); public string Why, Target, Stats; public float Len, MaxGrade; public RtlPlaced Portal; }

    static List<PD> RtlRoadsOnMap(List<PD> paths, bool trails) => paths.Where(p => p?.nodes != null && p.nodes.Length >= 2 && (p.name ?? "").StartsWith("Road", System.StringComparison.OrdinalIgnoreCase)
        && (trails ? p.width < 6f : p.width >= 6f)).ToList();

    // the approach of a portal: mouth, end of the flat apron, end of the ramp (Unity points at road height)
    static List<Vector3> RtlApproach(RtlPlaced it)
    {
        float F = it.Pos.Y, ze = Mathf.Max(18f, it.ApronEnd);
        var l = new List<Vector3>();
        foreach (float z in new[] { 1.5f, 9f, 18f })
            l.Add(RtlWorld(it, new Vector3(0, 0, z)) with { Y = F });
        for (float z = 18f + 8f; z < ze - 1f; z += 8f) l.Add(RtlWorld(it, new Vector3(0, 0, z)) with { Y = F + it.ApronDir * (z - 18f) * 0.12f });
        if (ze > 18.5f) l.Add(RtlWorld(it, new Vector3(0, 0, ze)) with { Y = F + it.ApronDir * (ze - 18f) * 0.12f });
        return l;
    }

    RtlRoad RtlRoute(RtlPlaced it, List<RtlPlaced> allPortals, List<PD> skipPaths)
    {
        var rd = new RtlRoad { Portal = it };
        var paths = (_world?.paths ?? new List<PD>()).Where(p => !skipPaths.Contains(p)).ToList();
        var approach = RtlApproach(it);
        foreach (bool trails in new[] { false, true })
        {
            var roads = RtlRoadsOnMap(paths, trails);
            if (roads.Count == 0) continue;
            var r = RtlRouteTo(it, allPortals, approach, roads);
            if (r.Why == null) return r;
            rd = r;
        }
        rd.Why ??= "the map has no road to connect to";
        return rd;
    }

    RtlRoad RtlRouteTo(RtlPlaced it, List<RtlPlaced> allPortals, List<Vector3> approach, List<PD> roads)
    {
        var rd = new RtlRoad { Portal = it };
        float size = _heightSize, half = size * 0.5f;
        float g = Mathf.Max(6f, size / 640f);
        int N = (int)Mathf.Ceil(size / g);
        float CX(int c) => -half + (c + 0.5f) * g;
        int Cell(float v) => System.Math.Clamp((int)((v + half) / g), 0, N - 1);
        var hgt = new float[N * N]; System.Array.Fill(hgt, float.NaN);
        var blocked = new byte[N * N];   // 0 unknown, 1 free, 2 blocked
        float H(int i) { if (float.IsNaN(hgt[i])) hgt[i] = RtlGround(CX(i % N), CX(i / N)); return hgt[i]; }
        // structures (non-decor boxes reaching the surface) and the portal zones, 6 m margin
        void BlockRect(float x0, float z0, float x1, float z1)
        {
            for (int cz = Cell(z0); cz <= Cell(z1); cz++) for (int cx = Cell(x0); cx <= Cell(x1); cx++) blocked[cz * N + cx] = 3;
        }
        var nearObs = new HashSet<string>();
        foreach (var o in _rtlObs ?? new List<RtlObs>())
        {
            if (o.Decor) continue;
            float gc = RtlGround((o.Min.X + o.Max.X) * 0.5f, (o.Min.Z + o.Max.Z) * 0.5f);
            if (o.Max.Y < gc - 1.5f || o.Min.Y > gc + 6f) continue;   // deep underground or high above
            BlockRect(o.Min.X - 6f, o.Min.Z - 6f, o.Max.X + 6f, o.Max.Z + 6f);
            if (new Vector2((o.Min.X + o.Max.X) * 0.5f - approach[^1].X, (o.Min.Z + o.Max.Z) * 0.5f - approach[^1].Z).Length() < 60f + (o.Max - o.Min).Length() * 0.5f) nearObs.Add(System.IO.Path.GetFileNameWithoutExtension(o.Name));
        }
        foreach (var p in allPortals.Where(q => q.Kind != "exit"))   // the tunnel itself: no road over it (the road would lower its cover)
            for (float lx = p.P.Bb.Position.X - 16f; lx <= p.P.Bb.End.X + 16f; lx += g * 0.5f)
                for (float lz = p.P.Bb.Position.Z - 2f; lz <= p.P.Bb.End.Z + 2f; lz += g * 0.5f)
                { var w = RtlWorld(p, new Vector3(lx, 0, lz)); blocked[Cell(w.Z) * N + Cell(w.X)] = 4; }
        allPortals = allPortals.Where(q => q.Kind == "exit").ToList();
        foreach (var p in allPortals)
            for (float lx = -24f; lx <= 24f; lx += g * 0.5f)
                for (float lz = -38f; lz <= (p == it ? 0.5f : Mathf.Max(18f, p.ApronEnd) + 2f); lz += g * 0.5f)
                { var w = RtlWorld(p, new Vector3(lx, 0, lz)); blocked[Cell(w.Z) * N + Cell(w.X)] = 4; }
        int topoRes = _topoRes; float tmps = _heightSize / (float)System.Math.Max(1, topoRes);
        int Topo(float x, float z)
        {
            if (_topo == null || topoRes < 2) return 0;
            int c = (int)((x + half) / tmps), r = (int)((-z + half) / tmps);
            return c < 0 || r < 0 || c >= topoRes || r >= topoRes ? 0 : _topo[r * topoRes + c];
        }
        bool Free(int i)
        {
            if (blocked[i] == 0)
            {
                float x = CX(i % N), z = CX(i / N);
                int t = Topo(x, z);
                if (allPortals.Any(p => new Vector2(p.Pos.X - x, p.Pos.Z - z).Length() < Mathf.Max(18f, p.ApronEnd) + 40f)) t &= ~1024;   // the portal prefab paints monument topology around itself
                blocked[i] = (byte)(H(i) < 1.5f || (t & (128 | 16384 | 65536 | 1024)) != 0 ? 2 : 1);
            }
            return blocked[i] == 1;
        }
        // goal cells: every node of the roads (and the cells around it)
        var goal = new Dictionary<int, (PD pd, int node)>();
        foreach (var pd in roads)
            for (int k = 0; k < pd.nodes.Length; k++)
            {
                var n = pd.nodes[k];
                int c0 = Cell(n.x), r0 = Cell(n.z);
                for (int dr = -1; dr <= 1; dr++) for (int dc = -1; dc <= 1; dc++)
                {
                    int c = c0 + dc, r = r0 + dr; if (c < 0 || r < 0 || c >= N || r >= N) continue;
                    int i = r * N + c;
                    if (blocked[i] >= 2 && !(dr == 0 && dc == 0)) continue;
                    blocked[i] = blocked[i] >= 2 ? (byte)1 : blocked[i];   // a road node inside a margin stays reachable
                    if (!goal.TryGetValue(i, out var have) || (new Vector2(n.x, n.z) - new Vector2(CX(c), CX(r))).Length() < (new Vector2(have.pd.nodes[have.node].x, have.pd.nodes[have.node].z) - new Vector2(CX(c), CX(r))).Length())
                        goal[i] = (pd, k);
                }
            }
        var start = approach[^1];
        // a road already passing the apron end: join it straight away
        int s0 = Cell(start.Z) * N + Cell(start.X);
        var cost = new float[N * N]; System.Array.Fill(cost, float.MaxValue);
        var from = new int[N * N];
        var pq = new PriorityQueue<int, float>();
        // seed: a few cells ahead of the apron end (outward), so the road leaves the portal straight
        var fo = RtlRot(new Vector3(0, 0, 1), it.Yaw);
        foreach (float ahead in new[] { 0f, g, 2 * g })
        {
            var p = start + fo * ahead; int i = Cell(p.Z) * N + Cell(p.X);
            blocked[i] = 1;
            if (cost[i] > ahead) { cost[i] = ahead; from[i] = -1; pq.Enqueue(i, ahead); }
        }
        int[] dc8 = { 1, -1, 0, 0, 1, 1, -1, -1 }, dr8 = { 0, 0, 1, -1, 1, -1, 1, -1 };
        int found = -1, pops = 0; float maxCost = size * 2.5f;
        while (pq.TryDequeue(out int cur, out float cc))
        {
            if (cc > cost[cur]) continue;
            if (goal.ContainsKey(cur)) { found = cur; break; }
            if (cc > maxCost || ++pops > 2_000_000) break;
            int cr = cur / N, ccx = cur % N; float h0 = H(cur);
            for (int d = 0; d < 8; d++)
            {
                int nc = ccx + dc8[d], nr = cr + dr8[d];
                if (nc < 0 || nr < 0 || nc >= N || nr >= N) continue;
                int ni = nr * N + nc;
                if (!Free(ni)) continue;
                float len = d < 4 ? g : g * 1.41421f, h1 = H(ni), grade = Mathf.Abs(h1 - h0) / len;
                if (grade > 0.3f) continue;   // the road profile is limited to 18 % afterwards and the terrain shaped to it
                float step = len * (1f + 30f * grade * grade) + (grade > 0.1f ? len * (grade - 0.1f) * 40f : 0f) + (grade > 0.18f ? len * (grade - 0.18f) * 400f : 0f);
                int t = Topo(CX(nc), CX(nr));
                if ((t & 2) != 0) step += len * 3f;   // cliff
                if ((t & (524288 | 1048576)) != 0) step += 60f;   // rail / railside: cross only when worth it
                float nv = cc + step;
                if (nv < cost[ni]) { cost[ni] = nv; from[ni] = cur; pq.Enqueue(ni, nv); }
            }
        }
        if (found < 0)
        {
            int nb = 0, nw = 0; for (int i = 0; i < N * N; i++) { if (blocked[i] >= 2) nb++; if (cost[i] < float.MaxValue) nw++; }
            var nbs = new System.Text.StringBuilder();
            for (int d = 0; d < 8; d++) { int nc = s0 % N + dc8[d], nr = s0 / N + dr8[d]; int ni = nr * N + nc; nbs.Append($" {blocked[ni]}/{H(ni) - H(s0):0.0}"); }
            rd.Why = "no road reachable over passable ground"; rd.Stats = $"{nw} cells reached, {nb} blocked, {goal.Count} goal cells, grid {N}x{N} at {g:0.#} m, start h {H(s0):0.0} vs {start.Y:0.0}, around (1 free 2 ground 3 structure 4 portal){nbs}, near: {string.Join(",", nearObs.Take(6))}";
            return rd;
        }
        var cells = new List<Vector2>();
        for (int i = found; i >= 0; i = from[i]) cells.Add(new Vector2(CX(i % N), CX(i / N)));
        cells.Reverse();
        var (tpd, tnode) = goal[found];
        var tn = tpd.nodes[tnode];
        var end = new Vector3(tn.x, tn.y, tn.z);
        // smooth (Chaikin ×3 on the cell polyline between the apron end and the road node), resample at ~10 m
        var poly = new List<Vector2> { new(start.X, start.Z) };
        poly.AddRange(cells.Skip(1).Where((_, k) => k % 2 == 0));
        poly.Add(new Vector2(end.X, end.Z));
        for (int it2 = 0; it2 < 3 && poly.Count > 2; it2++)
        {
            var np = new List<Vector2> { poly[0] };
            for (int k = 0; k + 1 < poly.Count; k++) { np.Add(poly[k].Lerp(poly[k + 1], 0.25f)); np.Add(poly[k].Lerp(poly[k + 1], 0.75f)); }
            np.Add(poly[^1]); poly = np;
        }
        var res = new List<Vector2> { poly[0] }; float acc = 0;
        for (int k = 1; k < poly.Count; k++)
        {
            float d = (poly[k] - poly[k - 1]).Length(); acc += d;
            if (acc >= 10f || k == poly.Count - 1) { if ((poly[k] - res[^1]).Length() > 3f || k == poly.Count - 1) res.Add(poly[k]); acc = 0; }
        }
        if (res.Count >= 2 && (res[^1] - res[^2]).Length() < 4f && res.Count > 2) res.RemoveAt(res.Count - 2);
        var ys = res.Select(p => RtlGround(p.X, p.Y)).ToArray();
        ys[0] = start.Y; ys[^1] = end.Y;
        for (int pass = 0; pass < 3; pass++)
        {
            var sm = (float[])ys.Clone();
            for (int k = 1; k + 1 < ys.Length; k++) sm[k] = (ys[k - 1] + ys[k] * 2f + ys[k + 1]) * 0.25f;
            ys = sm; ys[0] = start.Y; ys[^1] = end.Y;
        }
        // grade limit (18 %) between the fixed ends: relax the inner heights towards their neighbours' reach
        for (int pass = 0; pass < 40; pass++)
            for (int k = 1; k + 1 < ys.Length; k++)
            {
                float da = (res[k] - res[k - 1]).Length() * 0.18f, db = (res[k + 1] - res[k]).Length() * 0.18f;
                float lo = Mathf.Max(ys[k - 1] - da, ys[k + 1] - db), hi = Mathf.Min(ys[k - 1] + da, ys[k + 1] + db);
                ys[k] = lo <= hi ? Mathf.Clamp(ys[k], lo, hi) : (lo + hi) * 0.5f;
            }
        rd.Pts.AddRange(approach.Take(approach.Count - 1));
        for (int k = 0; k < res.Count; k++) rd.Pts.Add(new Vector3(res[k].X, Mathf.Max(1f, ys[k]), res[k].Y));
        rd.Target = tpd.name;
        for (int k = 1; k < rd.Pts.Count; k++)
        {
            var a = rd.Pts[k - 1]; var b = rd.Pts[k];
            float hd = new Vector2(b.X - a.X, b.Z - a.Z).Length(); rd.Len += hd;
            if (hd > 0.5f) rd.MaxGrade = Mathf.Max(rd.MaxGrade, Mathf.Abs(b.Y - a.Y) / hd);
        }
        return rd;
    }

    // gen60: a portal's approach ramp is cut (or filled) straight out of the mouth up to where it meets the natural ground,
    // up to ~120 m, before the road is routed. When the road turns off the line earlier (the bend fix cuts the fold across
    // its neck) the rest of the cutting was left: a trench beside the road going nowhere. Past the point where the road
    // leaves the line the ramp's cells go back to the ground they had (only cells the ramp's height still holds: nothing a
    // later step built is undone), blended in over 20 m, and the road's heights from there on follow the ground again.
    void RtlRampLeftover(RtlPlaced it, List<System.Numerics.Vector3> pts, List<IUndoable> ops)
    {
        if (it?.ApronCut == null || it.ApronCut.Count == 0 || pts.Count < 3 || _heightRaw == null) return;
        int dep = -1;
        for (int k = 1; k < pts.Count; k++)
        {
            var l = RtlLocal(it, pts[k].X, pts[k].Z);
            if (l.Z < 18f) continue;
            if (Mathf.Abs(l.X) > 3f || l.Z < RtlLocal(it, pts[k - 1].X, pts[k - 1].Z).Z) { dep = k - 1; break; }
        }
        if (dep < 1) return;
        float z0 = Mathf.Max(18f, RtlLocal(it, pts[dep].X, pts[dep].Z).Z);
        if (z0 > it.ApronEnd - 6f) return;   // the road keeps to the ramp to (near) its end
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        var news = new Dictionary<int, short>();
        foreach (var (i, (old, cut)) in it.ApronCut)
        {
            if (_heightRaw[i] != cut || old == cut) continue;
            float wx = -half + (i % res) * mps, wz = -(-half + (i / res) * mps);
            float t = Mathf.Clamp((RtlLocal(it, wx, wz).Z - z0) / 20f, 0f, 1f), w = t * t * (3f - 2f * t);
            if (w <= 0f) continue;
            news[i] = (short)Mathf.RoundToInt(Mathf.Lerp(cut, old, w));
        }
        int n = RailTrackBedSculpt(news, ops, false);
        if (n == 0) return;
        // the road's heights past the departure: on the ground put back, no steeper than 18 % (the route's own limit)
        var ys = pts.Select(p => p.Y).ToArray();
        for (int k = dep + 1; k < pts.Count - 1; k++) ys[k] = Mathf.Max(1f, RtlGround(pts[k].X, pts[k].Z));
        for (int pass = 0; pass < 3; pass++)
        {
            var sm = (float[])ys.Clone();
            for (int k = dep + 1; k < ys.Length - 1; k++) sm[k] = (ys[k - 1] + ys[k] * 2f + ys[k + 1]) * 0.25f;
            ys = sm;
        }
        for (int pass = 0; pass < 40; pass++)
            for (int k = dep + 1; k < ys.Length - 1; k++)
            {
                float da = new Vector2(pts[k].X - pts[k - 1].X, pts[k].Z - pts[k - 1].Z).Length() * 0.18f, db = new Vector2(pts[k + 1].X - pts[k].X, pts[k + 1].Z - pts[k].Z).Length() * 0.18f;
                float lo = Mathf.Max(ys[k - 1] - da, ys[k + 1] - db), hi = Mathf.Min(ys[k - 1] + da, ys[k + 1] + db);
                ys[k] = lo <= hi ? Mathf.Clamp(ys[k], lo, hi) : (lo + hi) * 0.5f;
            }
        for (int k = dep + 1; k < pts.Count - 1; k++) pts[k] = pts[k] with { Y = Mathf.Max(1f, ys[k]) };
        GD.Print($"[rivers] tunnel road turned off the portal ramp {z0:0} m out (ramp {it.ApronEnd:0} m): {n} texels of the cutting put back");
    }

    // places the road paths (one undo op list): new path, terrain apply, decor removal on the road
    List<IUndoable> RtlBuildRoads(List<RtlRoad> roads, List<RtlObs> decorOut)
    {
        var ops = new List<IUndoable>();
        foreach (var rd in roads.Where(r => r.Why == null && r.Pts.Count >= 2))
        {
            var pd = PedDefaultPath("Road");
            pd.name = PedNextName("Road");
            pd.start = true; pd.end = false;   // the portal end is a connection like a monument's; the other end joins a road
            var bend = rd.Pts.Select(p => new System.Numerics.Vector3(p.X, p.Y, p.Z)).ToList();
            if (BridgesOn && bend.Count >= 6)
            {   // the road out of a portal ran straight on and then turned back over itself to the road it joins: its fold is cut
                // across the neck and every bend widened to a sweeping one (the portal's straight lead-out and the join stay)
                wg::RustWorldGen.RailCurve.Fix(bend, false, 20f, 3, 2, null, q => HeightAt(q.X, -q.Z) > 1f, (x, z) => Mathf.Max(HeightAt(x, -z), 1f));
            }
            RtlRampLeftover(rd.Portal, bend, ops);   // gen60: the road turned off the portal's straight ramp: the rest of its cutting goes back
            pd.nodes = bend.Select(p => new VD(p.X, p.Y, p.Z)).ToArray();
            _world.paths.Add(pd);
            var pv = MakePathViz(pd, _world.paths.Count - 1);
            ops.Add(new NewPathOp(this, pv));
            var lastBefore = _undoTop > 0 ? _undoStack[_undoTop - 1] : null;
            ApplyPathToTerrain(pv, true, true, true, true);
            if (_undoTop > 0 && _undoStack[_undoTop - 1] != lastBefore)
            {
                var op = _undoStack[_undoTop - 1];
                _undoStack.RemoveAt(_undoTop - 1); _undoTop--;
                ops.Add(op);
            }
            // decor on the road
            float hw = pd.width * 0.5f + 1.5f;
            for (int k = 0; k + 1 < rd.Pts.Count; k++)
            {
                var a = new Vector2(rd.Pts[k].X, rd.Pts[k].Z); var b = new Vector2(rd.Pts[k + 1].X, rd.Pts[k + 1].Z);
                foreach (var o in RtlObsNear(Mathf.Min(a.X, b.X) - hw, Mathf.Min(a.Y, b.Y) - hw, Mathf.Max(a.X, b.X) + hw, Mathf.Max(a.Y, b.Y) + hw))
                {
                    if (!o.Decor || decorOut.Contains(o)) continue;
                    var c = new Vector2((o.Min.X + o.Max.X) * 0.5f, (o.Min.Z + o.Max.Z) * 0.5f);
                    var ab = b - a; float t = Mathf.Clamp((c - a).Dot(ab) / Mathf.Max(1e-4f, ab.LengthSquared()), 0, 1);
                    float r = Mathf.Min(o.Max.X - o.Min.X, o.Max.Z - o.Min.Z) * 0.35f;
                    if ((a + ab * t - c).Length() < hw + r) decorOut.Add(o);
                }
            }
        }
        return ops;
    }
}
