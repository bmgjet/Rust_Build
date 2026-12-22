using Godot;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;
using PD = RustBuild.MapIO.PathData;

namespace RustBuild;

// Road / rail / river meshes as map editors draw them (standard path mesh segments): the interpolator runs
// on the saved nodes as-is (±1 neighbour tangents, cubic hermite with tangent·StepSize, distance→index mapped uniformly),
// the unsubdivided road_9x18 / train_track / river template is bent along it with width noise from the game's
// Noise.SimplexUnsigned, and nothing is snapped to the terrain in the standard default mesh mode — the road follows the
// node heights and dips under rising ground between nodes. Rivers are top-aligned and widen with length.
public partial class Main
{
    // Height of the rendered terrain mesh at Godot (x, z): the decimated grid split along the same diagonal as RebuildChunk.
    float TerrainSurfaceY(float x, float z)
    {
        if (_terrH == null || _terrSamples < 2 || _terrScale <= 0f) return 0f;
        int n = _terrSamples;
        float fj = Mathf.Clamp((x + _terrHalf) / _terrScale, 0f, n - 1.0001f), fi = Mathf.Clamp((z + _terrHalf) / _terrScale, 0f, n - 1.0001f);
        int j = (int)fj, i = (int)fi; float u = fj - j, v = fi - i;
        float h00 = _terrH[i * n + j], h01 = _terrH[i * n + j + 1], h10 = _terrH[(i + 1) * n + j], h11 = _terrH[(i + 1) * n + j + 1];
        return u >= v ? h00 + (h01 - h00) * u + (h11 - h01) * v : h00 + (h10 - h00) * v + (h11 - h10) * u;
    }
    float USurf(Vector3 u) => TerrainSurfaceY(u.X, -u.Z);

    // Rust PathInterpolator after RecalculateTangents (Unity space).
    sealed class RustPath
    {
        public readonly Vector3[] P, T; public readonly float Length, StepSize; public readonly bool Circular;
        public RustPath(Vector3[] pts)
        {
            P = pts; int n = pts.Length; T = new Vector3[n];
            Circular = pts[0].DistanceTo(pts[^1]) < 0.1f;
            for (int i = 0; i < n; i++)
            {
                int a = i - 1, b = i + 1;
                if (a < 0) a = Circular ? n - 2 : 0;
                if (b > n - 1) b = Circular ? 1 : n - 1;
                var d = pts[b] - pts[a];
                T[i] = d.LengthSquared() > 1e-12f ? d.Normalized() : Vector3.Zero;
            }
            float len = 0f; for (int i = 0; i < n - 1; i++) len += pts[i].DistanceTo(pts[i + 1]);
            Length = len; StepSize = len / n;
        }
        float F(float d) => Length <= 0f ? 0f : d / Length * (P.Length - 1);
        public Vector3 Point(float d)
        {
            float f = F(d); if (f <= 0f) return P[0]; if (f >= P.Length - 1) return P[^1];
            int i = (int)f; return P[i].Lerp(P[i + 1], f - i);
        }
        public Vector3 Tangent(float d)
        {
            float f = F(d); if (f <= 0f) return T[0]; if (f >= T.Length - 1) return T[^1];
            int i = (int)f; var a = T[i]; var b = T[i + 1];
            if (a.LengthSquared() < 1e-12f || b.LengthSquared() < 1e-12f || a.Dot(b) < -0.9999f) return a.Lerp(b, f - i);
            return a.Slerp(b, f - i);
        }
        public Vector3 Hermite(float d)
        {
            float f = F(d); if (f <= 0f) return P[0]; if (f >= P.Length - 1) return P[^1];
            int i = (int)f; float s = f - i, s2 = s * s, s3 = s2 * s;
            return (2 * s3 - 3 * s2 + 1) * P[i] + (s3 - 2 * s2 + s) * (T[i] * StepSize) + (-2 * s3 + 3 * s2) * P[i + 1] + (s3 - s2) * (T[i + 1] * StepSize);
        }
        public Vector3 At(float d, bool spline) => spline ? Hermite(d) : Point(d);
    }

    static RustPath RustPathOf(PD pd)
    {
        if (pd?.nodes == null || pd.nodes.Length < 2) return null;
        var src = PathDrawNodes(pd);   // PathSave.cs: roads/rivers/rails run on the nodes compatible editors save (the game's curve)
        var pts = new Vector3[src.Length];
        for (int i = 0; i < pts.Length; i++) pts[i] = new Vector3(src[i].x, src[i].y, src[i].z);
        var rp = new RustPath(pts);
        return rp.Length > 0.01f ? rp : null;
    }

    // Noise.SimplexUnsigned = NativeNoise.Simplex1D(x) * 0.5 + 1 (game noise; Perlin permutation hash).
    static readonly byte[] PerlinPerm = {
        151,160,137,91,90,15,131,13,201,95,96,53,194,233,7,225,140,36,103,30,69,142,8,99,37,240,21,10,23,190,6,148,247,120,234,75,0,26,197,62,94,252,219,203,117,
        35,11,32,57,177,33,88,237,149,56,87,174,20,125,136,171,168,68,175,74,165,71,134,139,48,27,166,77,146,158,231,83,111,229,122,60,211,133,230,220,105,92,41,
        55,46,245,40,244,102,143,54,65,25,63,161,1,216,80,73,209,76,132,187,208,89,18,169,200,196,135,130,116,188,159,86,164,100,109,198,173,186,3,64,52,217,226,
        250,124,123,5,202,38,147,118,126,255,82,85,212,207,206,59,227,47,16,58,17,182,189,28,42,223,183,170,213,119,248,152,2,44,154,163,70,221,153,101,155,167,
        43,172,9,129,22,39,253,19,98,108,110,79,113,224,232,178,185,112,104,218,246,97,228,251,34,242,193,238,210,144,12,191,179,162,241,81,51,145,235,249,14,239,
        107,49,192,214,31,181,199,106,157,184,84,204,176,115,121,50,45,127,4,150,254,138,236,205,93,222,114,67,29,24,72,243,141,128,195,78,66,215,61,156,180 };
    static float RustSimplex1D(float x)
    {
        int Fl(float v) => v >= 0f ? (int)v : (int)v - 1;
        float r = 0f; int i0 = Fl(x);
        float x0 = x - i0, t0 = 1f - x0 * x0;
        if (t0 > 0f) r += ((PerlinPerm[i0 & 0xFF] & 1) == 0 ? 1f : -1f) * x0 * t0 * t0 * t0;
        int i1 = i0 + 1; float x1 = x - i1, t1 = 1f - x1 * x1;
        if (t1 > 0f) r += ((PerlinPerm[i1 & 0xFF] & 1) == 0 ? 1f : -1f) * x1 * t1 * t1 * t1;
        return r * 2.4074075f;
    }
    static float RustSimplexUnsigned(float x) => RustSimplex1D(x) * 0.5f + 1f;

    // PathList.GetRadius.
    static float RustPathRadius(float distance, float length, float baseRadius, float randomScale, bool scaleWidthWithLength)
    {
        if (scaleWidthWithLength)
        {
            float t = Mathf.Sqrt(Mathf.Max(0f, length - distance) / 100f);
            float endMul = length > 0f ? Mathf.Lerp(3f, 1f, Mathf.Clamp(t, 0f, 1f)) : 1f;
            float grow = Mathf.Lerp(1f, 8f, Mathf.Clamp(distance / 1000f, 0f, 1f));
            baseRadius = baseRadius * grow * endMul;
        }
        return Mathf.Lerp(baseRadius, baseRadius * randomScale, Mathf.Clamp(RustSimplexUnsigned(distance * 0.005f), 0f, 1f));
    }

    static Vector3 RustSide(Vector3 tan, out Vector3 flat, out Vector3 up)
    {
        flat = new Vector3(tan.X, 0f, tan.Z);
        flat = flat.LengthSquared() > 1e-10f ? flat.Normalized() : Vector3.Back;
        var side = new Vector3(flat.Z, 0f, -flat.X);   // Unity rot90 = Quaternion.Euler(0,90,0) * flat
        up = tan.Cross(side);                          // Unity Vector3.Cross(tangent, side)
        up = up.LengthSquared() < 1e-10f ? Vector3.Up : up.Normalized();
        return side;
    }

    readonly Dictionary<string, PathTemplate> _pathTemplatesRaw = new();
    const float PathDrawnLift = 0.04f;   // gap kept above the height map (no depth fighting where they meet)

    // Standard: roads wider than 10 m use road_asphalt_2, 5–10 m road_asphalt.
    Godot.Material PathMeshMaterialFor(int kind, PD pd)
    {
        if (kind == 1 && pd.width > 10f && _pathMaterials.TryGetValue(PathMatNames[2], out var m2)) return m2;
        return PathMeshMaterial(kind);
    }

    // Standard path mesh in its default render mode (generateMeshWithTerrainHeight = false): the template
    // (unsubdivided) is bent along the cubic-hermite curve through the nodes (the standard PathList always uses the spline),
    // vertices keep the node height + template Y — nothing is snapped to the terrain, so where the ground rises between
    // nodes the road dips under it exactly like in other editors. Rivers are top-aligned and widen with length; snapping (edges on
    // the terrain, ends on the terrain unless circular / Start / End for rails) is only used for maps whose nodes carry
    // no heights (all y = 0).
    sealed class PathGeom { public Vector3[] V, N; public Vector2[] UV; public int[] I; public GAABB Bounds; public int Segs, Nv; public float SegLen; }   // Segs template segments of Nv vertices each, SegLen metres long

    // RenderPaths: every template path's geometry, worked out ahead on worker threads (one long ring road or river alone took
    // most of a second). Taken once by BuildRustPathMesh2 while the paths are drawn.
    System.Collections.Concurrent.ConcurrentDictionary<PD, PathGeom> _pathPre;
    void PathGeomPrepare(List<PD> paths)
    {
        EnsurePathAssets();
        var pre = new System.Collections.Concurrent.ConcurrentDictionary<PD, PathGeom>(ReferenceEqualityComparer.Instance as IEqualityComparer<PD>);
        System.Threading.Tasks.Parallel.ForEach(paths, pd =>
        {
            if (pd?.nodes == null || pd.nodes.Length < 2) return;
            int kind = PathMeshKind(pd);
            if (kind == 0) return;
            try { if (RustPathGeom(pd, kind) is { } g) pre[pd] = g; } catch { }   // (built again, and its error shown, on the main thread)
        });
        _pathPre = pre;
    }

    ArrayMesh BuildRustPathMesh2(PD pd, int kind, out GAABB bounds)
    {
        bounds = default;
        EnsurePathAssets();
        var g = _pathPre != null && _pathPre.TryRemove(pd, out var ready) ? ready : RustPathGeom(pd, kind);
        if (g == null) return null;
        PathMeshBuilt(pd);   // PathTerrainFollow.cs
        if (_pathPiecesOn && kind != 3) { _pathPieces = g; bounds = g.Bounds; return new ArrayMesh(); }   // PathPieces.cs: RenderPaths cuts it
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = g.V;
        arr[(int)Mesh.ArrayType.Normal] = g.N;
        arr[(int)Mesh.ArrayType.TexUV] = g.UV;
        arr[(int)Mesh.ArrayType.Index] = g.I;
        var am = new ArrayMesh();
        am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        bounds = g.Bounds;
        return am;
    }

    // The mesh's arrays (pure: the template, the spline and terrain heights; EnsurePathAssets first): safe on worker threads.
    PathGeom RustPathGeom(PD pd, int kind)
    {
        string tname = kind == 1 ? PathMeshNames[0] : kind == 2 ? PathMeshNames[1] : PathMeshNames[2];
        if (!_pathTemplatesRaw.TryGetValue(tname, out var tpl) && !_pathTemplates.TryGetValue(tname, out tpl)) return null;
        if (tpl.Tri.Length == 0 || tpl.Size.X <= 0f || tpl.Size.Z <= 0f) return null;
        var path = RustPathOf(pd);
        if (path == null || path.Length < 1f || pd.width <= 0.01f) return null;
        bool snap = !PathUsesNodeY(pd);
        bool snapStart = snap && !path.Circular && (kind != 2 || !pd.start), snapEnd = snap && !path.Circular && (kind != 2 || !pd.end);
        bool scaleWidth = kind == 3, topAligned = kind == 3;
        // gen18: the game bakes the road surface into the height map (AddToHeightMap) and its client snaps the road edges to that
        // terrain (GenerateRoadMeshes snapToTerrain), so procedural roads drawn on their node heights sat under the ground. Roads
        // are never drawn below the game's snapped surface, and roads / rails never below the height map (near the camera the
        // terrain is drawn at full resolution, TerrainDetail.cs). Rails only lift: a rail path above the ground keeps its node
        // heights.
        // Roads are drawn on the terrain whatever height their nodes have, as the game draws them: some editors leave a
        // road's path floating above the ground, and drawn at its node heights the road hung in the air (HapisIslandV23).
        // The path's own line and node handles stay at the node heights; a click on the road on the ground still selects
        // the path (PathEditor.cs PathEdPick).
        bool gameSnap = kind == 1 && !snap, aboveDrawn = kind != 3;
        float normalSmoothing = kind == 3 ? 0.1f : 0f;
        float scale = pd.width / tpl.Size.X;
        int segs = Mathf.Max(1, (int)(path.Length / (scale * tpl.Size.Z)));
        if (segs > 8000) segs = 8000;
        float segLen = path.Length / segs, baseRadius = pd.width * 0.5f, rs = pd.randomScale;
        int nv = tpl.V.Length;
        var verts = new Vector3[segs * nv]; var norms = new Vector3[segs * nv]; var uvs = new Vector2[segs * nv];
        var idx = new int[segs * tpl.Tri.Length];
        Vector3 lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), hi = -lo;
        // The template's vertices lie on a few cross sections (rows of equal z). Where the row is on the path, which way it faces,
        // how wide the road is there and the ground under its two edges are the same for every vertex of a row: worked out
        // once per row, not once per vertex (a road template has about ten vertices to a row).
        var rowOf = new int[nv]; var rowTz = new List<float>();
        {
            var seen = new Dictionary<float, int>();
            for (int m = 0; m < nv; m++)
            {
                float tz = (tpl.V[m].Z - tpl.Min.Z) / tpl.Size.Z;
                if (!seen.TryGetValue(tz, out int r)) { r = rowTz.Count; seen[tz] = r; rowTz.Add(tz); }
                rowOf[m] = r;
            }
        }
        int nr = rowTz.Count;
        var rDist = new float[nr]; var rLeft = new Vector3[nr]; var rRight = new Vector3[nr]; var rUp = new Vector3[nr]; var rRgt = new Vector3[nr]; var rUp2 = new Vector3[nr]; var rFwd = new Vector3[nr];
        var rGsl = new float[nr]; var rGsr = new float[nr];
        for (int k = 0; k < segs; k++)
        {
            float d0 = k * segLen;
            int vb = k * nv;
            for (int r = 0; r < nr; r++)
            {
                float rd = d0 + rowTz[r] * segLen;
                var rp = path.Hermite(rd);
                var rside = RustSide(path.Tangent(rd), out var rflat, out var rup);
                float radius = RustPathRadius(rd, path.Length, baseRadius, rs, scaleWidth);
                var l = rp - rside * radius; var rr = rp + rside * radius;
                if (snap) { l.Y = HeightAt(l.X, -l.Z); rr.Y = HeightAt(rr.X, -rr.Z); }
                rGsl[r] = gameSnap ? HeightAt(l.X, -l.Z) : 0f; rGsr[r] = gameSnap ? HeightAt(rr.X, -rr.Z) : 0f;
                rLeft[r] = l + rup * pd.meshOffset; rRight[r] = rr + rup * pd.meshOffset;
                rDist[r] = rd; rUp[r] = rup; rFwd[r] = rflat; rRgt[r] = rup.Cross(rflat).Normalized(); rUp2[r] = rflat.Cross(rRgt[r]);   // LookRotation(flat, up)
            }
            for (int m = 0; m < nv; m++)
            {
                var v = tpl.V[m]; int row = rowOf[m];
                float tx = Mathf.Clamp((v.X - tpl.Min.X) / tpl.Size.X, 0f, 1f), dy = v.Y - tpl.Min.Y;
                if (topAligned) dy -= tpl.Size.Y;
                float dist = rDist[row];
                var up = rUp[row];
                var o = rLeft[row].Lerp(rRight[row], tx);
                if ((snapStart && dist < 0.1f) || (snapEnd && dist > path.Length - 0.1f)) o.Y = HeightAt(o.X, -o.Z);
                else o.Y += dy;
                if (gameSnap) o.Y = Mathf.Lerp(rGsl[row], rGsr[row], tx) + up.Y * pd.meshOffset + dy;
                if (aboveDrawn) o.Y = Mathf.Max(o.Y, HeightAt(o.X, -o.Z) + PathDrawnLift);
                if (kind == 2) o.Y -= 0.5f;
                var fwd = rFwd[row]; var rgt = rRgt[row]; var up2 = rUp2[row];
                var tn = tpl.N[m];
                var nrm = rgt * tn.X + up2 * tn.Y + fwd * tn.Z;
                if (normalSmoothing > 0f) nrm = nrm.Slerp(Vector3.Up, normalSmoothing);
                var g = new Vector3(o.X, o.Y, -o.Z);   // Unity → Godot
                verts[vb + m] = g;
                norms[vb + m] = new Vector3(nrm.X, nrm.Y, -nrm.Z).Normalized();
                uvs[vb + m] = tpl.UV[m];
                lo = new Vector3(Mathf.Min(lo.X, g.X), Mathf.Min(lo.Y, g.Y), Mathf.Min(lo.Z, g.Z));
                hi = new Vector3(Mathf.Max(hi.X, g.X), Mathf.Max(hi.Y, g.Y), Mathf.Max(hi.Z, g.Z));
            }
            int ib = k * tpl.Tri.Length;
            for (int q = 0; q < tpl.Tri.Length; q++) idx[ib + q] = vb + tpl.Tri[q];
        }
        return new PathGeom { V = verts, N = norms, UV = uvs, I = idx, Bounds = new GAABB(lo, hi - lo), Segs = segs, Nv = nv, SegLen = segLen };
    }

    // Centre line of a flat ribbon path (trails, powerlines, editor-drawn paths without a template) in Godot space with
    // Y from the rendered terrain: follows the same spline as the game, sampled every ~4 m.
    List<Vector3> RibbonCenterline(PD pd, float lift, int cap = 6000)
    {
        var cl = new List<Vector3>();
        var path = RustPathOf(pd);
        if (path == null) return cl;
        int n = Mathf.Clamp(Mathf.CeilToInt(path.Length / 4f), 1, cap - 1);
        for (int i = 0; i <= n; i++)
        {
            var u = path.At(path.Length * i / n, pd.spline);
            cl.Add(new Vector3(u.X, TerrainSurfaceY(u.X, -u.Z) + lift, -u.Z));
        }
        return cl;
    }

    // Unity-space XZ polyline (Vector2(x, -z) = Godot XZ) + node-Y heights following the path's spline, for terrain ops.
    static void SplinePolyline(PD pd, float step, out Vector2[] P, out float[] Y)
    {
        var path = RustPathOf(pd);
        if (path == null || !pd.spline)
        {
            int n0 = pd.nodes.Length; P = new Vector2[n0]; Y = new float[n0];
            for (int i = 0; i < n0; i++) { P[i] = new Vector2(pd.nodes[i].x, -pd.nodes[i].z); Y[i] = pd.nodes[i].y; }
            return;
        }
        int n = Mathf.Clamp(Mathf.CeilToInt(path.Length / step), 1, 20000);
        P = new Vector2[n + 1]; Y = new float[n + 1];
        for (int i = 0; i <= n; i++) { var u = path.Hermite(path.Length * i / n); P[i] = new Vector2(u.X, -u.Z); Y[i] = u.Y; }
    }
}
