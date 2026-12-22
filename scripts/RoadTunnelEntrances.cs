using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GQuat = Godot.Quaternion;
using ASM = AssetStudio.Mesh;
using UTransform = AssetStudio.Transform;

namespace RustBuild;

// tunnel46: road tunnel entrances after the user's bug pictures.
//   • Side cubes: next to a cliff / steep slope the ground in front of and beside the wing walls drops below the wall
//     foot and the mouth's terrain hole shows under the concrete. Each portal gets two concrete_d_cube (10 m, as in the
//     user's fix) at the outer edges of the mouth: from just outside the ramp (|x| 10.05) to past the wing-wall end,
//     z −4…+2 (into the slab end block behind, 2 m in front of the headwall), top 5 cm under the floor, as deep as the ground needs (10–30 m).
//     Never over the ramp / road or in the opening; rocks may rest on them.
//   • Dressing rocks measured by their mesh after everything that changes the ground (roads included): a rock whose
//     lowest vertex is above the support (terrain, cube tops, the piece's roof) is lowered onto it; one that would end
//     up buried or on a road is removed.
//   • Old prefabs: the heights before the build (portal area + every road built with it) are kept and TerrainSettle41
//     settles what the cut / fill / roads left floating, hanging or buried (one undo step with the tunnel).
//   • New Procedural Map / Rerun build the tunnels' roads later (after the other steps): the same rock pass and settle
//     run after those roads.
public partial class Main
{
    const float RoadTunnelEntrancesIn = 10.05f, RoadTunnelEntrancesW = 10f, RoadTunnelEntrancesZ0 = -4f, RoadTunnelEntrancesZ1 = 2f, RoadTunnelEntrancesTop = -0.05f;
    List<RtlCover> _rtlLastSide = new();
    TsSnap _roadTunnelEntrancesSnap;
    List<(string path, Vector3 pos, Vector3 scale)> _roadTunnelEntrancesPlanned;   // the portal rocks as planned (before the ground pass), for DebugRoadTunnelRocks's determinism check
    public string RoadTunnelEntrancesLast = "", RoadTunnelEntrancesRoles = "";
    public bool RoadTunnelEntrancesOff;   // verifier: the build as before tunnel46 (no side cubes, no rock pass, no settle)

    List<RtlCover> RtlSideCubes(List<RtlPlan> plans)
    {
        var res = new List<RtlCover>();
        if (pool.TryGetId(RtlRampCube) == null || RtlUnitBox(RtlRampCube) is not { } ub) return res;
        foreach (var it in plans.SelectMany(p => p.Items.Where(t => t.Kind == "exit")))
        {
            float F = it.Pos.Y;
            foreach (int sd in new[] { -1, 1 })
            {
                float gmin = F;
                for (float x = RoadTunnelEntrancesIn; x <= RoadTunnelEntrancesIn + RoadTunnelEntrancesW + 0.01f; x += 1f)
                    for (float z = RoadTunnelEntrancesZ0; z <= RoadTunnelEntrancesZ1 + 1.01f; z += 1f) { var w = RtlWorld(it, new Vector3(sd * x, 0, z)); gmin = Mathf.Min(gmin, RtlGround(w.X, w.Z)); }
                float top = F + RoadTunnelEntrancesTop, h = Mathf.Clamp(top - gmin + 1.5f, 10f, 30f);
                var size = new Vector3(RoadTunnelEntrancesW, h, RoadTunnelEntrancesZ1 - RoadTunnelEntrancesZ0);
                var lc = new Vector3(sd * (RoadTunnelEntrancesIn + RoadTunnelEntrancesW * 0.5f), RoadTunnelEntrancesTop - h * 0.5f, (RoadTunnelEntrancesZ0 + RoadTunnelEntrancesZ1) * 0.5f);
                var sc = new Vector3(size.X / ub.Size.X, size.Y / ub.Size.Y, size.Z / ub.Size.Z);
                var q = RtlYawRoll(it.Yaw, 0);
                var pos = RtlWorld(it, lc) - q * (ub.GetCenter() * sc);
                res.Add(new RtlCover { Path = RtlRampCube, Pos = pos, Rot = q, Scale = sc, Box = new Aabb(lc - size * 0.5f, size), Portal = it });
            }
        }
        return res;
    }

    // Hook (RtlBuild, after the ramp)
    async System.Threading.Tasks.Task RoadTunnelEntrancesPlaceSideCubes(List<RtlPlan> plans, int gid, List<IUndoable> ops, List<Inst> made)
    {
        _rtlLastSide = new();
        if (RoadTunnelEntrancesOff) return;
        var sc = RtlSideCubes(plans); var sops = new List<IUndoable>(); var smade = new List<Inst>();
        if (sc.Count > 0 && await RtlPlaceItemsQ(sc.Select(c => (c.Path, c.Pos, c.Rot, c.Scale)).ToList(), gid, null, false, sops, smade)) { made.AddRange(smade); ops.AddRange(sops); _rtlLastSide = sc; }
    }

    // heights before a change: the portal areas (the cut / fill reaches ~zEnd + 45 m in front, 25 m around the pieces)
    void RoadTunnelEntrancesSnapBegin(List<RtlPlan> plans) => _roadTunnelEntrancesSnap = TsBeginAround(plans.SelectMany(p => p.Items).Select(it => it.Pos), 140f);
    // Hook (before a tunnel road changes the terrain): its strip joins the snapshot
    void RoadTunnelEntrancesSnapRoad(RtlRoad rd) { if (rd?.Pts != null && rd.Pts.Count > 0) _roadTunnelEntrancesSnap = TsExtend(_roadTunnelEntrancesSnap, rd.Pts, 30f); }

    // snapshot s grown to cover the points (Unity) + pad; cells s already had keep their older heights
    TsSnap TsExtend(TsSnap s, IEnumerable<Vector3> unityPts, float pad)
    {
        var n = TsBeginAround(unityPts, pad);
        if (n == null) return s;
        if (s == null) return n;
        int res = _heightRes;
        var u = new TsSnap { R0 = System.Math.Min(s.R0, n.R0), R1 = System.Math.Max(s.R1, n.R1), C0 = System.Math.Min(s.C0, n.C0), C1 = System.Math.Max(s.C1, n.C1) };
        int w = u.C1 - u.C0 + 1, h = u.R1 - u.R0 + 1, sw = s.C1 - s.C0 + 1;
        u.H = new short[w * h];
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
            {
                int gr = u.R0 + r, gc = u.C0 + c;
                u.H[r * w + c] = gr >= s.R0 && gr <= s.R1 && gc >= s.C0 && gc <= s.C1 ? s.H[(gr - s.R0) * sw + gc - s.C0] : _heightRaw[gr * res + gc];
            }
        return u;
    }

    // Hook (end of RtlBuild / the late tunnel roads, before the undo step is pushed): dressing rocks on the final ground,
    // then the old prefabs settled. keep = the tunnels' own prefabs.
    void RoadTunnelEntrancesFinish(ICollection<Inst> keep, List<IUndoable> ops)
    {
        if (RoadTunnelEntrancesOff) { _roadTunnelEntrancesSnap = null; _roadTunnelEntrancesPlanned = null; RoadTunnelEntrancesLast = "off"; return; }
        var (lowered, removed) = RoadTunnelEntrancesFixRocks(keep, ops);
        var (del, mov) = _roadTunnelEntrancesSnap != null ? TsSettle(_roadTunnelEntrancesSnap, keep as HashSet<Inst> ?? keep.ToHashSet(), ops) : (0, 0);
        del += RoadTunnelEntrancesHangingOld(_roadTunnelEntrancesSnap, keep, ops);
        _roadTunnelEntrancesSnap = null;
        RoadTunnelEntrancesLast = $"portal rocks: {lowered} lowered onto the ground, {removed} removed ({RoadTunnelEntrancesRoles}); old prefabs: {del} removed (floating / buried), {mov} moved with the ground";
        if (lowered + removed + del + mov > 0) GD.Print("[tunnelentrance] " + RoadTunnelEntrancesLast + (TsLast.Length > 0 ? " | " + TsLast : ""));
    }

    // ground of a snapshot (before the change; Godot x / z), current heights outside it
    float RoadTunnelEntrancesOld(TsSnap snap, float x, float z)
    {
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        int w = snap.C1 - snap.C0 + 1, h = snap.R1 - snap.R0 + 1;
        float fj = Mathf.Clamp((x + half) / mps, 0f, res - 1.001f), fi = Mathf.Clamp((z + half) / mps, 0f, res - 1.001f);
        int j = (int)fj, i = (int)fi; float u = fj - j, v = fi - i;
        float H(int ii, int jj)
        {
            int rr = ii - snap.R0, cc = jj - snap.C0;
            short raw = rr >= 0 && rr < h && cc >= 0 && cc < w ? snap.H[rr * w + cc] : _heightRaw[ii * res + jj];
            return YOff + raw / 32766f * MaxH;
        }
        return Mathf.Lerp(Mathf.Lerp(H(i, j), H(i, j + 1), u), Mathf.Lerp(H(i + 1, j), H(i + 1, j + 1), u), v);
    }

    // old rocks TerrainSettle41 left: measured by their mesh, the underside now hanging (> 35 % of it 0.4 m over the
    // ground, 15 % more than before) or the whole rock off the ground → removed (TsSettle's own rule for rocks)
    int RoadTunnelEntrancesHangingOld(TsSnap snap, ICollection<Inst> keep, List<IUndoable> ops)
    {
        if (snap == null) return 0;
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        float ax0 = -half + snap.C0 * mps, ax1 = -half + snap.C1 * mps, az0 = -half + snap.R0 * mps, az1 = -half + snap.R1 * mps;
        var ks = keep as HashSet<Inst> ?? keep.ToHashSet(); int n = 0; var notes = new List<string>();
        foreach (var ins in instances.ToList())
        {
            if (!InstAlive(ins) || ks.Contains(ins) || ins.GroupId != 0 || !ins.Node.IsInsideTree()) continue;
            var o = ins.Node.GlobalPosition;
            if (o.X < ax0 - 20 || o.X > ax1 + 20 || o.Z < az0 - 20 || o.Z > az1 + 20) continue;
            string p = InstPath(ins);
            if (!TsTouchable(p) || !DcIsRock(p.ToLowerInvariant()) || !DcWorldAabb(ins, out var box)) continue;
            bool changed = false;
            for (int a = 0; a <= 2 && !changed; a++)
                for (int b = 0; b <= 2 && !changed; b++)
                {
                    float x = box.Position.X + box.Size.X * a * 0.5f, z = box.Position.Z + box.Size.Z * b * 0.5f;
                    changed = Mathf.Abs(RoadTunnelEntrancesOld(snap, x, z) - HeightAt(x, z)) > 0.1f;
                }
            if (!changed) continue;
            var xf = ins.Node.GlobalTransform;
            var d1 = RoadTunnelEntrancesTUnderside(ins, xf, (x, z) => RtlGround(x, z), null, false, out _, out _);
            var d0 = RoadTunnelEntrancesTUnderside(ins, xf, (x, z) => RoadTunnelEntrancesOld(snap, x, -z), null, false, out _, out _);
            if (d1.Count < 4) continue;
            float a1 = d1.Count(v => v > 0.4f) / (float)d1.Count, a0 = d0.Count(v => v > 0.4f) / (float)System.Math.Max(1, d0.Count);
            bool floats = d1[0] > 0.3f && d1[0] > d0[0] + 0.2f, hangs = a1 > 0.3f && a1 > a0 + 0.12f;
            if (!floats && !hangs) continue;
            var dop = new DeleteOp(this, ins, ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop); n++;
            if (notes.Count < 6) notes.Add($"{System.IO.Path.GetFileNameWithoutExtension(p)} ({(floats ? $"floating {d1[0]:0.0} m" : $"hanging {a1 * 100:0} %")})");
        }
        if (n > 0) GD.Print($"[tunnelentrance] {n} old rocks hanging after the change removed: " + string.Join(", ", notes));
        return n;
    }

    // support under a world point (Unity) at a portal: terrain, cube tops, the exit piece's roof
    float RoadTunnelEntrancesSup(RtlPlaced it, List<RtlCover> cubes, float wx, float wz)
    {
        float s = Mathf.Max(RtlGround(wx, wz), RtlCubeTop(cubes, wx, wz));
        var l = RtlLocal(it, wx, wz); float rf = RtlRoofAt(it.P, l.X, l.Z);
        if (rf >= 0) s = Mathf.Max(s, it.Pos.Y + rf);
        return s;
    }

    (int lowered, int removed) RoadTunnelEntrancesFixRocks(ICollection<Inst> keep, List<IUndoable> ops)
    {
        var list = (_rtlLastRocks ?? new()).Select(c => (c, own: true)).Concat(_rtlLastCovers.Where(c => !c.Path.Contains("/cubes/")).Select(c => (c, own: false))).ToList();   // own: tunnel36 rocks; the others: tunnel25's shoulder cliffs (lowered only)
        if (list.Count == 0) return (0, 0);
        var roleN = new Dictionary<string, int>();
        _roadTunnelEntrancesPlanned = (_rtlLastRocks ?? new()).Select(c => (c.Path, c.Pos, c.Scale)).ToList();
        var cubesAll = _rtlLastCovers.Where(c => c.Path.Contains("/cubes/")).Concat(_rtlLastRamps).Concat(_rtlLastSide).ToList();
        var cubesAt = new Dictionary<RtlPlaced, List<RtlCover>>();
        var cand = keep.Where(i => InstAlive(i) && i.Node.IsInsideTree() && (InstPath(i) ?? "").Contains("/nature/")).ToList();   // by path: a Fast run reopens the map (Proc43Fast)
        int low = 0, rem = 0; var gone = new List<RtlCover>();
        var roadsAt = new Dictionary<RtlPlaced, List<(Vector2 a, Vector2 b, float hw)>>();
        foreach (var (c, own) in list)
        {
            var ins = cand.FirstOrDefault(i => InstPath(i) == c.Path && i.Node.IsInsideTree() && new Vector3(i.Node.GlobalPosition.X, i.Node.GlobalPosition.Y, -i.Node.GlobalPosition.Z).DistanceTo(c.Pos) < 0.05f);
            if (ins == null) continue;
            var it = c.Portal;
            if (!roadsAt.TryGetValue(it, out var roads)) roadsAt[it] = roads = RoadTunnelRocksRoads(it);
            if (!cubesAt.TryGetValue(it, out var cubes)) cubesAt[it] = cubes = cubesAll.Where(q => q.Portal == it).ToList();
            var xf = ins.Node.GlobalTransform;
            bool crest = _rtlRockRole.GetValueOrDefault(c) == "crest";
            var d = RoadTunnelEntrancesTUnderside(ins, xf, (x, z) => RoadTunnelEntrancesSup(it, cubes, x, z), it, crest, out float ymin, out float ymax);
            if (d.Count < 3) continue;
            // the planner sat the mesh BOX on the ground; the mesh underside often stands well above the box bottom: lower
            // until three quarters of the underside is at / under the support (at most 4 m, never into the opening / road)
            // (a crest hangs over the headwall by design: only lowered when the whole rock is off the slab)
            bool openBottom = !PortalRocksOpenBottomOff && PortalRocksOpenBottomRimNode(ins) != null;   // tunnel50: an open rock's "underside" is the inside of its top: its rim decides (PortalRocksOpenBottomRimFix)
            float q75 = openBottom ? 0f : crest ? d[0] : d[(int)(0.75f * (d.Count - 1))];
            float dy = q75 > 0.3f ? -Mathf.Min(q75 + 0.1f, 4f) : 0f;
            if (dy != 0f) { float want = dy; dy = 0f; foreach (float f in new[] { 1f, 0.75f, 0.5f, 0.25f }) if (RoadTunnelEntrancesRockClear(c, it, roads, want * f, own)) { dy = want * f; break; } }
            float rim = !PortalRocksOpenBottomOff ? PortalRocksOpenBottomRimFix(ins, xf, c, it, cubes, roads, own, ref dy) : float.MinValue;   // tunnel50: open underside's rim over the support (tunnel25's cliffs too)
            // after the move: still showing (30 % of its height over the support somewhere), off the roads, not hanging
            float vis = float.MinValue; bool onRoad = false;
            foreach (var q in RoadTunnelEntrancesTVerts(ins))
            {
                var w = xf * q; float y = w.Y + dy, g = RoadTunnelEntrancesSup(it, cubes, w.X, -w.Z);
                vis = Mathf.Max(vis, y - g);
                if (!onRoad && y < RtlGround(w.X, -w.Z) + 5f) foreach (var (a, b, hw) in roads) if (RoadTunnelRocksSegDist(new Vector2(w.X, -w.Z), a, b) < hw) { onRoad = true; break; }
            }
            string role = own ? _rtlRockRole.GetValueOrDefault(c, "?") : "shoulder cliff";
            if (rim > PortalRocksOpenBottomTol || own && (onRoad || vis < 0.3f * (ymax - ymin) || (!crest && q75 + dy > 0.6f)))
            {
                string rk = "-" + role + (rim > PortalRocksOpenBottomTol ? " (open underside)" : onRoad ? " (road)" : vis < 0.3f * (ymax - ymin) ? " (buried)" : " (hanging)");
                roleN[rk] = roleN.GetValueOrDefault(rk) + 1;
                var dop = new DeleteOp(this, ins, ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop); rem++; gone.Add(c);
                continue;
            }
            if (dy == 0f) continue;
            var after = xf; after.Origin += new Vector3(0, dy, 0);
            var top = new TransformOp(this, ins, xf, after); top.DoRedo(); ops.Add(top); low++; roleN[role] = roleN.GetValueOrDefault(role) + 1;
            c.Pos = new Vector3(after.Origin.X, after.Origin.Y, -after.Origin.Z);
        }
        foreach (var c in gone) _rtlLastRocks.Remove(c);
        RoadTunnelEntrancesRoles = string.Join(" ", roleN.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}"));
        return (low, rem);
    }

    // a prefab's mesh vertices in its Unity frame (active, enabled renderers; thinned to ~3000), as CvPrefabBox reads them
    readonly Dictionary<string, Vector3[]> _roadTunnelEntrancesRkVerts = new();
    Vector3[] RoadTunnelEntrancesRkVerts(string path)
    {
        if (_roadTunnelEntrancesRkVerts.TryGetValue(path, out var have)) return have;
        var go = ResolveDataGo(path); var all = new List<Vector3>();
        void Walk(GameObject g, Transform3D parent, int d)
        {
            if (g == null || d > 6) return;
            g.EnsureLinks();
            if (!g.m_IsActive && d > 0) return;
            var t = g.m_Transform; var xf = d > 0 && t != null ? parent * CvUnityXf(t) : parent;
            var mr = g.m_MeshRenderer;
            if (mr != null && mr.m_Enabled && g.m_MeshFilter?.m_Mesh != null && g.m_MeshFilter.m_Mesh.TryGet(out ASM m) && m.m_Vertices != null && !g.m_Name.Contains("shadow") && !m.m_Name.Contains("LOD1") && !m.m_Name.Contains("LOD2"))
            {
                var v = m.m_Vertices; int n = System.Math.Min(m.m_VertexCount, v.Length / 3);
                for (int i = 0; i < n; i++) all.Add(xf * new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]));
            }
            if (t != null) foreach (var cr in t.m_Children) if (cr.TryGet(out UTransform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, xf, d + 1);
        }
        if (go != null) Walk(go, Transform3D.Identity, 0);
        int st = System.Math.Max(1, all.Count / 3000);
        have = all.Count == 0 ? null : all.Where((_, i) => i % st == 0).ToArray();
        _roadTunnelEntrancesRkVerts[path] = have;
        return have;
    }

    // underside of a scaled / turned prefab: the lowest vertex of each column (about 16 across its footprint, ≥ 0.6 m),
    // relative to the pivot (null when the mesh is unknown)
    List<Vector3> RoadTunnelEntrancesRkUnderside(string path, Vector3 sc, GQuat q)
    {
        var vs = RoadTunnelEntrancesRkVerts(path);
        if (vs == null) return null;
        var pts = new Vector3[vs.Length]; float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
        for (int i = 0; i < vs.Length; i++) { var p = q * (vs[i] * sc); pts[i] = p; x0 = Mathf.Min(x0, p.X); x1 = Mathf.Max(x1, p.X); z0 = Mathf.Min(z0, p.Z); z1 = Mathf.Max(z1, p.Z); }
        float cs = Mathf.Max(0.6f, Mathf.Max(x1 - x0, z1 - z0) / 16f);
        var col = new Dictionary<(int, int), Vector3>();
        foreach (var p in pts) { var k = ((int)Mathf.Floor((p.X - x0) / cs), (int)Mathf.Floor((p.Z - z0) / cs)); if (!col.TryGetValue(k, out var hv) || p.Y < hv.Y) col[k] = p; }
        return col.Count >= 4 ? col.Values.ToList() : null;
    }

    // underside of a prefab per 0.75 m column (lowest vertex) over the support, sorted; a crest rock's columns in front of
    // the headwall over the headwall / wing walls are left out (they overhang it by design)
    List<float> RoadTunnelEntrancesTUnderside(Inst r, Transform3D xf, System.Func<float, float, float> sup, RtlPlaced it, bool crest, out float ymin, out float ymax)
    {
        var col = new Dictionary<(int, int), (float y, float x, float z)>(); ymin = float.MaxValue; ymax = float.MinValue;
        foreach (var q in RoadTunnelEntrancesTVerts(r))
        {
            var w = xf * q; ymin = Mathf.Min(ymin, w.Y); ymax = Mathf.Max(ymax, w.Y);
            var key = ((int)Mathf.Floor(w.X / 0.75f), (int)Mathf.Floor(w.Z / 0.75f));
            if (!col.TryGetValue(key, out var have) || w.Y < have.y) col[key] = (w.Y, w.X, -w.Z);
        }
        var res = new List<float>();
        foreach (var v in col.Values)
        {
            if (crest && it != null && RtlLocal(it, v.x, v.z) is var lv && lv.Z > -1f && Mathf.Abs(lv.X) < 19.3f) continue;   // over the headwall / wing walls
            res.Add(v.y - sup(v.x, v.z));
        }
        res.Sort();
        return res;
    }

    // the rock moved down by dy still clear of the opening, the road clearance, the headwall face and map roads
    bool RoadTunnelEntrancesRockClear(RtlCover c, RtlPlaced it, List<(Vector2 a, Vector2 b, float hw)> roads, float dy, bool own)
    {
        if (CvPrefabBox(c.Path) is not { } ub) return false;
        if (!own)
        {   // tunnel25's shoulder cliffs keep their own rule (base out of the opening, off the apron)
            var p0 = c.Pos; c.Pos += new Vector3(0, dy, 0);
            string why = RtlCoverClip(c); c.Pos = p0;
            return why == null;
        }
        var sc = c.Scale;   // the planner's grid (RoadTunnelRocksPlace)
        int nx = System.Math.Clamp((int)Mathf.Ceil(ub.Size.X * sc.X / 1.2f), 2, 16), ny = System.Math.Clamp((int)Mathf.Ceil(ub.Size.Y * sc.Y / 1.2f), 2, 10), nz = System.Math.Clamp((int)Mathf.Ceil(ub.Size.Z * sc.Z / 1.2f), 2, 16);
        for (int i = 0; i <= nx; i++)
            for (int k = 0; k <= ny; k++)
                for (int j = 0; j <= nz; j++)
                {
                    var w = c.Pos + new Vector3(0, dy, 0) + c.Rot * (new Vector3(ub.Position.X + ub.Size.X * i / nx, ub.Position.Y + ub.Size.Y * k / ny, ub.Position.Z + ub.Size.Z * j / nz) * sc);
                    if (RoadTunnelRocksWhy(it, RtlRot(w - it.Pos, -it.Yaw), roads) != null) return false;
                }
        return true;
    }

    // Hook (GeneratorStepsTunnelRoadsAsync): before the late roads / after them
    void RoadTunnelEntrancesLateRoadsBegin() => _roadTunnelEntrancesSnap = null;
    void RoadTunnelEntrancesLateRoadsEnd(List<IUndoable> ops)
    {
        if (_generatorStepsTunnelInsts == null) return;
        var keep = new HashSet<Inst>(_generatorStepsTunnelInsts.Where(InstAlive));
        if (_rtlLastRocks.Count > 0 && _generatorStepsPlans != null && !_rtlLastRocks.Any(c => _generatorStepsPlans.Any(p => p.Items.Contains(c.Portal)))) return;   // another build since
        RoadTunnelEntrancesFinish(keep, ops);
    }

    // a placed cube node as an RtlCover (Unity space) for RtlCubeTop
    RtlCover RoadTunnelEntrancesCover(Inst ins)
    {
        var g = ins.Node.GlobalTransform; var gq = g.Basis.Orthonormalized().GetRotationQuaternion();
        return new RtlCover { Path = InstPath(ins), Pos = new Vector3(g.Origin.X, g.Origin.Y, -g.Origin.Z), Rot = new GQuat(-gq.X, -gq.Y, gq.Z, gq.W), Scale = g.Basis.Scale };
    }

    // mesh vertices of a prefab in its node frame (visible meshes, thinned to ~4000)
    Vector3[] RoadTunnelEntrancesTVerts(Inst ins)
    {
        string p = InstPath(ins) ?? "";
        if (_roadTunnelEntrancesTVerts.TryGetValue(p, out var v)) return v;
        var inv = ins.Node.GlobalTransform.AffineInverse(); var all = new List<Vector3>();
        void Walk(Godot.Node n)
        {
            if (n is MeshInstance3D mi && mi.Mesh != null && mi.Visible && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly && !IsOverlayMesh(mi))
            {
                var xf = inv * mi.GlobalTransform;
                for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
                {
                    var arr = MeshArrays(mi.Mesh, s);   // Vram.cs: none after the GPU refused buffers
                    if (arr == null || arr.Count <= (int)Godot.Mesh.ArrayType.Vertex) continue;
                    foreach (var q in arr[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array()) all.Add(xf * q);
                }
            }
            foreach (var ch in n.GetChildren()) Walk(ch);
        }
        Walk(ins.Node);
        int step = System.Math.Max(1, all.Count / 4000);
        v = all.Where((_, i) => i % step == 0).ToArray();
        _roadTunnelEntrancesTVerts[p] = v;
        return v;
    }

    readonly Dictionary<string, Vector3[]> _roadTunnelEntrancesTVerts = new();
}
