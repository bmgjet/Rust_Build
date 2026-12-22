using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using UTransform = AssetStudio.Transform;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;

namespace RustBuild;

// Measured ends of the game's cave pieces (assets/bundled/prefabs/caves). The pieces carry no socket components;
// the cave monuments join them by hand. Every piece's rock shell (cave_blend_a mesh, Terrain layer) is an open tube:
// its openings are the shell's boundary loops. Each loop gives an end: centre, outward direction, width / height.
// All in Unity local space of the prefab.
public partial class Main
{
    sealed class CvEnd { public Vector3 C, N; public float W, H, YMin, YMax; public int Count; public List<Vector3> Pts, Loop; public Vector3 In, NOld; }   // cave47: In = mean direction from the opening into its own shell (mesh truth)

    // shell renderer of a cave piece: the cave_blend mesh with the most vertices (LOD0), with its local→prefab matrix
    (ASM mesh, Godot.Transform3D xf, string name) CvShell(GameObject root)
    {
        ASM best = null; Godot.Transform3D bestXf = Godot.Transform3D.Identity; string bestName = null;
        void Walk(GameObject g, Godot.Transform3D parent, int d)
        {
            if (g == null || d > 4) return;
            g.EnsureLinks();
            var t = g.m_Transform;
            var xf = parent;
            if (d > 0 && t != null)
            {
                var q = t.m_LocalRotation; var p = t.m_LocalPosition; var s = t.m_LocalScale;
                var b = new Basis(new Godot.Quaternion(q.X, q.Y, q.Z, q.W).Normalized()).ScaledLocal(new Vector3(s.X, s.Y, s.Z));
                xf = parent * new Godot.Transform3D(b, new Vector3(p.X, p.Y, p.Z));
            }
            if (!g.m_IsActive && d > 0) return;
            var mr = g.m_MeshRenderer;
            if (g.m_MeshFilter?.m_Mesh != null && g.m_MeshFilter.m_Mesh.TryGet(out ASM m) && mr != null && mr.m_Enabled
                && mr.m_Materials != null && mr.m_Materials.Any(pm => pm.TryGet(out var mt) && mt.m_Name.StartsWith("cave_blend"))
                && (best == null || m.m_VertexCount > best.m_VertexCount))
            { best = m; bestXf = xf; bestName = m.m_Name; }
            if (t != null)
                foreach (var cr in t.m_Children)
                    if (cr.TryGet(out UTransform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, xf, d + 1);
        }
        Walk(root, Godot.Transform3D.Identity, 0);
        return (best, bestXf, bestName);
    }

    readonly Dictionary<string, (List<CvEnd> ends, GAABB bb)> _cvEndCache = new();
    static bool CvLegacyNormals = false;   // cave47 verifier only: measure with the old (bounding box) outward test
    string _cvDiag;

    List<CvEnd> CvMeasureEnds(GameObject go, out string meshName, out GAABB bb)
    {
        var res = new List<CvEnd>();
        var (m, xf, nm) = CvShell(go);
        meshName = nm; bb = new GAABB();
        if (m?.m_Vertices == null || m.m_Indices == null) return res;
        int n = m.m_VertexCount;
        var v = m.m_Vertices;
        // weld by position (UV seams split vertices)
        var key = new Dictionary<(int, int, int), int>();
        var wid = new int[n]; var wpos = new List<Vector3>();
        for (int i = 0; i < n; i++)
        {
            var p = xf * new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]);
            var k = ((int)Mathf.Round(p.X * 200), (int)Mathf.Round(p.Y * 200), (int)Mathf.Round(p.Z * 200));
            if (!key.TryGetValue(k, out int w)) { w = wpos.Count; key[k] = w; wpos.Add(p); }
            wid[i] = w;
        }
        var mn = wpos.Aggregate(wpos[0], (a, b) => a.Min(b)); var mx = wpos.Aggregate(wpos[0], (a, b) => a.Max(b));
        bb = new GAABB(mn, mx - mn);
        var edges = new Dictionary<long, int>();
        var tris = new HashSet<(int, int, int)>();
        int cursor = 0;
        foreach (var sm in m.m_SubMeshes)
        {
            int count = (int)sm.indexCount, bv = (int)sm.baseVertex;
            if (sm.topology != GfxPrimitiveType.Triangles || cursor + count > m.m_Indices.Count) { cursor += count; continue; }
            for (int i = 0; i + 2 < count; i += 3)
            {
                // the pocket shells hold every triangle twice (both windings): count each one once
                int t0 = (int)m.m_Indices[cursor + i] + bv, t1 = (int)m.m_Indices[cursor + i + 1] + bv, t2 = (int)m.m_Indices[cursor + i + 2] + bv;
                if ((uint)t0 >= (uint)n || (uint)t1 >= (uint)n || (uint)t2 >= (uint)n) continue;
                int a0 = wid[t0], a1 = wid[t1], a2 = wid[t2];
                if (a0 > a1) (a0, a1) = (a1, a0); if (a1 > a2) (a1, a2) = (a2, a1); if (a0 > a1) (a0, a1) = (a1, a0);
                if (!tris.Add((a0, a1, a2))) continue;
                for (int e = 0; e < 3; e++)
                {
                    int a = (int)m.m_Indices[cursor + i + e] + bv, b = (int)m.m_Indices[cursor + i + (e + 1) % 3] + bv;
                    if ((uint)a >= (uint)n || (uint)b >= (uint)n) continue;
                    int wa = wid[a], wb = wid[b]; if (wa == wb) continue;
                    long ek = wa < wb ? ((long)wa << 32) | (uint)wb : ((long)wb << 32) | (uint)wa;
                    edges[ek] = edges.TryGetValue(ek, out int c) ? c + 1 : 1;
                }
            }
            cursor += count;
        }
        _cvDiag = $"edges={edges.Count} b1={edges.Count(kv => kv.Value == 1)} b3={edges.Count(kv => kv.Value > 2)} subs={m.m_SubMeshes.Length}";
        foreach (var (ax, sgn) in new[] { (0, -1), (0, 1), (2, -1), (2, 1) })
        {
            float f = sgn < 0 ? (ax == 0 ? mn.X : mn.Z) : (ax == 0 ? mx.X : mx.Z);
            var on = wpos.Where(p => Mathf.Abs((ax == 0 ? p.X : p.Z) - f) < 0.03f).ToList();
            if (on.Count == 0) continue;
            var a = on.Aggregate(on[0], (x, y) => x.Min(y)); var b = on.Aggregate(on[0], (x, y) => x.Max(y));
            _cvDiag += $" | face{"XZ"[ax / 2]}{(sgn < 0 ? "-" : "+")}={f:0.##} n={on.Count} [{a.X:0.##},{a.Y:0.##},{a.Z:0.##}..{b.X:0.##},{b.Y:0.##},{b.Z:0.##}]";
        }
        // boundary vertices grouped into connected loops (union-find over boundary edges)
        var parent = new Dictionary<int, int>();
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        foreach (var kv in edges)
        {
            if (kv.Value != 1) continue;
            int a = (int)(kv.Key >> 32), b = (int)(kv.Key & 0xffffffff);
            if (!parent.ContainsKey(a)) parent[a] = a;
            if (!parent.ContainsKey(b)) parent[b] = b;
            int ra = Find(a), rb = Find(b); if (ra != rb) parent[ra] = rb;
        }
        var centre = (mn + mx) * 0.5f;
        foreach (var grp in parent.Keys.GroupBy(Find))
        {
            var pts = grp.Select(i => wpos[i]).ToList();
            if (pts.Count < 6) continue;
            var c = pts.Aggregate(Vector3.Zero, (a, b) => a + b) / pts.Count;
            var pmn = pts.Aggregate(pts[0], (a, b) => a.Min(b)); var pmx = pts.Aggregate(pts[0], (a, b) => a.Max(b));
            if ((pmx - pmn).Length() < 2.5f) continue;   // small holes in the shell, not a tunnel end
            // plane normal: smallest principal axis of the loop points
            double xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
            foreach (var p in pts) { var d = p - c; xx += d.X * d.X; xy += d.X * d.Y; xz += d.X * d.Z; yy += d.Y * d.Y; yz += d.Y * d.Z; zz += d.Z * d.Z; }
            Vector3 Mul(Vector3 a) => new((float)(xx * a.X + xy * a.Y + xz * a.Z), (float)(xy * a.X + yy * a.Y + yz * a.Z), (float)(xz * a.X + yz * a.Y + zz * a.Z));
            Vector3 v1 = new(1, 0.3f, 0.2f);
            for (int it = 0; it < 60; it++) { v1 = Mul(v1); if (v1.LengthSquared() < 1e-20f) break; v1 = v1.Normalized(); }
            Vector3 v2 = v1.Cross(Vector3.Up).LengthSquared() > 0.01f ? v1.Cross(Vector3.Up).Normalized() : v1.Cross(Vector3.Right).Normalized();
            for (int it = 0; it < 60; it++) { v2 = Mul(v2); v2 -= v1 * v2.Dot(v1); if (v2.LengthSquared() < 1e-20f) break; v2 = v2.Normalized(); }
            var nrm = v1.Cross(v2).Normalized();
            if (nrm.Dot(c - centre) < 0) nrm = -nrm;
            // cave47: outward = away from the shell next to the opening. The old test (away from the bounding box centre) flipped
            // ends whose piece reaches back past them (the sinkholes' big shells over their own tunnel): those pieces were joined 180° out.
            // the shell within 6 m of the opening (not the loop itself) lies behind it; edge-adjacent triangles are no guide (lips curl outward)
            var grpSet = grp.ToHashSet(); var inw = Vector3.Zero;
            for (int wi = 0; wi < wpos.Count; wi++)
            {
                if (grpSet.Contains(wi)) continue;
                var dv = wpos[wi] - c; if (dv.LengthSquared() > 36f) continue;
                inw += dv;
            }
            var nOld = nrm;
            if (!CvLegacyNormals && inw.LengthSquared() > 1e-8f && nrm.Dot(inw) > 0) nrm = -nrm;
            var side = Mathf.Abs(nrm.Y) > 0.7f ? Vector3.Right : new Vector3(nrm.Z, 0, -nrm.X).Normalized();
            float w = pts.Max(p => (p - c).Dot(side)) - pts.Min(p => (p - c).Dot(side));
            float h = Mathf.Abs(nrm.Y) > 0.7f ? pts.Max(p => p.Z) - pts.Min(p => p.Z) : pmx.Y - pmn.Y;
            res.Add(new CvEnd { C = c, N = nrm, W = w, H = h, Count = pts.Count, YMin = pmn.Y, YMax = pmx.Y, Pts = pts, Loop = CvOrderLoop(grp.ToList(), edges, wpos), In = inw.LengthSquared() > 1e-8f ? inw.Normalized() : Vector3.Zero, NOld = nOld });
        }
        return res;
    }

    // boundary vertices of one loop in walking order (along its boundary edges); null if the loop branches
    static List<Vector3> CvOrderLoop(List<int> verts, Dictionary<long, int> edges, List<Vector3> wpos)
    {
        var set = verts.ToHashSet(); var adj = new Dictionary<int, List<int>>();
        foreach (var kv in edges)
        {
            if (kv.Value != 1) continue;
            int a = (int)(kv.Key >> 32), b = (int)(kv.Key & 0xffffffff);
            if (!set.Contains(a)) continue;
            (adj.TryGetValue(a, out var la) ? la : adj[a] = new()).Add(b);
            (adj.TryGetValue(b, out var lb) ? lb : adj[b] = new()).Add(a);
        }
        if (adj.Values.Any(l => l.Count != 2)) return null;
        var order = new List<Vector3>(); int prev = -1, cur = verts[0];
        for (int i = 0; i < verts.Count; i++)
        {
            order.Add(wpos[cur]);
            int nx = adj[cur][0] == prev ? adj[cur][1] : adj[cur][0];
            prev = cur; cur = nx;
            if (cur == verts[0]) break;
        }
        return order.Count == verts.Count ? order : null;
    }
}
