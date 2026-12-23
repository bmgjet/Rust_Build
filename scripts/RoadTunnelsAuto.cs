using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Road tunnel generator, auto mode: finds the islands (connected land above the sea), joins the X largest with a
// minimum spanning tree over their closest shores, and per joined pair searches straight tunnels across the strait:
// portals inland on both shores (facing away from the water), length a whole number of 36 m cells, valid floor profile.
// Runs on a worker thread (only reads the heightmap); the pieces are measured on the main thread first.
public partial class Main
{
    sealed class RtlIsland { public int Index; public float Area; public List<Vector2> Shore = new(); public Vector2 Centre; }

    List<RtlIsland> RtlFindIslands()
    {
        float size = _heightSize, half = size * 0.5f;
        int res = System.Math.Clamp((int)(size / 8f), 64, 512);
        float cell = size / res;
        var land = new bool[res * res];
        for (int i = 0; i < res; i++) for (int j = 0; j < res; j++) land[i * res + j] = HeightAt(-half + (j + 0.5f) * cell, -half + (i + 0.5f) * cell) > 0.5f;
        var comp = new int[res * res]; System.Array.Fill(comp, -1);
        var list = new List<RtlIsland>(); var q = new Queue<int>();
        for (int s0 = 0; s0 < land.Length; s0++)
        {
            if (!land[s0] || comp[s0] >= 0) continue;
            var isl = new RtlIsland { Index = list.Count };
            comp[s0] = isl.Index; q.Enqueue(s0);
            int n = 0; double sx = 0, sz = 0;
            while (q.Count > 0)
            {
                int c = q.Dequeue(); n++; int ci = c / res, cj = c % res;
                float ux = -half + (cj + 0.5f) * cell, uz = -(-half + (ci + 0.5f) * cell);
                sx += ux; sz += uz;
                bool shore = false;
                void V(int o) { if (land[o]) { if (comp[o] < 0) { comp[o] = isl.Index; q.Enqueue(o); } } else shore = true; }
                if (cj > 0) V(c - 1); else shore = true;
                if (cj < res - 1) V(c + 1); else shore = true;
                if (ci > 0) V(c - res); else shore = true;
                if (ci < res - 1) V(c + res); else shore = true;
                if (shore) isl.Shore.Add(new Vector2(ux, uz));
            }
            isl.Area = n * cell * cell; isl.Centre = new Vector2((float)(sx / n), (float)(sz / n));
            list.Add(isl);
        }
        return list.Where(i => i.Area >= 20000f).OrderByDescending(i => i.Area).Select((i, k) => { i.Index = k; return i; }).ToList();
    }

    static (Vector2 a, Vector2 b, float d) RtlClosestShores(RtlIsland x, RtlIsland y)
    {
        var xs = x.Shore.Count > 3000 ? x.Shore.Where((_, k) => k % (x.Shore.Count / 3000 + 1) == 0).ToList() : x.Shore;
        var ys = y.Shore.Count > 3000 ? y.Shore.Where((_, k) => k % (y.Shore.Count / 3000 + 1) == 0).ToList() : y.Shore;
        float bd = float.MaxValue; Vector2 ba = default, bb = default;
        foreach (var a in xs) foreach (var b in ys) { float d = a.DistanceSquaredTo(b); if (d < bd) { bd = d; ba = a; bb = b; } }
        return (ba, bb, Mathf.Sqrt(bd));
    }

    // whether a portal at p facing out along -f has land and a usable apron in front of it
    bool RtlPortalSpot(Vector2 p, Vector2 f, out float floor)
    {
        floor = RtlGround(p.X, p.Y);
        if (floor < RtlSeaFloor) return false;   // RoadTunnelSeaLevel.cs
        for (float t = 6f; t <= 30f; t += 8f)
        {
            var q = p - f * t;
            float g = RtlGround(q.X, q.Y);
            if (g < RtlSeaMargin || Mathf.Abs(g - floor) > 6f) return false;
        }
        return true;
    }

    string _rtlAutoLog = "";

    // all tunnels for the auto settings; log = what was tried per pair
    List<RtlPlan> RtlAutoPlans(RtlSettings s, System.Func<bool> cancelled, System.Action<float, string> progress)
    {
        var plans = new List<RtlPlan>();
        var log = new System.Text.StringBuilder();
        var islands = RtlFindIslands();
        int k = System.Math.Min(s.Islands, islands.Count);
        if (k < 2) { _rtlAutoLog = islands.Count < 2 ? $"only {islands.Count} island found (land above the sea, at least 2 ha)" : "join at least 2 islands"; return plans; }
        var chosen = islands.Take(k).ToList();
        // Prim's MST on closest shore distance
        var inTree = new HashSet<int> { 0 }; var edges = new List<(RtlIsland a, RtlIsland b, Vector2 pa, Vector2 pb, float d)>();
        var pair = new Dictionary<(int, int), (Vector2, Vector2, float)>();
        for (int i = 0; i < k; i++) for (int j = i + 1; j < k; j++) pair[(i, j)] = RtlClosestShores(chosen[i], chosen[j]);
        while (inTree.Count < k)
        {
            (int a, int b, float d) best = (-1, -1, float.MaxValue);
            foreach (int a in inTree) for (int b = 0; b < k; b++) if (!inTree.Contains(b)) { var e = pair[(System.Math.Min(a, b), System.Math.Max(a, b))]; if (e.Item3 < best.d) best = (a, b, e.Item3); }
            inTree.Add(best.b);
            var (pa, pb, dd) = pair[(System.Math.Min(best.a, best.b), System.Math.Max(best.a, best.b))];
            if (best.a > best.b) (pa, pb) = (pb, pa);
            edges.Add((chosen[best.a], chosen[best.b], pa, pb, dd));
        }
        int ei = 0;
        foreach (var (ia, ib, pa, pb, dist) in edges)
        {
            if (cancelled()) break;
            var cands = new List<RtlPlan>();
            var dir = (pb - pa).Normalized();
            float psi0 = Mathf.RadToDeg(Mathf.Atan2(dir.X, dir.Y));
            var mid = (pa + pb) * 0.5f;
            int tries = 0, done = 0, limit = 8 + 4 * s.PerPair;
            foreach (var n in new[] { "str", "slope_a", "slope_b", "bend", "exit" }) RtlGet(n);   // read once, before the threads
            float[] turns = { 0f, 10f, -10f, 20f, -20f, 30f, -30f }, offs = { 0f, 60f, -60f, 120f, -120f, 200f, -200f, 300f, -300f };
            foreach (float dpsi in turns)
            {
                if (cancelled() || cands.Count >= limit) break;
                float psi = psi0 + dpsi; var f3 = RtlDir(psi); var f = new Vector2(f3.X, f3.Z); var r = new Vector2(f.Y, -f.X);
                // side by side on all cores; put together in order below, so the result is the same every time
                var part = new (List<RtlPlan> found, int tries)[offs.Length];
                System.Threading.Tasks.Parallel.For(0, offs.Length, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = System.Math.Max(1, System.Environment.ProcessorCount - 1) }, oi =>
                {
                    var found = new List<RtlPlan>(); int tried = 0; float off = offs[oi];
                    Search(); part[oi] = (found, tried);
                    int d = System.Threading.Interlocked.Increment(ref done);
                    progress?.Invoke((ei + d / (float)(turns.Length * offs.Length)) / edges.Count, $"pair {ei + 1} / {edges.Count}: direction {(d - 1) / offs.Length + 1} / {turns.Length}, {cands.Count} valid so far");
                    void Search()
                    {
                    if (cancelled()) return;
                    var o = mid + r * off;
                    if (RtlGround(o.X, o.Y) > 0.5f) return;
                    // first land going back from the strait centre (island a side) and forward (island b side)
                    float ta = float.NaN, tb = float.NaN;
                    for (float t = 0; t > -s.MaxLen * 0.5f; t -= 6f) { var q = o + f * t; if (RtlGround(q.X, q.Y) > 0.5f) { ta = t; break; } }
                    for (float t = 0; t < s.MaxLen * 0.5f; t += 6f) { var q = o + f * t; if (RtlGround(q.X, q.Y) > 0.5f) { tb = t; break; } }
                    if (float.IsNaN(ta) || float.IsNaN(tb)) return;
                    for (int ka = 0; ka < 20 && !cancelled(); ka++)
                    {
                        var A = o + f * (ta - 10f - 25f * ka);
                        if (!RtlPortalSpot(A, f, out float floorA)) continue;
                        for (int kb = 0; kb < 20 && !cancelled(); kb++)
                        {
                            float want = tb + 10f + 25f * kb - (ta - 10f - 25f * ka);
                            int n = Mathf.RoundToInt(want / RtlCell) - 2;
                            if (n < 2 || (n + 2) * RtlCell > s.MaxLen) continue;
                            var B = A + f * ((n + 2) * RtlCell);
                            if (!RtlPortalSpot(B, -f, out _)) continue;
                            tried++;
                            var pl = RtlSolve(new Vector3(A.X, floorA, A.Y), psi, RtlTokens(0, 0, n, 0, 0), s);
                            if (pl.Ok) { pl.Cost += pl.Raise * 0.4f; found.Add(pl); break; }
                        }
                    }
                    }
                });
                foreach (var (found, tried) in part)
                    if (found != null && cands.Count < limit) { cands.AddRange(found); tries += tried; }
            }
            int got = 0;
            foreach (var c in cands.OrderBy(c => c.Cost))
            {
                if (got >= s.PerPair) break;
                bool clash = plans.Any(o => RtlNear(o, c));
                if (clash) continue;
                plans.Add(c); got++;
            }
            log.Append($"islands {ia.Index + 1}+{ib.Index + 1} ({dist:0} m of water): {got} tunnel{(got == 1 ? "" : "s")} ({cands.Count} valid of {tries} tried). ");
            ei++;
        }
        _rtlAutoLog = log.ToString().Trim();
        return plans;
    }

    // two tunnels too close together (portals within 120 m or parallel routes within 60 m)
    static bool RtlNear(RtlPlan a, RtlPlan b)
    {
        Vector2 V(Vector3 v) => new(v.X, v.Z);
        if (V(a.A).DistanceTo(V(b.A)) < 120f || V(a.B).DistanceTo(V(b.B)) < 120f || V(a.A).DistanceTo(V(b.B)) < 120f || V(a.B).DistanceTo(V(b.A)) < 120f) return true;
        foreach (var x in a.Items) foreach (var y in b.Items) if (V(x.Pos).DistanceTo(V(y.Pos)) < 40f) return true;
        return false;
    }
}
