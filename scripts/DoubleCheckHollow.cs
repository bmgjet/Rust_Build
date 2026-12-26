using Godot;
using System;
using System.Collections.Generic;
using GAABB = Godot.Aabb;

namespace RustBuild;

// Double Check Work, two more faults a player sees and boxes don't show:
//   • open rock, looked at from under: a rock shell on a slope or a ledge stands on its uphill edge, the open bottom looks out on
//     the downhill side. Its rim (PortalRocksOpenBottomRimNode) has to be in the ground or out of sight: rays from eyes in the open
//     (some way out to the sky) beside, below and under it to the rim points over the ground.
//   • z-fighting: faces of two cubes in one plane, looking the same way, neither covered: they flicker as the camera moves. Any
//     angle, glass too. Also a prefab placed twice in the same spot.
public partial class Main
{
    // Is anything in the way (terrain or a drawn solid)? Stops at the first one: only the grid cells the ray crosses, no nearest hit.
    bool DcBlocked(Vector3 o, Vector3 d, float max)
    {
        for (float s = 0.4f; s < max; s += 0.8f) { var p = o + d * s; if (p.Y < HeightAt(p.X, p.Z)) return true; }
        float hl = new Vector2(d.X, d.Z).Length(), at = 0f; int lx = int.MinValue, lz = int.MinValue;
        while (true)
        {
            var p = o + d * at; int cx = (int)Mathf.Floor(p.X / BpCell), cz = (int)Mathf.Floor(p.Z / BpCell);
            if ((cx != lx || cz != lz) && _bpGrid.TryGetValue((cx, cz), out var l))
                foreach (var so in l)
                {
                    if ((so.Mask & PlayMoveMask) == 0 || !RayAabb(o, d, so.Box.Grow(0.01f), out float tb) || tb >= max) continue;
                    if (InstAlive(so.Ins) && !_selHidden.Contains(so.Ins) && !_hiddenByFilter.Contains(so.Ins) && !IsTriggerVolume(InstPath(so.Ins)) && McpRayMesh(so.Ins, o, d, max, out _, out _, out _)) return true;
                }
            lx = cx; lz = cz;
            if (at >= max || hl < 1e-4f) return false;
            float nx = Mathf.Abs(d.X) < 1e-6f ? float.MaxValue : ((d.X > 0f ? cx + 1 : cx) * BpCell - o.X) / d.X, nz = Mathf.Abs(d.Z) < 1e-6f ? float.MaxValue : ((d.Z > 0f ? cz + 1 : cz) * BpCell - o.Z) / d.Z;
            at = Mathf.Min(Mathf.Max(Mathf.Min(nx, nz), at) + 0.001f, max);
        }
    }

    // In the open: the eye has a way out. Inside a closed shell, or between rocks, every ray is stopped by something.
    bool DcEyeOpen(Vector3 eye)
    {
        int free = 0;
        for (int k = 0; k < 24; k++)
        {
            float a = k * 5f * Mathf.Tau / 24f, el = Mathf.DegToRad(k % 3 == 0 ? 50f : k % 3 == 1 ? 25f : 8f), c = Mathf.Cos(el);
            if (!DcBlocked(eye, new Vector3(Mathf.Cos(a) * c, Mathf.Sin(el), Mathf.Sin(a) * c), 60f) && ++free >= 2) return true;
        }
        return false;
    }

    // Only real openings: many models also have pinholes and seams of a few points, somewhere up on the rock, that nobody sees.
    // Then one point per 0.3 m, that is enough here.
    static Vector3[] DcRimClean(Vector3[] all)
    {
        if (all == null) return null;
        const float cell = 0.45f;
        static Vector3I C(Vector3 v, float s) => new(Mathf.FloorToInt(v.X / s), Mathf.FloorToInt(v.Y / s), Mathf.FloorToInt(v.Z / s));
        var grid = new Dictionary<Vector3I, List<Vector3>>();
        foreach (var v in all) { var k = C(v, cell); if (!grid.TryGetValue(k, out var l)) grid[k] = l = new(); l.Add(v); }
        var done = new HashSet<Vector3I>(); var thin = new HashSet<Vector3I>(); var res = new List<Vector3>();
        foreach (var k0 in grid.Keys)
        {
            if (!done.Add(k0)) continue;
            var part = new List<Vector3>(); var todo = new Stack<Vector3I>(); todo.Push(k0);
            while (todo.Count > 0)
            {
                var k = todo.Pop(); part.AddRange(grid[k]);
                for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) for (int z = -1; z <= 1; z++)
                        { var n = k + new Vector3I(x, y, z); if (grid.ContainsKey(n) && done.Add(n)) todo.Push(n); }
            }
            if (part.Count >= 12) foreach (var v in part) if (thin.Add(C(v, 0.3f))) res.Add(v);
        }
        return res.Count == 0 ? null : res.ToArray();
    }

    readonly Dictionary<string, Vector3[]> _dcRim = new(StringComparer.OrdinalIgnoreCase);
    void DcHollowRock(Inst ins, GAABB box, Dictionary<Inst, (int seen, float up, Vector3 at)> open)
    {
        string path = InstPath(ins) ?? "";
        if (!_dcRim.TryGetValue(path, out var rim))
        {
            _dcRim[path] = rim = DcRimClean(PortalRocksOpenBottomRimNode(ins));
        }
        if (rim == null) return;
        BpGridEnsure();
        var xf = ins.Node.GlobalTransform; var c = box.GetCenter();
        // the highest rim point over the ground in each of 24 directions
        Span<float> gap = stackalloc float[24]; var at = new Vector3[24]; gap.Clear();
        foreach (var r in rim)
        {
            var p = xf * r; float g = p.Y - HeightAt(p.X, p.Z);
            if (g < 0.25f) continue;
            int k = Mathf.PosMod((int)Mathf.Floor((Mathf.Atan2(p.Z - c.Z, p.X - c.X) + Mathf.Pi) / Mathf.Tau * 24f), 24);
            if (g > gap[k]) { gap[k] = g; at[k] = p; }
        }
        // the edge must be in the ground or out of sight: an eye in the open that sees it looks into the shell from there
        var order = new List<int>(); for (int k = 0; k < 24; k++) if (gap[k] > 0f) order.Add(k);
        if (order.Count == 0) return;
        var gaps = gap.ToArray(); order.Sort((a, b) => gaps[b].CompareTo(gaps[a]));
        int seen = 0; float worst = 0f; Vector3 wat = default;
        foreach (int k in order)
        {
            var o = new Vector3(at[k].X - c.X, 0f, at[k].Z - c.Z); o = o.LengthSquared() < 0.01f ? Vector3.Right : o.Normalized();
            var p = at[k] + o * 0.04f; p.Y -= 0.04f; bool sees = false;
            for (int e = 0; e < 5 && !sees; e++)
            {
                float off = e == 0 ? 3f : e == 1 ? 1.2f : e == 2 ? 6f : e == 3 ? 10f : -1.2f, ex = p.X + o.X * off, ez = p.Z + o.Z * off, eg = HeightAt(ex, ez);
                if (eg < -1f) continue;   // from deep water nobody looks up
                var eye = new Vector3(ex, eg + 1.5f, ez); var d = p - eye; float len = d.Length(); if (len < 0.2f) continue;
                sees = !DcBlocked(eye, d / len, len - 0.1f) && DcEyeOpen(eye);
            }
            if (!sees) continue;
            if (seen++ == 0) { worst = gaps[k]; wat = at[k]; }
            if (seen >= 2) break;
        }
        if (seen < 2 && worst < 0.6f) return;
        var had = open.GetValueOrDefault(ins);
        open[ins] = (Math.Max(2, had.seen + seen), Mathf.Max(worst, had.up), worst > had.up ? wat : had.at);
    }

    sealed class DcBox { public Inst Ins; public Vector3 C, H; public Vector3[] A; public Vector3 E; public bool Glass; }

    void DcFlicker(List<DcIssue> rows)
    {
        const float cell = 6f, eps = 0.0095f; const int N = 7;
        float minArea = 0.04f;
        var L = new List<DcBox>(); var once = new Dictionary<(string, Vector3I, Vector3I, Vector3I), Inst>();
        foreach (var ins in instances)
        {
            string p = InstPath(ins) ?? "";
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || p.Contains("invisible", StringComparison.OrdinalIgnoreCase) || IsTriggerVolume(p)) continue;
            var xf = ins.Node.GlobalTransform; var b = xf.Basis;
            if (DcWorldAabb(ins, out _))
            {
                static Vector3I R(Vector3 v, float f) => new(Mathf.RoundToInt(v.X * f), Mathf.RoundToInt(v.Y * f), Mathf.RoundToInt(v.Z * f));
                var key = (p, R(xf.Origin, 100f), R(b.X, 50f), R(b.Y, 50f) * 1000 + R(b.Z, 50f));
                if (once.TryGetValue(key, out var twin)) { rows.Add(new DcIssue { Kind = "z-fighting", Ins = ins, Amount = 0.01f, At = xf.Origin, Name = $"{System.IO.Path.GetFileNameWithoutExtension(p)} is placed twice in this spot: delete one or move it 0.01 m" }); continue; }
                once[key] = ins;
            }
            if (!p.Contains("/modding/cubes/", StringComparison.OrdinalIgnoreCase) || !_dcLocalAabb.TryGetValue(p, out var loc) || loc.Size.LengthSquared() < 1e-6f) continue;
            var h = loc.Size * 0.5f; float sx = b.X.Length(), sy = b.Y.Length(), sz = b.Z.Length();
            if (sx < 1e-5f || sy < 1e-5f || sz < 1e-5f) continue;
            var o = new DcBox { Ins = ins, C = xf * loc.GetCenter(), H = new Vector3(h.X * sx, h.Y * sy, h.Z * sz), A = new[] { b.X / sx, b.Y / sy, b.Z / sz }, Glass = p.Contains("glass", StringComparison.OrdinalIgnoreCase) };
            o.E = o.A[0].Abs() * o.H.X + o.A[1].Abs() * o.H.Y + o.A[2].Abs() * o.H.Z;
            L.Add(o);
        }
        var grid = new Dictionary<(int, int, int), List<int>>(); var big = new List<int>();
        static int F(float v) => (int)Mathf.Floor(v / cell);
        for (int i = 0; i < L.Count; i++)
        {
            var o = L[i]; var lo = o.C - o.E; var hi = o.C + o.E;
            if (Mathf.Max(o.E.X, Mathf.Max(o.E.Y, o.E.Z)) > 30f) { big.Add(i); continue; }
            for (int x = F(lo.X - 0.05f); x <= F(hi.X + 0.05f); x++) for (int y = F(lo.Y - 0.05f); y <= F(hi.Y + 0.05f); y++) for (int z = F(lo.Z - 0.05f); z <= F(hi.Z + 0.05f); z++)
                    { if (!grid.TryGetValue((x, y, z), out var g)) grid[(x, y, z)] = g = new(); g.Add(i); }
        }
        var near = new HashSet<int>[L.Count];
        static bool Touch(DcBox a, DcBox b) { var d = (a.C - b.C).Abs(); var e = a.E + b.E; return d.X <= e.X + 0.04f && d.Y <= e.Y + 0.04f && d.Z <= e.Z + 0.04f; }
        void Pair(int a, int b) { if (a == b || !Touch(L[a], L[b])) return; (near[a] ??= new()).Add(b); (near[b] ??= new()).Add(a); }
        foreach (var g in grid.Values) for (int i = 0; i < g.Count; i++) for (int j = i + 1; j < g.Count; j++) Pair(g[i], g[j]);
        foreach (int i in big) for (int j = 0; j < L.Count; j++) Pair(i, j);
        static bool In(DcBox b, Vector3 p) { var d = p - b.C; return Mathf.Abs(d.Dot(b.A[0])) < b.H.X && Mathf.Abs(d.Dot(b.A[1])) < b.H.Y && Mathf.Abs(d.Dot(b.A[2])) < b.H.Z; }
        for (int ia = 0; ia < L.Count; ia++)
        {
            if (near[ia] == null) continue;
            foreach (int ib in near[ia])
            {
                if (ib <= ia) continue;
                for (int f = 0; f < 3; f++) for (int g = 0; g < 3; g++)
                    {
                        DcBox a = L[ia], b = L[ib]; float dot = a.A[f].Dot(b.A[g]);
                        if (Mathf.Abs(dot) < 0.99985f) continue;
                        for (int side = -1; side <= 1; side += 2)
                        {
                            var n = a.A[f] * side;
                            if (Mathf.Abs(n.Dot(b.C - a.C) + b.H[g] - a.H[f]) >= eps) continue;
                            // points on the smaller face, on the other one too, not under a third cube or the ground
                            int u = f == 0 ? 1 : 0, v = f == 2 ? 1 : 2, u2 = g == 0 ? 1 : 0, v2 = g == 2 ? 1 : 2, ff = f; var s = a; var t = b;
                            if (a.H[u] * a.H[v] > b.H[u2] * b.H[v2]) { s = b; t = a; (u, u2) = (u2, u); (v, v2) = (v2, v); ff = g; }
                            float one = 4f * s.H[u] * s.H[v] / (N * N); if (one * N * N < minArea) continue;
                            var mid = s.C + n * s.H[ff]; int vis = 0; Vector3 at = default;
                            for (int i = 0; i < N; i++) for (int j = 0; j < N; j++)
                                {
                                    var p = mid + s.A[u] * s.H[u] * ((i + 0.5f) / N * 2f - 1f) + s.A[v] * s.H[v] * ((j + 0.5f) / N * 2f - 1f); var d = p - t.C;
                                    if (Mathf.Abs(d.Dot(t.A[u2])) > t.H[u2] || Mathf.Abs(d.Dot(t.A[v2])) > t.H[v2]) continue;
                                    p += n * 0.03f; if (p.Y < HeightAt(p.X, p.Z)) continue;
                                    bool hid = false;
                                    foreach (int k in near[ia]) if (k != ib && !L[k].Glass && In(L[k], p)) { hid = true; break; }
                                    if (!hid) foreach (int k in near[ib]) if (k != ia && !L[k].Glass && In(L[k], p)) { hid = true; break; }
                                    if (hid) continue;
                                    if (vis++ == 0) at = p;
                                }
                            if (vis * one < minArea) continue;
                            rows.Add(new DcIssue { Kind = "z-fighting", Ins = s.Ins, Amount = Mathf.Sqrt(vis * one), At = at, Name = $"{System.IO.Path.GetFileNameWithoutExtension(InstPath(s.Ins))}: {vis * one:0.##} m² in the same plane as {System.IO.Path.GetFileNameWithoutExtension(InstPath(t.Ins))}, it flickers: move or resize one by 0.01 m" });
                        }
                    }
            }
        }
    }
}
