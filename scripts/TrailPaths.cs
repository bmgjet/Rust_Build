using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GAABB = Godot.Aabb;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Trails (dirt desire paths) are "Road N" paths without a road mesh: map editors treat a road narrower than 5 m as a trail
// (BasePath: no mesh job, trail node material, "trail paths are just roads with a width less than 5") and the game's
// GenerateRoadMeshes skips Hierarchy >= 2 (GenerateRoadLayout trails: width 4, splat Dirt, topology Road, hierarchy 2).
// In game a trail is only its dirt splat + Road topology in the terrain, so the editor draws it as a ghost: a faint centre
// line and a flat translucent marker per node on the ground — no road surface — and it is picked / edited like any other path.
public partial class Main
{
    StandardMaterial3D _trailGhostMat;

    bool IsTrailPath(PD pd) => pd != null && (pd.name ?? "").StartsWith("Road", System.StringComparison.OrdinalIgnoreCase) && PathMeshKind(pd) == 0;

    StandardMaterial3D TrailGhostMaterial() => _trailGhostMat ??= new StandardMaterial3D
    {
        ResourceName = "trail_ghost",
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        VertexColorUseAsAlbedo = true,
        Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        CullMode = BaseMaterial3D.CullModeEnum.Disabled,
    };

    // Same placement as NodeWorldPos for a normal path (the selection handles sit on the ghosts).
    Vector3 TrailNodeG(PD pd, VD n, bool nodeY)
        => nodeY ? new Vector3(n.x, n.y + 0.4f, -n.z) : new Vector3(n.x, TerrainSurfaceY(n.x, -n.z) + 0.4f + pd.meshOffset, -n.z);

    static readonly Color TrailLineCol = new(1f, 0.8f, 0.45f, 0.35f), TrailNodeCol = new(1f, 0.75f, 0.35f, 0.7f);

    // 0.5 m faint centre line on the terrain along the game spline + a flat diamond (r 0.9 m) draped on the ground at every
    // node. Upright markers (octahedra) read as a road rising into a spike at every node when seen from the ground.
    const int TrailNodeVerts = 4;
    static readonly Vector3[] TrailDiamond = { new(1, 0, 0), new(0, 0, 1), new(-1, 0, 0), new(0, 0, -1) };
    ArrayMesh BuildTrailGhost(PD pd, out GAABB bounds, out Godot.Material mat)
    {
        bounds = default; mat = TrailGhostMaterial();
        if (pd?.nodes == null || pd.nodes.Length < 2) return null;
        var verts = new List<Vector3>(); var idx = new List<int>(); var cols = new List<Color>();
        var cl = RibbonCenterline(pd, 0.3f);
        for (int i = 0; i < cl.Count; i++)
        {
            var fwd = i == 0 ? cl[1] - cl[0] : i == cl.Count - 1 ? cl[i] - cl[i - 1] : cl[i + 1] - cl[i - 1];
            fwd.Y = 0f; fwd = fwd.LengthSquared() > 1e-6f ? fwd.Normalized() : Vector3.Right;
            var perp = Vector3.Up.Cross(fwd) * 0.25f;
            verts.Add(cl[i] + perp); verts.Add(cl[i] - perp); cols.Add(TrailLineCol); cols.Add(TrailLineCol);
            if (i > 0) { int b = verts.Count - 4; idx.AddRange(new[] { b, b + 2, b + 3, b, b + 3, b + 1 }); }
        }
        bool nodeY = PathUsesNodeY(pd);
        const float r = 0.9f;
        foreach (var n in pd.nodes)
        {
            var c = TrailNodeG(pd, n, nodeY); c.Y -= 0.08f; int b = verts.Count;
            float lift = c.Y - TerrainSurfaceY(c.X, c.Z);
            foreach (var o in TrailDiamond)
                verts.Add(new Vector3(c.X + o.X * r, TerrainSurfaceY(c.X + o.X * r, c.Z + o.Z * r) + lift, c.Z + o.Z * r));
            idx.AddRange(new[] { b, b + 1, b + 2, b, b + 2, b + 3 });
            for (int k = 0; k < TrailNodeVerts; k++) cols.Add(TrailNodeCol);
        }
        Vector3 lo = verts[0], hi = verts[0];
        foreach (var v in verts) { lo = VMin(lo, v); hi = VMax(hi, v); }
        bounds = new GAABB(lo, hi - lo);
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arr[(int)Mesh.ArrayType.Color] = cols.ToArray();
        arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
        var am = new ArrayMesh(); am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return am;
    }

    // ---- verifiers ------------------------------------------------------------------------------------
    float SplatAtWorld(int ch, float gx, float gz)
    {
        if (_splat == null || _splatRes < 2) return -1f;
        int sr = _splatRes; float mps = _splatSize / (float)sr, h = _splatSize * 0.5f;
        int c = System.Math.Clamp((int)System.Math.Round((gx + h) / mps), 0, sr - 1), rr = System.Math.Clamp((int)System.Math.Round((gz + h) / mps), 0, sr - 1);
        return _splat[ch * sr * sr + rr * sr + c] / 255f;
    }

    // Average splat weight of the path's own layer and share of nodes carrying its topology, at the interior nodes.
    (float splat, float topo) TrailGround(PD pd)
    {
        int ch = pd.splat == 0 ? 0 : System.Math.Clamp(System.Numerics.BitOperations.TrailingZeroCount(pd.splat), 0, 7);
        int topoBits = pd.topology != 0 ? pd.topology : 2048;
        float s = 0f; int t = 0, n = 0;
        for (int i = 1; i < pd.nodes.Length - 1; i++)
        {
            var v = pd.nodes[i];
            s += System.Math.Max(0f, SplatAtWorld(ch, v.x, -v.z));
            int tv = TopoAtWorld(v.x, -v.z); if (tv >= 0 && (tv & topoBits) != 0) t++;
            n++;
        }
        return n == 0 ? (0f, 0f) : (s / n, t / (float)n);
    }


    static string TrailSig(PD p) => $"{p.name}|{p.spline}|{p.start}|{p.end}|{p.width}|{p.innerPadding}|{p.outerPadding}|{p.innerFade}|{p.outerFade}|{p.randomScale}|{p.meshOffset}|{p.terrainOffset}|{p.splat}|{p.topology}|{p.hierarchy}|"
        + string.Join(";", p.nodes.Select(v => $"{v.x:R},{v.y:R},{v.z:R}"));


}
