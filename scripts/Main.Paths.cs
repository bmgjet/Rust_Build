using Godot;
using AssetStudio;
using System.Linq;
using RustBuild.Core;
using RustBuild.MapIO;
using System.Xml.Linq;
using ASM = AssetStudio.Mesh;
using ASM2D = AssetStudio.Texture2D;
using ASMTEX = AssetStudio.Texture;
using ASMMat = AssetStudio.Material;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using GAABB = Godot.Aabb; // Godot's type is `Aabb`; AssetStudio.AABB (m_Center/m_Extent) is also in scope via `using AssetStudio;`
using GTransform = Godot.Transform3D; // `Transform` alone binds to AssetStudio.Transform (Unity component)

namespace RustBuild;

public partial class Main
{
    // ---- Paths ---------------------------------------------------------------------------
    // PathData.nodes are Unity-space control points (x,y,z). Godot pos = (x, y, -z) (Z-flip, same as prefabs).
    // First pass: render each path as a terrain-hugging ribbon (triangle strip) so roads/rivers/powerlines
    // are visible and toggleable. Node editing + Rust road-segment prefab spawning + terrain flatten = later.
    // Resolve Rust's real road material once. Albedo only: _MainTex is an ATLAS band
    // (TexEnv scale=(1,0.25) offset=(0,-0.34)) so its UV transform is baked into ribbon vertex UVs;
    // _BumpMap uses raw UVs (scale 1) — one UV set can't serve both, documented deviation.
    void EnsureRoadMaterial()
    {
        if (_roadMatTried) return;
        _roadMatTried = true;
        ASMMat um = FerriteReady ? FerritePathMat("hapis_road_asphalt") : null;   // FerritePaths.cs
        if (um == null)
        {
            if (bundles == null || !bundles.FindMaterialByName("hapis_road_asphalt", out var sf, out var pid))
            { GD.Print("[road] material 'hapis_road_asphalt' not found - roads stay flat-colored"); return; }
            um = bundles.Manager.LoadObjectByPathID(sf, pid) as ASMMat;
            if (um == null) return;
        }
        var m = new StandardMaterial3D { CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        var sp = um.m_SavedProperties;
        if (sp?.m_TexEnvs != null)
            foreach (var kv in sp.m_TexEnvs)
            {
                if (!kv.Key.Equals("_MainTex", StringComparison.OrdinalIgnoreCase)) continue;
                var tex = GetGodotTexture(kv.Value.m_Texture, out int cs);
                if (tex == null) { GD.Print("[road] _MainTex unresolved - roads stay flat-colored"); return; }
                m.AlbedoTexture = tex;
                if (cs == 1) m.AlbedoTextureForceSrgb = true;
                _roadUvScale = new Vector2(kv.Value.m_Scale.X, kv.Value.m_Scale.Y);
                _roadUvOffset = new Vector2(kv.Value.m_Offset.X, kv.Value.m_Offset.Y);
            }
        if (m.AlbedoTexture == null) { GD.Print("[road] no _MainTex - roads stay flat-colored"); return; }
        if (sp?.m_Colors != null)
            foreach (var kv in sp.m_Colors)
                if (kv.Key.Equals("_Color", StringComparison.OrdinalIgnoreCase))
                    m.AlbedoColor = new Color(kv.Value.R, kv.Value.G, kv.Value.B, 1f);
        _roadMat = m;
        GD.Print($"[road] material hapis_road_asphalt resolved uvScale=({_roadUvScale.X},{_roadUvScale.Y}) uvOffset=({_roadUvOffset.X},{_roadUvOffset.Y})");
    }

    // ---- Rust path meshes (roads / rails / rivers) -------------------------------------------------
    // Port of Rust's PathList.CreateMesh (RustMapper FacepunchRender/PathList.cs): a template segment mesh is
    // stretched across the path width and repeated along it, every vertex bent onto the spline. Templates and
    // materials are the ones Rust's own "Procedural Map" generators reference (GenerateRoadMeshes /
    // GenerateRailMeshes / GenerateRiverMeshes in the client bundles):
    //   road  -> road_9x18_asphalt_LOD0 + road_asphalt      (Road paths wider than trails, snapped to terrain)
    //   rail  -> train_track_3x18_procgen_LOD0 + train_track_procgen
    //   river -> river_mesh_LOD2 + inland water shader       (snapped to terrain at the banks)
    // Everything is computed in Unity space exactly like the game, then converted (x, y, -z) for Godot.
    sealed class PathTemplate { public Vector3[] V, N; public Vector2[] UV; public int[] Tri; public Vector3 Min, Size; }
    readonly Dictionary<string, PathTemplate> _pathTemplates = new();
    readonly Dictionary<string, Godot.Material> _pathMaterials = new();
    bool _pathAssetsTried;
    StandardMaterial3D _pathSelOverlay;
    StandardMaterial3D PathSelOverlay() => _pathSelOverlay ??= new StandardMaterial3D
    {
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        AlbedoColor = new Color(0.3f, 1f, 0.5f, 0.35f * 0.25f),   // a quarter of the old tint: the path itself stays readable under it
        Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        CullMode = BaseMaterial3D.CullModeEnum.Disabled,
        NoDepthTest = false,
    };
    static readonly string[] PathMeshNames = { "road_9x18_asphalt_LOD0", "train_track_3x18_procgen_LOD0", "river_mesh_LOD2" };
    static readonly string[] PathMatNames = { "road_asphalt", "train_track_procgen", "road_asphalt_2" };

    void EnsurePathAssets()
    {
        if (_pathAssetsTried || (bundles == null && !FerriteReady)) return;
        _pathAssetsTried = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (FerriteReady) FerriteLoadPathAssets();   // FerritePaths.cs: templates + materials from the Ferrite packs
            if (bundles != null && _pathTemplates.Count == 0)
            {
            var meshes = bundles.FindByName(ClassIDType.Mesh, new HashSet<string>(PathMeshNames, StringComparer.OrdinalIgnoreCase));
            foreach (var kv in meshes)
                if (bundles.Manager.LoadObjectByPathID(kv.Value.sf, kv.Value.pathID) is ASM m && m.m_Vertices != null)
                {
                    var tpl = MakePathTemplate(m);
                    _pathTemplatesRaw[kv.Key] = MakePathTemplate(m);   // PathMesh.cs: standard meshes use the template as-is
                    if (!kv.Key.StartsWith("train_track")) SubdividePathTemplate(tpl, 2.25f);   // rails follow the path height, no terrain to clear
                    _pathTemplates[kv.Key] = tpl;
                }
            var mats = bundles.FindByName(ClassIDType.Material, new HashSet<string>(PathMatNames, StringComparer.OrdinalIgnoreCase));
            foreach (var kv in mats)
            {
                var gm = GetMaterial(new PPtr<ASMMat>(0, kv.Value.pathID, kv.Value.sf));
                if (gm != null) { gm.CullMode = BaseMaterial3D.CullModeEnum.Back; _pathMaterials[kv.Key] = gm; }
            }
            }
        }
        catch (Exception ex) { GD.PrintErr($"[paths] template load failed: {ex.Message}"); }
        GD.Print($"[paths] Rust path templates: meshes={string.Join(",", _pathTemplates.Keys)} materials={string.Join(",", _pathMaterials.Keys)} ({sw.ElapsedMilliseconds} ms)");
    }

    // Split every template edge longer than maxLen (measured along X/Z) at its midpoint until none remain.
    // Edge decisions are global per pass, so neighbouring triangles always split the same edges (no cracks).
    // Long 18 m template triangles otherwise cut through uneven terrain between their vertices.
    static void SubdividePathTemplate(PathTemplate t, float maxLen)
    {
        var V = new List<Vector3>(t.V); var N = new List<Vector3>(t.N); var UV = new List<Vector2>(t.UV);
        var tri = new List<int>(t.Tri);
        for (int pass = 0; pass < 8; pass++)
        {
            var mids = new Dictionary<long, int>();
            int Mid(int a, int b)
            {
                long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                if (mids.TryGetValue(key, out int m)) return m;
                V.Add((V[a] + V[b]) * 0.5f); N.Add((N[a] + N[b]).Normalized()); UV.Add((UV[a] + UV[b]) * 0.5f);
                mids[key] = V.Count - 1;
                return V.Count - 1;
            }
            bool Long(int a, int b) { var d = V[a] - V[b]; return new Vector2(d.X, d.Z).Length() > maxLen; }
            var outTri = new List<int>(tri.Count * 2);
            bool any = false;
            for (int i = 0; i < tri.Count; i += 3)
            {
                int a = tri[i], b = tri[i + 1], c = tri[i + 2];
                bool ab = Long(a, b), bc = Long(b, c), ca = Long(c, a);
                if (!ab && !bc && !ca) { outTri.Add(a); outTri.Add(b); outTri.Add(c); continue; }
                any = true;
                int mab = ab ? Mid(a, b) : -1, mbc = bc ? Mid(b, c) : -1, mca = ca ? Mid(c, a) : -1;
                void T(int x, int y, int z) { outTri.Add(x); outTri.Add(y); outTri.Add(z); }
                if (ab && bc && ca) { T(a, mab, mca); T(mab, b, mbc); T(mca, mbc, c); T(mab, mbc, mca); }
                else if (ab && bc) { T(a, mab, c); T(mab, b, mbc); T(mab, mbc, c); }
                else if (bc && ca) { T(b, mbc, a); T(mbc, c, mca); T(mbc, mca, a); }
                else if (ca && ab) { T(c, mca, b); T(mca, a, mab); T(mca, mab, b); }
                else if (ab) { T(a, mab, c); T(mab, b, c); }
                else if (bc) { T(b, mbc, a); T(mbc, c, a); }
                else { T(c, mca, b); T(mca, a, b); }
            }
            tri = outTri;
            if (!any) break;
        }
        t.V = V.ToArray(); t.N = N.ToArray(); t.UV = UV.ToArray(); t.Tri = tri.ToArray();
    }

    static PathTemplate MakePathTemplate(ASM m)
    {
        int n = m.m_VertexCount;
        var t = new PathTemplate { V = new Vector3[n], N = new Vector3[n], UV = new Vector2[n] };
        int ns = m.m_Normals != null && n > 0 ? m.m_Normals.Length / n : 0;
        var lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue); var hi = -lo;
        for (int i = 0; i < n; i++)
        {
            var v = new Vector3(m.m_Vertices[i * 3], m.m_Vertices[i * 3 + 1], m.m_Vertices[i * 3 + 2]);
            t.V[i] = v;
            lo = new Vector3(Mathf.Min(lo.X, v.X), Mathf.Min(lo.Y, v.Y), Mathf.Min(lo.Z, v.Z));
            hi = new Vector3(Mathf.Max(hi.X, v.X), Mathf.Max(hi.Y, v.Y), Mathf.Max(hi.Z, v.Z));
            t.N[i] = ns >= 3 ? new Vector3(m.m_Normals[i * ns], m.m_Normals[i * ns + 1], m.m_Normals[i * ns + 2]) : Vector3.Up;
            if (m.m_UV0 != null && m.m_UV0.Length >= (i + 1) * 2) t.UV[i] = new Vector2(m.m_UV0[i * 2], m.m_UV0[i * 2 + 1]);
        }
        var tri = new List<int>(m.m_Indices.Count);
        int cursor = 0;
        foreach (var sm in m.m_SubMeshes)
        {
            int count = (int)sm.indexCount;
            for (int i = 0; i + 2 < count && cursor + i + 2 < m.m_Indices.Count; i += 3)
            {
                int a = (int)(m.m_Indices[cursor + i] + sm.baseVertex), b = (int)(m.m_Indices[cursor + i + 1] + sm.baseVertex), c = (int)(m.m_Indices[cursor + i + 2] + sm.baseVertex);
                if (a < n && b < n && c < n) { tri.Add(a); tri.Add(b); tri.Add(c); }
            }
            cursor += count;
        }
        t.Tri = tri.ToArray();
        t.Min = lo; t.Size = hi - lo;
        return t;
    }

    // Rust PathInterpolator.Resample: redistribute the polyline to evenly spaced points (its distance
    // mapping and hermite tangents assume uniform spacing; uneven map nodes otherwise shear the mesh).
    static Vector3[] ResamplePolyline(Vector3[] pts, float spacing)
    {
        float len = 0f;
        for (int i = 0; i < pts.Length - 1; i++) len += pts[i].DistanceTo(pts[i + 1]);
        int count = Mathf.RoundToInt(len / spacing);
        if (count < 2) return pts;
        float step = len / (count - 1);
        var outPts = new List<Vector3>(count + 1) { pts[0] };
        float acc = 0f;
        for (int i = 0; i < pts.Length - 1; i++)
        {
            var a = pts[i]; var b = pts[i + 1];
            float seg = a.DistanceTo(b);
            while (acc + seg > step)
            {
                float t = (step - acc) / seg;
                a = a.Lerp(b, t);
                outPts.Add(a);
                seg -= step - acc;
                acc = 0f;
            }
            acc += seg;
        }
        if (outPts[^1].DistanceTo(pts[^1]) > step * 0.5f) outPts.Add(pts[^1]); else outPts[^1] = pts[^1];
        return outPts.ToArray();
    }

    // Rust PathInterpolator (linear + cubic hermite sampling by distance along the polyline).
    sealed class PathInterp
    {
        public readonly Vector3[] P, T; public readonly float Length, Step; public readonly bool Circular;
        public PathInterp(Vector3[] pts)
        {
            P = pts; T = new Vector3[pts.Length];
            Circular = pts[0].DistanceTo(pts[^1]) < 0.1f;
            // Central-difference tangents over a ~10 m window (Rust uses +/-1 point, but its paths are pre-smoothed;
            // raw map nodes carry small sideways jitter that otherwise twists every template segment).
            const int W = 5;
            for (int i = 0; i < pts.Length; i++)
            {
                int a = i - W, b = i + W;
                if (Circular) { a = ((a % (pts.Length - 1)) + (pts.Length - 1)) % (pts.Length - 1); b = b % (pts.Length - 1); }
                else { a = System.Math.Max(a, 0); b = System.Math.Min(b, pts.Length - 1); }
                var d = pts[b] - pts[a];
                T[i] = d.LengthSquared() > 1e-8f ? d.Normalized() : (i > 0 ? T[i - 1] : Vector3.Back);
            }
            float len = 0f;
            for (int i = 0; i < pts.Length - 1; i++) len += pts[i].DistanceTo(pts[i + 1]);
            Length = len; Step = len / pts.Length;
        }
        float Idx(float d) => Length <= 0f ? 0f : d / Length * (P.Length - 1);
        public Vector3 Point(float d)
        {
            float f = Idx(d); if (f <= 0f) return P[0]; if (f >= P.Length - 1) return P[^1];
            int i = (int)f; return P[i].Lerp(P[i + 1], f - i);
        }
        public Vector3 Tangent(float d)
        {
            float f = Idx(d); if (f <= 0f) return T[0]; if (f >= T.Length - 1) return T[^1];
            int i = (int)f; return T[i].Slerp(T[i + 1], f - i);
        }
        public Vector3 Hermite(float d)
        {
            float f = Idx(d); if (f <= 0f) return P[0]; if (f >= P.Length - 1) return P[^1];
            int i = (int)f; float s = f - i, s2 = s * s, s3 = s2 * s;
            return (2 * s3 - 3 * s2 + 1) * P[i] + (s3 - 2 * s2 + s) * (T[i] * Step) + (-2 * s3 + 3 * s2) * P[i + 1] + (s3 - s2) * (T[i + 1] * Step);
        }
    }

    // 0 = flat ribbon, 1 = road mesh, 2 = rail mesh, 3 = river mesh
    int PathMeshKind(RustBuild.MapIO.PathData pd)
    {
        string n = pd.name ?? "";
        if (n.StartsWith("Road", StringComparison.OrdinalIgnoreCase) && pd.width >= 5f && pd.hierarchy < 2) return 1;   // trails (narrow dirt) stay terrain-only
        if (n.StartsWith("Rail", StringComparison.OrdinalIgnoreCase)) return 2;
        if (n.StartsWith("River", StringComparison.OrdinalIgnoreCase)) return 3;
        return 0;
    }

    // Unity terrain height at a Unity-space point.
    float UHeight(Vector3 u) => SampleTerrain(u.X, -u.Z);

    // Returns the deformed path mesh in Godot space (null when the template is unavailable).
    ArrayMesh BuildRustPathMesh(RustBuild.MapIO.PathData pd, int kind, out GAABB bounds)
    {
        bounds = default;
        EnsurePathAssets();
        string tname = kind == 1 ? PathMeshNames[0] : kind == 2 ? PathMeshNames[1] : PathMeshNames[2];
        if (!_pathTemplates.TryGetValue(tname, out var tpl) || tpl.Tri.Length == 0 || tpl.Size.X <= 0f || tpl.Size.Z <= 0f) return null;
        var pts = new Vector3[pd.nodes.Length];
        for (int i = 0; i < pts.Length; i++) pts[i] = new Vector3(pd.nodes[i].x, pd.nodes[i].y, pd.nodes[i].z);
        if (pts.Length < 2) return null;
        pts = ResamplePolyline(pts, kind == 3 ? 4f : 2f);
        if (pts.Length < 2) return null;
        var path = new PathInterp(pts);
        if (path.Length < 1f) return null;
        bool snap = kind != 2;                       // roads and rivers sit on the terrain; rails follow the path height
        bool snapEnds = !path.Circular;
        float normalSmoothing = kind == 3 ? 0.1f : 0f;
        float scale = pd.width / tpl.Size.X;
        int segs = Mathf.Max(1, (int)(path.Length / (scale * tpl.Size.Z)));
        if (segs > 6000) segs = 6000;
        float segLen = path.Length / segs;
        float baseRadius = pd.width * 0.5f;
        int nv = tpl.V.Length;
        var verts = new Vector3[segs * nv]; var norms = new Vector3[segs * nv]; var uvs = new Vector2[segs * nv];
        var idx = new int[segs * tpl.Tri.Length];
        Vector3 lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), hi = -lo;
        for (int k = 0; k < segs; k++)
        {
            float d0 = k * segLen;
            int vb = k * nv;
            for (int m = 0; m < nv; m++)
            {
                var v = tpl.V[m];
                float tx = (v.X - tpl.Min.X) / tpl.Size.X;
                float dy = v.Y - tpl.Min.Y;
                float tz = (v.Z - tpl.Min.Z) / tpl.Size.Z;
                float dist = d0 + tz * segLen;
                var p = pd.spline ? path.Hermite(dist) : path.Point(dist);
                var tan = path.Tangent(dist);
                var flat = new Vector3(tan.X, 0f, tan.Z);
                flat = flat.LengthSquared() > 1e-8f ? flat.Normalized() : Vector3.Back;
                var side = new Vector3(flat.Z, 0f, -flat.X);                 // Unity Quaternion.Euler(0,90,0) * flat
                var up = tan.Cross(side);                                      // Unity Vector3.Cross(tangent, side)
                if (up.LengthSquared() < 1e-8f) up = Vector3.Up; else up = up.Normalized();
                float radius = baseRadius * Mathf.Lerp(1f, pd.randomScale <= 0f ? 1f : pd.randomScale, SimplexUnsigned1(dist * 0.005f));
                var left = p - side * radius; var right = p + side * radius;
                if (snap) { left.Y = UHeight(left); right.Y = UHeight(right); }
                left += up * pd.meshOffset; right += up * pd.meshOffset;
                var outV = left.Lerp(right, tx);
                if ((snapEnds && snap && dist < 0.1f) || (snapEnds && snap && dist > path.Length - 0.1f)) outV.Y = UHeight(outV);
                else outV.Y += dy;
                // Rust flattens the terrain under roads/rails before meshing; on unflattened ground keep every vertex
                // above the terrain at its own position so the ground never pokes through the deck.
                if (snap) outV.Y = Mathf.Max(outV.Y, UHeight(outV) + 0.06f + dy);
                // template normal rotated by LookRotation(flat, up): right = up x forward, up' = forward x right
                var fwd = flat; var rgt = up.Cross(fwd).Normalized(); var up2 = fwd.Cross(rgt);
                var tn = tpl.N[m];
                var nrm = rgt * tn.X + up2 * tn.Y + fwd * tn.Z;
                if (normalSmoothing > 0f) nrm = nrm.Slerp(Vector3.Up, normalSmoothing);
                var g = new Vector3(outV.X, outV.Y + 0.02f, -outV.Z);       // tiny lift against terrain z-fighting
                verts[vb + m] = g;
                norms[vb + m] = new Vector3(nrm.X, nrm.Y, -nrm.Z).Normalized();
                uvs[vb + m] = tpl.UV[m];
                lo = new Vector3(Mathf.Min(lo.X, g.X), Mathf.Min(lo.Y, g.Y), Mathf.Min(lo.Z, g.Z));
                hi = new Vector3(Mathf.Max(hi.X, g.X), Mathf.Max(hi.Y, g.Y), Mathf.Max(hi.Z, g.Z));
            }
            int ib = k * tpl.Tri.Length;
            for (int q = 0; q < tpl.Tri.Length; q++) idx[ib + q] = vb + tpl.Tri[q];
        }
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts;
        arr[(int)Mesh.ArrayType.Normal] = norms;
        arr[(int)Mesh.ArrayType.TexUV] = uvs;
        arr[(int)Mesh.ArrayType.Index] = idx;
        var am = new ArrayMesh();
        am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        bounds = new GAABB(lo, hi - lo);
        return am;
    }

    // Smooth 1D noise in [0,1] standing in for Rust's Noise.SimplexUnsigned (only modulates width by RandomScale).
    static float SimplexUnsigned1(float x)
    {
        float i = Mathf.Floor(x), f = x - i;
        float h(float n) { float s = Mathf.Sin(n * 127.1f) * 43758.5453f; return s - Mathf.Floor(s); }
        float u = f * f * (3f - 2f * f);
        return Mathf.Lerp(h(i), h(i + 1f), u);
    }

    // Material for a path mesh kind (shared; selection uses an overlay, not a tint).
    Godot.Material PathMeshMaterial(int kind)
    {
        if (kind == 3)
        {
            if (_nwActive && _nwRiverMat != null) return _nwRiverMat;   // NativeWater.cs
            if (_riverMat == null)
            {
                _riverMat = MakeWaterMaterial(false);
                // river meshes sit just above their bed: keep foam to the very edges and tint by colour, not depth
                (_riverMat as ShaderMaterial)?.SetShaderParameter("foam_amount", 0.0f);
                (_riverMat as ShaderMaterial)?.SetShaderParameter("depth_fade", 2.5f);
                (_riverMat as ShaderMaterial)?.SetShaderParameter("shore_fade", 0.0f);
            }
            return _riverMat;
        }
        string key = kind == 1 ? PathMatNames[0] : PathMatNames[1];
        return _pathMaterials.TryGetValue(key, out var m) ? m : null;
    }
    Godot.Material _riverMat;
    bool IsPathMeshMaterial(Godot.Material m) => m != null && (m == _riverMat || m == _nwRiverMat || _pathMaterials.ContainsValue(m) || _pathBiomeMats.Contains(m));

    // One entry point for every path renderer: Rust mesh when available, flat ribbon otherwise.
    ArrayMesh BuildPathMesh(RustBuild.MapIO.PathData pd, out GAABB bounds, out Godot.Material mat)
    {
        if (IsTrailPath(pd)) return BuildTrailGhost(pd, out bounds, out mat);   // TrailPaths.cs: trails have no mesh, only splat
        int kind = PathMeshKind(pd);
        if (kind != 0)
        {
            var am = BuildRustPathMesh2(pd, kind, out bounds);   // PathMesh.cs
            mat = PathBiomeMaterial(PathMeshMaterialFor(kind, pd), pd);   // PathMesh.cs: road_asphalt_2 above 10 m
            if (am != null && mat != null) return am;
        }
        mat = null;
        return BuildRibbon(pd, out bounds);
    }

    Godot.Material RibbonMaterial(RustBuild.MapIO.PathData pd)
        => TexturedRoad(pd) ? _roadMat.Duplicate() as StandardMaterial3D
           : new StandardMaterial3D { AlbedoColor = PathColor(pd.name), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, CullMode = BaseMaterial3D.CullModeEnum.Disabled };

    bool TexturedRoad(RustBuild.MapIO.PathData pd)
        => _roadMat != null && pd.name != null && pd.name.StartsWith("Road");

    void RenderPaths(WorldData w)
    {
        EnsureRoadMaterial();
        _pathCount = 0;
        _pathsRoot = new Node3D { Name = "Paths" };
        world.AddChild(_pathsRoot);
        if (w.paths == null) return;
        int pieces = 0;
        PathGeomPrepare(w.paths);   // PathMesh.cs: the geometry on worker threads
        for (int pi = 0; pi < w.paths.Count; pi++)
        {
            var pd = w.paths[pi];
            if (pd.nodes == null || pd.nodes.Length < 2) continue;
            _pathPieces = null; _pathPiecesOn = true;
            ArrayMesh am; GAABB bounds; Godot.Material mat;
            try { am = BuildPathMesh(pd, out bounds, out mat); } finally { _pathPiecesOn = false; }
            if (am == null) continue;
            mat ??= RibbonMaterial(pd);
            var mi = new MeshInstance3D
            {
                Name = $"Path_{pd.name}_{_pathCount}",
                Mesh = am,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            _pathsRoot.AddChild(mi);
            var pv = new PathViz { Data = pd, Mesh = mi, Index = pi, Bounds = bounds };
            _pathVizes.Add(pv);
            if (_pathPieces is { } geom)   // PathPieces.cs: a road or railway, in pieces
            {
                _pathPieces = null;
                int cut = PathCut(mi, geom, PathMeshKind(pd));
                if (cut == 0) { mi.Mesh = null; PathWhole(pv); }
                pieces += cut;
            }
            _pathCount++;
        }
        _pathPre = null;
        GD.Print($"paths: rendered={_pathCount} of {w.paths.Count}, roads and rails in {pieces} pieces");
    }

    // Densify control nodes, snap Y to terrain, build a triangle-strip ribbon mesh. Returns the mesh
    // and the merged world AABB (used for ribbon picking). Godot pos = (-x, terrainY+lift, z).
    ArrayMesh BuildRibbon(RustBuild.MapIO.PathData pd, out GAABB bounds)
    {
        bounds = default;
        var cl = RibbonCenterline(pd, 0.25f + pd.meshOffset);   // PathMesh.cs: game spline + rendered-terrain height
        if (cl.Count < 2) return null;

        float half = Mathf.Max(0.5f, pd.width * 0.5f);
        bool tex = TexturedRoad(pd);
        var verts = new Vector3[cl.Count * 2];
        Vector2[] uvs = tex ? new Vector2[cl.Count * 2] : null;
        Vector3[] norms = tex ? new Vector3[cl.Count * 2] : null;
        var idx = new List<int>((cl.Count - 1) * 6);
        bool any = false; Vector3 lo = default, hi = default;
        float arc = 0f;
        for (int i = 0; i < cl.Count; i++)
        {
            if (i > 0) arc += new Vector2(cl[i].X - cl[i - 1].X, cl[i].Z - cl[i - 1].Z).Length();
            Vector3 fwd = i == 0 ? cl[1] - cl[0] : (i == cl.Count - 1 ? cl[i] - cl[i - 1] : cl[i + 1] - cl[i - 1]);
            fwd.Y = 0f;
            fwd = fwd.LengthSquared() > 1e-6f ? fwd.Normalized() : Vector3.Right;
            Vector3 perp = Vector3.Up.Cross(fwd) * half;
            verts[i * 2] = cl[i] + perp;
            verts[i * 2 + 1] = cl[i] - perp;
            if (tex)
            {
                // arc-length tiling every RoadTileLen metres, wrapped, then baked through the
                // material's atlas-band TexEnv transform (v' = v*scale + offset)
                float v = arc / RoadTileLen; v -= Mathf.Floor(v);
                float vv = v * _roadUvScale.Y + _roadUvOffset.Y;
                uvs[i * 2] = new Vector2(_roadUvScale.X + _roadUvOffset.X, vv);
                uvs[i * 2 + 1] = new Vector2(_roadUvOffset.X, vv);
                Vector3 nrm = fwd.Cross(Vector3.Up.Cross(fwd));
                if (nrm.LengthSquared() > 1e-6f) nrm = nrm.Normalized(); else nrm = Vector3.Up;
                norms[i * 2] = norms[i * 2 + 1] = nrm;
            }
            foreach (var v2 in new[] { verts[i * 2], verts[i * 2 + 1] })
            {
                if (!any) { lo = v2; hi = v2; any = true; } else { lo = VMin(lo, v2); hi = VMax(hi, v2); }
            }
        }
        for (int i = 0; i < cl.Count - 1; i++)
        {
            int l0 = i * 2, r0 = i * 2 + 1, l1 = (i + 1) * 2, r1 = (i + 1) * 2 + 1;
            idx.Add(l0); idx.Add(l1); idx.Add(r1);
            idx.Add(l0); idx.Add(r1); idx.Add(r0);
        }
        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts;
        arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
        if (tex)
        {
            arr[(int)Mesh.ArrayType.TexUV] = uvs;
            arr[(int)Mesh.ArrayType.Normal] = norms;
        }
        var am = new ArrayMesh();
        am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        bounds = new GAABB(lo, hi - lo);
        return am;
    }

    // Render + EDIT entity-blob-stored paths (ocean/cargo lanes + Bradley APC routes) that are NOT in PathData.paths.
    // These live as XML blobs (identifiers recovered via BlobCrypto); they become PathViz entries (BlobKind 1/2) so the
    // standard select/drag-node machinery edits them; SaveTo writes the XML back (oceanpathpoints / bradleypathpoints).
    void RenderBlobPaths(WorldData w)
    {
        if (_pathsRoot == null) return;
        int ocean = 0, apc = 0;
        foreach (var m in w.maps)
        {
            string id = BlobCrypto.DecryptName(m.name, _loadedPrefabCount);
            if (id == null || m.data == null) continue;
            XDocument doc;
            try { doc = XDocument.Parse(System.Text.Encoding.UTF8.GetString(m.data)); } catch { continue; }
            if (id == "oceanpathpoints")
            {
                var vd = doc.Root?.Element("vectorData");
                if (vd == null) continue;
                var nodes = ParseVectorDataListToVD(vd);
                if (nodes.Count >= 2)
                {
                    _oceanViz = AddBlobPathViz(new RustBuild.MapIO.PathData { name = "Ocean path", spline = true, width = 6f, nodes = nodes.ToArray() }, 1, null, -1);
                    _oceanMapData = m; ocean++;
                }
            }
            else if (id == "bradleypathpoints")
            {
                int ix = 0;
                foreach (var p in doc.Root?.Element("paths")?.Elements("SerializedAPCPath") ?? Enumerable.Empty<XElement>())
                {
                    var nodesEl = p.Element("nodes");
                    if (nodesEl != null)
                    {
                        var nodes = ParseVectorDataListToVD(nodesEl);
                        if (nodes.Count >= 2)
                        {
                            _apcVizes.Add(AddBlobPathViz(new RustBuild.MapIO.PathData { name = $"APC path {ix}", spline = true, width = 3f, nodes = nodes.ToArray() }, 2, p.Element("interestNodes"), ix));
                            _apcMapData = m; apc++;
                        }
                    }
                    ix++;
                }
            }
        }
        _blobPathCount = ocean + apc;
        GD.Print($"[blobpaths] ocean={ocean} apc={apc}");
    }

    // XML <VectorData> list → Unity-space VectorData list (PathData convention; NodeWorldPos mirrors X)
    List<RustBuild.MapIO.VectorData> ParseVectorDataListToVD(XElement container)
    {
        var list = new List<RustBuild.MapIO.VectorData>();
        foreach (var v in container.Elements("VectorData"))
            list.Add(new RustBuild.MapIO.VectorData(ParseF(v.Element("x")?.Value), ParseF(v.Element("y")?.Value), ParseF(v.Element("z")?.Value)));
        return list;
    }

    PathViz AddBlobPathViz(RustBuild.MapIO.PathData pd, int kind, XElement interestRaw, int apcIx)
    {
        var col = kind == 1 ? new Color(0.15f, 0.55f, 0.78f) : new Color(0.85f, 0.45f, 0.15f);
        var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = col };
        mat.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
        var mi = new MeshInstance3D { MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _pathsRoot.AddChild(mi);
        var pv = new PathViz { Data = pd, Mesh = mi, Index = -2, BlobKind = kind, InterestNodesRaw = interestRaw, ApcIndex = apcIx };
        RebuildPathViz(pv);
        _pathVizes.Add(pv);
        return pv;
    }

    // rebuild the oceanpathpoints XML from the edited node list (XmlSerializer layout, floats shortest-round-trip like XmlSerializer)
    byte[] BuildOceanXml()
    {
        var root = new XElement("SerializedPathList",
            new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"),
            new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"),
            new XElement("vectorData", _oceanViz.Data.nodes.Select(VdEl)));
        return XmlToBytes(new XDocument(new XDeclaration("1.0", null, null), root));
    }

    byte[] BuildApcXml()
    {
        var root = new XElement("SerializedAPCPathList",
            new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"),
            new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"));
        var paths = new XElement("paths");
        foreach (var pv in _apcVizes)
        {
            var e = new XElement("SerializedAPCPath", new XElement("nodes", pv.Data.nodes.Select(VdEl)));
            if (pv.InterestNodesRaw != null) e.Add(new XElement(pv.InterestNodesRaw)); // pass-through, never edited here
            paths.Add(e);
        }
        root.Add(paths);
        return XmlToBytes(new XDocument(new XDeclaration("1.0", null, null), root));
    }

    XElement VdEl(RustBuild.MapIO.VectorData n) => new XElement("VectorData",
        new XElement("x", n.x.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        new XElement("y", n.y.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        new XElement("z", n.z.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    static byte[] XmlToBytes(XDocument doc)
    {
        var settings = new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = true, IndentChars = "  ", CloseOutput = false };
        using var ms = new System.IO.MemoryStream();
        using (var xw = System.Xml.XmlWriter.Create(ms, settings)) doc.Save(xw);
        return ms.ToArray();
    }

}
