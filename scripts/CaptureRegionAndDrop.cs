using Godot;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Small fixes found while writing the website how-to:
//  • Capture Region: "Pick point on map" arms a click in the 3-D view (the old button captured whatever terrain was
//    behind the button itself, because the mouse is on the button when it is pressed).
//  • Auto-Texture radius: a square around the terrain point at the view centre (was always the map origin).
//  • Drop to Ground / selection bounds / Double Check ignored nothing under a prefab: the View ▸ Overlays volume meshes
//    (VolView*, e.g. a 250 m prevent-building sphere, kept hidden after the overlay is switched off) counted as the
//    prefab's bottom, so Drop to Ground threw harbours 250 m into the air. Editor overlay meshes are skipped now.
//  • Double Check (DoubleCheck.cs): monuments that a terrain fit knocked out of range are snapped instead of fitted
//    again (the second fit re-lowered the shared ground and left a lifted stables_a 7.5 m in the air).
//  • Time / Weather Day / Month / Year: the date now moves the noon sun height with the season (northern-hemisphere
//    style: highest around 21 June) instead of being stored and ignored.
public partial class Main
{
    static bool IsOverlayMesh(MeshInstance3D mi) => mi.Name.ToString().StartsWith("VolView");

    // Editor-only helpers under a prefab instance that are never part of what the game shows: the View ▸ volume views,
    // collider / volume gizmos (View ▸ Show Volumes) and the safe zone of the selected monument (MonumentServerSettings.cs
    // "SafeZone26"). Web views skip them: a selected apartments complex exported its safe zone as a green block.
    bool IsEditorHelperMesh(MeshInstance3D mi)
    {
        if (IsOverlayMesh(mi)) return true;
        string n = mi.Name.ToString();
        if (n == "Volume" || n == "VolumeGizmo") return true;
        var mo = mi.MaterialOverride;
        if (mo != null && (mo == _volGizmoMat || mo == _ssMatOn || mo == _ssMatOff || mo == _ssMatLine)) return true;
        for (Node p = mi.GetParent(); p != null && p is not Window; p = p.GetParent()) if (p.Name == "SafeZone26") return true;
        return false;
    }

    bool _regionPick;
    Button _regionPickBtn;

    void ToggleRegionPick(Button b)
    {
        _regionPickBtn = b;
        _regionPick = !_regionPick;
        b.Text = _regionPick ? "Click the map… (Esc)" : "Pick point on map";
        if (_regionStatus != null) _regionStatus.Text = _regionPick ? "Click a point in the 3-D view to capture around it." : "";
    }

    // LMB hook (SelectionToolsMouseDown): the armed click picks the capture centre.
    bool RegionPickClick(Vector2 mouse)
    {
        if (!_regionPick) return false;
        _regionPick = false;
        if (_regionPickBtn != null) _regionPickBtn.Text = "Pick point on map";
        CaptureRegionAtScreen(mouse);
        return true;
    }

    bool RegionPickCancel()
    {
        if (!_regionPick) return false;
        _regionPick = false;
        if (_regionPickBtn != null) _regionPickBtn.Text = "Pick point on map";
        if (_regionStatus != null) _regionStatus.Text = "";
        return true;
    }

    // Auto-Texture / Smooth rectangle: whole map for r <= 0, else a square of half-size r around the view centre.
    (float x0, float x1, float z0, float z1) AutoTexRect(float r)
    {
        float half = _heightSize * 0.5f;
        if (r <= 0f) return (-half, half, -half, half);
        var c = Vector3.Zero;
        if (_cam != null)
        {
            var mid = GetViewport().GetVisibleRect().Size * 0.5f;
            if (!RayTerrain(_cam.ProjectRayOrigin(mid), _cam.ProjectRayNormal(mid), out c)) c = _cam.GlobalPosition;
        }
        float cx = Mathf.Clamp(c.X, -half, half), cz = Mathf.Clamp(c.Z, -half, half);
        return (cx - r, cx + r, cz - r, cz + r);
    }

    // Noon sun height offset (degrees) for the Time / Weather date: +/- 23.4 deg over the year, peak at day 172.
    float SeasonElevOffset()
    {
        int m = Mathf.Clamp(_calMonth, 1, 12), d = Mathf.Clamp(_calDay, 1, 31);
        int[] cum = { 0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334 };
        int doy = cum[m - 1] + d + (m > 2 && System.DateTime.IsLeapYear(Mathf.Clamp(_calYear, 1, 9999)) ? 1 : 0);
        return 23.44f * Mathf.Cos(Mathf.Tau * (doy - 172) / 365.25f);
    }

}
