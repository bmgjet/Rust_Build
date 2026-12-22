using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Batch 12 view options.
//  - View ▸ Keep Gizmo Centered: the transform gizmo is drawn in the middle of the screen (at the selection's view depth,
//    or a few metres ahead when the selection is behind / beside the camera) instead of at the selection's pivot, so it
//    stays findable right up against a big monument. The handles still act on the selection: moves are translations
//    (same on any line parallel to the axis), rotations and uniform scale use the real pivot (_gzOpPivot).
//  - View ▸ Show Powerline Paths: the flat yellow ribbons of the "Powerline" paths (monuments ↔ powerline platforms)
//    on their own toggle; roads, rails and rivers stay under Show Paths. The poles and wires are prefabs and stay.
public partial class Main
{
    bool _gzCentred;
    Vector3 _gzOpPivot;
    bool _powerPathsVisible = true;
    const float GzCentreMinDepth = 6f, GzCentreBehindMax = 60f;

    void ViewOptionsLoadPrefs(ConfigFile cf)
    {
        _gzCentred = (bool)cf.GetValue("view", "gizmoCentred", false);
        _powerPathsVisible = (bool)cf.GetValue("view", "powerlinePaths", true);
        _rotKeyAxis = Mathf.Clamp((int)cf.GetValue("edit", "rotKeyAxis", 1), 0, 2);   // RotKeyAxis.cs
    }

    void ViewOptionsSavePrefs(ConfigFile cf)
    {
        cf.SetValue("view", "gizmoCentred", _gzCentred);
        cf.SetValue("view", "powerlinePaths", _powerPathsVisible);
        cf.SetValue("edit", "rotKeyAxis", _rotKeyAxis);
    }

    public void SetGizmoCentred(bool on)
    {
        if (_gzCentred == on) return;
        if (_gzDrag != GzPart.None) GizmoCancel();
        _gzCentred = on;
        SavePrefs();
        GD.Print($"[view] keep gizmo centered={on}");
    }

    // Where the gizmo is drawn and picked for a selection pivot.
    Vector3 GzDisplayPivot(Vector3 op)
    {
        if (!_gzCentred || _cam == null) return op;
        var fwd = -_cam.GlobalTransform.Basis.Z;
        var rel = op - _cam.GlobalPosition;
        float depth = rel.Dot(fwd);
        float d = depth >= GzCentreMinDepth ? depth : Mathf.Clamp(rel.Length(), GzCentreMinDepth, GzCentreBehindMax);
        d = Mathf.Min(d, Mathf.Max(GzCentreMinDepth, _cam.Far * 0.5f));
        var c = _cam.GetViewport().GetVisibleRect().Size * 0.5f;
        return _cam.ProjectPosition(c, d);
    }

    // Map Data window (MapDataView.cs MdScan): the password blob is left out entirely (no row, size, length or count).
    bool MdIsPasswordBlob(RustBuild.MapIO.MapData m, RustBuild.MapIO.WorldData w, int count)
    {
        if (m?.name == null || m.name.Length < 24) return false;
        if (RustBuild.MapIO.BlobCrypto.DecryptName(m.name, count) == PasswordBlobId) return true;
        int n = w?.prefabs?.Count ?? 0;
        return (n != count && RustBuild.MapIO.BlobCrypto.DecryptName(m.name, n) == PasswordBlobId) || ReferenceEquals(m, FindPasswordBlob(_world));
    }

    static bool IsPowerPath(RustBuild.MapIO.PathData pd) => pd?.name != null && pd.name.Contains("power", System.StringComparison.OrdinalIgnoreCase);
    bool PowerPathHidden(PathViz pv) => !_powerPathsVisible && pv.BlobKind == 0 && IsPowerPath(pv.Data);

    public void SetPowerPathsVisible(bool on)
    {
        if (_powerPathsVisible == on) return;
        _powerPathsVisible = on;
        if (!on && _selPath != null && PowerPathHidden(_selPath)) DeselectPath();
        ViewOptionsTick();
        SavePrefs();
        GD.Print($"[view] powerline paths={on} ({_pathVizes.Count(pv => pv.BlobKind == 0 && IsPowerPath(pv.Data))} path(s))");
    }

    // Per frame (after UpdateTransformGizmo): new / rebuilt / undone powerline meshes follow the toggle. Play mode hides
    // them itself (PlayOverlays.cs) and restores what was visible, so it is left alone there.
    void ViewOptionsTick()
    {
        if (_playMode) return;
        foreach (var pv in _pathVizes)
        {
            if (pv.BlobKind != 0 || pv.Mesh == null || !IsInstanceValid(pv.Mesh) || !IsPowerPath(pv.Data)) continue;
            if (pv.Mesh.Visible != _powerPathsVisible) pv.Mesh.Visible = _powerPathsVisible;
        }
    }

}
