using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using ASM = AssetStudio.Mesh;
using UTransform = AssetStudio.Transform;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GAABB = Godot.Aabb;
using GQuat = Godot.Quaternion;
using Color = Godot.Color;

namespace RustBuild;

// Cave generator, part 2: rocks around the entrances and the exposure check.
// Entrance rocks: the game's cave monuments (autospawn/monument/cave/*) hide the edge of the terrain hole round each
// sinkhole with rock formations (rock_ledge_a, rock_formation_huge_a..e / large_b..d, cliff_tall_a/c). The monuments
// are flattened in the bundles, so each rock is a child named like its prefab. Their placement relative to the
// cave_entrance_a/b piece is read from the monuments and reused (one monument's set per entrance, by seed): the same
// rocks, scale and tilt. Rocks that would cut into another cave piece are left out; floating ones are lowered onto
// the ground. Biome variants follow the ground like any rock prefab.
// Exposure check: the top of every cave piece's rock shell (on a 1 m grid) against the terrain height and the alpha
// map. Ceiling above the ground, less than MinCover metres of ground over it, or a terrain hole over it (away from
// the entrance mouths) is a spot a player could see or fall into the cave.
public partial class Main
{
    static readonly string[] CvCaveMonuments = { "cave_small_easy", "cave_small_medium", "cave_small_hard", "cave_medium_easy", "cave_medium_medium", "cave_medium_hard",
                                                 "cave_large_medium", "cave_large_hard", "cave_large_sewers_hard" };
    sealed class CvRockT { public string Path; public Transform3D Rel; public string From; }   // Unity space, relative to the entrance piece pivot
    Dictionary<string, List<List<CvRockT>>> _cvRockTpl;
    Dictionary<string, string> _cvRockPaths;
    readonly Dictionary<string, GAABB?> _cvBoxCache = new();
    CvSettings _cvLastSettings; int _cvLastUndo = -1;

    static float CvHoleInset(float mps) => 0.35f + 0.75f * mps;
    const float CvRimBand = 2.5f;

    // horizontal distance to the rim loop (Unity XZ) and the rim's height at the nearest point
    static (float d, float y) CvRimNearest(List<Vector3> loop, Vector2 u)
    {
        float bd = float.MaxValue, by = 0;
        for (int i = 0; i < loop.Count; i++)
        {
            var a = loop[i]; var b = loop[(i + 1) % loop.Count];
            var a2 = new Vector2(a.X, a.Z); var ab = new Vector2(b.X, b.Z) - a2; float l2 = ab.LengthSquared();
            float t = l2 < 1e-6f ? 0 : Mathf.Clamp((u - a2).Dot(ab) / l2, 0, 1);
            float d = (a2 + ab * t - u).Length();
            if (d < bd) { bd = d; by = Mathf.Lerp(a.Y, b.Y, t); }
        }
        return (bd, by);
    }

    static bool CvInPoly(List<Vector2> poly, Vector2 p)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var a = poly[i]; var b = poly[j];
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }
    static float CvPolyDist(List<Vector2> poly, Vector2 p)
    {
        float d = float.MaxValue;
        for (int i = 0; i < poly.Count; i++) d = Mathf.Min(d, CvSegDist(p, poly[i], poly[(i + 1) % poly.Count]));
        return d;
    }

    static Transform3D CvUnityXf(UTransform t)
    {
        var q = t.m_LocalRotation; var p = t.m_LocalPosition; var s = t.m_LocalScale;
        return new Transform3D(new Basis(new GQuat(q.X, q.Y, q.Z, q.W).Normalized()).ScaledLocal(new Vector3(s.X, s.Y, s.Z)), new Vector3(p.X, p.Y, p.Z));
    }

    static string CvBaseName(string n) { int k = n.IndexOf(" ("); return k > 0 ? n[..k] : n; }

    // rock sets round each entrance piece, read from the game's cave monuments
    List<List<CvRockT>> CvRockTemplates(string entrance)
    {
        if (_cvRockTpl == null && bundles != null && pool != null)
        {
            _cvRockTpl = new(); _cvRockPaths = new();
            foreach (var p in pool.Paths)
            {
                if (!p.EndsWith(".prefab") || !(p.StartsWith("assets/content/nature/") || p.StartsWith("assets/bundled/prefabs/autospawn/decor/"))) continue;
                var n = System.IO.Path.GetFileNameWithoutExtension(p);
                if (!n.StartsWith("rock_") && !n.StartsWith("cliff_")) continue;
                if (!_cvRockPaths.TryGetValue(n, out var have) || (p.StartsWith("assets/content/") && !have.StartsWith("assets/content/"))) _cvRockPaths[n] = p;
            }
            var biome = new System.Text.RegularExpressions.Regex("_(temperate|arctic|arid|tundra|snow|lod\\d|shadowproxy)$");
            foreach (var mn in CvCaveMonuments)
            {
                var go = ResolveDataGo("assets/bundled/prefabs/autospawn/monument/cave/" + mn + ".prefab");
                if (go == null) continue;
                go.EnsureLinks();
                var kids = new List<(string name, Transform3D xf)>();
                foreach (var cr in go.m_Transform.m_Children)
                    if (cr.TryGet(out UTransform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg) && cg.m_IsActive) kids.Add((CvBaseName(cg.m_Name), CvUnityXf(ct)));
                foreach (var (en, exf) in kids.Where(k => CvEntrancePieces.Contains(k.name)))
                {
                    var pc = CvGet(en);
                    if (pc?.Mouth == null) continue;
                    var mouth = exf * pc.Mouth.C; float rad = pc.Mouth.W * 0.5f;
                    var inv = exf.AffineInverse();
                    var tpl = new List<CvRockT>(); var seen = new HashSet<(string, int, int, int)>();
                    foreach (var (rn, rxf) in kids)
                    {
                        if (biome.IsMatch(rn) || !_cvRockPaths.TryGetValue(rn, out var path)) continue;
                        var o = rxf.Origin;
                        if (new Vector2(o.X - mouth.X, o.Z - mouth.Z).Length() > rad + 10f || o.Y < mouth.Y - 18f) continue;
                        if (!seen.Add((rn, Mathf.RoundToInt(o.X * 10), Mathf.RoundToInt(o.Y * 10), Mathf.RoundToInt(o.Z * 10)))) continue;
                        tpl.Add(new CvRockT { Path = path, Rel = inv * rxf, From = mn });
                    }
                    if (tpl.Count == 0) continue;
                    (_cvRockTpl.TryGetValue(en, out var l) ? l : _cvRockTpl[en] = new()).Add(tpl);
                }
            }
        }
        return _cvRockTpl != null && _cvRockTpl.TryGetValue(entrance, out var r) ? r : new();
    }

    // Unity-local bounds of a prefab's active, enabled meshes
    GAABB? CvPrefabBox(string path)
    {
        if (_cvBoxCache.TryGetValue(path, out var have)) return have;
        var go = ResolveDataGo(path);
        Vector3 mn = new(float.MaxValue, float.MaxValue, float.MaxValue), mx = -mn; bool any = false;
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
                for (int i = 0; i < n; i += 3) { var p = xf * new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]); mn = mn.Min(p); mx = mx.Max(p); any = true; }
            }
            if (t != null) foreach (var cr in t.m_Children) if (cr.TryGet(out UTransform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, xf, d + 1);
        }
        if (go != null) Walk(go, Transform3D.Identity, 0);
        GAABB? r = any ? new GAABB(mn, mx - mn) : null;
        _cvBoxCache[path] = r;
        return r;
    }

    static GAABB CvXfBox(Transform3D xf, GAABB b)
    {
        Vector3 mn = new(float.MaxValue, float.MaxValue, float.MaxValue), mx = -mn;
        for (int c = 0; c < 8; c++)
        {
            var p = xf * new Vector3((c & 1) == 0 ? b.Position.X : b.End.X, (c & 2) == 0 ? b.Position.Y : b.End.Y, (c & 4) == 0 ? b.Position.Z : b.End.Z);
            mn = mn.Min(p); mx = mx.Max(p);
        }
        return new GAABB(mn, mx - mn);
    }

    // rocks for every entrance of a plan (call after the terrain is fitted: they are set on the current ground)
    List<DgItem> CvPlanRocks(CvPlan plan, CvSettings s)
    {
        var res = new List<DgItem>();
        var rnd = new System.Random(s.Seed * 9176 + 5);
        var boxes = plan.Items.Select(i => CvRotBox(i.P.Bb, i.K, i.It.Pos).Grow(-1f)).ToList();
        for (int ii = 0; ii < plan.Items.Count; ii++)
        {
            var it = plan.Items[ii];
            if (it.Kind != "entrance" || it.P.Mouth == null) continue;
            var tpls = CvRockTemplates(it.P.Name);
            if (tpls.Count == 0) continue;
            var tpl = tpls[rnd.Next(tpls.Count)];
            var pxf = new Transform3D(new Basis(DgUnityYaw(it.K * 90)), it.It.Pos);
            var loop = it.P.Mouth.Loop?.Select(p => pxf * p).ToList();
            foreach (var r in tpl)
            {
                var lb = CvPrefabBox(r.Path);
                if (lb == null) continue;
                var w = pxf * r.Rel;
                var box = CvXfBox(w, lb.Value);
                if (loop != null)
                {   // gen41: the monuments shape their ground to the rim; round a sunk sinkhole the ground rises away from it, so each rock
                    // keeps its height over the rim height at its spot relative to the ground there (else the outer ones end up buried)
                    var bc = box.GetCenter();
                    float up = SampleTerrain(bc.X, -bc.Z) - CvRimNearest(loop, new Vector2(bc.X, bc.Z)).y;
                    if (up > 0.05f) { w.Origin += new Vector3(0, up, 0); box = CvXfBox(w, lb.Value); }
                }
                // the core of the rock must stay out of the other cave pieces (it would show inside a tunnel)
                var core = new GAABB(box.GetCenter() - box.Size * 0.3f, box.Size * 0.6f);
                bool hit = false;
                for (int j = 0; j < boxes.Count && !hit; j++) if (j != ii && boxes[j].Intersects(core)) hit = true;
                if (hit) continue;
                // ground under the footprint: no floating rock (the monuments sit on their own shaped ground)
                var c = box.GetCenter();
                float gMin = float.MaxValue;
                foreach (var (fx, fz) in new[] { (0.5f, 0.5f), (0.2f, 0.2f), (0.8f, 0.2f), (0.2f, 0.8f), (0.8f, 0.8f) })
                    gMin = Mathf.Min(gMin, SampleTerrain(box.Position.X + box.Size.X * fx, -(box.Position.Z + box.Size.Z * fz)));
                float sink = 0.4f;
                if (box.Position.Y > gMin - sink) w.Origin -= new Vector3(0, box.Position.Y - (gMin - sink), 0);
                float top = CvXfBox(w, lb.Value).End.Y;
                if (top < SampleTerrain(c.X, -c.Z) + 0.3f) continue;   // buried: nothing to show
                res.Add(new DgItem { Path = r.Path, Pos = w.Origin, URot = w.Basis.GetRotationQuaternion(), Scale = w.Basis.Scale, Cell = it.It.Cell });
            }
        }
        return res;
    }

    // ---------------- exposure check ----------------
    public sealed class CvSpot { public Vector3 G; public string Kind; public float Value; public int Samples; public float Top, Ground; public List<Vector3> Pts = new(); }
    readonly Dictionary<string, List<Vector3>> _cvTopCache = new();
    List<CvSpot> _cvSpots = new();
    MeshInstance3D _cvSpotMesh; Node3D _cvSpotLabels;

    // top of a cave piece's rock shell: highest shell point per 1 m cell (Unity local)
    List<Vector3> CvTopSamples(string path)
    {
        if (_cvTopCache.TryGetValue(path, out var have)) return have;
        var res = new List<Vector3>();
        var go = ResolveDataGo(path);
        var (m, xf, _) = go == null ? (null, Transform3D.Identity, null) : CvShell(go);
        if (m?.m_Vertices != null && m.m_Indices != null)
        {
            var v = m.m_Vertices; int n = m.m_VertexCount;
            var top = new Dictionary<(int, int), Vector3>();
            void Add(Vector3 p) { var k = (Mathf.FloorToInt(p.X), Mathf.FloorToInt(p.Z)); if (!top.TryGetValue(k, out var t) || p.Y > t.Y) top[k] = p; }
            Vector3 V(int i) => xf * new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]);
            int cursor = 0;
            foreach (var sm in m.m_SubMeshes)
            {
                int count = (int)sm.indexCount, bv = (int)sm.baseVertex;
                if (sm.topology == GfxPrimitiveType.Triangles && cursor + count <= m.m_Indices.Count)
                    for (int i = 0; i + 2 < count; i += 3)
                    {
                        int a = (int)m.m_Indices[cursor + i] + bv, b = (int)m.m_Indices[cursor + i + 1] + bv, c = (int)m.m_Indices[cursor + i + 2] + bv;
                        if ((uint)a >= (uint)n || (uint)b >= (uint)n || (uint)c >= (uint)n) continue;
                        Vector3 pa = V(a), pb = V(b), pc = V(c);
                        Add(pa); Add(pb); Add(pc); Add((pa + pb + pc) / 3f); Add((pa + pb) * 0.5f); Add((pb + pc) * 0.5f); Add((pc + pa) * 0.5f);
                    }
                cursor += count;
            }
            res = top.Values.ToList();
        }
        _cvTopCache[path] = res;
        return res;
    }

    // Godot-space XZ polygons of every entrance mouth on the map (expected openings)
    List<List<Vector2>> CvMouthZones(IEnumerable<Inst> pieces)
    {
        var zones = new List<List<Vector2>>();
        foreach (var ins in pieces)
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(InstPath(ins) ?? "");
            if (!CvEntrancePieces.Contains(name)) continue;
            var pc = CvGet(name);
            if (pc?.Mouth == null) continue;
            var gx = ins.Node.GlobalTransform;
            var pts = (pc.Mouth.Loop ?? pc.Mouth.Pts).Select(p => { var g = gx * new Vector3(p.X, p.Y, -p.Z); return new Vector2(g.X, g.Z); }).ToList();
            zones.Add(CvHull(pts));
        }
        return zones;
    }

    // all cave pieces on the map vs the terrain; returns the spots (also kept for the markers / fixes)
    async Task<List<CvSpot>> CvCheckExposure(float minCover, bool ui)
    {
        var spots = new List<CvSpot>();
        if (world == null || bundles == null) return spots;
        var pieces = instances.Where(i => InstAlive(i) && (InstPath(i) ?? "").StartsWith(CvRoot)).ToList();
        var zones = CvMouthZones(pieces);
        bool InMouth(Vector2 p) => zones.Any(z => CvInPoly(z, p) || CvPolyDist(z, p) < 3f);
        var bad = new List<(Vector3 g, string kind, float val, float top, float ground)>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var ins in pieces)
        {
            var tops = CvTopSamples(InstPath(ins));
            var gx = ins.Node.GlobalTransform;
            foreach (var t in tops)
            {
                var g = gx * new Vector3(t.X, t.Y, -t.Z);
                var p2 = new Vector2(g.X, g.Z);
                float ground = SampleTerrain(g.X, g.Z);
                bool hole = AlphaAt(g.X, g.Z) < 128;
                float cover = ground - g.Y;
                if (!hole && cover >= minCover) continue;
                if (InMouth(p2)) continue;
                if (hole) bad.Add((g, "hole", cover, g.Y, ground));
                else if (cover < 0) bad.Add((g, "above", -cover, g.Y, ground));
                else bad.Add((g, "thin", cover, g.Y, ground));
            }
            if (ui && sw.ElapsedMilliseconds > 12) { await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); sw.Restart(); }
        }
        // spots: the worst sample left and every flagged sample within 8 m of it (holes first, then highest ceiling / thinnest ground)
        if (bad.Count > 20000) { int k = bad.Count / 20000 + 1; bad = bad.Where((x, i) => i % k == 0).ToList(); }
        var left = bad.OrderBy(x => x.kind == "hole" ? 0 : 1).ThenBy(x => x.ground - x.top).ToList();
        while (left.Count > 0)
        {
            var seed = left[0];
            var grp = left.Where(x => new Vector2(x.g.X - seed.g.X, x.g.Z - seed.g.Z).Length() < 8f).ToList();
            left = left.Except(grp).ToList();
            if (ui && sw.ElapsedMilliseconds > 12) { await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); sw.Restart(); }
            string kind = grp.Any(x => x.kind == "hole") ? "hole" : grp.Any(x => x.kind == "above") ? "above" : "thin";
            var main = grp.Where(x => x.kind == kind).ToList();
            float val = kind == "thin" ? main.Min(x => x.val) : main.Max(x => x.val);
            var c = grp.Aggregate(Vector3.Zero, (a, x) => a + x.g) / grp.Count;
            spots.Add(new CvSpot { G = new Vector3(c.X, SampleTerrain(c.X, c.Z), c.Z), Kind = kind, Value = val, Samples = grp.Count, Top = grp.Max(x => x.top), Ground = grp.Min(x => x.ground), Pts = grp.Select(x => x.g).ToList() });
        }
        spots = spots.OrderBy(sp => sp.Kind == "hole" ? 0 : sp.Kind == "above" ? 1 : 2).ThenByDescending(sp => sp.Kind == "thin" ? -sp.Value : sp.Value).ToList();
        _cvSpots = spots;
        CvDrawSpots();
        return spots;
    }

    static string CvSpotText(CvSpot sp) => sp.Kind switch
    {
        "hole" => "terrain hole over the cave — players fall in",
        "above" => $"cave pokes {sp.Value:0.0} m out of the ground",
        _ => $"only {sp.Value:0.0} m of ground over the cave",
    };

    void CvClearSpots()
    {
        if (_cvSpotMesh != null && GodotObject.IsInstanceValid(_cvSpotMesh)) _cvSpotMesh.QueueFree();
        if (_cvSpotLabels != null && GodotObject.IsInstanceValid(_cvSpotLabels)) _cvSpotLabels.QueueFree();
        _cvSpotMesh = null; _cvSpotLabels = null;
    }

    // red beams + rings at the spots, numbered, drawn through the terrain
    void CvDrawSpots()
    {
        CvClearSpots();
        if (_cvSpots.Count == 0) return;
        var im = new ImmediateMesh();
        im.SurfaceBegin(Godot.Mesh.PrimitiveType.Triangles);
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Color col) { im.SurfaceSetColor(col); im.SurfaceAddVertex(a); im.SurfaceAddVertex(b); im.SurfaceAddVertex(c); im.SurfaceAddVertex(a); im.SurfaceAddVertex(c); im.SurfaceAddVertex(d); }
        _cvSpotLabels = new Node3D { Name = "CaveExposureLabels" };
        int n = 0;
        foreach (var sp in _cvSpots)
        {
            n++;
            var col = sp.Kind == "thin" ? new Color(1f, 0.55f, 0.1f, 0.85f) : new Color(1f, 0.12f, 0.1f, 0.9f);
            var g = sp.G; float h = 12f, w = 0.4f;
            Quad(g + new Vector3(-w, 0, 0), g + new Vector3(w, 0, 0), g + new Vector3(w, h, 0), g + new Vector3(-w, h, 0), col);
            Quad(g + new Vector3(0, 0, -w), g + new Vector3(0, 0, w), g + new Vector3(0, h, w), g + new Vector3(0, h, -w), col);
            float rad = Mathf.Max(2f, sp.Pts.Max(p => new Vector2(p.X - g.X, p.Z - g.Z).Length()) + 1f);
            for (int i = 0; i < 24; i++)
            {
                float a0 = i * Mathf.Tau / 24, a1 = (i + 1) * Mathf.Tau / 24;
                Vector3 P(float a, float r) { var x = g.X + Mathf.Cos(a) * r; var z = g.Z + Mathf.Sin(a) * r; return new Vector3(x, SampleTerrain(x, z) + 0.3f, z); }
                Quad(P(a0, rad - 0.4f), P(a1, rad - 0.4f), P(a1, rad + 0.4f), P(a0, rad + 0.4f), col);
            }
            var lbl = new Label3D { Text = $"{n}", Position = g + new Vector3(0, h + 1.5f, 0), Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = true, FontSize = 96, PixelSize = 0.02f, Modulate = col, OutlineSize = 12, RenderPriority = 12, FixedSize = false };
            _cvSpotLabels.AddChild(lbl);
        }
        im.SurfaceEnd();
        var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 11 };
        _cvSpotMesh = new MeshInstance3D { Name = "CaveExposure", Mesh = im, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        AddChild(_cvSpotMesh); AddChild(_cvSpotLabels);
    }

    public void CvGoToSpot(int i)
    {
        if (i < 0 || i >= _cvSpots.Count || _cam == null) return;
        var g = _cvSpots[i].G;
        FocusEntity(g, 12f);
    }

    // raise the ground over the spots to MinCover + 0.5 m above the cave top and close terrain holes there; one undo step
    string CvRaiseTerrain(IEnumerable<CvSpot> spots, float minCover)
    {
        if (_heightRaw == null) return "no terrain";
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        const float inner = 2.5f, fall = 8f;
        var want = new Dictionary<int, float>();
        var holePts = new List<Vector3>();
        foreach (var sp in spots)
            foreach (var p in sp.Pts)
            {
                float target = p.Y + minCover + 0.5f;
                int c0 = System.Math.Max(0, (int)((p.X - inner - fall + half) / mps)), c1 = System.Math.Min(res - 1, (int)((p.X + inner + fall + half) / mps) + 1);
                int r0 = System.Math.Max(0, (int)((p.Z - inner - fall + half) / mps)), r1 = System.Math.Min(res - 1, (int)((p.Z + inner + fall + half) / mps) + 1);
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        float d = new Vector2(-half + c * mps - p.X, -half + r * mps - p.Z).Length();
                        if (d >= inner + fall) continue;
                        float t = d <= inner ? 1f : 1f - (d - inner) / fall; t = t * t * (3 - 2 * t);
                        int i = r * res + c;
                        float cur = YOff + _heightRaw[i] / 32766f * MaxH;
                        float nv = Mathf.Lerp(cur, Mathf.Max(cur, target), t);
                        if (nv > cur + 0.01f && (!want.TryGetValue(i, out var w) || nv > w)) want[i] = nv;
                    }
                if (sp.Kind == "hole") holePts.Add(p);
            }
        var ops = new List<IUndoable>();
        if (want.Count > 0)
        {
            var idx = want.Keys.ToArray(); var olds = idx.Select(i => _heightRaw[i]).ToArray();
            var news = idx.Select(i => (short)System.Math.Clamp((want[i] - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue)).ToArray();
            int mi = idx.Min(i => i / res), ma = idx.Max(i => i / res), mj = idx.Min(i => i % res), mb = idx.Max(i => i % res);
            int sc = Step * Chunk, m2 = 2 * Step;
            var op = new SculptOp(this, idx, olds, news, System.Math.Clamp((mi - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((ma + m2) / sc, 0, _chunksX - 1),
                                  System.Math.Clamp((mj - m2) / sc, 0, _chunksX - 1), System.Math.Clamp((mb + m2) / sc, 0, _chunksX - 1));
            op.DoRedo(); ops.Add(op);
        }
        int filled = 0;
        if (holePts.Count > 0 && _alphaMap?.data != null && _alphaRes > 1)
        {
            int ar = _alphaRes; float amps = _heightSize / (float)ar;
            var zones = CvMouthZones(instances.Where(i => InstAlive(i) && (InstPath(i) ?? "").StartsWith(CvRoot)));
            var set = new Dictionary<int, byte>();
            foreach (var p in holePts)
            {
                int c0 = System.Math.Max(0, (int)((p.X - 2f + half) / amps)), c1 = System.Math.Min(ar - 1, (int)((p.X + 2f + half) / amps));
                int r0 = System.Math.Max(0, (int)((p.Z - 2f + half) / amps)), r1 = System.Math.Min(ar - 1, (int)((p.Z + 2f + half) / amps));
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        int i = r * ar + c;
                        if (_alphaMap.data[i] == 255 || set.ContainsKey(i)) continue;
                        var u = new Vector2(-half + (c + 0.5f) * amps, -half + (r + 0.5f) * amps);
                        if (zones.Any(z => CvInPoly(z, u))) continue;
                        set[i] = _alphaMap.data[i];
                    }
            }
            if (set.Count > 0)
            {
                var idx = set.Keys.ToArray();
                var op = new PlanePaintOp(this, _alphaMap, "close cave holes", idx, idx.Select(i => set[i]).ToArray(), idx.Select(_ => (byte)255).ToArray(), ar);
                op.DoRedo(); ops.Add(op); filled = idx.Length;
            }
        }
        if (ops.Count == 0) return "nothing to change";
        Push(new CompositeOp("raise terrain over cave", ops));
        return $"raised {want.Count} height points{(filled > 0 ? $", closed {filled} hole texels" : "")}";
    }

    // the last built cave again, deeper by what the worst spot needs (undoes the build first)
    async Task<string> CvRebuildDeeper(float minCover, bool ui)
    {
        if (_cvLastSettings == null || _cvLastUndo != _undoTop) return "the last cave build is not the latest change any more — use Raise Terrain, or Undo and build again with more Depth";
        var built = _cvLastBuilt.ToHashSet();
        float need = 0;
        foreach (var sp in _cvSpots)
            foreach (var p in sp.Pts) need = Mathf.Max(need, p.Y + minCover + 0.5f - SampleTerrain(p.X, p.Z));
        if (need <= 0) return "nothing to fix";
        var s = _cvLastSettings.Clone();
        s.Depth = Mathf.Ceil((s.Depth + need) * 2f) / 2f;
        Undo();
        var r = await CvBuild(s, ui);
        if (_cvDepth != null && _cv != null) { _cvSyncing = true; _cvDepth.Value = s.Depth; _cvSyncing = false; _cv.Depth = s.Depth; CvSaveCfg(); }
        return $"rebuilt {need:0.0} m deeper (depth {s.Depth:0.#} m): " + r;
    }
}
