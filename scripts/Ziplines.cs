using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Zip lines (View ▸ Zip Lines). Power-line platforms and monuments carry ZiplineLaunchPoint components (cable
// start: LineDeparturePoint, LineSlackAmount) and ZiplineTarget components (dismount points; some are chain points
// that a cable may pass through). The game picks each launch point's cable at runtime, so the editor runs the same
// selection to show which pylons will get a working zip line:
//   • candidates: non-chain targets inside a 185 m sphere centred 185 m ahead of the launch point;
//   • the target must be ahead (dot > 0.2), no more than 3 m above the start, > 10 m away (distance + climb),
//     and the start must lie inside the target's accepted arc (MonumentConnectionDotMin..Max);
//   • best score = (distance + climb) · ahead-dot · facing-dot;
//   • the cable needs clear line of sight: 0.5 m sphere casts start→end, start→sag point, sag point→end
//     (sag point = midpoint − slack − 0.75 m), ignoring 2 m at each end — against terrain and prefab colliders;
//   • if blocked, one or two chain points may route the cable around the obstacle.
// Cables are drawn with the game's sag curve (quadratic bezier through the slack midpoint, 25 steps per span).
// Launch points without a valid cable get a red marker and a red line to the nearest blocked candidate.
// All maths here is in Godot space: dot products and distances are unchanged by the z flip.
public partial class Main
{
    const float ZipSearch = 185f, ZipMaxClimb = 3f, ZipMinLen = 10f, ZipRadius = 0.5f, ZipPadding = 2f, ZipSagDrop = 0.75f;
    const int ZipSteps = 25;

    sealed class ZipLaunchDef { public GTransform Launch; public Vector3 Depart; public float Slack = 2f; }
    sealed class ZipTargetDef { public GTransform Go; public GTransform Target; public bool Chain; public float DotMin = 0.2f, DotMax = 1f; }
    sealed class ZipDef { public List<ZipLaunchDef> Launches = new(); public List<ZipTargetDef> Targets = new(); }
    sealed class ZipLaunch { public Inst Owner; public Vector3 Depart, Fwd; public float Slack; }
    sealed class ZipTarget { public Inst Owner; public Vector3 Pos, Fwd, TPos, TFwd; public bool Chain; public float DotMin, DotMax; }
    sealed class ZipResult { public ZipLaunch L; public List<ZipTarget> Path; public ZipTarget Blocked; }

    readonly Dictionary<string, ZipDef> _zipDefs = new(System.StringComparer.OrdinalIgnoreCase);
    int _zipTerrHits, _zipColHits;
    int _zipMade;
    readonly Dictionary<VolSpec, (StaticBody3D body, GTransform xf)> _zipBodies = new();
    bool _zipOn, _zipDirty; double _zipDirtyAt;
    Node3D _zipRoot, _zipPhysRoot;
    readonly List<ZipResult> _zipResults = new();
    StandardMaterial3D _zipCableMat, _zipOkMat, _zipBadMat;

    static Vector3 GodotForward(Basis b) => (b * new Vector3(0, 0, -1)).Normalized();   // Unity +Z

    // Transform of `t` relative to the prefab root (Godot space), composed through m_Father links.
    static GTransform ChainToRoot(AssetStudio.Transform t, long rootPathId)
    {
        var xf = GTransform.Identity;
        int guard = 0;
        while (t != null && t.m_PathID != rootPathId && guard++ < 64)
        {
            xf = LocalTransform(t) * xf;
            if (t.m_Father == null || !t.m_Father.TryGet(out AssetStudio.Transform f)) break;
            t = f;
        }
        return xf;
    }

    ZipDef ZipDefFor(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_zipDefs.TryGetValue(path, out var d)) return d;
        d = null;
        var go = ResolveDataGo(path);
        if (go != null)
        {
            go.EnsureLinks();
            long rootId = go.m_Transform?.m_PathID ?? 0;
            var def = new ZipDef();
            void Walk(GameObject g, int depth)
            {
                if (g == null || depth > 24) return;
                g.EnsureLinks();
                foreach (var cp in g.m_Components)
                {
                    if (!cp.TryGet(out var comp) || comp is not MonoBehaviour mb) continue;
                    if (!mb.m_Script.TryGet(out var ms)) continue;
                    if (ms.m_ClassName != "ZiplineLaunchPoint" && ms.m_ClassName != "ZiplineTarget") continue;
                    System.Collections.IDictionary f;
                    try { f = mb.ToType() as System.Collections.IDictionary; } catch { continue; }
                    if (f == null) continue;
                    var goXf = ChainToRoot(g.m_Transform, rootId);
                    AssetStudio.Transform Ref(string key)
                    {
                        if (!f.Contains(key) || f[key] is not System.Collections.IDictionary pp) return null;
                        long pid = System.Convert.ToInt64(pp["m_PathID"]); int fid = System.Convert.ToInt32(pp["m_FileID"]);
                        if (pid == 0) return null;
                        return new PPtr<AssetStudio.Transform>(fid, pid, mb.assetsFile).TryGet(out var tt) ? tt : null;
                    }
                    float F(string key, float def0) { try { return f.Contains(key) ? System.Convert.ToSingle(f[key]) : def0; } catch { return def0; } }
                    if (ms.m_ClassName == "ZiplineLaunchPoint")
                    {
                        var dep = Ref("LineDeparturePoint");
                        def.Launches.Add(new ZipLaunchDef { Launch = goXf, Depart = dep != null ? ChainToRoot(dep, rootId).Origin : goXf.Origin, Slack = F("LineSlackAmount", 2f) });
                    }
                    else
                    {
                        var tgt = Ref("Target");
                        def.Targets.Add(new ZipTargetDef
                        {
                            Go = goXf, Target = tgt != null ? ChainToRoot(tgt, rootId) : goXf,
                            Chain = F("IsChainPoint", 0f) != 0f, DotMin = F("MonumentConnectionDotMin", 0.2f), DotMax = F("MonumentConnectionDotMax", 1f),
                        });
                    }
                }
                var ut = g.m_Transform;
                if (ut != null)
                    foreach (var cr in ut.m_Children)
                        if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo)) Walk(cgo, depth + 1);
            }
            Walk(go, 0);
            if (def.Launches.Count > 0 || def.Targets.Count > 0) d = def;
        }
        _zipDefs[path] = d;
        return d;
    }

    void ZipCollect(List<ZipLaunch> launches, List<ZipTarget> targets)
    {
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsVisibleInTree()) continue;
            string path = InstPath(ins);
            if (path == null) continue;
            // only prefabs that can hold zipline parts (cheap name gate before touching the bundles)
            if (!_zipDefs.ContainsKey(path) && !(path.Contains("powerline", System.StringComparison.OrdinalIgnoreCase) || path.Contains("monument", System.StringComparison.OrdinalIgnoreCase) || path.Contains("zipline", System.StringComparison.OrdinalIgnoreCase))) continue;
            var def = ZipDefFor(path);
            if (def == null) continue;
            var w = ins.Node.GlobalTransform;
            foreach (var l in def.Launches)
            {
                var lx = w * l.Launch;
                launches.Add(new ZipLaunch { Owner = ins, Depart = w * l.Depart, Fwd = GodotForward(lx.Basis), Slack = l.Slack });
            }
            foreach (var t in def.Targets)
            {
                var gx = w * t.Go; var tx = w * t.Target;
                targets.Add(new ZipTarget { Owner = ins, Pos = gx.Origin, Fwd = GodotForward(gx.Basis), TPos = tx.Origin, TFwd = GodotForward(tx.Basis), Chain = t.Chain, DotMin = t.DotMin, DotMax = t.DotMax });
            }
        }
    }

    static Vector3 WithY(Vector3 v, float y) => new Vector3(v.X, y, v.Z);

    static bool ZipValidPosition(ZipTarget t, Vector3 p)
    {
        float d = (p - WithY(t.TPos, p.Y)).Normalized().Dot(t.TFwd);
        return d >= t.DotMin && d <= t.DotMax;
    }

    static bool ZipValidChain(ZipTarget t, Vector3 a, Vector3 b)
    {
        float d1 = (a - WithY(t.TPos, a.Y)).Normalized().Dot(t.TFwd);
        float d2 = (b - WithY(t.TPos, a.Y)).Normalized().Dot(t.TFwd);
        if ((d1 > 0f && d2 > 0f) || (d1 < 0f && d2 < 0f)) return false;
        d2 = Mathf.Abs(d2);
        return d2 >= t.DotMin && d2 <= t.DotMax;
    }

    // Sphere cast a→b (radius ZipRadius) ignoring ZipPadding at both ends; colliders the sphere starts inside
    // are ignored (as a physics sphere cast would).
    bool ZipClear(Vector3 a, Vector3 b)
    {
        var v = b - a; float len = v.Length();
        if (len <= ZipPadding * 2f) return true;
        var dir = v / len;
        var s = a + dir * ZipPadding; var e = b - dir * ZipPadding;
        // terrain (heightmap) along the swept sphere
        float tl = (e - s).Length();
        for (float t = 0f; t <= tl; t += 1f)
        {
            var p = s + dir * t;
            if (p.Y - ZipRadius < SampleTerrain(p.X, p.Z)) { _zipTerrHits++; return false; }
        }
        // prefab colliders
        var space = GetWorld3D().DirectSpaceState;
        var sphere = new SphereShape3D { Radius = ZipRadius };
        var q = new PhysicsShapeQueryParameters3D { Shape = sphere, Transform = new GTransform(Basis.Identity, s), CollideWithAreas = false, CollideWithBodies = true };
        var exclude = new Godot.Collections.Array<Rid>();
        foreach (var hit in space.IntersectShape(q, 32)) if (hit.TryGetValue("rid", out var rid)) exclude.Add(rid.AsRid());
        q.Exclude = exclude;
        q.Motion = e - s;
        var frac = space.CastMotion(q);
        bool clear = frac.Length < 1 || frac[0] >= 0.999f;
        if (!clear) _zipColHits++;
        return clear;
    }

    static Vector3 ZipSag(Vector3 a, Vector3 b, float slack) => (a + b) * 0.5f - new Vector3(0, slack, 0);

    bool ZipLos(Vector3 a, Vector3 b, float slack)
    {
        var mid = ZipSag(a, b, slack) - new Vector3(0, ZipSagDrop, 0);
        return ZipClear(a, b) && ZipClear(a, mid) && ZipClear(mid, b);
    }

    ZipResult ZipEvaluate(ZipLaunch l, List<ZipTarget> all)
    {
        var res = new ZipResult { L = l };
        var pos = l.Depart; var centre = pos + l.Fwd * ZipSearch;
        var list = all.Where(t => (t.Pos - centre).Length() <= ZipSearch + 1f).ToList();
        float best = float.MinValue, bestBlocked = float.MinValue;
        foreach (var t4 in list)
        {
            if (t4.Chain) continue;
            var p2 = t4.Pos;
            float n3 = (WithY(p2, pos.Y) - pos).Normalized().Dot(l.Fwd);
            float n4 = (pos - WithY(p2, pos.Y)).Normalized().Dot(t4.Fwd);
            float n5 = (pos - p2).Length() + (p2.Y - pos.Y);
            float n6 = n5 * n3 * n4;
            if (!(n3 > 0.2f) || !ZipValidPosition(t4, pos) || !(pos.Y + ZipMaxClimb > p2.Y) || !(n5 > ZipMinLen) || !(n6 > best)) continue;
            if (ZipLos(pos, p2, l.Slack)) { best = n6; res.Path = new List<ZipTarget> { t4 }; continue; }
            bool routed = false;
            foreach (var t5 in list)
            {
                if (!t5.Chain || !ZipValidChain(t5, pos, p2)) continue;
                bool f1 = ZipLos(pos, t5.Pos, l.Slack), f2 = ZipLos(t5.Pos, p2, l.Slack);
                if (f1 && f2) { best = n6; res.Path = new List<ZipTarget> { t5, t4 }; routed = true; }
                else if (f1)
                    foreach (var t6 in list)
                        if (t6 != t5 && ZipValidChain(t6, t5.TPos, t4.TPos) && ZipLos(t5.Pos, t6.Pos, l.Slack) && ZipLos(t6.Pos, t4.Pos, l.Slack))
                        { best = n6; res.Path = new List<ZipTarget> { t5, t6, t4 }; routed = true; }
            }
            if (!routed && n6 > bestBlocked) { bestBlocked = n6; res.Blocked = t4; }
        }
        return res;
    }

    // Cable curve exactly as the game draws it: per span a quadratic bezier through the midpoint lowered by
    // the slack, sampled at t = k/steps·0.8 + 0.1.
    static List<Vector3> ZipCurve(List<Vector3> pts, float slack)
    {
        var o = new List<Vector3>();
        float inv = 1f / ZipSteps;
        for (int j = 0; j < pts.Count - 1; j++)
        {
            var a = pts[j]; var b = pts[j + 1];
            var m = (a + b) * 0.5f + Vector3.Down * slack;
            o.Add(a);
            for (int k = 0; k < ZipSteps; k++)
            {
                float t = k * inv * 0.8f + 0.1f;
                o.Add(a.Lerp(m, t).Lerp(m.Lerp(b, t), t));
            }
        }
        o.Add(pts[^1]);
        return o;
    }

    static void AddTube(TubeBuf st, List<Vector3> pts, float r)
    {
        const int sides = 6;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i]; var b = pts[i + 1];
            var d = (b - a); if (d.LengthSquared() < 1e-8f) continue; d = d.Normalized();
            var u = Mathf.Abs(d.Y) < 0.95f ? d.Cross(Vector3.Up).Normalized() : d.Cross(Vector3.Right).Normalized();
            var v = d.Cross(u);
            for (int s = 0; s < sides; s++)
            {
                float a0 = Mathf.Tau * s / sides, a1 = Mathf.Tau * (s + 1) / sides;
                var n0 = u * Mathf.Cos(a0) + v * Mathf.Sin(a0); var n1 = u * Mathf.Cos(a1) + v * Mathf.Sin(a1);
                st.SetNormal(n0); st.AddVertex(a + n0 * r); st.SetNormal(n0); st.AddVertex(b + n0 * r); st.SetNormal(n1); st.AddVertex(b + n1 * r);
                st.SetNormal(n0); st.AddVertex(a + n0 * r); st.SetNormal(n1); st.AddVertex(b + n1 * r); st.SetNormal(n1); st.AddVertex(a + n1 * r);
            }
        }
    }

    // Physics layers the game's zip line cast tests: Default, Deployed, Vehicle World, World, Construction,
    // Terrain, Vehicle Large, Tree. Everything else (triggers, prevent-building volumes, debris…) is ignored.
    const int ZipLayerMask = 1218511105;

    // Every span the search could test (launch → candidate, launch → chain point, chain → chain → target).
    IEnumerable<(Vector3 a, Vector3 b, float slack)> ZipCandidateSpans(ZipLaunch l, List<ZipTarget> all)
    {
        var pos = l.Depart; var centre = pos + l.Fwd * ZipSearch;
        var list = all.Where(t => (t.Pos - centre).Length() <= ZipSearch + 1f).ToList();
        foreach (var t4 in list)
        {
            if (t4.Chain) continue;
            var p2 = t4.Pos;
            float n3 = (WithY(p2, pos.Y) - pos).Normalized().Dot(l.Fwd);
            float n5 = (pos - p2).Length() + (p2.Y - pos.Y);
            if (!(n3 > 0.2f) || !ZipValidPosition(t4, pos) || !(pos.Y + ZipMaxClimb > p2.Y) || !(n5 > ZipMinLen)) continue;
            yield return (pos, p2, l.Slack);
            foreach (var t5 in list)
            {
                if (!t5.Chain || !ZipValidChain(t5, pos, p2)) continue;
                yield return (pos, t5.Pos, l.Slack); yield return (t5.Pos, p2, l.Slack);
                foreach (var t6 in list)
                    if (t6 != t5 && ZipValidChain(t6, t5.TPos, t4.TPos)) { yield return (t5.Pos, t6.Pos, l.Slack); yield return (t6.Pos, p2, l.Slack); }
            }
        }
    }

    // Colliders along the candidate spans are instanced as static bodies so the sphere casts can hit them.
    void ZipBuildPhysics(List<ZipLaunch> launches, List<ZipTarget> targets)
    {
        if (_zipPhysRoot == null) { _zipPhysRoot = new Node3D { Name = "ZiplinePhysics" }; AddChild(_zipPhysRoot); }
        BuildSpecGrid();
        var cells = new HashSet<(int, int)>();
        void Mark(Vector3 a, Vector3 b)
        {
            float len = (b - a).Length();
            int steps = Mathf.Max(1, Mathf.CeilToInt(len / (PlayCell * 0.5f)));
            for (int i = 0; i <= steps; i++)
            {
                var p = a.Lerp(b, i / (float)steps);
                int cx = (int)Mathf.Floor(p.X / PlayCell), cz = (int)Mathf.Floor(p.Z / PlayCell);
                for (int dz = -1; dz <= 1; dz++) for (int dx = -1; dx <= 1; dx++) cells.Add((cx + dx, cz + dz));
            }
        }
        foreach (var l in launches)
            foreach (var (a, b, slack) in ZipCandidateSpans(l, targets))
            {
                var mid = ZipSag(a, b, slack) - new Vector3(0, ZipSagDrop, 0);
                Mark(a, mid); Mark(mid, b);
            }
        // Bodies are cached between refreshes; only colliders whose prefab moved (or that are newly needed) are rebuilt.
        var need = new HashSet<VolSpec>();
        int made = 0;
        foreach (var key in cells)
            if (_specGrid.TryGetValue(key, out var list))
                foreach (var s in list)
                {
                    if (((1 << (s.Layer & 31)) & ZipLayerMask) == 0) continue;
                    need.Add(s);
                    var hx = s.Host.GlobalTransform;
                    if (_zipBodies.TryGetValue(s, out var c) && c.xf == hx) continue;
                    if (c.body != null && GodotObject.IsInstanceValid(c.body)) c.body.QueueFree();
                    var b = MakeSpecBody(s);
                    if (b != null) { _zipPhysRoot.AddChild(b); made++; }
                    _zipBodies[s] = (b, hx);
                }
        foreach (var s in _zipBodies.Keys.Where(k => !need.Contains(k)).ToList())
        { var b = _zipBodies[s].body; if (b != null && GodotObject.IsInstanceValid(b)) b.QueueFree(); _zipBodies.Remove(s); }
        _zipMade = made;
        GD.Print($"[zip] collider bodies={_zipBodies.Count} (new {made}) cells={cells.Count}");
    }

    async void ZipRefresh()
    {
        _zipDirty = false;
        if (!_zipOn) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var launches = new List<ZipLaunch>(); var targets = new List<ZipTarget>();
        ZipCollect(launches, targets);
        ZipBuildPhysics(launches, targets);
        if (_zipMade > 0) { await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame); await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame); }
        if (!_zipOn) return;
        _zipTerrHits = _zipColHits = 0;
        _zipResults.Clear();
        foreach (var l in launches) _zipResults.Add(ZipEvaluate(l, targets));
        ZipDraw();
        int ok = _zipResults.Count(r => r.Path != null);
        GD.Print($"[zip] launch points={launches.Count} targets={targets.Count} valid={ok} invalid={launches.Count - ok} blocked={_zipResults.Count(r => r.Path == null && r.Blocked != null)} terrainHits={_zipTerrHits} colliderHits={_zipColHits} ({sw.ElapsedMilliseconds} ms)");
    }

    void ZipDraw()
    {
        if (_zipRoot != null) { _zipRoot.QueueFree(); _zipRoot = null; }
        _zipRoot = new Node3D { Name = "Ziplines" };
        AddChild(_zipRoot);
        _zipCableMat ??= new StandardMaterial3D { AlbedoColor = new Color(0.08f, 0.08f, 0.09f), Metallic = 0.6f, Roughness = 0.45f };
        _zipOkMat ??= new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(0.25f, 1f, 0.35f), NoDepthTest = true, FixedSize = true };
        _zipBadMat ??= new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(1f, 0.25f, 0.2f), NoDepthTest = true, FixedSize = true };
        var cable = new TubeBuf(); cable.Begin(Godot.Mesh.PrimitiveType.Triangles);   // PerfEdit.cs: C# arrays, one upload
        var bad = new TubeBuf(); bad.Begin(Godot.Mesh.PrimitiveType.Triangles);
        bool anyCable = false, anyBad = false;
        var marker = new SphereMesh { Radius = 0.012f, Height = 0.024f, RadialSegments = 8, Rings = 4 };   // FixedSize material: screen-constant dot
        foreach (var r in _zipResults)
        {
            var mk = new MeshInstance3D { Mesh = marker, MaterialOverride = r.Path != null ? _zipOkMat : _zipBadMat, Position = r.L.Depart, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            _zipRoot.AddChild(mk);
            if (r.Path != null)
            {
                var pts = new List<Vector3> { r.L.Depart }; pts.AddRange(r.Path.Select(t => t.Pos));
                AddTube(cable, ZipCurve(pts, r.L.Slack), 0.04f); anyCable = true;
                float len = 0f; for (int i = 0; i < pts.Count - 1; i++) len += (pts[i + 1] - pts[i]).Length();
                _zipRoot.AddChild(new Label3D { Text = $"zip {len:F0} m{(r.Path.Count > 1 ? $" ({r.Path.Count - 1} chain)" : "")}", Position = r.L.Depart + r.L.Fwd * 3f + new Vector3(0, 1.2f, 0), FontSize = 30, PixelSize = 0.0011f, FixedSize = true, NoDepthTest = true, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Modulate = new Color(0.6f, 1f, 0.65f), OutlineSize = 8 });
            }
            else
            {
                if (r.Blocked != null) { AddTube(bad, ZipCurve(new List<Vector3> { r.L.Depart, r.Blocked.Pos }, r.L.Slack), 0.08f); anyBad = true; }
                _zipRoot.AddChild(new Label3D { Text = r.Blocked != null ? "zip line blocked" : "no zip target", Position = r.L.Depart + r.L.Fwd * 3f + new Vector3(0, 1.2f, 0), FontSize = 30, PixelSize = 0.0011f, FixedSize = true, NoDepthTest = true, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Modulate = new Color(1f, 0.5f, 0.45f), OutlineSize = 8 });
            }
        }
        if (anyCable) _zipRoot.AddChild(new MeshInstance3D { Name = "Cables", Mesh = cable.Commit(), MaterialOverride = _zipCableMat });
        if (anyBad) _zipRoot.AddChild(new MeshInstance3D { Name = "Blocked", Mesh = bad.Commit(), MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(1f, 0.2f, 0.15f, 0.6f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha }, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
    }

    void SetZiplines(bool on)
    {
        _zipOn = on;
        if (!on) { if (_zipRoot != null) { _zipRoot.QueueFree(); _zipRoot = null; } _zipResults.Clear(); if (_zipPhysRoot != null) { _zipPhysRoot.QueueFree(); _zipPhysRoot = null; } _zipBodies.Clear(); }
        else ZipRefresh();
        GD.Print($"[view] zip lines={on}");
    }

    // Re-run after edits (debounced) so moving a pylon immediately shows whether its line still works.
    void ZipMarkDirty() { if (_zipOn) { _zipDirty = true; _zipDirtyAt = Time.GetTicksMsec() / 1000.0 + 0.6; } }
    void ZipTick() { if (_zipDirty && Time.GetTicksMsec() / 1000.0 >= _zipDirtyAt) ZipRefresh(); }


}
