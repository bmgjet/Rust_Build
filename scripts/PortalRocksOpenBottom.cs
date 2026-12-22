using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GQuat = Godot.Quaternion;
using ASM = AssetStudio.Mesh;
using GMesh = Godot.Mesh;
using GNode = Godot.Node;
using UTransform = AssetStudio.Transform;

namespace RustBuild;

// tunnel50: portal rocks with an open underside. Many rock meshes have no bottom: the edge of that opening (the mesh's
// boundary edges, used by one triangle only) is the "rim". Wherever the rim stands over the support (terrain, cube tops,
// the exit piece's roof) a player sees into the hollow rock / the gap under it. The rim is read from the mesh and every
// portal rock is placed (and re-checked after the ground pass) with its whole rim at / under the support.
public partial class Main
{
    const float PortalRocksOpenBottomTol = 0.15f;   // rim may stand this much over the support (texel / slope rounding)
    public bool PortalRocksOpenBottomOff;   // verifier: the portal rocks as before tunnel50 (large_b allowed, no rim rule)

    // RoadTunnelRocksPlace: lowers ly (pivot height, portal frame) until the whole rim of an open rock is at / under the support;
    // false when that would sink it by more than half its height (tried smaller / moved, then left out)
    bool PortalRocksOpenBottomRimFits(RtlPlaced it, List<RtlCover> cubes, string path, Vector3 sc, GQuat q, float lx, float lz, ref float ly, float h, out string why)
    {
        why = null;
        var rim = PortalRocksOpenBottomOff ? null : PortalRocksOpenBottomRim(path);
        if (rim == null) return true;
        float lim = float.MaxValue; int st = System.Math.Max(1, rim.Length / 600);
        for (int i = 0; i < rim.Length; i += st) { var p = q * (rim[i] * sc); lim = Mathf.Min(lim, RoadTunnelRocksSup(it, cubes, lx + p.X, lz + p.Z) - p.Y); }
        lim -= 0.05f;
        if (lim >= ly) return true;
        if (ly - lim > 0.5f * h) { why = "open underside"; return false; }
        // sunk this deep the mesh itself (not its box) must still show 30 % of its height (else the ground pass removes it)
        var vs = RoadTunnelEntrancesRkVerts(path);
        if (vs != null)
        {
            float y0 = float.MaxValue, y1 = float.MinValue, vis = float.MinValue; int vst = System.Math.Max(1, vs.Length / 300);
            for (int i = 0; i < vs.Length; i += vst) { var p = q * (vs[i] * sc); y0 = Mathf.Min(y0, p.Y); y1 = Mathf.Max(y1, p.Y); vis = Mathf.Max(vis, lim + p.Y - RoadTunnelRocksSup(it, cubes, lx + p.X, lz + p.Z)); }
            if (vis < 0.35f * (y1 - y0)) { why = "buried"; return false; }
        }
        ly = lim;
        return true;
    }

    // an open rock turned (yaw) and leaned to the plane fitted to the support under its rim (≤ 20°, half the planner's
    // random lean kept); a crest's front stays behind the headwall afterwards
    GQuat PortalRocksOpenBottomTilt(RtlPlaced it, List<RtlCover> cubes, string path, Vector3 sc, GQuat q, float yaw, float pitch, float roll, float lx, ref float lz, bool crest)
    {
        var rim = PortalRocksOpenBottomOff ? null : PortalRocksOpenBottomRim(path);
        if (rim == null) return q;
        var qy = RoadTunnelRocksQ3(Vector3.Up, yaw); int st = System.Math.Max(1, rim.Length / 150);
        double n = 0, sx = 0, sz = 0, ss = 0, sxx = 0, szz = 0, sxz = 0, sxs = 0, szs = 0;
        for (int i = 0; i < rim.Length; i += st)
        {
            var p = qy * (rim[i] * sc); float s = RoadTunnelRocksSup(it, cubes, lx + p.X, lz + p.Z);
            if (s < -1000f) continue;
            n++; sx += p.X; sz += p.Z; ss += s; sxx += p.X * p.X; szz += p.Z * p.Z; sxz += p.X * p.Z; sxs += p.X * s; szs += p.Z * s;
        }
        if (n < 6) return q;
        // least squares s = a + gx x + gz z (centred)
        double mx = sx / n, mz = sz / n, ms = ss / n;
        double cxx = sxx / n - mx * mx, czz = szz / n - mz * mz, cxz = sxz / n - mx * mz, cxs = sxs / n - mx * ms, czs = szs / n - mz * ms, det = cxx * czz - cxz * cxz;
        if (System.Math.Abs(det) < 1e-6) return q;
        float gx = (float)((cxs * czz - czs * cxz) / det), gz = (float)((czs * cxx - cxs * cxz) / det);
        var nq = RoadTunnelRocksRot(yaw, Mathf.Clamp(-Mathf.RadToDeg(Mathf.Atan(gz)), -20f, 20f) + pitch * 0.5f, Mathf.Clamp(Mathf.RadToDeg(Mathf.Atan(gx)), -20f, 20f) + roll * 0.5f);
        if (crest) lz = PortalRocksOpenBottomCrestZ(path, sc, nq, lz);
        return nq;
    }

    bool PortalRocksOpenBottomOpen(string path) => !PortalRocksOpenBottomOff && PortalRocksOpenBottomRim(path) != null;

    // a crest's front overhangs the headwall; an open rock's rim must stay on the slab / headwall top behind it
    float PortalRocksOpenBottomCrestZ(string path, Vector3 sc, GQuat q, float lz)
    {
        var rim = PortalRocksOpenBottomOff ? null : PortalRocksOpenBottomRim(path);
        if (rim == null) return lz;
        float zr = float.MinValue;
        foreach (var r in rim) zr = Mathf.Max(zr, (q * (r * sc)).Z);
        return Mathf.Min(lz, -0.4f - zr);
    }

    // RoadTunnelEntrancesFixRocks: the rim's worst height over the support after dy; lowered further (≤ 4 m in all, clear of the opening /
    // roads) when it stands over it; returns what is left
    float PortalRocksOpenBottomRimFix(Inst ins, Transform3D xf, RtlCover c, RtlPlaced it, List<RtlCover> cubes, List<(Vector2 a, Vector2 b, float hw)> roads, bool own, ref float dy)
    {
        var rim = PortalRocksOpenBottomRimNode(ins);
        if (rim == null) return float.MinValue;
        float w1 = float.MinValue, w2 = w1, worst = w1;   // the third highest rim point (one or two stray seam points don't count)
        foreach (var q in rim)
        {
            var w = xf * q; float d = w.Y + dy - RoadTunnelEntrancesSup(it, cubes, w.X, -w.Z);
            if (d > w1) { worst = w2; w2 = w1; w1 = d; } else if (d > w2) { worst = w2; w2 = d; } else if (d > worst) worst = d;
        }
        if (worst <= PortalRocksOpenBottomTol) return worst;
        float want = dy - worst - 0.05f;
        if (want >= -4f && RoadTunnelEntrancesRockClear(c, it, roads, want, own)) { worst -= dy - want; dy = want; }
        return worst;
    }

    // the boundary edges of a prefab's visible meshes in its Unity frame, sampled about every 0.4 m (null = closed mesh)
    readonly Dictionary<string, Vector3[]> _portalRocksOpenBottomRim = new();
    Vector3[] PortalRocksOpenBottomRim(string path)
    {
        if (_portalRocksOpenBottomRim.TryGetValue(path, out var have)) return have;
        var pts = new List<Vector3>();
        var go = ResolveDataGo(path);
        void Walk(GameObject g, Transform3D parent, int d)
        {
            if (g == null || d > 6) return;
            g.EnsureLinks();
            if (!g.m_IsActive && d > 0) return;
            var t = g.m_Transform; var xf = d > 0 && t != null ? parent * CvUnityXf(t) : parent;
            var mr = g.m_MeshRenderer;
            if (mr != null && mr.m_Enabled && g.m_MeshFilter?.m_Mesh != null && g.m_MeshFilter.m_Mesh.TryGet(out ASM m) && m.m_Vertices != null && m.m_Indices != null
                && !g.m_Name.Contains("shadow") && !m.m_Name.Contains("LOD1") && !m.m_Name.Contains("LOD2"))
                PortalRocksOpenBottomMeshRim(m, xf, pts);
            if (t != null) foreach (var cr in t.m_Children) if (cr.TryGet(out UTransform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, xf, d + 1);
        }
        if (go != null) Walk(go, Transform3D.Identity, 0);
        have = pts.Count < 12 ? null : pts.ToArray();   // a few stray seam edges are no opening
        _portalRocksOpenBottomRim[path] = have;
        return have;
    }

    static void PortalRocksOpenBottomMeshRim(ASM m, Transform3D xf, List<Vector3> outPts)
    {
        int n = System.Math.Min(m.m_VertexCount, m.m_Vertices.Length / 3); var v = m.m_Vertices;
        var key = new Dictionary<(int, int, int), int>(); var wid = new int[n]; var wpos = new List<Vector3>();
        for (int i = 0; i < n; i++)
        {
            var p = xf * new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]);
            var k = ((int)Mathf.Round(p.X * 200), (int)Mathf.Round(p.Y * 200), (int)Mathf.Round(p.Z * 200));
            if (!key.TryGetValue(k, out int w)) { w = wpos.Count; key[k] = w; wpos.Add(p); }
            wid[i] = w;
        }
        var edges = new Dictionary<long, int>(); int cursor = 0;
        foreach (var sm in m.m_SubMeshes)
        {
            int count = (int)sm.indexCount, bv = (int)sm.baseVertex;
            if (sm.topology != GfxPrimitiveType.Triangles || cursor + count > m.m_Indices.Count) { cursor += count; continue; }
            for (int i = 0; i + 2 < count; i += 3)
                for (int e = 0; e < 3; e++)
                {
                    int a = (int)m.m_Indices[cursor + i + e] + bv, b = (int)m.m_Indices[cursor + i + (e + 1) % 3] + bv;
                    if ((uint)a >= (uint)n || (uint)b >= (uint)n) continue;
                    int wa = wid[a], wb = wid[b]; if (wa == wb) continue;
                    long ek = wa < wb ? ((long)wa << 32) | (uint)wb : ((long)wb << 32) | (uint)wa;
                    edges[ek] = edges.TryGetValue(ek, out int c) ? c + 1 : 1;
                }
            cursor += count;
        }
        foreach (var (ek, c) in edges)
        {
            if (c != 1) continue;
            var a = wpos[(int)(ek >> 32)]; var b = wpos[(int)(ek & 0xffffffff)];
            int steps = System.Math.Clamp((int)Mathf.Ceil(a.DistanceTo(b) / 0.4f), 1, 20);
            for (int s = 0; s < steps; s++) outPts.Add(a.Lerp(b, s / (float)steps));
        }
    }

    // rim of a placed prefab in its node frame (Godot), from the rendered meshes (null = closed)
    readonly Dictionary<string, Vector3[]> _portalRocksOpenBottomRimNode = new();
    Vector3[] PortalRocksOpenBottomRimNode(Inst ins)
    {
        string p = InstPath(ins) ?? "";
        if (_portalRocksOpenBottomRimNode.TryGetValue(p, out var have)) return have;
        var inv = ins.Node.GlobalTransform.AffineInverse(); var pts = new List<Vector3>();
        void Walk(GNode nd)
        {
            if (nd is MeshInstance3D mi && mi.Mesh != null && mi.Visible && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly && !IsOverlayMesh(mi))
            {
                var xf = inv * mi.GlobalTransform;
                for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
                {
                    if ((mi.Mesh as ArrayMesh)?.SurfaceGetPrimitiveType(s) is { } pt && pt != GMesh.PrimitiveType.Triangles) continue;
                    var arr = MeshArrays(mi.Mesh, s);
                    if (arr == null || arr.Count <= (int)GMesh.ArrayType.Index) continue;
                    var vs = arr[(int)GMesh.ArrayType.Vertex].AsVector3Array(); var ix = arr[(int)GMesh.ArrayType.Index].AsInt32Array();
                    if (vs.Length == 0) continue;
                    if (ix.Length == 0) ix = Enumerable.Range(0, vs.Length).ToArray();
                    var key = new Dictionary<(int, int, int), int>(); var wid = new int[vs.Length]; var wpos = new List<Vector3>();
                    for (int i = 0; i < vs.Length; i++)
                    {
                        var q = xf * vs[i]; var k = ((int)Mathf.Round(q.X * 200), (int)Mathf.Round(q.Y * 200), (int)Mathf.Round(q.Z * 200));
                        if (!key.TryGetValue(k, out int w)) { w = wpos.Count; key[k] = w; wpos.Add(q); }
                        wid[i] = w;
                    }
                    var edges = new Dictionary<long, int>();
                    for (int i = 0; i + 2 < ix.Length; i += 3)
                        for (int e = 0; e < 3; e++)
                        {
                            int a = ix[i + e], b = ix[i + (e + 1) % 3];
                            if ((uint)a >= (uint)vs.Length || (uint)b >= (uint)vs.Length) continue;
                            int wa = wid[a], wb = wid[b]; if (wa == wb) continue;
                            long ek = wa < wb ? ((long)wa << 32) | (uint)wb : ((long)wb << 32) | (uint)wa;
                            edges[ek] = edges.TryGetValue(ek, out int c) ? c + 1 : 1;
                        }
                    foreach (var (ek, c) in edges)
                    {
                        if (c != 1) continue;
                        var a = wpos[(int)(ek >> 32)]; var b = wpos[(int)(ek & 0xffffffff)];
                        int steps = System.Math.Clamp((int)Mathf.Ceil(a.DistanceTo(b) / 0.4f), 1, 20);
                        for (int st = 0; st < steps; st++) pts.Add(a.Lerp(b, st / (float)steps));
                    }
                }
            }
            foreach (var ch in nd.GetChildren()) Walk(ch);
        }
        Walk(ins.Node);
        have = pts.Count < 12 ? null : pts.ToArray();   // a few stray seam edges are no opening
        _portalRocksOpenBottomRimNode[p] = have;
        return have;
    }

    // rim points of a placed rock over the support: (count over PortalRocksOpenBottomTol, total, worst height over the support)
    (int over, int total, float worst, Vector3 at) PortalRocksOpenBottomRimGap(Inst ins, System.Func<float, float, float> sup)
    {
        var rim = PortalRocksOpenBottomRimNode(ins);
        if (rim == null) return (0, 0, 0f, default);
        var xf = ins.Node.GlobalTransform; int over = 0; float worst = float.MinValue; Vector3 at = default;
        foreach (var q in rim)
        {
            var w = xf * q; float d = w.Y - sup(w.X, -w.Z);
            if (d > PortalRocksOpenBottomTol) over++;
            if (d > worst) { worst = d; at = w; }
        }
        return (over, rim.Length, worst, at);
    }


    string PortalRocksOpenBottomMeasure(bool detail, out int exposedDress, out int largeB)
    {
        exposedDress = 0; largeB = 0;
        if (_heightRaw == null) return "FAIL no map";
        var portals = RtlMapPortals();
        if (portals.Count == 0) return "FAIL no portals";
        var alive = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree()).ToList();
        var info = new List<string>(); int pi = 0, exOld = 0, open = 0, rocksN = 0;
        foreach (var it in portals)
        {
            float F = it.Pos.Y;
            var near = alive.Where(i => { var o = i.Node.GlobalPosition; return new Vector2(o.X - it.Pos.X, -o.Z - it.Pos.Z).Length() < 75f; }).ToList();
            var cubes = near.Where(i => (InstPath(i) ?? "").Contains("/cubes/")).Select(RoadTunnelEntrancesCover).ToList();
            float Sup(float wx, float wz) => RoadTunnelEntrancesSup(it, cubes, wx, wz);
            var ex = new List<string>(); int nr = 0, lb = 0, ed = 0, eo = 0, op = 0;
            foreach (var r in near)
            {
                string p = InstPath(r) ?? "", pl = p.ToLowerInvariant();
                if (!DcIsRock(pl) || pl.Contains("/cubes/") || pl.Contains("road_tunnel")) continue;
                var o = r.Node.GlobalPosition;
                if (!DcWorldAabb(r, out var box) || new Vector2(o.X - it.Pos.X, -o.Z - it.Pos.Z).Length() > 40f + Mathf.Max(box.Size.X, box.Size.Z) * 0.5f) continue;
                nr++;
                bool dress = r.GroupId != 0;
                if (dress && pl.EndsWith("_large_b.prefab")) lb++;
                var (over, total, worst, at) = PortalRocksOpenBottomRimGap(r, Sup);
                if (total == 0) continue;
                op++;
                if (worst <= 0.3f || over < 3) continue;   // a gap a player sees: ≥ 3 rim points (≥ ~1 m of rim) over the support, one ≥ 0.3 m
                if (dress) ed++; else eo++;
                var cv = dress ? _rtlLastRocks.FirstOrDefault(c => c.Path == p && new Vector3(o.X, o.Y, -o.Z).DistanceTo(c.Pos) < 0.05f) : null;
                string role = cv != null ? _rtlRockRole.GetValueOrDefault(cv, "?") : dress ? (p == RtlCliff ? "shoulder cliff" : "grp") : "old";
                var l = RtlLocal(it, at.X, -at.Z);
                if (detail && ex.Count < 10) ex.Add($"{System.IO.Path.GetFileNameWithoutExtension(p)} {role} rim {over}/{total} over, worst +{worst:0.0} m at l({l.X:0.0},{at.Y - F:0.0},{l.Z:0.0})");
            }
            exposedDress += ed; exOld += eo; largeB += lb; open += op; rocksN += nr;
            info.Add($"portal {pi} ({it.Pos.X:0},{it.Pos.Z:0}): rocks {nr} (open underside {op}), large_b {lb}, exposed rims {ed} portal rocks / {eo} old{(ex.Count > 0 ? " [" + string.Join("; ", ex) + "]" : "")}");
            pi++;
        }
        return (exposedDress == 0 && largeB == 0 ? "ok " : "FAIL ") + $"{portals.Count} portals, rocks {rocksN} (open {open}), large_b {largeB}, exposed portal rocks {exposedDress}, exposed old rocks {exOld} | " + string.Join(" | ", info);
    }



}
