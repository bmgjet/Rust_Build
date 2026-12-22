using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Transform gizmo for the selection: Move (arrows + plane squares + centre), Rotate (axis rings + view ring +
// free trackball inside the ring sphere, like the usual "Any" axis), Scale (axis cubes + centre cube).
// Keys 1/2/3 pick the mode, 4 toggles Global/Local, Ctrl snaps (_snapMove m / _snapRot ° / _snapScale).
// Axes follow Rust's convention: red = X, green = Y (up), blue = Z (north / forward).
// Handles keep a constant on-screen size (GzScreenFrac of the viewport height, measured at the pivot's view depth),
// draw over the scene and are picked in screen space with a generous radius; a press near the gizmo that misses
// every handle is swallowed so it never selects/drags the prefab behind. Every drag is one undo step;
// Esc / RMB during a drag cancels it. A readout next to the cursor shows the distance / angle / factor.
public partial class Main
{
    enum GzMode { Move, Rotate, Scale, Select }   // Select: no gizmo; a drag draws a selection box, also from a prefab
    enum GzPart { None, X, Y, Z, XY, XZ, YZ, Free, View, Uniform }

    const float GzScreenFrac = 0.15f;   // arrow length / ring radius ÷ viewport height (standard editor: 0.25·depth ≈ 0.2 of the screen)
    const float GzViewRing = 1.18f;

    GzMode _gzMode = GzMode.Move;
    bool _gzLocal;
    Node3D _gzRoot;
    readonly Dictionary<GzPart, List<MeshInstance3D>> _gzParts = new();
    readonly Dictionary<GzPart, Color> _gzBaseCol = new();
    GzPart _gzHover = GzPart.None, _gzDrag = GzPart.None;
    Vector3 _gzPivot; Basis _gzAxes = Basis.Identity; float _gzScale = 1f;
    Vector3 _gzStartHit; float _gzStartT; Vector2 _gzStartMouse, _gzPrevMouse;
    float _gzPrevAngle, _gzAngle; bool _gzRingLinear; Vector2 _gzRingTan; Vector3 _gzGrab;
    Basis _gzFree = Basis.Identity;
    string _gzReadoutText = "";
    Vector2 _gzMouse;   // last mouse position seen by the gizmo (the readout follows it; GetMousePosition lags warped / synthetic input)
    GTransform _gzInspXf; Inst _gzInspFor;   // inspector numeric fields re-filled when the selection's transform changes
    readonly Dictionary<Inst, GTransform> _gzBefore = new();
    HBoxContainer _gzBar; Button[] _gzBtns; Button _gzSpaceBtn;
    MeshInstance3D _gzRotMi; ImmediateMesh _gzIm; Label _gzReadout;
    bool _gzForceSnap, _gzSynthetic;   // verifier hooks: snap without Ctrl / skip the real-mouse-button release check

    static readonly Color GzRed = new(0.95f, 0.22f, 0.2f), GzGreen = new(0.35f, 0.9f, 0.25f), GzBlue = new(0.25f, 0.5f, 1f), GzHot = new(1f, 0.9f, 0.15f), GzGrey = new(0.85f, 0.85f, 0.85f);

    bool GizmoActive =>
        !_playMode && !_sculptMode && !_paintMode && !_tunnelMode && !_brushMode && !_npcMode && !_vehicleMode && !_ioMode && !_newPathMode
        && _gzMode != GzMode.Select
        && _selected != null && !_selected.Deleted && _selected.Node != null && _selected.Node.IsInsideTree();

    // Rust axes in Godot space: X = +X, Y = +Y, Z (north) = −Z.
    Vector3 GzAxis(int i) => i == 0 ? _gzAxes.X.Normalized() : i == 1 ? _gzAxes.Y.Normalized() : -_gzAxes.Z.Normalized();
    Vector3 GzToCam => (_cam.GlobalPosition - _gzPivot).Normalized();
    float GzViewH => GetViewport().GetVisibleRect().Size.Y;
    float GzLenPx => GzScreenFrac * GzViewH;   // handle length / ring radius in pixels
    bool GzSnapOn => _gzForceSnap || KBHeld("gizmo.snap");

    StandardMaterial3D GzMat(Color c) => new()
    {
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = c, NoDepthTest = true,
        Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 100,
    };

    void GzAdd(GzPart part, Mesh mesh, GTransform xf, Color c)
    {
        var mi = new MeshInstance3D { Mesh = mesh, Transform = xf, MaterialOverride = GzMat(c), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, IgnoreOcclusionCulling = true };   // drawn over everything: the terrain occluder must not cull it (centred gizmo sits inside hills)
        _gzRoot.AddChild(mi);
        if (!_gzParts.TryGetValue(part, out var l)) _gzParts[part] = l = new List<MeshInstance3D>();
        l.Add(mi);
        _gzBaseCol[part] = c;
    }

    // Unit-size handles in gizmo space (x right, y up, z = Rust forward mapped to −Z below).
    // Rotate mode has no meshes here: its rings are rebuilt every frame (front half solid, back half faint).
    void BuildGizmoMeshes()
    {
        _gzRoot?.QueueFree();
        _gzParts.Clear(); _gzBaseCol.Clear();
        _gzRoot = new Node3D { Name = "TransformGizmo", Visible = false };
        AddChild(_gzRoot);
        var shaft = new CylinderMesh { TopRadius = 0.021f, BottomRadius = 0.021f, Height = 0.82f, RadialSegments = 8, Rings = 1 };
        var cone = new CylinderMesh { TopRadius = 0f, BottomRadius = 0.065f, Height = 0.2f, RadialSegments = 12, Rings = 1 };
        var cube = new BoxMesh { Size = new Vector3(0.12f, 0.12f, 0.12f) };
        var quad = new PlaneMesh { Size = new Vector2(0.22f, 0.22f) };
        var centre = new SphereMesh { Radius = 0.065f, Height = 0.13f, RadialSegments = 12, Rings = 6 };
        // direction bases: rotate +Y (mesh axis) onto each Rust axis
        var toX = new Basis(Vector3.Back, -Mathf.Pi / 2f);   // +Y → +X
        var toY = Basis.Identity;
        var toZ = new Basis(Vector3.Right, -Mathf.Pi / 2f);  // +Y → −Z (Rust forward)
        (GzPart part, Basis b, Color c)[] axes = { (GzPart.X, toX, GzRed), (GzPart.Y, toY, GzGreen), (GzPart.Z, toZ, GzBlue) };
        if (_gzMode == GzMode.Move)
        {
            foreach (var (p, b, c) in axes)
            {
                GzAdd(p, shaft, new GTransform(b, b * new Vector3(0, 0.41f, 0)), c);
                GzAdd(p, cone, new GTransform(b, b * new Vector3(0, 0.9f, 0)), c);
            }
            // plane squares (between two axes)
            GzAdd(GzPart.XZ, quad, new GTransform(Basis.Identity, new Vector3(0.2f, 0, -0.2f)), new Color(GzGreen, 0.45f));
            GzAdd(GzPart.XY, quad, new GTransform(new Basis(Vector3.Right, Mathf.Pi / 2f), new Vector3(0.2f, 0.2f, 0)), new Color(GzBlue, 0.45f));
            GzAdd(GzPart.YZ, quad, new GTransform(new Basis(Vector3.Back, Mathf.Pi / 2f), new Vector3(0, 0.2f, -0.2f)), new Color(GzRed, 0.45f));
            GzAdd(GzPart.Free, centre, GTransform.Identity, GzGrey);
        }
        else if (_gzMode == GzMode.Scale)
        {
            foreach (var (p, b, c) in axes)
            {
                GzAdd(p, shaft, new GTransform(b, b * new Vector3(0, 0.41f, 0)), c);
                GzAdd(p, cube, new GTransform(b, b * new Vector3(0, 0.88f, 0)), c);
            }
            GzAdd(GzPart.Uniform, new BoxMesh { Size = new Vector3(0.15f, 0.15f, 0.15f) }, GTransform.Identity, GzGrey);
        }
        if (_gzRotMi == null)
        {
            _gzIm = new ImmediateMesh();
            var m = GzMat(Colors.White); m.VertexColorUseAsAlbedo = true; m.VertexColorIsSrgb = true;   // vertex colours are sRGB like the handle materials (else the rings render washed-out pastel)
            _gzRotMi = new MeshInstance3D { Name = "RotateGizmo", Mesh = _gzIm, MaterialOverride = m, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Visible = false, IgnoreOcclusionCulling = true };
            AddChild(_gzRotMi);
        }
    }

    void GizmoSetMode(GzMode m)
    {
        if (_gzDrag != GzPart.None) GizmoCancel();
        _gzMode = m;
        BuildGizmoMeshes();
        if (_gzBtns != null) for (int i = 0; i < _gzBtns.Length; i++) _gzBtns[i].ButtonPressed = i == (int)m;
        GD.Print($"[gizmo] mode={m} space={(_gzLocal ? "local" : "global")}");
    }

    void GizmoToggleSpace()
    {
        _gzLocal = !_gzLocal;
        if (_gzSpaceBtn != null) _gzSpaceBtn.Text = _gzLocal ? "Local" : "Global";
        GD.Print($"[gizmo] space={(_gzLocal ? "local" : "global")}");
    }

    void BuildGizmoBar()
    {
        // Merged into the top toolbar row (user bug: the old floating bar at (268,2) sat over the
        // MenuBar and covered the Help menu). UpdateToolbar recenters the toolbar each frame,
        // so the extra width is handled.
        if (_toolbar == null || _gzBar != null) return;
        _gzBar = new HBoxContainer { Name = "GizmoBar" };
        _gzBar.AddThemeConstantOverride("separation", 4);
        _gzBar.AddChild(new VSeparator());
        // indexed by GzMode; Select is shown first
        string[] names = { "Move (1)", "Rotate (2)", "Scale (3)", "Select (5)" };
        string[] tips = {
            "Drag an arrow to move along it, a square to move in that plane, the centre to move in the view plane, or the prefab itself. Ctrl snaps; Alt + drag a prefab or an arrow keeps it on the terrain.",
            "Drag a ring to spin about that axis, inside the rings to rotate freely, the outer ring to spin about the view. Ctrl snaps.",
            "Drag a cube to scale along that axis, the centre cube to scale uniformly. Ctrl snaps.",
            "No gizmo: click to select, drag to draw a selection box (also starting on a prefab). Shift adds to the selection, Ctrl removes." };
        _gzBtns = new Button[4];
        foreach (var m in new[] { GzMode.Select, GzMode.Move, GzMode.Rotate, GzMode.Scale })
        {
            var mode = m; int i = (int)m;
            var b = new Button { Text = names[i], ToggleMode = true, ButtonPressed = m == _gzMode, FocusMode = Control.FocusModeEnum.None, TooltipText = tips[i] };
            b.Pressed += () => GizmoSetMode(mode);
            _gzBar.AddChild(b); _gzBtns[i] = b;
        }
        _gzSpaceBtn = new Button { Text = _gzLocal ? "Local" : "Global", FocusMode = Control.FocusModeEnum.None, TooltipText = "Handle orientation (4)" };
        _gzSpaceBtn.Pressed += GizmoToggleSpace;
        _gzBar.AddChild(_gzSpaceBtn);
        _toolbar.AddChild(_gzBar);
    }

    Vector3 SelectionPivot()
    {
        // no list (it was LINQ Where + ToList every frame); the same instances summed in the same order
        int pf2Cnt = 0; var sum = Vector3.Zero;
        foreach (var s in _selection)
        {
            if (s == null || s.Deleted || s.Node == null || !s.Node.IsInsideTree()) continue;
            pf2Cnt++; sum += s.Node.GlobalPosition;
        }
        if (pf2Cnt <= 1) return _selected.Node.GlobalPosition;
        return sum / pf2Cnt;
    }

    // world size of the gizmo unit at the pivot: GzScreenFrac of the viewport height at the pivot's view depth
    float GzWorldScale()
    {
        float depth = Mathf.Max(0.05f, (_gzPivot - _cam.GlobalPosition).Dot(-_cam.GlobalTransform.Basis.Z));
        return depth * 2f * Mathf.Tan(Mathf.DegToRad(_cam.Fov) * 0.5f) * GzScreenFrac;
    }

    // Per-frame: place the gizmo at the selection, keep it a constant size on screen.
    void UpdateTransformGizmo()
    {
        if (_gzRoot == null) BuildGizmoMeshes();
        BuildGizmoBar();
        if (_gzDrag != GzPart.None)
        {
            if (KBHeld("edit.escape") || Input.IsMouseButtonPressed(MouseButton.Right)) GizmoCancel();
            else if (!_gzSynthetic && !Input.IsMouseButtonPressed(MouseButton.Left)) GizmoMouseUp();   // release lost (over UI / while captured)
        }
        GzInspSync();
        bool on = GizmoActive && (_gzCentred || !_cam.IsPositionBehind(_selected.Node.GlobalPosition));   // ViewOptions.cs: centred gizmo shows even when the pivot is behind
        _gzRoot.Visible = on && _gzMode != GzMode.Rotate;
        _gzRotMi.Visible = on && _gzMode == GzMode.Rotate;
        if (_gzReadout != null) _gzReadout.Visible = on && _gzDrag != GzPart.None && _gzReadoutText != "";
        if (!on) { _gzHover = GzPart.None; return; }
        if (_gzDrag == GzPart.None)
        {
            _gzOpPivot = SelectionPivotCached();   // PerfEdit.cs
            _gzPivot = GzDisplayPivot(_gzOpPivot);   // ViewOptions.cs: screen centre when Keep Gizmo Centered
            _gzAxes = _gzLocal ? _selected.Node.GlobalTransform.Basis.Orthonormalized() : Basis.Identity;
        }
        _gzScale = GzWorldScale();
        var hot = _gzDrag != GzPart.None ? _gzDrag : _gzHover;
        if (_gzMode == GzMode.Rotate) DrawRotateGizmo(hot);
        else
        {
            _gzRoot.GlobalTransform = new GTransform(_gzAxes.Scaled(Vector3.One * _gzScale), _gzPivot);
            foreach (var kv in _gzParts)
            {
                var c = kv.Key == hot ? GzHot : _gzBaseCol[kv.Key];
                bool dim = _gzDrag != GzPart.None && kv.Key != _gzDrag;
                foreach (var mi in kv.Value) ((StandardMaterial3D)mi.MaterialOverride).AlbedoColor = new Color(c, _gzBaseCol[kv.Key].A * (dim ? 0.35f : 1f));
            }
        }
        if (_gzReadout != null && _gzReadout.Visible)
        {
            _gzReadout.Text = _gzReadoutText;
            _gzReadout.Position = _gzMouse + new Vector2(18, -30);
        }
    }

    // The inspector's numeric fields were only filled on selection change, so after a gizmo drag / undo they showed the
    // old values and "Apply Transform" snapped the prefab back. Re-fill them whenever the transform changed (not mid-drag;
    // PopulateInspectorFields still skips while a field has focus).
    void GzInspSync()
    {
        var s = _selected;
        if (s == null || s.Deleted || s.Node == null || !s.Node.IsInsideTree()) { _gzInspFor = null; return; }
        var xf = s.Node.GlobalTransform;
        if (_gzInspFor == s && xf == _gzInspXf) return;
        bool same = _gzInspFor == s;
        _gzInspFor = s; _gzInspXf = xf;
        if (same && _gzDrag == GzPart.None && !_dragging && _inspPopulatedFor == s) _inspPopulatedFor = null;
    }

    static void GzRingUV(Vector3 n, out Vector3 u, out Vector3 v)
    {
        u = Mathf.Abs(n.Dot(Vector3.Up)) < 0.9f ? n.Cross(Vector3.Up).Normalized() : n.Cross(Vector3.Right).Normalized();
        v = n.Cross(u);
    }

    // Screen-facing ribbon through world points (constant pixel width), coloured per segment.
    void GzRibbon(IReadOnlyList<Vector3> pts, float widthPx, System.Func<int, Color> col)
    {
        float half = widthPx * 0.5f * _gzScale / GzLenPx;
        var toCam = GzToCam;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i]; var b = pts[i + 1];
            var s = (b - a).Cross(toCam); if (s.LengthSquared() < 1e-12f) continue;
            s = s.Normalized() * half;
            var c = col(i);
            _gzIm.SurfaceSetColor(c); _gzIm.SurfaceAddVertex(a - s);
            _gzIm.SurfaceSetColor(c); _gzIm.SurfaceAddVertex(a + s);
            _gzIm.SurfaceSetColor(c); _gzIm.SurfaceAddVertex(b + s);
            _gzIm.SurfaceSetColor(c); _gzIm.SurfaceAddVertex(a - s);
            _gzIm.SurfaceSetColor(c); _gzIm.SurfaceAddVertex(b + s);
            _gzIm.SurfaceSetColor(c); _gzIm.SurfaceAddVertex(b - s);
        }
    }

    void GzFan(Vector3 centre, Vector3 u, Vector3 v, float r, float a0, float a1, Color c, int segs = 48)
    {
        for (int s = 0; s < segs; s++)
        {
            float t0 = a0 + (a1 - a0) * s / segs, t1 = a0 + (a1 - a0) * (s + 1) / segs;
            _gzIm.SurfaceSetColor(c); _gzIm.SurfaceAddVertex(centre);
            _gzIm.SurfaceSetColor(c); _gzIm.SurfaceAddVertex(centre + (u * Mathf.Cos(t0) + v * Mathf.Sin(t0)) * r);
            _gzIm.SurfaceSetColor(c); _gzIm.SurfaceAddVertex(centre + (u * Mathf.Cos(t1) + v * Mathf.Sin(t1)) * r);
        }
    }

    void DrawRotateGizmo(GzPart hot)
    {
        _gzRotMi.GlobalTransform = GTransform.Identity;
        _gzIm.ClearSurfaces();
        _gzIm.SurfaceBegin(Mesh.PrimitiveType.Triangles);
        var toCam = GzToCam; float R = _gzScale;
        bool dragging = _gzDrag != GzPart.None;
        GzRingUV(toCam, out var cu, out var cv);
        var circle = new List<Vector3>(97);
        // free-rotate sphere: silhouette circle, filled while hovered / dragged
        if (hot == GzPart.Free) GzFan(_gzPivot, cu, cv, R, 0f, Mathf.Tau, new Color(1, 1, 1, dragging ? 0.14f : 0.08f), 64);
        for (int s = 0; s <= 96; s++) { float a = Mathf.Tau * s / 96f; circle.Add(_gzPivot + (cu * Mathf.Cos(a) + cv * Mathf.Sin(a)) * R); }
        float silA = dragging && _gzDrag != GzPart.Free ? 0.12f : 0.35f;
        GzRibbon(circle, hot == GzPart.Free ? 2.5f : 1.5f, _ => new Color(GzGrey, hot == GzPart.Free ? 0.8f : silA));
        Color[] cols = { GzRed, GzGreen, GzBlue };
        for (int i = 0; i < 3; i++)
        {
            var part = GzPart.X + i;
            if (dragging && _gzDrag != part && _gzDrag != GzPart.Free) continue;   // only the active ring while spinning
            var n = GzAxis(i); GzRingUV(n, out var u, out var v);
            var pts = new List<Vector3>(97);
            for (int s = 0; s <= 96; s++) { float a = Mathf.Tau * s / 96f; pts.Add(_gzPivot + (u * Mathf.Cos(a) + v * Mathf.Sin(a)) * R); }
            var c = part == hot ? GzHot : cols[i];
            float fa = _gzDrag == GzPart.Free ? 0.3f : 1f;
            GzRibbon(pts, part == hot ? 7f : 4.5f, k => ((pts[k] + pts[k + 1]) * 0.5f - _gzPivot).Dot(toCam) >= -0.02f * R ? new Color(c, fa) : new Color(c, 0.16f * fa));
        }
        if (!dragging || _gzDrag == GzPart.View)
        {
            for (int s = 0; s <= 96; s++) circle[s] = _gzPivot + (circle[s] - _gzPivot) * GzViewRing;
            GzRibbon(circle, hot == GzPart.View ? 6f : 3f, _ => hot == GzPart.View ? GzHot : new Color(GzGrey, 0.8f));
        }
        // swept-angle pie while spinning a ring
        if (dragging && _gzDrag >= GzPart.X && _gzDrag <= GzPart.Z && Mathf.Abs(_gzAngle) > 1e-4f)
        {
            var n = GzAxis(_gzDrag - GzPart.X);
            var r0 = (_gzGrab - _gzPivot); r0 -= n * r0.Dot(n);
            if (r0.LengthSquared() > 1e-10f)
            {
                var u = r0.Normalized(); var v = n.Cross(u);
                float a = GzSnapOn ? Mathf.DegToRad(Snap(Mathf.RadToDeg(_gzAngle), _snapRot)) : _gzAngle;
                GzFan(_gzPivot, u, v, R, 0f, a, new Color(cols[_gzDrag - GzPart.X], 0.22f), Mathf.Clamp((int)(Mathf.Abs(a) * 20), 4, 256));
                GzRibbon(new[] { _gzPivot, _gzPivot + u * R }, 1.5f, _ => new Color(1, 1, 1, 0.6f));
                GzRibbon(new[] { _gzPivot, _gzPivot + (u * Mathf.Cos(a) + v * Mathf.Sin(a)) * R }, 1.5f, _ => new Color(1, 1, 1, 0.9f));
            }
        }
        _gzIm.SurfaceEnd();
    }

    // ---- picking (screen space) ----
    static float DistToSegment2D(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a; float l2 = ab.LengthSquared();
        float t = l2 < 1e-6f ? 0f : Mathf.Clamp((p - a).Dot(ab) / l2, 0f, 1f);
        return (a + ab * t - p).Length();
    }

    bool RayPlaneHit(Vector2 mouse, Vector3 n, Vector3 p0, out Vector3 hit)
    {
        hit = default;
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        float den = d.Dot(n);
        if (Mathf.Abs(den) < 1e-5f) return false;
        float t = (p0 - o).Dot(n) / den;
        if (t < 0f) return false;
        hit = o + d * t; return true;
    }

    float GzTol => Mathf.Max(12f, 0.075f * GzLenPx);

    // nearest front-facing ring sample; returns screen distance and the ring angle there
    float RingScreenDist(Vector2 mouse, int i, out float bestA)
    {
        var n = GzAxis(i); GzRingUV(n, out var u, out var v);
        var toCam = GzToCam; float best = float.MaxValue; bestA = 0f;
        Vector2 prev = default; float prevA = 0f; bool prevFront = false;
        for (int s = 0; s <= 72; s++)
        {
            float a = Mathf.Tau * s / 72f;
            var wp = _gzPivot + (u * Mathf.Cos(a) + v * Mathf.Sin(a)) * _gzScale;
            var sp = _cam.UnprojectPosition(wp);
            bool front = (wp - _gzPivot).Dot(toCam) > -0.1f * _gzScale;
            if (s > 0 && front && prevFront)
            {
                float d = DistToSegment2D(mouse, prev, sp);
                if (d < best) { best = d; float l2 = (sp - prev).LengthSquared(); float f = l2 < 1e-6f ? 0f : Mathf.Clamp((mouse - prev).Dot(sp - prev) / l2, 0f, 1f); bestA = Mathf.Lerp(prevA, a, f); }
            }
            prev = sp; prevA = a; prevFront = front;
        }
        return best;
    }

    GzPart GizmoPick(Vector2 mouse)
    {
        if (!GizmoActive || _gzRoot == null || _cam.IsPositionBehind(_gzPivot)) return GzPart.None;
        if (!_gzRoot.Visible && !_gzRotMi.Visible) return GzPart.None;
        var c2 = _cam.UnprojectPosition(_gzPivot);
        float L = GzLenPx, tol = GzTol;
        if (_gzMode == GzMode.Move || _gzMode == GzMode.Scale)
        {
            if ((mouse - c2).Length() < Mathf.Max(13f, 0.1f * L)) return _gzMode == GzMode.Move ? GzPart.Free : GzPart.Uniform;
            if (_gzMode == GzMode.Move)
            {
                // plane squares first (they sit between the arrows); skip squares seen edge-on
                (GzPart p, int a, int b)[] planes = { (GzPart.XZ, 0, 2), (GzPart.XY, 0, 1), (GzPart.YZ, 1, 2) };
                foreach (var (p, a, b) in planes)
                {
                    var n = GzAxis(a).Cross(GzAxis(b)).Normalized();
                    if (Mathf.Abs(n.Dot(_cam.ProjectRayNormal(mouse))) < 0.12f) continue;
                    if (!RayPlaneHit(mouse, n, _gzPivot, out var h)) continue;
                    var rel = (h - _gzPivot) / _gzScale;
                    float u = rel.Dot(GzAxis(a)), v = rel.Dot(GzAxis(b));
                    if (u > 0.07f && u < 0.34f && v > 0.07f && v < 0.34f) return p;
                }
            }
            GzPart best = GzPart.None; float bd = tol;
            for (int i = 0; i < 3; i++)
            {
                var e2 = _cam.UnprojectPosition(_gzPivot + GzAxis(i) * _gzScale);
                if ((e2 - c2).Length() < 0.12f * L) continue;   // axis pointing at the camera: unusable, don't let it steal clicks
                float d = DistToSegment2D(mouse, c2, e2);
                if (d < bd) { bd = d; best = (GzPart)(GzPart.X + i); }
            }
            return best;
        }
        // rotate: nearest ring (front half), then the view ring, then free rotation anywhere inside the sphere
        GzPart rb = GzPart.None; float rd = tol;
        for (int i = 0; i < 3; i++)
        {
            float d = RingScreenDist(mouse, i, out _);
            if (d < rd) { rd = d; rb = (GzPart)(GzPart.X + i); }
        }
        if (rb != GzPart.None) return rb;
        float dist = (mouse - c2).Length();
        float rr = GzRingPx();
        if (Mathf.Abs(dist - rr * GzViewRing) < tol) return GzPart.View;
        if (dist < rr) return GzPart.Free;
        return GzPart.None;
    }

    float GzRingPx() => (_cam.UnprojectPosition(_gzPivot + _cam.GlobalTransform.Basis.X * _gzScale) - _cam.UnprojectPosition(_gzPivot)).Length();

    // Close to the gizmo but on no handle: the press is swallowed (no selection change, no prefab drag).
    bool GizmoNear(Vector2 mouse)
    {
        if (!GizmoActive || _gzRoot == null || _cam.IsPositionBehind(_gzPivot)) return false;
        var c2 = _cam.UnprojectPosition(_gzPivot);
        float guard = GzTol + 12f;
        if (_gzMode == GzMode.Rotate) return (mouse - c2).Length() < GzRingPx() * GzViewRing + guard;
        if ((mouse - c2).Length() < guard + 6f) return true;
        for (int i = 0; i < 3; i++)
            if (DistToSegment2D(mouse, c2, _cam.UnprojectPosition(_gzPivot + GzAxis(i) * _gzScale * 1.05f)) < guard) return true;
        return false;
    }

    // closest-point parameter along the axis line (pivot + axis·t) to the mouse ray
    float AxisParam(Vector2 mouse, Vector3 axis)
    {
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        var w0 = _gzPivot - o;
        float a = axis.Dot(axis), b = axis.Dot(d), c = d.Dot(d), dd = axis.Dot(w0), e = d.Dot(w0);
        float den = a * c - b * b;
        if (Mathf.Abs(den) < 1e-6f) return 0f;
        return (b * e - c * dd) / den;
    }

    Vector3 GzPlaneNormal(GzPart p) => p switch
    {
        GzPart.XZ => GzAxis(1),
        GzPart.XY => GzAxis(2),
        GzPart.YZ => GzAxis(0),
        _ => GzToCam,
    };

    float RingAngle(Vector2 mouse, Vector3 n, float fallback)
    {
        if (!RayPlaneHit(mouse, n, _gzPivot, out var h)) return fallback;
        GzRingUV(n, out var u, out var v);
        var r = h - _gzPivot;
        return Mathf.Atan2(r.Dot(v), r.Dot(u));
    }

    float ScreenAngle(Vector2 mouse) { var c = _cam.UnprojectPosition(_gzPivot); return Mathf.Atan2(mouse.Y - c.Y, mouse.X - c.X); }

    bool GizmoMouseDown(Vector2 mouse)
    {
        var part = GizmoPick(mouse);
        if (part == GzPart.None) return GizmoNear(mouse);
        _gzDrag = part; _gzHover = part; _gzStartMouse = _gzPrevMouse = _gzMouse = mouse;
        _gzAngle = 0f; _gzFree = Basis.Identity; _gzReadoutText = "";
        _gzBefore.Clear();
        foreach (var s in _selection)
            if (s != null && !s.Deleted && s.Node != null && s.Node.IsInsideTree() && !SelBlocked(s)) _gzBefore[s] = s.Node.GlobalTransform;
        if (!_gzBefore.ContainsKey(_selected) && !SelBlocked(_selected)) _gzBefore[_selected] = _selected.Node.GlobalTransform;
        if (part >= GzPart.X && part <= GzPart.Z && _gzMode != GzMode.Rotate) _gzStartT = AxisParam(mouse, GzAxis(part - GzPart.X));
        if (_gzMode == GzMode.Move && (part == GzPart.XY || part == GzPart.XZ || part == GzPart.YZ || part == GzPart.Free))
            RayPlaneHit(mouse, GzPlaneNormal(part), _gzPivot, out _gzStartHit);
        if (_gzMode == GzMode.Rotate)
        {
            if (part == GzPart.View) _gzPrevAngle = ScreenAngle(mouse);
            else if (part != GzPart.Free)
            {
                int i = part - GzPart.X; var n = GzAxis(i);
                RingScreenDist(mouse, i, out float a0);
                GzRingUV(n, out var u, out var v);
                _gzGrab = _gzPivot + (u * Mathf.Cos(a0) + v * Mathf.Sin(a0)) * _gzScale;
                // ring facing the camera: follow the mouse round the ring exactly; edge-on: angle from travel along the tangent
                _gzRingLinear = Mathf.Abs(n.Dot(GzToCam)) < 0.22f;
                var tan2 = _cam.UnprojectPosition(_gzPivot + (u * Mathf.Cos(a0 + 0.02f) + v * Mathf.Sin(a0 + 0.02f)) * _gzScale) - _cam.UnprojectPosition(_gzGrab);
                _gzRingTan = tan2.LengthSquared() > 1e-8f ? tan2.Normalized() : Vector2.Right;
                _gzPrevAngle = RingAngle(mouse, n, 0f);
                if (!RayPlaneHit(mouse, n, _gzPivot, out _)) _gzRingLinear = true;
            }
        }
        return true;
    }

    static float Snap(float v, float step) => step > 0f ? Mathf.Round(v / step) * step : v;

    void GzApplyRotation(Basis rot)
    {
        var pv = CpePivotOr(_gzOpPivot);   // CpePivot.cs: the Custom Prefab Editor's own rotation pivot
        foreach (var kv in _gzBefore)
        {
            var x = kv.Value;
            kv.Key.Node.GlobalTransform = new GTransform(rot * x.Basis, pv + rot * (x.Origin - pv));
            kv.Key.Modified = true;
        }
    }

    void GizmoMouseMove(Vector2 mouse)
    {
        _gzMouse = mouse;
        if (_gzDrag == GzPart.None) { _gzHover = GizmoPick(mouse); return; }
        bool snap = GzSnapOn;
        if (_gzMode == GzMode.Move)
        {
            Vector3 delta;
            if (_gzDrag >= GzPart.X && _gzDrag <= GzPart.Z)
            {
                var ax = GzAxis(_gzDrag - GzPart.X);
                if (Mathf.Abs(ax.Dot(_cam.ProjectRayNormal(mouse))) > 0.995f) return;   // axis along the view ray: ill-defined
                float t = AxisParam(mouse, ax) - _gzStartT;
                if (snap) t = Snap(t, _snapMove);
                delta = ax * t;
                _gzReadoutText = $"{"XYZ"[_gzDrag - GzPart.X]}  {t * GameAxisSign(_gzDrag - GzPart.X, false):+0.00;-0.00} m";
            }
            else
            {
                var n = GzPlaneNormal(_gzDrag);
                if (_gzDrag != GzPart.Free && Mathf.Abs(n.Dot(_cam.ProjectRayNormal(mouse))) < 0.03f) return;   // grazing plane
                if (!RayPlaneHit(mouse, n, _gzPivot, out var h)) return;
                delta = h - _gzStartHit;
                delta -= n * delta.Dot(n);
                if (snap) delta = new Vector3(Snap(delta.X, _snapMove), Snap(delta.Y, _snapMove), Snap(delta.Z, _snapMove));
                _gzReadoutText = $"Δ  x {delta.X:0.00}  y {delta.Y:0.00}  z {-delta.Z:0.00} m";
            }
            bool ground = GroundFollowHeld && _gzDrag is GzPart.X or GzPart.Z or GzPart.XZ or GzPart.Free;
            if (ground) delta.Y = 0f;
            foreach (var kv in _gzBefore) { var x = kv.Value; x.Origin += delta; kv.Key.Node.GlobalTransform = x; kv.Key.Modified = true; }
            if (ground) { GroundFollowApply(_gzBefore.Keys); _gzReadoutText += "  · on ground"; }
        }
        else if (_gzMode == GzMode.Rotate)
        {
            if (_gzDrag == GzPart.Free)
            {
                // trackball: mouse travel rotates about the camera's up / right axes, 1 rad per ring radius of travel
                var d = mouse - _gzPrevMouse;
                float L = Mathf.Max(20f, GzRingPx());
                if (d.LengthSquared() > 0f)
                {
                    var cb = _cam.GlobalTransform.Basis;
                    var ax = (cb.Y * d.X + cb.X * d.Y).Normalized();
                    _gzFree = (new Basis(ax, d.Length() / L) * _gzFree).Orthonormalized();
                }
                var rot = _gzFree;
                if (snap && _gzBefore.TryGetValue(_selected, out var b0x))
                {
                    // snap the primary's resulting orientation to whole _snapRot steps per Euler axis
                    var b0 = b0x.Basis.Orthonormalized();
                    var e = (rot * b0).Orthonormalized().GetEuler();
                    var es = new Vector3(Mathf.DegToRad(Snap(Mathf.RadToDeg(e.X), _snapRot)), Mathf.DegToRad(Snap(Mathf.RadToDeg(e.Y), _snapRot)), Mathf.DegToRad(Snap(Mathf.RadToDeg(e.Z), _snapRot)));
                    rot = Basis.FromEuler(es) * b0.Inverse();
                }
                GzApplyRotation(rot);
                var q = rot.GetRotationQuaternion();
                _gzReadoutText = $"Free  {Mathf.RadToDeg(q.GetAngle()):0.0}°";
            }
            else
            {
                Vector3 axis;
                if (_gzDrag == GzPart.View)
                {
                    axis = GzToCam;
                    float a = ScreenAngle(mouse);
                    _gzAngle -= Mathf.Wrap(a - _gzPrevAngle, -Mathf.Pi, Mathf.Pi);
                    _gzPrevAngle = a;
                }
                else
                {
                    axis = GzAxis(_gzDrag - GzPart.X);
                    if (_gzRingLinear) _gzAngle = (mouse - _gzStartMouse).Dot(_gzRingTan) / Mathf.Max(20f, GzRingPx());
                    else
                    {
                        float a = RingAngle(mouse, axis, _gzPrevAngle);
                        _gzAngle += Mathf.Wrap(a - _gzPrevAngle, -Mathf.Pi, Mathf.Pi);
                        _gzPrevAngle = a;
                    }
                }
                float ang = snap ? Mathf.DegToRad(Snap(Mathf.RadToDeg(_gzAngle), _snapRot)) : _gzAngle;
                GzApplyRotation(new Basis(axis.Normalized(), ang));
                _gzReadoutText = $"{(_gzDrag == GzPart.View ? "View" : "XYZ"[_gzDrag - GzPart.X].ToString())}  {Mathf.RadToDeg(ang) * (_gzDrag == GzPart.View ? 1f : GameAxisSign(_gzDrag - GzPart.X, true)):0.0}°";
            }
        }
        else
        {
            if (_gzDrag == GzPart.Uniform)
            {
                float f = Mathf.Max(0.01f, 1f + (mouse.X - _gzStartMouse.X - (mouse.Y - _gzStartMouse.Y)) / Mathf.Max(60f, GzLenPx));
                if (snap) f = GzSnapScale(f);
                foreach (var kv in _gzBefore)
                {
                    var x = kv.Value;
                    kv.Key.Node.GlobalTransform = new GTransform(x.Basis.Scaled(Vector3.One * f), _gzOpPivot + (x.Origin - _gzOpPivot) * f);
                    kv.Key.Modified = true;
                }
                _gzReadoutText = $"×{f:0.000}";
            }
            else
            {
                int i = _gzDrag - GzPart.X;
                float t0 = Mathf.Abs(_gzStartT) < 0.05f * _gzScale ? 0.05f * _gzScale * Mathf.Sign(_gzStartT == 0 ? 1 : _gzStartT) : _gzStartT;
                float f = Mathf.Max(0.01f, AxisParam(mouse, GzAxis(i)) / t0);
                if (snap) f = GzSnapScale(f);
                // scale along the object's own axis (Rust Z = Godot −Z, same magnitude)
                var sv = new Vector3(i == 0 ? f : 1f, i == 1 ? f : 1f, i == 2 ? f : 1f);
                foreach (var kv in _gzBefore)
                {
                    var x = kv.Value;
                    kv.Key.Node.GlobalTransform = new GTransform(x.Basis * Basis.FromScale(sv), x.Origin);
                    kv.Key.Modified = true;
                }
                _gzReadoutText = $"{"XYZ"[i]}  ×{f:0.000}";
            }
        }
        _gzPrevMouse = mouse;
        GzEnsureReadout();
        SetPrimaryBox(_selected);
    }

    void GzEnsureReadout()
    {
        if (_gzReadout != null || _uiLayer == null) return;
        _gzReadout = new Label { Name = "GizmoReadout", Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore };
        _gzReadout.AddThemeColorOverride("font_color", new Color(1f, 0.95f, 0.6f));
        _gzReadout.AddThemeColorOverride("font_outline_color", Colors.Black);
        _gzReadout.AddThemeConstantOverride("outline_size", 5);
        _gzReadout.AddThemeFontSizeOverride("font_size", 15);
        _uiLayer.AddChild(_gzReadout);
    }

    void GizmoMouseUp()
    {
        if (_gzDrag == GzPart.None) return;
        var ops = new List<IUndoable>();
        bool trig = false;
        foreach (var kv in _gzBefore)
        {
            var ins = kv.Key;
            if (ins.Node == null || !ins.Node.IsInsideTree()) continue;
            var cur = ins.Node.GlobalTransform;
            if (cur != kv.Value) { ops.Add(new TransformOp(this, ins, kv.Value, cur)); if (IsTriggerVolume(PathOf(ins))) trig = true; }
        }
        string label = _gzMode == GzMode.Move ? "move" : _gzMode == GzMode.Rotate ? "rotate" : "scale";
        if (ops.Count == 1) Push(ops[0]);
        else if (ops.Count > 1) Push(new CompositeOp(label, ops));
        if (trig) { RebuildWaterCullVolumes(); BuildWaterMesh(); }
        if (ops.Count > 0) GD.Print($"[gizmo] {label} {_gzDrag} {_gzReadoutText} ({ops.Count} prefab(s))");
        _gzBefore.Clear();
        _gzDrag = GzPart.None; _gzReadoutText = "";
        if (_gzReadout != null) _gzReadout.Visible = false;
    }

    // Esc / RMB mid-drag: put everything back, no undo step.
    void GizmoCancel()
    {
        if (_gzDrag == GzPart.None) return;
        foreach (var kv in _gzBefore)
            if (kv.Key.Node != null && kv.Key.Node.IsInsideTree()) kv.Key.Node.GlobalTransform = kv.Value;
        _gzBefore.Clear();
        _gzDrag = GzPart.None; _gzReadoutText = "";
        if (_gzReadout != null) _gzReadout.Visible = false;
        if (_selected != null) SetPrimaryBox(_selected);
        GD.Print("[gizmo] drag cancelled");
    }


}
