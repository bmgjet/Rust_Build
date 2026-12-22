using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// misc22: the Create Custom Prefab lasso no longer closes on release. Strokes and single clicks add to the outline, a double
// left click (or Enter) closes it, Esc discards it; the camera (RMB fly, WASD, wheel) and the transform gizmo keep working meanwhile.
public partial class Main
{
    bool _lassoFixesGz;   // an LMB press while drawing went to the transform gizmo: its drag and release go there too

    string CustomPrefabLassoFinishHint() => !_customPrefabCreateDrawing || CustomPrefabCreateShapeIx == 0 ? "" : " Double-click or Enter finishes, Esc cancels.";

    bool CustomPrefabLassoGizmoPass(InputEvent e)
    {
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && !_captured)
        {
            if (mb.Pressed) { _lassoFixesGz = !_customPrefabCreateDragging && GizmoPick(mb.Position) != GzPart.None; return _lassoFixesGz; }
            if (_lassoFixesGz) { _lassoFixesGz = false; return true; }
            return false;
        }
        return e is InputEventMouseMotion && _lassoFixesGz;
    }

    void CustomPrefabLassoLassoButton(InputEventMouseButton mb, Vector2 p)
    {
        if (mb.Pressed)
        {
            if (mb.DoubleClick && _customPrefabCreatePoly.Count >= 3) { _customPrefabCreateDragging = false; CustomPrefabCreateFinish(); return; }
            if (_customPrefabCreatePoly.Count == 0 || _customPrefabCreatePoly[^1].DistanceTo(p) >= 0.5f) _customPrefabCreatePoly.Add(p);
            _customPrefabCreateDragging = true;
        }
        else if (_customPrefabCreateDragging)
        {
            _customPrefabCreateDragging = false;
            if (_customPrefabCreatePoly[^1].DistanceTo(p) >= 1.5f) _customPrefabCreatePoly.Add(p);
        }
    }

    // ---------------- verifier: real input events through Input.ParseInputEvent (needs a prefab, e.g. DebugPrefabGrid("barrel", 1))
    string _lassoFixesResult = "";

    async Task CustomPrefabLassoRun()
    {
        var fails = new List<string>(); var notes = new List<string>();
        bool syn = _gzSynthetic;
        try
        {
            // About: no project history, Discord link present and clickable
            string about = AboutText();
            if (about.Contains("Project history")) fails.Add("about still has Project history");
            if (!about.Contains($"[url={DiscordUrl}]")) fails.Add("about has no Discord link");
            if (!about.Contains("bmgjet")) fails.Add("about lost the bmgjet credit");

            var ins = instances.FirstOrDefault(i => InstAlive(i) && i.Node.IsInsideTree() && !SelBlocked(i));
            if (ins == null) { _lassoFixesResult = "fail: no prefab (DebugPrefabGrid(\"barrel\", 1) first)"; return; }
            CancelPlace(); _customMode = false;
            var c = ins.Node.GlobalPosition;
            LvLookAt(c, c + new Vector3(0, 40f, 40f));
            Select(ins); GizmoSetMode(GzMode.Move);
            if (_customPrefabCreateCcPanel?.Visible != true) ToggleCustomCreate();
            _customPrefabCreateCcPanel.Visible = false;   // keep the window off the area the strokes are drawn over
            _customPrefabCreateShape.Selected = 2; CustomPrefabCreateStartDrawing(); _customPrefabCreateCcPanel.Visible = true; _customPrefabCreateCcPanel.Position = new Vector2(10, 400);
            await LvFrames(3);
            UpdateTransformGizmo();
            var vs = GetViewport().GetVisibleRect().Size;
            var sc = _cam.UnprojectPosition(c);
            float R = Mathf.Min(vs.X, vs.Y) * 0.3f;
            Vector2 Ring(float a) => sc + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * R;
            // stroke 1: half a circle, released → still drawing
            LvMove(Ring(0), Ring(0)); LvBtn(Ring(0), MouseButton.Left, true);
            var prev = Ring(0);
            for (int s = 1; s <= 24; s++) { var p = Ring(s / 24f * Mathf.Pi); LvMove(p, prev); prev = p; }
            LvBtn(prev, MouseButton.Left, false);
            int n1 = _customPrefabCreatePoly.Count;
            notes.Add($"stroke1 pts={n1}");
            if (!_customPrefabCreateDrawing) fails.Add("release closed the lasso");
            if (n1 < 10) fails.Add($"stroke gave {n1} points");
            // a single click adds one corner
            var q = Ring(1.25f * Mathf.Pi);
            LvMove(q, prev); LvBtn(q, MouseButton.Left, true); LvBtn(q, MouseButton.Left, false);
            if (!_customPrefabCreateDrawing || _customPrefabCreatePoly.Count != n1 + 1) fails.Add($"click: drawing={_customPrefabCreateDrawing} pts {n1}→{_customPrefabCreatePoly.Count}");
            int n2 = _customPrefabCreatePoly.Count;
            // camera: RMB fly + wheel + W key, nothing lost
            var cam0 = _cam.GlobalPosition;
            LvBtn(vs * 0.5f, MouseButton.Right, true); LvKey(Key.W, true);
            await LvFrames(10);
            LvKey(Key.W, false); LvBtn(vs * 0.5f, MouseButton.Right, false);
            LvBtn(vs * 0.5f, MouseButton.WheelDown, true); LvBtn(vs * 0.5f, MouseButton.WheelDown, false);
            await LvFrames(3);
            notes.Add($"cam moved {(_cam.GlobalPosition - cam0).Length():0.0} m");
            if ((_cam.GlobalPosition - cam0).Length() < 0.5f) fails.Add("camera did not move");
            if (!_customPrefabCreateDrawing || _customPrefabCreatePoly.Count != n2) fails.Add($"camera move: drawing={_customPrefabCreateDrawing} pts {n2}→{_customPrefabCreatePoly.Count}");
            // gizmo: drag the X arrow, the prefab moves, the outline stays
            LvLookAt(c, c + new Vector3(0, 40f, 40f)); await LvFrames(2); UpdateTransformGizmo();
            _gzSynthetic = true;
            var ex = _cam.UnprojectPosition(_gzPivot + GzAxis(0) * _gzScale * 0.6f);
            var part = GizmoPick(ex);
            var p0 = ins.Node.GlobalPosition;
            LvMove(ex, ex); LvBtn(ex, MouseButton.Left, true);
            var ee = ex + (ex - _cam.UnprojectPosition(_gzPivot)) * 0.8f;
            LvPath(ex, ee, 6); LvBtn(ee, MouseButton.Left, false);
            _gzSynthetic = syn;
            await LvFrames(2);
            float moved = (ins.Node.GlobalPosition - p0).Length();
            notes.Add($"gizmo part={part} moved {moved:0.00} m");
            if (part != GzPart.X) fails.Add($"X arrow pick gave {part}");
            if (moved < 0.1f) fails.Add("gizmo drag did not move the prefab");
            if (!_customPrefabCreateDrawing || _customPrefabCreatePoly.Count != n2) fails.Add($"gizmo drag: drawing={_customPrefabCreateDrawing} pts {n2}→{_customPrefabCreatePoly.Count}");
            // stroke 2 continues from the last point, then a double click closes it
            sc = _cam.UnprojectPosition(c);
            prev = Ring(1.5f * Mathf.Pi); LvMove(prev, prev); LvBtn(prev, MouseButton.Left, true);
            for (int s = 1; s <= 8; s++) { var p = Ring((1.5f + s / 16f) * Mathf.Pi); LvMove(p, prev); prev = p; }
            LvBtn(prev, MouseButton.Left, false);
            if (!_customPrefabCreateDrawing || _customPrefabCreatePoly.Count <= n2) fails.Add($"stroke2: drawing={_customPrefabCreateDrawing} pts {n2}→{_customPrefabCreatePoly.Count}");
            LvBtn(prev, MouseButton.Left, true); LvBtn(prev, MouseButton.Left, false);
            LvBtn(prev, MouseButton.Left, true, true); LvBtn(prev, MouseButton.Left, false);
            notes.Add($"closed pts={_customPrefabCreatePoly.Count} '{_customPrefabCreateCcInfo.Text}'");
            if (_customPrefabCreateDrawing || _customPrefabCreatePoly.Count < 3) fails.Add($"double-click: drawing={_customPrefabCreateDrawing} pts={_customPrefabCreatePoly.Count}");
            if (_customPrefabCreatePoly.Count >= 3 && !CustomPrefabCreateInside(_customPrefabCreatePoly, ins.Node.GlobalPosition.X, ins.Node.GlobalPosition.Z)) fails.Add("prefab not inside the lasso");
            // Esc discards a partly drawn lasso
            CustomPrefabCreateStartDrawing();
            LvMove(Ring(0), Ring(0)); LvBtn(Ring(0), MouseButton.Left, true); LvPath(Ring(0), Ring(1f), 6); LvBtn(Ring(1f), MouseButton.Left, false);
            int ne = _customPrefabCreatePoly.Count;
            LvKey(Key.Escape, true); LvKey(Key.Escape, false);
            if (_customPrefabCreateDrawing || _customPrefabCreatePoly.Count != 0 || ne < 3) fails.Add($"esc: drawing={_customPrefabCreateDrawing} pts {ne}→{_customPrefabCreatePoly.Count}");
            // Enter closes too
            CustomPrefabCreateStartDrawing();
            prev = Ring(0); LvMove(prev, prev); LvBtn(prev, MouseButton.Left, true);
            for (int s = 1; s <= 20; s++) { var p = Ring(s / 20f * 1.9f * Mathf.Pi); LvMove(p, prev); prev = p; }
            LvBtn(prev, MouseButton.Left, false);
            LvKey(Key.Enter, true); LvKey(Key.Enter, false);
            if (_customPrefabCreateDrawing || _customPrefabCreatePoly.Count < 3) fails.Add($"enter: drawing={_customPrefabCreateDrawing} pts={_customPrefabCreatePoly.Count}");
            // polygon: clicks + double click; box: one drag
            _customPrefabCreateShape.Selected = 1; CustomPrefabCreateStartDrawing();
            foreach (var a in new[] { 0f, 2f, 4f }) { var p = Ring(a); LvMove(p, p); LvBtn(p, MouseButton.Left, true); LvBtn(p, MouseButton.Left, false); }
            LvBtn(Ring(4f), MouseButton.Left, true, true); LvBtn(Ring(4f), MouseButton.Left, false);
            if (_customPrefabCreateDrawing || _customPrefabCreatePoly.Count != 3) fails.Add($"polygon: drawing={_customPrefabCreateDrawing} pts={_customPrefabCreatePoly.Count}");
            _customPrefabCreateShape.Selected = 0; CustomPrefabCreateStartDrawing();
            LvDrag(sc - Vector2.One * R, sc + Vector2.One * R);
            if (_customPrefabCreateDrawing || _customPrefabCreatePoly.Count != 4) fails.Add($"box: drawing={_customPrefabCreateDrawing} pts={_customPrefabCreatePoly.Count}");
            _customPrefabCreateShape.Selected = 2; CustomPrefabCreateStartDrawing();   // leave a lasso being drawn for the screenshot
            prev = Ring(0); LvMove(prev, prev); LvBtn(prev, MouseButton.Left, true);
            for (int s = 1; s <= 20; s++) { var p = Ring(s / 20f * 1.4f * Mathf.Pi); LvMove(p, prev); prev = p; }
            LvBtn(prev, MouseButton.Left, false);
            LvMove(Ring(1.7f * Mathf.Pi), prev);
        }
        catch (Exception ex) { fails.Add("exception " + ex.Message); }
        finally { _gzSynthetic = syn; }
        _lassoFixesResult = (fails.Count == 0 ? "ok" : "FAIL " + string.Join("; ", fails)) + " | " + string.Join("; ", notes);
    }
}
