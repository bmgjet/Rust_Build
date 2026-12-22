using Godot;
using GameObject = AssetStudio.GameObject;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// misc24: camera look past windows, building block Inspector, smooth brush hitch, swamp bounds, invisible collider boxes.
//  • Camera: while the right mouse button holds the camera the pointer is captured at the window centre, so every look
//    motion / wheel event was delivered to the window under the centre (it ate them; _UnhandledInput never saw them).
//    InspectorFixesCamInput runs from CameraMouseInput._Input (before the GUI) and owns those events while the camera is held.
public partial class Main
{
    bool _inspectorFixesCamOff;   // verifier: compare with the old behaviour
    internal bool InspectorCameraCaptureCamInput(InputEvent e)
    {
        if (_inspectorFixesCamOff || !_captured || _playMode || StartMenuVisible || _cam == null || Input.MouseMode != Input.MouseModeEnum.Captured) return false;
        if (e is InputEventMouseMotion mm)
        {
            _yaw -= mm.Relative.X * 0.0025f;
            _pitch = System.Math.Clamp(_pitch - mm.Relative.Y * 0.0025f, -CamPitchMax, CamPitchMax);
            return true;
        }
        if (e is InputEventMouseButton wb && (wb.ButtonIndex == MouseButton.WheelUp || wb.ButtonIndex == MouseButton.WheelDown))
        {
            if (wb.Pressed) _moveSpeed = System.Math.Clamp(_moveSpeed * (wb.ButtonIndex == MouseButton.WheelUp ? 1.25f : 0.8f), 2f, 2000f);
            return true;
        }
        if (e is InputEventMouseButton rb && rb.ButtonIndex == MouseButton.Right && !rb.Pressed)
        {
            _captured = false; Input.MouseMode = Input.MouseModeEnum.Visible;
            return true;
        }
        return false;
    }
}

// misc24: swamp_c's selection box was 416 m wide: its Prevent_building volumes carry a "building_blocked_preview" cube whose
// BuildingBlockedGuide script (client only) moves and shows it as the red building-blocked preview while a player holds a
// building plan. The editor drew that cube where it is saved (340 m off the monument) and the box stretched to it. Renderers with
// BuildingBlockedGuide are now skipped (never drawn in the game's normal view either), for every prefab that has one.
public partial class Main
{
    bool BbGuideOnly(GameObject go)
    {
        if (go == null) return false;
        string n = go.m_Name ?? "";
        if (go.m_Layer != 18 && !n.Contains("blocked", System.StringComparison.OrdinalIgnoreCase)) return false;
        return GoHasScript(go, "BuildingBlockedGuide");
    }
}
