using Godot;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Box select over crowded prefabs: while the "Box select over prefabs" key is held (Keybindings sel.boxmod, default Alt) a left
// press always starts the box selection, also on top of a prefab, a road or the gizmo, so nothing gets picked or dragged.
// Ctrl / Shift still add to the selection; a click without moving steps through the prefabs under the cursor (GizmoSelect.cs).
// Rebindable because some desktops (many Linux window managers) use Alt+drag to move windows.
public partial class Main
{
    bool BoxModHeld() => KBHeld("sel.boxmod");

    void MarqueePressMod(Vector2 p)
    {
        HidePickList();
        MqEnsureRelay(); EnsureMarqueeRect();
        _marquee = true; _mqPlain = false; _marqueeA = _marqueeB = p;
        _marqueeRect.Visible = true; _marqueeLine.Visible = true; UpdateMarqueeRect();
    }

    // While a box is open it follows the mouse and finishes over windows too (an open panel used to freeze the box where the
    // mouse entered it and swallow the release, leaving the box on screen).
    UiInputRelay _mqRelay;
    void MqEnsureRelay()
    {
        if (_mqRelay != null && GodotObject.IsInstanceValid(_mqRelay)) return;
        _mqRelay = new UiInputRelay { Name = "MarqueeInput", OnInput = MqRelayInput };
        AddChild(_mqRelay);
    }
    bool MqRelayInput(InputEvent e)
    {
        if (!_marquee || _captured) return false;
        if (e is InputEventMouseMotion mm) { _marqueeB = mm.Position; UpdateMarqueeRect(); return false; }
        if (e is not InputEventMouseButton mb || mb.ButtonIndex != MouseButton.Left || mb.Pressed || GetViewport().GuiGetHoveredControl() == null) return false;
        _marqueeB = mb.Position;
        _marquee = false;
        if (_marqueeRect != null) _marqueeRect.Visible = false;
        if (_marqueeLine != null) _marqueeLine.Visible = false;
        if (!AltClickCycle(_marqueeA, _marqueeB)) MarqueeFinish();
        return true;
    }

    // ---- verifier: real input events (Input.ParseInputEvent → GUI → _UnhandledInput) on a crowded scene already on screen,
    // e.g. after DebugPrefabGrid. DebugAltBox() starts, call again for the result.
    string _abResult; bool _abRunning;

    void AbKey(Key k, bool down) { Input.ParseInputEvent(new InputEventKey { Keycode = k, PhysicalKeycode = k, Pressed = down }); Input.FlushBufferedEvents(); }
    readonly List<Control> _abHidden = new();
    void AbBtn(Vector2 p, bool down)
    {
        if (down) _abHidden.AddRange(GzHideWindowsOver(new Rect2(p - new Vector2(6, 6), new Vector2(12, 12))));   // a window that popped up under the press point (Inspector, loot…)
        var w = GetViewport().GetScreenTransform() * p;   // like a real OS click: modifier flags on the mouse event too
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = down, Position = w, GlobalPosition = w, ButtonMask = down ? MouseButtonMask.Left : 0,
            AltPressed = Input.IsKeyPressed(Key.Alt), ShiftPressed = Input.IsKeyPressed(Key.Shift), CtrlPressed = Input.IsKeyPressed(Key.Ctrl) });
        Input.FlushBufferedEvents();
    }
    async Task AbDrag(Vector2 a, Vector2 b, int steps = 8)
    {
        var st = GetViewport().GetScreenTransform();
        AbBtn(a, true); await LvFrames(1);
        var prev = a;
        for (int s = 1; s <= steps; s++)
        {
            var p = a.Lerp(b, s / (float)steps);
            Input.ParseInputEvent(new InputEventMouseMotion { Position = st * p, GlobalPosition = st * p, Relative = st * p - st * prev, ButtonMask = MouseButtonMask.Left,
                AltPressed = Input.IsKeyPressed(Key.Alt), ShiftPressed = Input.IsKeyPressed(Key.Shift), CtrlPressed = Input.IsKeyPressed(Key.Ctrl) });
            Input.FlushBufferedEvents(); prev = p;
            await LvFrames(1);
        }
        AbBtn(b, false); await LvFrames(2);
        if (_mqPanel != null) _mqPanel.Visible = false;
    }

    async Task AbTest()
    {
        var fails = new List<string>(); var notes = new List<string>();
        var savedKey = KBKey("sel.boxmod"); bool savedFilter = _mqFilterOn; var savedGz = _gzMode;
        try
        {
            if (savedKey != Key.Alt) { notes.Add($"binding was {KeyText(savedKey)}"); KBSet("sel.boxmod", Key.Alt); }
            SetSelectMode(); GizmoSetMode(GzMode.Select); Select(null); await LvFrames(2);   // box tests in the Select gizmo mode
            var vp = GetViewport().GetVisibleRect().Size;
            // start points: pivots on screen where a press would grab a prefab
            var onScreen = instances.Where(i => InstAlive(i) && i.Node.IsVisibleInTree() && (i.Node.GlobalPosition - _cam.GlobalPosition).Dot(_cam.GlobalTransform.Basis.Z) < 0)
                .Select(i => (ins: i, sp: _cam.UnprojectPosition(i.Node.GlobalPosition)))
                .Where(t => t.sp.X > 60 && t.sp.Y > 80 && t.sp.X < vp.X * 0.55f && t.sp.Y < vp.Y * 0.55f).ToList();
            var starts = onScreen.Where(t => GzClickHit(PickAllFast(t.sp, true), t.sp) != null).OrderBy(t => t.sp.DistanceTo(vp * 0.3f)).ToList();
            notes.Add($"onScreen={onScreen.Count} grabbable={starts.Count}");
            if (starts.Count < 2) { fails.Add("scene not crowded enough (need prefabs on screen; run DebugPrefabGrid + FocusEntity first)"); return; }
            Dictionary<Inst, Transform3D> Snap() => instances.Where(InstAlive).ToDictionary(i => i, i => i.Node.GlobalTransform);
            int Moved(Dictionary<Inst, Transform3D> s) => s.Count(kv => InstAlive(kv.Key) && !kv.Key.Node.GlobalTransform.IsEqualApprox(kv.Value));
            var before = Snap(); int undo0 = _undoTop;
            var a = starts[0].sp; var b = a + new Vector2(Mathf.Min(260, vp.X * 0.3f), Mathf.Min(200, vp.Y * 0.3f));

            // 1) Alt+drag starting on a prefab: box selection, nothing moved, no undo step
            var expect = MarqueeCandidates(a, b);
            AbKey(Key.Alt, true); await AbDrag(a, b); AbKey(Key.Alt, false);
            bool same = expect.Count >= 2 && _selection.Count == expect.Count && expect.All(_selection.Contains);
            notes.Add($"alt: start={System.IO.Path.GetFileNameWithoutExtension(InstPath(starts[0].ins))} boxed={expect.Count} sel={_selection.Count}");
            if (!same) fails.Add($"Alt+drag selected {_selection.Count}, box holds {expect.Count}");
            if (Moved(before) > 0) fails.Add($"Alt+drag moved {Moved(before)} prefab(s)");
            if (_undoTop != undo0) fails.Add("Alt+drag pushed an undo step");

            // 2) Alt+Shift+drag over another area adds to it; Alt+drag without Shift replaces
            var first = _selection.ToList();
            var a2 = new Vector2(b.X + 20, a.Y); var b2 = a2 + new Vector2(Mathf.Min(220, vp.X * 0.25f), b.Y - a.Y);
            var exp2 = MarqueeCandidates(a2, b2);
            AbKey(Key.Alt, true); AbKey(Key.Shift, true); await AbDrag(a2, b2); AbKey(Key.Shift, false); AbKey(Key.Alt, false);
            var union = new HashSet<Inst>(first.Concat(exp2));
            notes.Add($"alt+shift: second box={exp2.Count} sel={_selection.Count} union={union.Count}");
            if (_selection.Count != union.Count || !union.All(_selection.Contains)) fails.Add("Alt+Shift+drag did not add to the selection");
            // v0.14: Alt+Ctrl+drag over the first box removes those prefabs; the second box's stay selected
            AbKey(Key.Alt, true); AbKey(Key.Ctrl, true); await AbDrag(a, b); AbKey(Key.Ctrl, false); AbKey(Key.Alt, false);
            var rest = union.Where(i => !expect.Contains(i)).ToList();
            notes.Add($"alt+ctrl: removed box={expect.Count} sel={_selection.Count} expect={rest.Count}");
            if (_selection.Count != rest.Count || !rest.All(_selection.Contains)) fails.Add($"Alt+Ctrl+drag did not remove the boxed prefabs (sel {_selection.Count}, expect {rest.Count})");
            AbKey(Key.Alt, true); AbKey(Key.Shift, true); await AbDrag(a, b); AbKey(Key.Shift, false); AbKey(Key.Alt, false);   // back to the union
            AbKey(Key.Alt, true); await AbDrag(a2, b2); AbKey(Key.Alt, false);
            if (_selection.Count != exp2.Count || !exp2.All(_selection.Contains)) fails.Add("Alt+drag did not replace the selection");
            if (Moved(before) > 0) fails.Add("modifier boxes moved prefabs");

            // 3) Alt on the gizmo of a selected prefab: a vertical / rotate handle boxes; a horizontal move arrow (when gizmo.ground
            //    is the same key) moves along the terrain instead (SnapButtons.cs)
            GizmoSetMode(GzMode.Move);
            var P = starts[1].ins; Select(P); UpdateTransformGizmo(); await LvFrames(2);
            var gp = _cam.UnprojectPosition(P.Node.GlobalPosition); Vector2? onGz = null;
            for (int r = 0; r <= 60 && onGz == null; r += 4)
                for (int k = 0; k < 16 && onGz == null; k++) { var q = gp + new Vector2(Mathf.Cos(Mathf.Tau * k / 16f), Mathf.Sin(Mathf.Tau * k / 16f)) * r; if (GizmoPick(q) != GzPart.None) onGz = q; }
            if (onGz == null) notes.Add("no gizmo handle found (skipped)");
            else
            {
                var gb = onGz.Value + new Vector2(150, 120);
                var exp3 = MarqueeCandidates(onGz.Value, gb);
                var part = GizmoPick(onGz.Value);
                bool follows = _gzMode == GzMode.Move && part is GzPart.X or GzPart.Z or GzPart.XZ or GzPart.Free && KBKey("gizmo.ground") == KBKey("sel.boxmod");
                AbKey(Key.Alt, true); await AbDrag(onGz.Value, gb); AbKey(Key.Alt, false);
                notes.Add($"gizmo {part}: {(follows ? "terrain move" : "box")}, boxed={exp3.Count} sel={_selection.Count}");
                if (_gzDrag != GzPart.None) fails.Add("gizmo drag still running after the release");
                if (follows)
                {
                    if (P.Node.GlobalTransform.IsEqualApprox(before[P])) fails.Add("Alt drag on a move arrow did not move the prefab");
                    if (_selection.Count != 1 || !_selection.Contains(P)) fails.Add("Alt drag on a move arrow changed the selection");
                    P.Node.GlobalTransform = before[P];
                }
                else
                {
                    if (!P.Node.GlobalTransform.IsEqualApprox(before[P])) fails.Add("Alt press on the gizmo moved the prefab");
                    if (_selection.Count != exp3.Count || !exp3.All(_selection.Contains)) fails.Add("Alt box from the gizmo wrong");
                }
            }

            // 4) Alt+click without moving: next prefab under the cursor, nothing moved
            GizmoSetMode(GzMode.Select);
            Select(null);
            AbKey(Key.Alt, true); AbBtn(a, true); await LvFrames(1); AbBtn(a, false); await LvFrames(2); AbKey(Key.Alt, false);
            if (_selection.Count != 1) fails.Add($"Alt+click selected {_selection.Count}");
            if (Moved(before) > 0) fails.Add("Alt+click moved a prefab");
            if (_mqPanel != null && _mqPanel.Visible) { fails.Add("Alt+click opened the filter window"); _mqPanel.Visible = false; }

            // 5) control: a plain drag from a prefab still moves it (some props never drag: try a few), undone again
            bool movedPlain = false; string grabName = "-";
            foreach (var st0 in starts.Take(5))
            {
                Select(null); await LvFrames(1);
                var pa = st0.sp; var grab = GzClickHit(PickAllFast(pa, true), pa);
                if (grab == null) continue;
                await AbDrag(pa, pa + new Vector2(80, 0));
                grabName = System.IO.Path.GetFileNameWithoutExtension(InstPath(grab));
                movedPlain = !grab.Node.GlobalTransform.IsEqualApprox(before[grab]);
                if (movedPlain) break;
            }
            notes.Add($"plain drag grab={grabName} moved={movedPlain}");
            if (!movedPlain) fails.Add("plain drag on a prefab did not move it (control)");
            while (_undoTop > undo0) Undo();
            if (Moved(before) > 0) fails.Add("undo did not restore the plain drag");

            // 6) rebinding: Shift as the box key (Shift then replaces instead of adding); no key = feature off
            KBSet("sel.boxmod", Key.Shift); Select(starts[1].ins);
            AbKey(Key.Shift, true); await AbDrag(a, b); AbKey(Key.Shift, false);
            if (_selection.Count != expect.Count || !expect.All(_selection.Contains)) fails.Add($"Shift as box key: sel={_selection.Count} expect={expect.Count}");
            AbKey(Key.Alt, true); bool altOff = !BoxModHeld(); AbKey(Key.Alt, false);
            if (!altOff) fails.Add("Alt still counts after rebinding");
            KBSet("sel.boxmod", Key.None); AbKey(Key.Alt, true); if (BoxModHeld()) fails.Add("unbound key still active"); AbKey(Key.Alt, false);
            if (Moved(before) > 0) fails.Add("rebinding test moved prefabs");
            var help = KeysHelpText2();
            KBSet("sel.boxmod", Key.Alt);
            help = KeysHelpText2();
            if (!help.Contains("Alt + drag")) fails.Add("Keyboard Shortcuts text lacks the box key");
            if (KBConflicts().Count > 0) fails.Add("default keys conflict");
        }
        catch (System.Exception e) { fails.Add("exception " + e.Message); }
        finally
        {
            AbKey(Key.Alt, false); AbKey(Key.Shift, false); AbKey(Key.Ctrl, false);
            if (KBKey("sel.boxmod") != savedKey) KBSet("sel.boxmod", savedKey);
            GizmoSetMode(savedGz);
            _mqFilterOn = savedFilter; if (_mqPanel != null) _mqPanel.Visible = false;
            if (_abHidden.Count > 0) notes.Add($"hid {_abHidden.Distinct().Count()} window(s) under press points");
            foreach (var w in _abHidden) if (GodotObject.IsInstanceValid(w)) w.Visible = true;
            _abHidden.Clear();
            _abResult = (fails.Count == 0 ? "ok " : "FAIL " + string.Join("; ", fails) + " | ") + string.Join(" ", notes);
            GD.Print("[altbox] " + _abResult);
            _abRunning = false;
        }
    }
}
