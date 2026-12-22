using Godot;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Every selected prefab gets a box (user bug: "only the last selected object displays a selection box" — box select,
// Ctrl+click, select all of type, groups). One MultiMesh of 12-edge line boxes draws the whole selection in one call,
// each box the prefab's up-close mesh bounds in its own space (it turns with the prefab), light blue so the primary
// (green box + silhouette, SelOutline.cs) stays the one that stands out; the primary's slot is collapsed.
// Cost with thousands selected: the selection is compared in place each frame; boxes of new members are measured
// 1500 per frame; root transforms are read every frame up to 600 boxes, while dragging the selection, the frame after
// an undo / redo, else 1500 per frame round-robin (a move made elsewhere shows within a few frames); the buffer is only
// uploaded when a box changed.
public partial class Main
{
    MultiMeshInstance3D _smMmi;
    MultiMesh _smMm;
    readonly List<Inst> _smList = new();
    readonly List<GTransform> _smBox = new();   // box (scale = size) in the root's space, or in world space when _smWorld
    readonly List<bool> _smWorld = new();
    float[] _smBuf = System.Array.Empty<float>();
    int _smMeasured, _smCursor, _smUndoTop = -1, _smUndoN = -1, _smUploads;
    Inst _smPrim;
    const int SmEveryFrame = 600, SmSlice = 1500;
    static readonly Color SmColor = new(0.35f, 0.8f, 1f, 0.7f);
    static ArrayMesh _selLineBox;

    // Unit cube (-0.5..0.5) as 12 line segments.
    static ArrayMesh SelLineBoxMesh()
    {
        if (_selLineBox != null) return _selLineBox;
        var c = new Vector3[8];
        for (int k = 0; k < 8; k++) c[k] = new Vector3((k & 1) != 0 ? 0.5f : -0.5f, (k & 2) != 0 ? 0.5f : -0.5f, (k & 4) != 0 ? 0.5f : -0.5f);
        int[] e = { 0, 1, 2, 3, 4, 5, 6, 7, 0, 2, 1, 3, 4, 6, 5, 7, 0, 4, 1, 5, 2, 6, 3, 7 };
        var v = new Vector3[e.Length];
        for (int k = 0; k < e.Length; k++) v[k] = c[e[k]];
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max); arr[(int)Mesh.ArrayType.Vertex] = v;
        _selLineBox = new ArrayMesh(); _selLineBox.AddSurfaceFromArrays(Mesh.PrimitiveType.Lines, arr);
        return _selLineBox;
    }

    // Lines drawn over everything (like the primary box), after the transparent pass.
    static StandardMaterial3D SelLineMat(Color c) => new()
    {
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = c, Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        NoDepthTest = true, DisableFog = true, RenderPriority = 122, VertexColorUseAsAlbedo = false,
    };

    void SelMultiInit()
    {
        if (_smMmi != null) return;
        _smMm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, Mesh = SelLineBoxMesh() };
        _smMmi = new MultiMeshInstance3D { Name = "SelMultiBoxes", Multimesh = _smMm, MaterialOverride = SelLineMat(SmColor), Layers = GizmoLayer,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Visible = false };
        AddChild(_smMmi);
        AddChild(new ServerSpawnsTicker { Name = "SelMultiTicker", OnTick = _ => SelMultiTick() });
    }

    bool SelMultiChanged()
    {
        int k = 0, n = _smList.Count;
        foreach (var i in _selection) if (InstAlive(i)) { if (k >= n || _smList[k] != i) return true; k++; }
        return k != n;
    }

    void SelMultiTick()
    {
        FzTrackSmall();   // BigSelections.cs
        bool show = _selOutlines && !_playMode && _selection.Count > 1;
        if (!show)
        {
            if (_smMmi.Visible) _smMmi.Visible = false;
            if (_smList.Count > 0 && _selection.Count <= 1) SelMultiReset();
            return;
        }
        if (SelMultiChanged()) SelMultiReset();
        int n = _smList.Count;
        if (n == 0) { _smMmi.Visible = false; return; }
        bool measured = false;
        if (_smMeasured < n)
        {
            int end = System.Math.Min(n, _smMeasured + SmSlice);
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();   // BigSelections.cs: time budget per frame
            for (int i = _smMeasured; i < end; i++) { SelMultiMeasure(_smList[i], out var b, out bool w); _smBox[i] = b; _smWorld[i] = w; if (FzSmBudgetHit(t0)) end = i + 1; }
            _smMeasured = end; measured = true;
            FzSelProgress(n);
        }
        bool all = measured || n <= SmEveryFrame || _dragging || _gzDrag != GzPart.None || _undoTop != _smUndoTop || _undoStack.Count != _smUndoN || _selected != _smPrim;
        _smUndoTop = _undoTop; _smUndoN = _undoStack.Count; _smPrim = _selected;
        bool changed = false;
        if (all) { for (int i = 0; i < n; i++) changed |= SelMultiWrite(i); }
        else
        {
            for (int c = 0; c < SmSlice && c < n; c++) { if (_smCursor >= n) _smCursor = 0; changed |= SelMultiWrite(_smCursor++); }
        }
        if (changed) { _smMm.Buffer = _smBuf; _smUploads++; }
        if (!_smMmi.Visible) _smMmi.Visible = true;
    }

    void SelMultiReset()
    {
        FzSelReset();   // BigSelections.cs
        _smList.Clear(); _smBox.Clear(); _smWorld.Clear();
        foreach (var i in _selection) if (InstAlive(i)) { _smList.Add(i); _smBox.Add(default); _smWorld.Add(false); }
        int n = _smList.Count, cap = 16;
        while (cap < n) cap *= 2;
        if (_smMm.InstanceCount != cap) { _smMm.InstanceCount = cap; _smBuf = new float[cap * 12]; }
        else System.Array.Clear(_smBuf);
        _smMm.VisibleInstanceCount = n;
        _smMm.Buffer = _smBuf;
        _smMeasured = 0; _smCursor = 0; _smPrim = null;
    }

    // 12 floats per instance (rows of the 3×4 matrix); the primary and not yet measured boxes collapse to a point.
    bool SelMultiWrite(int i)
    {
        var ins = _smList[i];
        GTransform t = default;
        if (i < _smMeasured && ins != _selected && InstAlive(ins) && ins.Node.IsInsideTree()) t = _smWorld[i] ? _smBox[i] : ins.Node.GlobalTransform * _smBox[i];
        var b = t.Basis; var o = t.Origin; int k = i * 12;
        var f = _smBuf;
        bool same = f[k] == b.X.X && f[k + 1] == b.Y.X && f[k + 2] == b.Z.X && f[k + 3] == o.X && f[k + 4] == b.X.Y && f[k + 5] == b.Y.Y
            && f[k + 6] == b.Z.Y && f[k + 7] == o.Y && f[k + 8] == b.X.Z && f[k + 9] == b.Y.Z && f[k + 10] == b.Z.Z && f[k + 11] == o.Z;
        if (same) return false;
        f[k] = b.X.X; f[k + 1] = b.Y.X; f[k + 2] = b.Z.X; f[k + 3] = o.X;
        f[k + 4] = b.X.Y; f[k + 5] = b.Y.Y; f[k + 6] = b.Z.Y; f[k + 7] = o.Y;
        f[k + 8] = b.X.Z; f[k + 9] = b.Y.Z; f[k + 10] = b.Z.Z; f[k + 11] = o.Z;
        return true;
    }

    // Bounds of the meshes drawn up close (no far LODs / HLODs, shadow proxies or volume overlays), in the root's space.
    void SelMultiMeasure(Inst ins, out GTransform box, out bool world)
    {
        box = default; world = false;
        if (!InstAlive(ins) || !ins.Node.IsInsideTree()) return;
        var g = InstGeoOf(ins);
        if (g == null)
        {
            if (InstanceAabbSlow(ins, out var wb)) { box = new GTransform(Basis.FromScale(wb.Size.Max(Vector3.One * 0.05f)), wb.GetCenter()); world = true; }
            return;
        }
        bool any = false; Vector3 lo = default, hi = default;
        for (int pass = 0; pass < 2 && !any; pass++)
            for (int i = 0; i < g.Meshes.Length; i++)
            {
                var mi = g.Meshes[i];
                if (g.Overlay[i] || g.NoPick[i] || !GodotObject.IsInstanceValid(mi)) continue;
                if (pass == 0 && (mi.VisibilityRangeBegin > 0f || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly)) continue;
                var b = XfAabb(g.Local[i], g.LocalBox[i]);
                if (pass == 0 && !b.HasVolume()) continue;
                if (!any) { lo = b.Position; hi = b.End; any = true; }
                else { lo = VMin(lo, b.Position); hi = VMax(hi, b.End); }
            }
        if (!any) { lo = -Vector3.One * 0.5f; hi = Vector3.One * 0.5f; }   // no mesh (logic-only prefab): 1 m box at its origin
        box = new GTransform(Basis.FromScale((hi - lo).Max(Vector3.One * 0.05f)), (lo + hi) * 0.5f);
    }

    // Verifier data: boxes drawn (non-collapsed slots), whether each live non-primary member has one around its centre.
    (int drawn, int missing, int wrong) SelMultiAudit()
    {
        int drawn = 0, missing = 0, wrong = 0;
        var buf = _smMm?.Buffer ?? System.Array.Empty<float>();
        for (int i = 0; i < _smList.Count && (i + 1) * 12 <= buf.Length; i++)
        {
            int k = i * 12;
            var basis = new Basis(new Vector3(buf[k], buf[k + 4], buf[k + 8]), new Vector3(buf[k + 1], buf[k + 5], buf[k + 9]), new Vector3(buf[k + 2], buf[k + 6], buf[k + 10]));
            var t = new GTransform(basis, new Vector3(buf[k + 3], buf[k + 7], buf[k + 11]));
            bool collapsed = basis.X == Vector3.Zero && basis.Y == Vector3.Zero && basis.Z == Vector3.Zero;
            var ins = _smList[i];
            if (ins == _selected) { if (!collapsed) wrong++; continue; }
            if (collapsed) { missing++; continue; }
            drawn++;
            if (InstAlive(ins) && InstanceAabb(ins, out var wb))
            {
                var c = wb.GetCenter(); var l = t.AffineInverse() * c;
                if (Mathf.Abs(l.X) > 1f || Mathf.Abs(l.Y) > 1f || Mathf.Abs(l.Z) > 1f) wrong++;   // box centre far off the prefab's
            }
        }
        return (drawn, missing, wrong);
    }
}
