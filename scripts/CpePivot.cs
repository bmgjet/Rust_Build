using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Custom Prefab Editor: the pivot rotations turn about.
//  - Rotate about: Selection centre (as everywhere else: one prefab turns in place, several about the middle of their
//    origins), The anchor, or A point (typed in game x / z, Pick on Map, or At Selection: the selected prefab's origin,
//    e.g. a hinge, with its height).
//  - It is used by the rotate gizmo (rings, view ring, free rotate), the rotate key and the Rotate 90° buttons; a single
//    prefab then orbits the pivot too. Move and scale are unchanged. The gizmo stays at the selection, the pivot is the
//    pink marker. The height of the pivot (only matters for tilting) is the selection's own unless set by At Selection.
//  - Only while the editor is open (CpePivotOn); it is an editing aid and is not saved in the .prefab.
public partial class Main
{
    OptionButton _cpePivotOpt; SpinBox _cpePx, _cpePz; HBoxContainer _cpePivotRow, _cpePivotBtns; bool _cpePickPivot;

    bool CpePivotOn => _cpe != null && _cpe.Pivot != 0;

    // The pivot for a rotation of a selection whose own centre is `centre`.
    Vector3 CpePivotOr(Vector3 centre)
    {
        if (!CpePivotOn) return centre;
        var p = _cpe.Pivot == 1 ? _cpe.Anchor : _cpe.PivotPt;
        return new Vector3(p.X, _cpe.Pivot == 2 && !float.IsNaN(_cpe.PivotY) ? _cpe.PivotY : centre.Y, p.Y);
    }

    void CpePivotSet(int mode, Vector2 pt, float y)
    {
        if (_cpe == null) return;
        if (_gzDrag != GzPart.None) GizmoCancel();
        _cpe.Pivot = mode;
        if (mode == 2) { _cpe.PivotPt = pt; _cpe.PivotY = y; _cpe.PivotSet = true; }
        CpeRefresh();
    }

    void CpePivotUi(VBoxContainer vb)
    {
        var pr = new HBoxContainer(); pr.AddThemeConstantOverride("separation", 6); vb.AddChild(pr);
        pr.AddChild(new Label { Text = "Rotate about", CustomMinimumSize = new Vector2(70, 0) });
        _cpePivotOpt = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "The point the selected prefabs turn about with the rotate gizmo, the rotate key and the Rotate 90° buttons.\nSelection centre: one prefab turns in place, several about their middle." };
        _cpePivotOpt.AddItem("Selection centre"); _cpePivotOpt.AddItem("The anchor"); _cpePivotOpt.AddItem("A point");
        _cpePivotOpt.ItemSelected += i =>
        {
            if (_cpeSync || _cpe == null) return;
            if (i == 2 && !_cpe.PivotSet) CpePivotSet(2, _cpe.Anchor, float.NaN); else CpePivotSet((int)i, _cpe.PivotPt, _cpe.PivotY);
        };
        pr.AddChild(_cpePivotOpt);
        _cpePivotRow = new HBoxContainer(); _cpePivotRow.AddThemeConstantOverride("separation", 6); vb.AddChild(_cpePivotRow);
        _cpePivotRow.AddChild(new Label { Text = "Pivot", CustomMinimumSize = new Vector2(70, 0) });
        SpinBox Spin(string tip) { var sb = new SpinBox { MinValue = -4000, MaxValue = 4000, Step = 0.01, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = tip, AllowGreater = true, AllowLesser = true }; _cpePivotRow.AddChild(sb); return sb; }
        _cpePx = Spin("Pivot x (game coordinates)"); _cpePz = Spin("Pivot z (game coordinates)");
        _cpePx.ValueChanged += v => { if (!_cpeSync && _cpe != null) CpePivotSet(2, new Vector2((float)v, _cpe.PivotPt.Y), _cpe.PivotY); };
        _cpePz.ValueChanged += v => { if (!_cpeSync && _cpe != null) CpePivotSet(2, new Vector2(_cpe.PivotPt.X, -(float)v), _cpe.PivotY); };
        _cpePivotBtns = new HBoxContainer(); _cpePivotBtns.AddThemeConstantOverride("separation", 6); vb.AddChild(_cpePivotBtns);
        Button B(string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, CustomMinimumSize = new Vector2(0, 32), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; b.Pressed += a; _cpePivotBtns.AddChild(b); return b; }
        B("Pick on Map", "Click the ground where the pivot goes (Esc cancels)", () => { _cpePickPivot = true; _cpePicking = false; CpeRefresh(); });
        B("At Selection", "Put the pivot at the selected prefab (the middle of several), with its height: select the hinge or corner, click this, then select what turns about it", CpePivotAtSelection);
    }

    void CpePivotAtSelection()
    {
        var sel = ActiveSelection();
        if (sel.Count == 0) { Notify("Select the prefab the pivot goes at first", LogNotice, null, true); return; }
        var c = EditGroupTransformsPivot(sel);
        CpePivotSet(2, new Vector2(c.X, c.Z), c.Y);
    }

    // CpeRefresh: the controls follow the session (inside its _cpeSync)
    void CpePivotSync()
    {
        if (_cpePivotOpt == null || !IsInstanceValid(_cpePivotOpt)) return;
        _cpePivotOpt.Selected = _cpe.Pivot;
        _cpePivotRow.Visible = _cpePivotBtns.Visible = _cpe.Pivot == 2;
        _cpePx.SetValueNoSignal(Math.Round(_cpe.PivotPt.X, 2)); _cpePz.SetValueNoSignal(Math.Round(-_cpe.PivotPt.Y, 2));
        if (_cpe.Pivot != 2) _cpePanel.ResetSize();
    }

    // CpeDrawViz: the pink pivot marker (the anchor's own pin shows the pivot when it is the anchor)
    void CpePivotDraw(ImmediateMesh m, float s)
    {
        if (_cpe.Pivot != 2 && !_cpePickPivot) return;
        if (_cpe.Pivot != 2) return;
        var c = _cpe.PivotPt; float gy = SampleTerrain(c.X, c.Y); float r = s * 0.6f;
        float top = Mathf.Max(gy + s * 2f, float.IsNaN(_cpe.PivotY) ? gy : _cpe.PivotY + r);
        m.SurfaceBegin(Mesh.PrimitiveType.Lines);
        m.SurfaceSetColor(new Color(1f, 0.35f, 0.85f));
        void L(Vector3 a, Vector3 b) { m.SurfaceAddVertex(a); m.SurfaceAddVertex(b); }
        L(new Vector3(c.X, gy, c.Y), new Vector3(c.X, top, c.Y));
        for (int pass = 0; pass < 2; pass++)
        {
            float y = pass == 0 ? gy + 0.3f : _cpe.PivotY;
            if (float.IsNaN(y)) continue;
            // a diamond with a cross through it
            Vector3 e = new(c.X + r, y, c.Y), w = new(c.X - r, y, c.Y), n = new(c.X, y, c.Y - r), so = new(c.X, y, c.Y + r);
            L(e, n); L(n, w); L(w, so); L(so, e); L(e, w); L(n, so);
        }
        m.SurfaceEnd();
    }


}
