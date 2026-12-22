using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Cinematic mode, part 5: the camera path in the 3D view while the window is open — the smooth path line, look rays,
// node spheres with numbers (constant screen size), the target marker and move arrows on the selected node. Click a node
// to select it, drag it (camera-facing plane) or an arrow (one axis); every drag is one undo step. "Pick Look Point"
// takes the next click in the view (geometry, else terrain). All of it lives on CinVizLayer, which the video camera
// leaves out unless Show ▸ Camera path is ticked.
public partial class Main
{
    Node3D _cinVizRoot; MeshInstance3D _cinLine; ImmediateMesh _cinLineMesh;
    readonly List<MeshInstance3D> _cinNodeMi = new(); readonly List<Label3D> _cinNodeLbl = new();
    Node3D _cinArrows; readonly Node3D[] _cinAxis = new Node3D[3];
    StandardMaterial3D _cinMatNode, _cinMatSel, _cinMatPause, _cinMatLine;
    readonly StandardMaterial3D[] _cinMatAxis = new StandardMaterial3D[3];
    bool _cinVizDirty = true, _cinPickLook;
    int _cinDrag = -1, _cinHoverAxis = -1; Vector3 _cinDragPos0, _cinDragHit0; float _cinDragT0; List<CinPath> _cinDragBefore;
    const float CinNodePx = 8f, CinArrowPx = 90f;
    static readonly Color[] CinAxisCol = { new(0.95f, 0.22f, 0.2f), new(0.35f, 0.9f, 0.25f), new(0.25f, 0.5f, 1f) };

    StandardMaterial3D CinMat(Color c, bool vcol = false) => new()
    {
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = c, NoDepthTest = true, VertexColorUseAsAlbedo = vcol,
        Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 90, DisableFog = true,
    };
    static void CinLayerRec(Node n) { if (n is VisualInstance3D vi) vi.Layers = CinVizLayer; foreach (var c in n.GetChildren()) CinLayerRec(c); }

    void CinVizEnsure()
    {
        if (_cinVizRoot != null && IsInstanceValid(_cinVizRoot)) return;
        _cinVizRoot = new Node3D { Name = "CinemaPathViz", Visible = false };
        AddChild(_cinVizRoot);
        _cinMatNode = CinMat(new Color(1f, 0.82f, 0.35f, 0.95f)); _cinMatSel = CinMat(new Color(1f, 1f, 0.2f)); _cinMatPause = CinMat(new Color(0.3f, 0.9f, 1f, 0.95f));
        _cinMatLine = CinMat(Colors.White, true);
        _cinLineMesh = new ImmediateMesh();
        _cinLine = new MeshInstance3D { Name = "Line", Mesh = _cinLineMesh, MaterialOverride = _cinMatLine, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _cinVizRoot.AddChild(_cinLine);
        _cinArrows = new Node3D { Name = "Arrows", Visible = false };
        _cinVizRoot.AddChild(_cinArrows);
        for (int a = 0; a < 3; a++)
        {
            _cinMatAxis[a] = CinMat(CinAxisCol[a]);
            var ax = new Node3D();
            var shaft = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.025f, BottomRadius = 0.025f, Height = 0.8f, RadialSegments = 8 }, Position = new Vector3(0, 0.4f, 0), MaterialOverride = _cinMatAxis[a] };
            var head = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0f, BottomRadius = 0.08f, Height = 0.2f, RadialSegments = 12 }, Position = new Vector3(0, 0.9f, 0), MaterialOverride = _cinMatAxis[a] };
            ax.AddChild(shaft); ax.AddChild(head);
            // +Y mesh → axis: X = +X, Y = up, Z = Rust north (Godot −Z)
            ax.Basis = a == 0 ? new Basis(Vector3.Back, -Mathf.Pi / 2) : a == 2 ? new Basis(Vector3.Right, -Mathf.Pi / 2) : Basis.Identity;
            _cinArrows.AddChild(ax); _cinAxis[a] = ax;
        }
        CinLayerRec(_cinVizRoot);
    }
    Vector3 CinAxisDir(int a) => a == 0 ? Vector3.Right : a == 1 ? Vector3.Up : Vector3.Forward;

    void CinVizRebuild(CinPath p)
    {
        _cinVizDirty = false;
        _cinLineMesh.ClearSurfaces();
        while (_cinNodeMi.Count > p.Nodes.Count) { _cinNodeMi[^1].QueueFree(); _cinNodeMi.RemoveAt(_cinNodeMi.Count - 1); _cinNodeLbl[^1].QueueFree(); _cinNodeLbl.RemoveAt(_cinNodeLbl.Count - 1); }
        var sphere = new SphereMesh { Radius = 1f, Height = 2f, RadialSegments = 12, Rings = 6 };
        while (_cinNodeMi.Count < p.Nodes.Count)
        {
            var mi = new MeshInstance3D { Mesh = sphere, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Layers = CinVizLayer };
            var lb = new Label3D { FixedSize = true, PixelSize = 0.0011f, FontSize = 22, OutlineSize = 8, NoDepthTest = true, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Layers = CinVizLayer, RenderPriority = 95, OutlineRenderPriority = 94 };
            _cinVizRoot.AddChild(mi); _cinVizRoot.AddChild(lb);
            _cinNodeMi.Add(mi); _cinNodeLbl.Add(lb);
        }
        for (int i = 0; i < p.Nodes.Count; i++)
        {
            var n = p.Nodes[i];
            _cinNodeMi[i].MaterialOverride = i == _cinSelNode ? _cinMatSel : n.Pause > 0 ? _cinMatPause : _cinMatNode;
            _cinNodeLbl[i].Text = $"{i + 1}{(n.Pause > 0 ? $"  (pause {n.Pause:0.#} s)" : "")}";
            _cinNodeLbl[i].Modulate = i == _cinSelNode ? new Color(1f, 1f, 0.4f) : Colors.White;
        }
        if (p.Nodes.Count == 0) return;
        var tl = CinTl(p);
        _cinLineMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
        void L(Vector3 a, Vector3 b, Color c) { _cinLineMesh.SurfaceSetColor(c); _cinLineMesh.SurfaceAddVertex(a); _cinLineMesh.SurfaceSetColor(c); _cinLineMesh.SurfaceAddVertex(b); }
        int samples = Math.Clamp((int)(tl.Length / 1.5f), 2, 1500);
        var prev = tl.PosAt(0f);
        for (int i = 1; i <= samples && tl.Length > 0; i++) { var q = tl.PosAt(tl.Length * i / samples); L(prev, q, new Color(1f, 0.6f, 0.15f, 0.95f)); prev = q; }
        // look rays at each node and the camera direction every few seconds
        for (int i = 0; i < p.Nodes.Count; i++)
        {
            var n = p.Nodes[i];
            var look = n.Look switch { 1 => n.LookPt, 2 => n.Pos + tl.Tangent(tl.NodeS[i]) * 12f, 3 => n.Pos + n.Dir.Normalized() * 12f, _ => p.HasTarget ? p.Target : n.Pos + tl.Tangent(tl.NodeS[i]) * 12f };
            var d = look - n.Pos;
            float len = n.Look == 1 || (n.Look == 0 && p.HasTarget) ? d.Length() : 12f;
            L(n.Pos, n.Pos + d.Normalized() * Mathf.Min(len, 4000f), n.Look == 1 ? new Color(1f, 0.35f, 0.9f, 0.8f) : new Color(0.3f, 0.85f, 1f, 0.55f));
            if (n.Look == 1) for (int k = 0; k < 3; k++) { var o = CinAxisDir(k) * 2f; L(n.LookPt - o, n.LookPt + o, new Color(1f, 0.35f, 0.9f)); }
        }
        if (tl.Total > 0)
            for (float t = 0; t <= tl.Total; t += Mathf.Max(1f, tl.Total / 40f))
            {
                tl.Eval(t, out var pos, out var b, out _);
                L(pos, pos - b.Z * 6f, new Color(1f, 1f, 1f, 0.45f));
            }
        if (p.HasTarget)
        {
            var c = p.Target; var tc = new Color(1f, 0.25f, 0.25f, 0.9f);
            L(c, c + Vector3.Up * 25f, tc);
            for (int k = 0; k < 32; k++) { float a0 = k * Mathf.Tau / 32, a1 = (k + 1) * Mathf.Tau / 32; L(c + new Vector3(Mathf.Cos(a0), 0, Mathf.Sin(a0)) * 6f, c + new Vector3(Mathf.Cos(a1), 0, Mathf.Sin(a1)) * 6f, tc); }
        }
        _cinLineMesh.SurfaceEnd();
    }

    float CinPxToWorld(Camera3D cam, Vector3 at, float px)
    {
        float h = GetViewport().GetVisibleRect().Size.Y;
        if (cam == _recCam && _recSv != null) h = _recSv.Size.Y;
        float dist = Mathf.Max(0.1f, (at - cam.GlobalPosition).Dot(-cam.GlobalTransform.Basis.Z));
        return 2f * dist * Mathf.Tan(Mathf.DegToRad(cam.Fov) * 0.5f) * px / Mathf.Max(1f, h);
    }

    void CinVizTick()
    {
        var p = CinCurPath;
        bool show = p != null && _cinWin != null && _cinWin.Visible && world != null && (!_cinPlaying || CinVisOn("campath"));
        if (!show) { if (_cinVizRoot != null && IsInstanceValid(_cinVizRoot)) _cinVizRoot.Visible = false; return; }
        CinVizEnsure();
        _cinVizRoot.Visible = true;
        if (_cinVizDirty || _cinNodeMi.Count != p.Nodes.Count) CinVizRebuild(p);
        var cam = CinActiveCam();
        for (int i = 0; i < p.Nodes.Count; i++)
        {
            var pos = p.Nodes[i].Pos;
            float s = CinPxToWorld(cam, pos, i == _cinSelNode ? CinNodePx * 1.3f : CinNodePx);
            _cinNodeMi[i].GlobalTransform = new Transform3D(Basis.Identity.Scaled(new Vector3(s, s, s)), pos);
            _cinNodeLbl[i].GlobalPosition = pos + Vector3.Up * s * 2.2f;
        }
        var sel = CinSelNodeObj();
        bool arrows = sel != null && !_cinPlaying;
        _cinArrows.Visible = arrows;
        if (arrows)
        {
            float L = CinPxToWorld(cam, sel.Pos, CinArrowPx);
            _cinArrows.GlobalTransform = new Transform3D(Basis.Identity.Scaled(new Vector3(L, L, L)), sel.Pos);
            for (int a = 0; a < 3; a++) _cinMatAxis[a].AlbedoColor = a == _cinDrag || (a == _cinHoverAxis && _cinDrag < 0) ? new Color(1f, 0.9f, 0.15f) : CinAxisCol[a];
        }
    }

    // ------------------------------------------------------------------ picking / dragging
    int CinPickAxis(Vector2 m)
    {
        var sel = CinSelNodeObj();
        if (sel == null || _cam.IsPositionBehind(sel.Pos)) return -1;
        var c2 = _cam.UnprojectPosition(sel.Pos);
        float L = CinPxToWorld(_cam, sel.Pos, CinArrowPx), best = 11f; int hit = -1;
        for (int a = 0; a < 3; a++)
        {
            var e2 = _cam.UnprojectPosition(sel.Pos + CinAxisDir(a) * L);
            if ((e2 - c2).Length() < 12f) continue;
            float d = DistToSegment2D(m, c2 + (e2 - c2) * 0.15f, e2);
            if (d < best) { best = d; hit = a; }
        }
        return hit;
    }
    int CinPickNode(Vector2 m) => CinPickNode(m, out _);
    int CinPickNode(Vector2 m, out float dist)
    {
        dist = float.MaxValue;
        var p = CinCurPath; if (p == null) return -1;
        int hit = -1; float best = CinNodePx + 7f;
        for (int i = 0; i < p.Nodes.Count; i++)
        {
            if (_cam.IsPositionBehind(p.Nodes[i].Pos)) continue;
            float d = (_cam.UnprojectPosition(p.Nodes[i].Pos) - m).Length();
            if (d < best) { best = d; hit = i; }
        }
        dist = best;
        return hit;
    }
    float CinAxisParam(Vector2 m, Vector3 pivot, Vector3 axis)
    {
        var o = _cam.ProjectRayOrigin(m); var d = _cam.ProjectRayNormal(m);
        var w0 = pivot - o;
        float a = axis.Dot(axis), b = axis.Dot(d), c = d.Dot(d), dd = axis.Dot(w0), e = d.Dot(w0), den = a * c - b * b;
        return Mathf.Abs(den) < 1e-6f ? 0f : (b * e - c * dd) / den;
    }
    bool CinPlaneHit(Vector2 m, Vector3 p0, Vector3 n, out Vector3 hit)
    {
        hit = default;
        var o = _cam.ProjectRayOrigin(m); var d = _cam.ProjectRayNormal(m);
        float den = d.Dot(n); if (Mathf.Abs(den) < 1e-5f) return false;
        float t = (p0 - o).Dot(n) / den; if (t < 0) return false;
        hit = o + d * t; return true;
    }
    bool CinPickPoint(Vector2 m, out Vector3 pt)
    {
        var o = _cam.ProjectRayOrigin(m); var d = _cam.ProjectRayNormal(m);
        float best = float.MaxValue;
        try { var hs = PickAll(m); if (hs.Count > 0) best = hs[0].t; } catch { }
        if (RayTerrain(o, d, out var th)) best = Mathf.Min(best, (th - o).Length());
        pt = best < float.MaxValue ? o + d * best : default;
        return best < float.MaxValue;
    }

    bool CinVizInput(InputEvent e)
    {
        var p = CinCurPath;
        if (_cinWin == null || !_cinWin.Visible || p == null || world == null) return false;
        if (e is InputEventKey k && k.Pressed && !k.Echo && k.Keycode == Key.Escape)
        {
            if (_cinPickLook) { _cinPickLook = false; CinUiRefresh(); return true; }
            if (_cinDrag >= 0) { CinDragCancel(); return true; }
            return false;
        }
        if (e is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Right && mb.Pressed && _cinDrag >= 0) { CinDragCancel(); return true; }
            if (mb.ButtonIndex != MouseButton.Left || _captured) return false;
            if (mb.Pressed)
            {
                if (_cinPickLook)
                {
                    var n = CinSelNodeObj();
                    _cinPickLook = false;
                    if (n != null && CinPickPoint(mb.Position, out var pt)) { CinEdit("look point", () => { n.Look = 1; n.LookPt = pt; }); GD.Print($"[cinema] node {_cinSelNode + 1} looks at {pt}"); }
                    else Notify("Nothing under the cursor to look at.", LogWarn);
                    CinUiRefresh();
                    return true;
                }
                // a press right on a node drags the node (camera-facing plane); next to it, on an arrow, one axis
                int node = CinPickNode(mb.Position, out float nd);
                int ax = node >= 0 && nd <= CinNodePx * 1.3f + 2f ? -1 : CinPickAxis(mb.Position);
                if (ax >= 0) node = _cinSelNode;
                if (node < 0) return false;
                if (node != _cinSelNode) { _cinSelNode = node; _cinVizDirty = true; CinUiRefresh(); }
                var sel = p.Nodes[node];
                _cinDrag = ax >= 0 ? ax : 3; _cinDragPos0 = sel.Pos; _cinDragBefore = CinSnap();
                if (ax >= 0) _cinDragT0 = CinAxisParam(mb.Position, sel.Pos, CinAxisDir(ax));
                else CinPlaneHit(mb.Position, sel.Pos, -_cam.GlobalTransform.Basis.Z, out _cinDragHit0);
                return true;
            }
            if (_cinDrag >= 0)
            {
                var n = CinSelNodeObj();
                if (n != null && n.Pos != _cinDragPos0) { Push(new CinOp(this, "camera path: move node", _cinDragBefore, _cinCur, CinSnap(), _cinCur)); GD.Print($"[cinema] node {_cinSelNode + 1} moved to {n.Pos}"); }
                _cinDrag = -1; _cinDragBefore = null; _cinVizDirty = true; CinUiRefresh();
                return true;
            }
            return false;
        }
        if (e is InputEventMouseMotion mm)
        {
            if (_cinDrag < 0) { _cinHoverAxis = _captured ? -1 : CinPickAxis(mm.Position); return false; }
            var n = CinSelNodeObj(); if (n == null) { _cinDrag = -1; return true; }
            if (_cinDrag < 3)
            {
                var ax = CinAxisDir(_cinDrag);
                if (Mathf.Abs(ax.Dot(_cam.ProjectRayNormal(mm.Position))) > 0.995f) return true;
                float t = CinAxisParam(mm.Position, _cinDragPos0, ax) - _cinDragT0;
                if (KBHeld("gizmo.snap")) t = Snap(t, _snapMove);
                n.Pos = _cinDragPos0 + ax * t;
            }
            else if (CinPlaneHit(mm.Position, _cinDragPos0, -_cam.GlobalTransform.Basis.Z, out var h)) n.Pos = _cinDragPos0 + (h - _cinDragHit0);
            _cinVizDirty = true;
            return true;
        }
        return false;
    }
    void CinDragCancel()
    {
        if (_cinDrag < 0) return;
        var n = CinSelNodeObj(); if (n != null) n.Pos = _cinDragPos0;
        _cinDrag = -1; _cinDragBefore = null; _cinVizDirty = true;
    }
}
