using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using NV = System.Numerics.Vector3;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Line-of-sight test the demo overlays use. The built-in one ray-casts the terrain height map plus the map's colliders
// and the demo's static entities (building blocks, deployables) with the server's IsVisible mask. Another test (e.g. the
// server's occlusion grid) can be plugged in with Main.DemoSetVisibilityProvider; null restores the ray cast.
public interface IDemoVisibility
{
    string Name { get; }
    // Godot world positions; true = target can be seen from eye
    bool CanSee(Vector3 eye, Vector3 target);
}

// Demo overlays, all in 3D so they are in recorded videos too: bullet tracers + trails + impact flashes, projectile
// trails, aim pointers (eyes → where the player looks, with the point it hits), a wireframe box around every player
// coloured by line of sight from the watched player (green seen / red hidden / blue = the watched player / grey down)
// and labels with name, health, held item and distance.
public partial class Main
{
    const int DemLosMask = 1218519041;   // BaseEntity.IsVisible
    IDemoVisibility _demVisProvider;
    ChinookWorld _demVisMap, _demVisDemo, _demVisDyn; double _demVisDemoAt;
    readonly List<int> _demLosCand = new(), _demLosTri = new();
    MeshInstance3D _demFxMi, _demOvMi; ImmediateMesh _demFxIm, _demOvIm; StandardMaterial3D _demFxMat, _demOvMat;
    readonly Dictionary<int, Label3D> _demLabels = new();
    readonly Dictionary<int, bool> _demSeen = new();
    readonly Dictionary<int, (Vector3 hit, bool any)> _demAimHit = new();
    long _demVisKey = long.MinValue, _demAimKey = long.MinValue;
    public int DemLosChecks, DemLosBlocked;

    public void DemoSetVisibilityProvider(IDemoVisibility v) { _demVisProvider = v; _demVisKey = long.MinValue; GD.Print("[demo] line of sight: " + (v?.Name ?? "ray cast")); }
    public string DemoVisibilityName => _demVisProvider?.Name ?? "ray cast (terrain + colliders)";

    // ------------------------------------------------------------------ line of sight
    ChinookWorld DemBuildLosWorld(IEnumerable<VolSpec> specs, bool needTree)
    {
        var w = new ChinookWorld { Half = _heightSize * 0.5f, MaxTerrain = -1000f };
        foreach (var sp in specs)
        {
            if (sp == null || !sp.Enabled || sp.Trigger || sp.Host == null || ((DemLosMask >> sp.Layer) & 1) == 0 || !GodotObject.IsInstanceValid(sp.Host) || _noMeshCols.Contains(sp)) continue;
            if (!sp.Host.IsInsideTree() || (needTree && !sp.Host.IsVisibleInTree())) continue;
            var c = new ChinookClearance { Host = sp.Host, Spec = sp, Kind = sp.Kind, Layer = sp.Layer, Gt = sp.Host.GlobalTransform };
            if (!SimOilRigClearanceShape(c)) continue;
            int ci = w.Cols.Count;
            w.Cols.Add(c);
            SimOilRigClearanceGridAdd(w, ci);
        }
        w.ColStamp = new int[w.Cols.Count];
        return w;
    }

    void DemEnsureLos()
    {
        if (_demVisMap == null) { var sw = System.Diagnostics.Stopwatch.StartNew(); _demVisMap = DemBuildLosWorld(_volSpecs, true); GD.Print($"[demo] line-of-sight world: {_demVisMap.Cols.Count} map colliders in {sw.ElapsedMilliseconds} ms"); }
        double now = Time.GetTicksMsec() / 1000.0;
        if (_dem != null && (_demVisDemo == null && (now - _demVisDemoAt > 1.0 || _demRecActive)))
        {
            _demVisDemoAt = now;
            var specs = new List<VolSpec>();
            foreach (var (ix, v) in _dem.Viz) if (!v.Empty && !v.Dynamic && v.Cols != null && IsInstanceValid(v.Node) && _dem.AliveSet.Contains(ix)) specs.AddRange(v.Cols);
            _demVisDemo = DemBuildLosWorld(specs, false);
        }
    }

    // moving demo entities (boats, vehicles) where they are now, near the watched player
    void DemBuildDynLos(Vector3 at, float radius)
    {
        var specs = new List<VolSpec>();
        foreach (var (ix, v) in _dem.Viz)
            if (!v.Empty && v.Dynamic && v.Cols != null && IsInstanceValid(v.Node) && v.Node.Visible && _dem.AliveSet.Contains(ix) && v.Node.GlobalPosition.DistanceTo(at) < radius) specs.AddRange(v.Cols);
        _demVisDyn = specs.Count > 0 ? DemBuildLosWorld(specs, false) : null;
    }

    // true = something (terrain when asked, a map collider, a demo entity) is between a and b
    bool DemSegBlocked(Vector3 a, Vector3 b, bool terrain, out Vector3 hit)
    {
        hit = b;
        DemEnsureLos();
        var d = b - a; float len = d.Length();
        if (len < 1e-3f) return false;
        var dir = d / len;
        float best = len;
        foreach (var w in new[] { _demVisMap, _demVisDemo, _demVisDyn })
        {
            if (w == null || w.Cols.Count == 0) continue;
            // in 24 m pieces so the grid / triangle queries stay small
            for (float s0 = 0f; s0 < best; s0 += 24f)
            {
                float s1 = Mathf.Min(best, s0 + 24f);
                var p0 = a + dir * s0; var p1 = a + dir * s1;
                var q = new Aabb(p0.Min(p1) - Vector3.One * 0.05f, (p0.Max(p1) - p0.Min(p1)) + Vector3.One * 0.1f);
                SimOilRigClearanceCands(w, q, _demLosCand);
                float found = float.MaxValue;
                foreach (int ci in _demLosCand)
                {
                    var c = w.Cols[ci];
                    SimOilRigClearanceTris(w, c);
                    SimOilRigClearanceTriRange(w, c, q, _demLosTri);
                    foreach (int ti in _demLosTri)
                    {
                        var tr = w.Tris[ti];
                        float dd = (tr.S - a).Dot(dir);
                        if (dd + tr.R < s0 || dd - tr.R > s1) continue;
                        if (DemRayTri(a, dir, tr.A, tr.B, tr.C, out float tt) && tt > 0.05f && tt < found && tt <= s1 + 0.01f) found = tt;
                    }
                }
                if (found < best) { best = found; break; }
            }
        }
        if (terrain && _terrH != null)
        {
            float step = Mathf.Clamp(_terrScale * 0.5f, 0.5f, 2f);
            for (float s = 0.3f; s < Mathf.Min(best, len - 0.3f); s += step)
            {
                var p = a + dir * s;
                if (Mathf.Abs(p.X) > _terrHalf || Mathf.Abs(p.Z) > _terrHalf) continue;
                if (p.Y < SampleTerrain(p.X, p.Z) - 0.05f) { best = s; break; }
            }
        }
        if (best < len - 0.05f) { hit = a + dir * best; return true; }
        return false;
    }

    static bool DemRayTri(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c, out float t)
    {
        t = 0f;
        var e1 = b - a; var e2 = c - a;
        var p = d.Cross(e2); float det = e1.Dot(p);
        if (Mathf.Abs(det) < 1e-9f) return false;
        float inv = 1f / det;
        var s = o - a; float u = s.Dot(p) * inv;
        if (u < 0f || u > 1f) return false;
        var q = s.Cross(e1); float v = d.Dot(q) * inv;
        if (v < 0f || u + v > 1f) return false;
        t = e2.Dot(q) * inv;
        return t > 0f;
    }

    bool DemCanSee(Vector3 eye, Vector3 target)
    {
        DemLosChecks++;
        bool seen = _demVisProvider != null ? _demVisProvider.CanSee(eye, target) : !DemSegBlocked(eye, target, _dem?.TerrainLos ?? true, out _);
        if (!seen) DemLosBlocked++;
        return seen;
    }

    // seen from the watched player's eyes: head, chest or (lying) the body
    bool DemPlayerSeen(DemPlayer watcher, DemPlayer target, int t)
    {
        var eye = DemEye(watcher, t, out bool ok); if (!ok) return false;
        var feet = DemPlayerPos(target, t, out bool ok2); if (!ok2) return false;
        bool lying = target.IsDead(t) || target.Sleeping(t) || target.Wounded(t);
        if (lying) return DemCanSee(eye, feet + Vector3.Up * 0.35f);
        float eh = _dem.D.EyeHeight(target, t);
        return DemCanSee(eye, feet + Vector3.Up * (eh + 0.1f)) || DemCanSee(eye, feet + Vector3.Up * Mathf.Max(0.5f, eh - 0.45f));
    }

    void DemUpdateVisibility(int t)
    {
        var s = _dem;
        long key = ((long)s.Watch << 40) ^ (t / 100) ^ ((long)(s.TerrainLos ? 1 : 0) << 39) ^ (_demVisProvider?.GetHashCode() ?? 0);
        if (key == _demVisKey) return;
        _demVisKey = key;
        _demSeen.Clear();
        if (s.Watch < 0) return;
        var w = s.D.Players[s.Watch];
        if (!w.Ent.Alive(t)) return;
        DemBuildDynLos(DemPlayerPos(w, t, out _), 400f);
        foreach (var p in s.D.Players) if (p.Ix != s.Watch && DemPlayerShown(p, t) && p.Ent.Xf.Count > 0) _demSeen[p.Ix] = DemPlayerSeen(w, p, t);
    }

    // where each shown player looks: the first thing their view ray hits within 200 m (10 Hz)
    void DemUpdateAim(int t)
    {
        long key = t / 100;
        if (key == _demAimKey) return;
        _demAimKey = key;
        _demAimHit.Clear();
        foreach (var p in _dem.D.Players)
        {
            if (!DemPlayerShown(p, t) || p.Ent.Xf.Count == 0 || p.IsDead(t) || p.Sleeping(t)) continue;
            var eye = DemEye(p, t, out bool ok); if (!ok) continue;
            var end = eye + DemViewDir(p, t) * 200f;
            bool any = DemSegBlocked(eye, end, _dem.TerrainLos, out var hit);
            _demAimHit[p.Ix] = (any ? hit : end, any);
        }
    }

    // ------------------------------------------------------------------ drawing
    void DemOverlayEnsure()
    {
        if (_demFxMi != null && IsInstanceValid(_demFxMi)) return;
        StandardMaterial3D M(bool noDepth) => new()
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled, NoDepthTest = noDepth, DisableReceiveShadows = true, RenderPriority = noDepth ? 10 : 0,
        };
        _demFxMat = M(false); _demOvMat = M(true);
        _demFxIm = new ImmediateMesh(); _demOvIm = new ImmediateMesh();
        _demFxMi = new MeshInstance3D { Name = "DemoFx", Mesh = _demFxIm, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, ExtraCullMargin = 16384f };
        _demOvMi = new MeshInstance3D { Name = "DemoOverlay", Mesh = _demOvIm, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, ExtraCullMargin = 16384f };
        AddChild(_demFxMi); AddChild(_demOvMi);
    }

    void DemOverlayFree()
    {
        if (_demFxMi != null && IsInstanceValid(_demFxMi)) _demFxMi.QueueFree();
        if (_demOvMi != null && IsInstanceValid(_demOvMi)) _demOvMi.QueueFree();
        _demFxMi = _demOvMi = null; _demFxIm = _demOvIm = null;
        foreach (var l in _demLabels.Values) if (IsInstanceValid(l)) l.QueueFree();
        _demLabels.Clear(); _demSeen.Clear(); _demAimHit.Clear(); _demFlight.Clear();
        DemEntLabelsFree();   // DemoLabels.cs
        _demVisKey = _demAimKey = long.MinValue;
    }

    sealed class DemRib { public readonly List<Vector3> V = new(); public readonly List<Color> C = new(); }
    readonly DemRib _demFxTris = new(), _demOvTris = new();

    // camera-facing strip a→b, width in pixels (scaled by the distance so it reads the same near and far; long lines are
    // cut into pieces no longer than a fraction of their distance to the camera, so a line passing close by stays thin)
    void DemRibbon(DemRib r, Vector3 cam, Vector3 a, Vector3 b, Color ca, Color cb, float px)
    {
        float len = a.DistanceTo(b);
        if (len < 1e-4f) return;
        float near = DemSegPointDist(a, b, cam);
        int n = Math.Clamp((int)Mathf.Ceil(len / Mathf.Max(0.5f, near * 0.35f)), 1, 48);
        for (int i = 0; i < n; i++)
        {
            float f0 = (float)i / n, f1 = (float)(i + 1) / n;
            DemRibbon1(r, cam, a.Lerp(b, f0), a.Lerp(b, f1), ca.Lerp(cb, f0), ca.Lerp(cb, f1), px);
        }
    }
    static float DemSegPointDist(Vector3 a, Vector3 b, Vector3 p)
    {
        var ab = b - a; float l2 = ab.LengthSquared();
        float t = l2 < 1e-9f ? 0f : Mathf.Clamp((p - a).Dot(ab) / l2, 0f, 1f);
        return (a + ab * t).DistanceTo(p);
    }
    void DemRibbon1(DemRib r, Vector3 cam, Vector3 a, Vector3 b, Color ca, Color cb, float px)
    {
        var d = b - a; if (d.LengthSquared() < 1e-8f) return;
        float vh = _demRecActive && _recSv != null && IsInstanceValid(_recSv) ? _recSv.Size.Y : GetViewport().GetVisibleRect().Size.Y;
        float k = Mathf.Tan(Mathf.DegToRad(_cam.Fov) * 0.5f) * 2f / Mathf.Max(200f, vh);
        float wa = Mathf.Max(0.004f, a.DistanceTo(cam) * k * px) * 0.5f, wb = Mathf.Max(0.004f, b.DistanceTo(cam) * k * px) * 0.5f;
        var side = d.Cross(cam - (a + b) * 0.5f);
        if (side.LengthSquared() < 1e-10f) return;
        side = side.Normalized();
        Vector3 a0 = a - side * wa, a1 = a + side * wa, b0 = b - side * wb, b1 = b + side * wb;
        r.V.Add(a0); r.V.Add(b0); r.V.Add(b1); r.C.Add(ca); r.C.Add(cb); r.C.Add(cb);
        r.V.Add(a0); r.V.Add(b1); r.V.Add(a1); r.C.Add(ca); r.C.Add(cb); r.C.Add(ca);
    }
    void DemStar(DemRib r, Vector3 cam, Vector3 at, float size, Color c)
    {
        var f = (cam - at).Normalized();
        var u = f.Cross(Mathf.Abs(f.Y) < 0.95f ? Vector3.Up : Vector3.Right).Normalized(); var v = f.Cross(u);
        var clear = new Color(c, 0f);
        for (int i = 0; i < 8; i++)
        {
            float a0 = Mathf.Tau * i / 8, a1 = Mathf.Tau * (i + 1) / 8;
            r.V.Add(at); r.V.Add(at + (u * Mathf.Cos(a0) + v * Mathf.Sin(a0)) * size); r.V.Add(at + (u * Mathf.Cos(a1) + v * Mathf.Sin(a1)) * size);
            r.C.Add(c); r.C.Add(clear); r.C.Add(clear);
        }
    }
    static void DemFlush(ImmediateMesh im, Material mat, DemRib r)
    {
        im.ClearSurfaces();
        if (r.V.Count < 3) return;
        im.SurfaceBegin(Mesh.PrimitiveType.Triangles, mat);
        for (int i = 0; i < r.V.Count; i++) { im.SurfaceSetColor(r.C[i]); im.SurfaceAddVertex(r.V[i]); }
        im.SurfaceEnd();
    }

    static readonly Color DemColWatch = new(0.3f, 0.8f, 1f), DemColSeen = new(0.35f, 1f, 0.4f), DemColHidden = new(1f, 0.28f, 0.22f), DemColDown = new(0.6f, 0.6f, 0.6f), DemColNeutral = new(1f, 0.92f, 0.5f);
    Color DemPlayerColor(DemPlayer p, int t)
    {
        var s = _dem;
        if (p.Ix == s.Watch) return DemColWatch;
        if (p.IsDead(t) || p.Sleeping(t)) return DemColDown;
        if (!s.VisColors || s.Watch < 0) return DemColNeutral;
        return _demSeen.TryGetValue(p.Ix, out bool seen) ? (seen ? DemColSeen : DemColHidden) : DemColNeutral;
    }

    // after the camera is placed (ribbons face it)
    void DemFxUpdate(int t)
    {
        var s = _dem;
        if (s == null) return;
        DemOverlayEnsure();
        var cam = _cam.GlobalPosition;
        _demFxTris.V.Clear(); _demFxTris.C.Clear(); _demOvTris.V.Clear(); _demOvTris.C.Clear();
        var d = s.D;
        if (s.Bullets)
        {
            // bullets: bright head + fading trail along the ballistic path, flash at the impact
            for (int i = DemShotIndexAt(t); i >= 0; i--)
            {
                var sh = d.Shots[i];
                if (t - sh.T > 2600) break;
                if (sh.Shooter >= 0 && !s.ShowNpcs && d.Players[sh.Shooter].Npc && sh.Shooter != s.Watch) continue;
                float fl = DemShotFlight(sh), tt = (t - sh.T) / 1000f;
                if (tt <= fl)
                {
                    var head = DG(DemoFile.ShotPos(sh, tt));
                    var tail = DG(DemoFile.ShotPos(sh, Mathf.Max(0f, tt - 0.03f)));
                    var tail2 = DG(DemoFile.ShotPos(sh, Mathf.Max(0f, tt - 0.35f)));
                    bool mine = sh.Shooter == s.Watch;
                    var hc = mine ? new Color(1f, 0.95f, 0.6f) : new Color(1f, 0.75f, 0.4f);
                    // the bullet the camera rides on: only a short streak in front of the camera (its trail runs through the lens)
                    bool riding = _demCamEff == DemCamBullet && _demBulletFollow?.Shot == sh;
                    if (riding) tail = head - (head - tail).Normalized() * 0.8f;
                    else DemRibbon(_demFxTris, cam, tail2, tail, new Color(hc, 0f), new Color(hc, 0.45f), 2f);
                    DemRibbon(_demFxTris, cam, tail, head, new Color(hc, 0.9f), new Color(1, 1, 1, 1), 4f);
                }
                else if (tt <= fl + 0.3f && sh.ImpactT >= 0)
                {
                    var at = DG(sh.Impact);
                    var c = sh.ImpactKind is "flesh" or "headshot" ? new Color(1f, 0.15f, 0.1f) : new Color(1f, 0.85f, 0.5f);
                    float k = 1f - (tt - fl) / 0.3f;
                    DemStar(_demOvTris, cam, at, (sh.Headshot ? 0.6f : 0.35f) * (0.5f + k) * Mathf.Max(1f, at.DistanceTo(cam) / 40f), new Color(c, k));
                }
            }
            // rockets / cannon balls / grenades: trail over the last 1.5 s
            foreach (var e in s.Alive)
            {
                if (e.Kind != DemKind.Projectile) continue;
                var pts = new List<Vector3>();
                for (int ms = Math.Max(e.FirstSeen, t - 1500); ms <= t; ms += 50) if (DemWorldU(e, ms, out var u, out _)) pts.Add(DG(u));
                if (DemWorldU(e, t, out var un, out _)) pts.Add(DG(un));
                for (int k = 1; k < pts.Count; k++) { float a0 = (k - 1f) / pts.Count, a1 = (float)k / pts.Count; DemRibbon(_demFxTris, cam, pts[k - 1], pts[k], new Color(0.9f, 0.9f, 0.9f, a0 * 0.6f), new Color(1f, 0.95f, 0.85f, a1 * 0.7f), 6f); }
            }
        }
        if (s.Aim || s.Wire || s.Labels) { if (s.VisColors) DemUpdateVisibility(t); if (s.Aim) DemUpdateAim(t); }
        var shownLabels = _demShownLbl; shownLabels.Clear();   // DemoLabels.cs
        DemPlayer watch = s.Watch >= 0 ? d.Players[s.Watch] : null;
        var wpos = watch != null ? DemPlayerPos(watch, s.Ms, out _) : cam;
        foreach (var p in d.Players)
        {
            if (!DemPlayerShown(p, t) || p.Ent.Xf.Count == 0) continue;
            var feet = DemPlayerPos(p, s.Ms, out bool ok); if (!ok) continue;
            var col = DemPlayerColor(p, t);
            bool fp = p.Ix == s.Watch && _demCamEff is DemCamFirst or DemCamBarrel;
            bool lying = p.IsDead(t) || p.Sleeping(t) || p.Wounded(t);
            if (s.Aim && !lying && !fp)
            {
                var eye = DemEye(p, s.Ms, out _);
                var end = _demAimHit.TryGetValue(p.Ix, out var ah) ? ah.hit : eye + DemViewDir(p, s.Ms) * 60f;
                // eye → aim point (fades with distance), dot where it hits
                var mid = eye + (end - eye).Normalized() * Mathf.Min(eye.DistanceTo(end), 25f);
                DemRibbon(_demOvTris, cam, eye, mid, new Color(col, 0.95f), new Color(col, 0.35f), 2.2f);
                if (eye.DistanceTo(end) > 25f) DemRibbon(_demOvTris, cam, mid, end, new Color(col, 0.35f), new Color(col, 0.08f), 1.4f);
                if (ah.any) DemStar(_demOvTris, cam, end, Mathf.Max(0.12f, end.DistanceTo(cam) * 0.006f), new Color(col, 0.95f));
            }
            if (s.Wire && !fp)
            {
                // wireframe box around the player (lying: flat)
                var b = new Basis(Vector3.Up, -Mathf.DegToRad(DemViewAngles(p, s.Ms).Y));
                Vector3 h = lying ? new Vector3(0.45f, 0.25f, 1f) : new Vector3(0.4f, 0.9f, 0.4f);
                float hy = lying ? 0.25f : (p.Crouched(t) ? 0.65f : 0.92f);
                if (!lying && p.Crouched(t)) h.Y = 0.65f;
                var c0 = feet + Vector3.Up * hy;
                Vector3 P(int i) => c0 + b * new Vector3(h.X * ((i & 1) != 0 ? 1 : -1), h.Y * ((i & 2) != 0 ? 1 : -1), h.Z * ((i & 4) != 0 ? 1 : -1));
                int[] edges = { 0, 1, 2, 3, 4, 5, 6, 7, 0, 2, 1, 3, 4, 6, 5, 7, 0, 4, 1, 5, 2, 6, 3, 7 };
                var cc = new Color(col, 0.9f);
                for (int i = 0; i < edges.Length; i += 2) DemRibbon(_demOvTris, cam, P(edges[i]), P(edges[i + 1]), cc, cc, 1.8f);
            }
            if (s.Labels && !fp && DemPlayerLabelWanted(p, feet, cam))   // DemoLabels.cs: category on + distance
            {
                if (!_demLabels.TryGetValue(p.Ix, out var l) || !IsInstanceValid(l))
                {
                    l = new Label3D { Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, FixedSize = true, PixelSize = 0.0008f, FontSize = 30, OutlineSize = 9, NoDepthTest = true, Shaded = false, DoubleSided = true,
                        OutlineModulate = new Color(0, 0, 0, 0.85f), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, RenderPriority = 20, OutlineRenderPriority = 19, VerticalAlignment = VerticalAlignment.Bottom };
                    _demFxMi.AddChild(l);
                    _demLabels[p.Ix] = l;
                }
                float hp = p.Health.At(t, -1f);
                string state = p.IsDead(t) ? "dead" : p.Wounded(t) ? "wounded" : p.Sleeping(t) ? "sleeping" : "";
                string held = DemHeldName(p, t);
                float dist = p.Ix == s.Watch ? 0f : feet.DistanceTo(wpos);
                l.Text = $"{p.Name}{(p.Npc ? " (NPC)" : "")}\n{(hp >= 0 ? $"♥ {Mathf.CeilToInt(hp)}" : "")}{(state.Length > 0 ? "  " + state : "")}{(held.Length > 0 ? "  " + held : "")}{(dist > 0.5f ? $"  {dist:F0} m" : "")}";
                l.Modulate = col;
                l.GlobalPosition = feet + Vector3.Up * (lying ? 0.8f : 2.05f);
                l.TopLevel = true;
                l.Visible = true;
                shownLabels.Add(p.Ix);
            }
        }
        foreach (var (ix, l) in _demLabels) if (!shownLabels.Contains(ix) && IsInstanceValid(l)) l.Visible = false;
        DemEntLabels(cam);   // DemoLabels.cs: animals, ores, loot, vehicles, other
        DemFlush(_demFxIm, _demFxMat, _demFxTris);
        DemFlush(_demOvIm, _demOvMat, _demOvTris);
    }
}
