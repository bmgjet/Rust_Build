using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// DebugManholeFitCheck: manhole fit (hole vs opening, padding, ground, Building topology) and clearance (bridge only).
public partial class Main
{
    // ---- solid boxes (Unity space) of plan items, for the clip check ----
    static (Vector3 lo, Vector3 hi) DgXBox(Vector3 lo, Vector3 hi, int k, Vector3 pos, Vector3 sc)
    {
        var a = DgRotY(lo * sc, k); var b = DgRotY(hi * sc, k);
        return (pos + a.Min(b), pos + a.Max(b));
    }

    List<(Vector3 lo, Vector3 hi)> DgSolids(DgItem it)
    {
        var r = new List<(Vector3, Vector3)>(); int k = it.Yaw / 90;
        void B(float x0, float y0, float z0, float x1, float y1, float z1) => r.Add(DgXBox(new Vector3(x0, y0, z0), new Vector3(x1, y1, z1), k, it.Pos, it.Scale));
        if (IsTriggerVolume(it.Path) || it.Path == DgBlendPath || it.Path == DgInvisCol) return r;
        string f = it.Path.StartsWith(DgSewerRoot) ? it.Path[DgSewerRoot.Length..] : "";
        switch (f)
        {
            case "sewer_tunnel_600.prefab": B(-6, 0, -2.25f, 0, 4.5f, 2.25f); break;
            case "sewer_tunnel_300.prefab": B(-3, 0, -2.25f, 0, 4.5f, 2.25f); break;
            case "sewer_tunnel_600_end.prefab": B(-6.43f, 0, -2.25f, 0, 4.5f, 2.25f); break;
            case "sewer_tunnel_junction_600x600.prefab": B(-3, 0, -2.25f, 3, 4.5f, 2.25f); B(-2.25f, 0, -3, 2.25f, 4.5f, 3); break;
            case "sewer_tunnel_tjunction_600x600.prefab": B(-3, 0, -2.25f, 3, 4.5f, 2.25f); B(-2.25f, 0, 0, 2.25f, 4.5f, 3); break;
            case "sewer_tunnel_bend_600x600.prefab": B(-3, 0, -2.25f, 0, 4.5f, 2.25f); B(-5.25f, 0, -0.75f, -0.75f, 4.5f, 3); break;
            case "sewer_tunnel_300_high_ladder.prefab": B(-3, 0, -2.25f, 0, 4.5f, 2.25f); B(-2.6f, 0, -1.1f, -0.4f, 9.4f, 1.1f); break;
            case "sewer_tunnel_1500up600.prefab": B(-15, 0, -2.25f, 0, 10.5f, 2.25f); break;
            default: { var b = DgBoxOf(it.Path); r.Add(DgXBox(b.Position, b.End, k, it.Pos, it.Scale)); } break;   // cubes, big rooms
        }
        return r;
    }

    static float DgOverlap((Vector3 lo, Vector3 hi) a, (Vector3 lo, Vector3 hi) b)
        => Mathf.Min(Mathf.Min(a.hi.X, b.hi.X) - Mathf.Max(a.lo.X, b.lo.X), Mathf.Min(Mathf.Min(a.hi.Y, b.hi.Y) - Mathf.Max(a.lo.Y, b.lo.Y), Mathf.Min(a.hi.Z, b.hi.Z) - Mathf.Max(a.lo.Z, b.lo.Z)));

    // environment volume boxes (lighting changes only) of a prefab, Unity local space
    readonly Dictionary<string, List<(Vector3 lo, Vector3 hi)>> _dgVols = new();
    List<(Vector3 lo, Vector3 hi)> DgVolsOf(string path)
    {
        if (_dgVols.TryGetValue(path, out var have)) return have;
        var res = new List<(Vector3, Vector3)>();
        void WalkGo(GameObject g, GTransform acc, int depth)
        {
            var e = EnvGoOf(g);
            if (e != null && e.HasEnv && e.Type != 0)
            {
                var lo = Vector3.Inf; var hi = -Vector3.Inf;
                for (int i = 0; i < 8; i++)
                {
                    var c = acc * (e.C + new Vector3((i & 1) == 0 ? -0.5f : 0.5f, (i & 2) == 0 ? -0.5f : 0.5f, (i & 4) == 0 ? -0.5f : 0.5f) * e.S);
                    c.Z = -c.Z; lo = lo.Min(c); hi = hi.Max(c);
                }
                res.Add((lo, hi));
            }
            if (depth > 6 || g.m_Transform?.m_Children == null) return;
            foreach (var cr in g.m_Transform.m_Children)
                if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg) && cg.m_IsActive)
                    WalkGo(cg, acc * LocalTransform(ct), depth + 1);
        }
        var go = IsTriggerVolume(path) ? null : ResolveDataGo(path);
        if (go != null) WalkGo(go, GTransform.Identity, 0);
        return _dgVols[path] = res;
    }

    // alpha as the terrain shader sees it (bilinear between texel centres), Unity x/z
    float DgAlphaBilinear(float x, float z)
    {
        if (_alphaMap?.data == null || _alphaRes < 2) return 1f;
        int n = _alphaRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)n;
        float fx = Mathf.Clamp((x + half) / mps - 0.5f, 0, n - 1.001f), fy = Mathf.Clamp((-z + half) / mps - 0.5f, 0, n - 1.001f);
        int c = (int)fx, r = (int)fy; float u = fx - c, v = fy - r;
        float A(int rr, int cc) => _alphaMap.data[rr * n + cc] / 255f;
        return Mathf.Lerp(Mathf.Lerp(A(r, c), A(r, c + 1), u), Mathf.Lerp(A(r + 1, c), A(r + 1, c + 1), u), v);
    }

    static string DgShort(string p) => System.IO.Path.GetFileNameWithoutExtension(p);



}
