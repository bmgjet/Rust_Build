using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Click selection that doesn't fight the gizmo:
//  - PickAll hits are refined against the visible triangles of each MeshInstance3D (merged instance AABBs made a big
//    prefab behind — or a hidden trigger volume — win over the one you clicked);
//  - a click on any already-selected prefab keeps the selection (even when something else is in front);
//  - Alt+click (no drag) cycles through the prefabs under the cursor (nearest first), MMB still lists them;
//  - dragging a prefab body only starts after 5 px, so a click never nudges / re-grounds it.
public partial class Main
{
    readonly Dictionary<Mesh, TriangleMesh> _pickTri = new();
    readonly HashSet<Mesh> _pickNoTri = new();
    Vector2 _clickPressPos; bool _clickDragLive; Inst _clickCollapse;

    TriangleMesh PickTriMesh(Mesh m)
    {
        if (_pickTri.TryGetValue(m, out var tm)) { _pickTriUse[m] = ++_pickTriClock; return tm; }
        if (_pickNoTri.Contains(m)) return null;
        var tsw = System.Diagnostics.Stopwatch.StartNew();
        tm = SelTriBuild(m);   // SelCache.cs: CPU faces / worker-built, GPU read-back only as fallback
        _triGens++; _triMs += tsw.Elapsed.TotalMilliseconds;
        if (tm == null) { _pickNoTri.Add(m); return null; }
        _pickTri[m] = tm; PickTriTouch(m);   // PickCache.cs: oldest evicted, not all at once
        return tm;
    }

    // The AABB hit only counts when the ray meets a visible triangle of the instance; t becomes that distance.
    bool PickRefine(Inst ins, Vector3 o, Vector3 d, ref float t)
    {
        float best = float.MaxValue;
        foreach (var n in ins.Node.FindChildren("*", "MeshInstance3D", true, false))
        {
            if (n is not MeshInstance3D mi || mi.Mesh == null) continue;
            var nm = mi.Name.ToString();
            if (nm.Contains("Terrain") || nm.Contains("Socket")) continue;
            if (PickIgnoreMesh(mi)) continue;
            if (!mi.IsVisibleInTree() || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly) continue;
            var g = WorldAabb(mi);
            if (!g.HasVolume() || !RayAabb(o, d, g, out float ta)) continue;
            var tm = PickTriMesh(mi.Mesh);
            if (tm == null) { float tb = Mathf.Max(ta, 0f); if (tb < best) best = tb; continue; }   // lines / points: box hit is enough
            var xf = mi.GlobalTransform;
            var inv = xf.AffineInverse();
            var ld = inv.Basis * d;
            float ll = ld.Length();
            var r = tm.IntersectRay(inv * o, ll > 1e-6f ? ld / ll : ld);
            if (r.Count == 0) continue;
            var wp = xf * r["position"].AsVector3();
            float th = (wp - o).Dot(d);
            if (th > 0f && th < best) best = th;
        }
        if (best == float.MaxValue) return false;
        t = best;
        return true;
    }

    // Press on a prefab: prefer one that is already selected (any depth), else the nearest hit.
    Inst GzClickHit(List<(Inst ins, float t)> hits, Vector2 mouse)
    {
        _clickPressPos = mouse; _clickDragLive = false; _clickCollapse = null;
        if (hits.Count == 0) return null;
        if (!Input.IsKeyPressed(Key.Ctrl))
            foreach (var h in hits)
                if (_selection.Contains(h.ins) && !ClickBehindBig(h.ins, hits[0].ins))   // PickClose.cs: not a selected monument behind a small prefab
                {
                    if (_selection.Count > 1 && h.ins.GroupId == 0) _clickCollapse = h.ins;   // plain click (no drag) on a multi-selection member → just it
                    return h.ins;
                }
        if (hits.Count >= 2 && _status != null && !Input.IsKeyPressed(Key.Ctrl))
            _status.Text = $"{hits.Count} prefabs under the cursor — Alt+click cycles, middle-click lists them";
        return hits[0].ins;
    }

    bool DragPastThreshold(Vector2 mouse)
    {
        if (_clickDragLive) return true;
        if ((mouse - _clickPressPos).Length() < 5f) return false;
        _clickDragLive = true;
        return true;
    }

    void GzClickRelease()
    {
        if (!_clickDragLive && _clickCollapse != null && !_clickCollapse.Deleted && _clickCollapse.Node != null && _clickCollapse.Node.IsInsideTree())
            Select(_clickCollapse);
        _clickCollapse = null;
    }

    // Alt+click without dragging: step to the next prefab under the cursor (after the current selection).
    bool AltClickCycle(Vector2 a, Vector2 b)
    {
        if ((_mqPlain && !BoxModHeld()) || (a - b).Length() > 4f) return false;   // a plain click on empty ground is no Alt+click (PickAll again for nothing)
        var hits = PickAll(b);
        if (hits.Count == 0) return false;
        int ix = hits.FindIndex(h => h.ins == _selected);
        var next = hits[(ix + 1) % hits.Count].ins;
        DeselectPath();
        Select(next);
        string path = PathOf(next);
        string msg = $"[{(ix + 1) % hits.Count + 1}/{hits.Count}] {(path != null ? System.IO.Path.GetFileName(path) : "?")}  (Alt+click again for the next one)";
        if (_status != null) _status.Text = msg;
        GD.Print($"[pick] alt-cycle {msg}");
        return true;
    }

    // ---- verifier ----
    void GzSendButton(Vector2 p, bool pressed)
    {
        // through Input → viewport → GUI → _UnhandledInput, like a real click (UI layers that eat / pass clicks are tested too)
        // positions are viewport pixels; Input events are window pixels (content-scale stretch in between)
        var w = GetViewport().GetScreenTransform() * p;
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = pressed, Position = w, GlobalPosition = w, ButtonMask = pressed ? MouseButtonMask.Left : 0 });
        Input.FlushBufferedEvents();
    }
    void GzSendMotion(Vector2 p, Vector2 prev)
    {
        var st = GetViewport().GetScreenTransform(); var w = st * p;
        Input.ParseInputEvent(new InputEventMouseMotion { Position = w, GlobalPosition = w, Relative = w - st * prev, ButtonMask = Input.IsMouseButtonPressed(MouseButton.Left) ? MouseButtonMask.Left : 0 });
        Input.FlushBufferedEvents();
    }
    void GzDrag(Vector2 a, Vector2 b, int steps = 6)
    {
        GzSendButton(a, true);
        var prev = a;
        for (int s = 1; s <= steps; s++) { var p = a.Lerp(b, s / (float)steps); GzSendMotion(p, prev); prev = p; }
        GzSendButton(b, false);
    }

    // The verifier clicks through the real GUI: floating windows left open (window state is shared in user:// prefs)
    // would eat the clicks — and press whatever button sits there. Hide the ones over the test area; caller restores them.
    List<Control> GzHideWindowsOver(Rect2 area)
    {
        var hidden = new List<Control>();
        foreach (var layer in FindChildren("*", "CanvasLayer", true, false))
            foreach (var ch in layer.GetChildren())
                if (ch is Control w && w.Visible && w.MouseFilter != Control.MouseFilterEnum.Ignore && w.GetGlobalRect().Intersects(area)
                    && w != _toolbar && !(w is MenuBar))
                { w.Visible = false; hidden.Add(w); }
        return hidden;
    }

    // Moves B so its AABB centre sits on the camera ray through `screen`, `dist` metres from the camera.
    bool ParkOnRay(Inst b, Vector2 screen, float dist)
    {
        if (!InstanceAabb(b, out var bb)) return false;
        var o = _cam.ProjectRayOrigin(screen); var d = _cam.ProjectRayNormal(screen);
        b.Node.GlobalPosition += o + d * (dist + bb.Size.Length() * 0.5f) - (bb.Position + bb.Size * 0.5f);
        return true;
    }

}
