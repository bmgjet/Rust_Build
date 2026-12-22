using Godot;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Selection box turned with the prefab.
// The primary box was the WORLD axis-aligned bounds of the prefab's meshes: on a turned prefab a bigger box at the world's
// angle, never the prefab's. Now it is the up-close mesh bounds in the prefab root's own space (SelMultiMeasure, the same
// boxes the other selected prefabs get) placed with the root's full transform, so it follows the exact rotation and scale;
// it is re-placed every frame from the root, so undo / co-op / nudge moves keep it on the prefab.
public partial class Main
{
    Inst _selectionBoxRotationFor; GTransform _selectionBoxRotationLocal; bool _selectionBoxRotationWorld; ulong _selectionBoxRotationFrame;

    // SetPrimaryBox hook, after the world box was set: replace it by the oriented one
    void SelBoxOrient(Inst ins)
    {
        if (_selBox == null || !InstAlive(ins) || !ins.Node.IsInsideTree()) { _selectionBoxRotationFor = null; return; }
        SelMultiMeasure(ins, out var box, out bool world);
        if (box.Basis == default) { _selectionBoxRotationFor = null; return; }
        _selectionBoxRotationFor = ins; _selectionBoxRotationLocal = box; _selectionBoxRotationWorld = world;
        SelBoxPlace();
    }

    void SelBoxPlace()
    {
        var size = new Vector3(_selectionBoxRotationLocal.Basis.X.Length(), _selectionBoxRotationLocal.Basis.Y.Length(), _selectionBoxRotationLocal.Basis.Z.Length());
        var at = new GTransform(Basis.Identity, _selectionBoxRotationLocal.Origin);
        _selBox.GlobalTransform = _selectionBoxRotationWorld ? at : _selectionBoxRotationFor.Node.GlobalTransform * at;
        if (_selBox.Mesh is BoxMesh bm && bm.Size != size) bm.Size = size;
        if (_selBoxLines != null) _selBoxLines.Scale = size.Max(Vector3.One * 0.02f);
    }

    // per frame (inspector tick): keep the box on the prefab whatever moved it
    void SelBoxFollow()
    {
        if (_selectionBoxRotationFor == null || _selectionBoxRotationWorld || _selectionBoxRotationFor != _selected || !InstAlive(_selectionBoxRotationFor) || !_selectionBoxRotationFor.Node.IsInsideTree() || _selBox == null || !_selBox.Visible) return;
        ulong f = Engine.GetProcessFrames(); if (f == _selectionBoxRotationFrame) return; _selectionBoxRotationFrame = f;
        var want = _selectionBoxRotationFor.Node.GlobalTransform * new GTransform(Basis.Identity, _selectionBoxRotationLocal.Origin);
        if (!_selBox.GlobalTransform.IsEqualApprox(want)) _selBox.GlobalTransform = want;
    }

}
