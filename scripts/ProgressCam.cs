using Godot;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// The camera keeps flying while a progress window is up (ProgressUI.cs): RMB look, wheel speed and WASD/Q/E reach the
// camera (fly keys from the key bindings, Keybinds.cs); every other click and key stays blocked. Soft windows (map loading) sit at the bottom without dimming the view.
public partial class Main
{
    ColorRect _busyDim; CenterContainer _busyCenter;

    void BusyLayout(bool soft)
    {
        if (_busyDim == null) return;
        _busyDim.Color = new Color(0f, 0f, 0f, soft ? 0f : 0.28f);
        if (soft)
        {
            _busyCenter.AnchorLeft = 0; _busyCenter.AnchorRight = 1; _busyCenter.AnchorTop = 1; _busyCenter.AnchorBottom = 1;
            _busyCenter.OffsetLeft = 0; _busyCenter.OffsetRight = 0; _busyCenter.OffsetTop = -230; _busyCenter.OffsetBottom = -96;
        }
        else _busyCenter.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
    }

    // True when the event moved the camera (RMB capture, look, wheel speed).
    bool BusyCameraInput(InputEvent e)
    {
        if (_cam == null || _playMode) return false;
        if (e is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Right)
            {
                _captured = mb.Pressed;
                Input.MouseMode = _captured ? Input.MouseModeEnum.Captured : Input.MouseModeEnum.Visible;
                return true;
            }
            if (mb.Pressed && (mb.ButtonIndex == MouseButton.WheelUp || mb.ButtonIndex == MouseButton.WheelDown))
            {
                _moveSpeed = System.Math.Clamp(_moveSpeed * (mb.ButtonIndex == MouseButton.WheelUp ? 1.25f : 0.8f), 2f, 2000f);
                return true;
            }
        }
        else if (e is InputEventMouseMotion mm && _captured)
        {
            _yaw -= mm.Relative.X * 0.0025f;
            _pitch = System.Math.Clamp(_pitch - mm.Relative.Y * 0.0025f, -CamPitchMax, CamPitchMax);
            return true;
        }
        return false;
    }

    // _Process while a worker holds the map caches (BusyExclusive): only the fly camera runs.
    void BusyCamTick(double delta)
    {
        if (_cam == null || _playMode) return;
        var basis = Basis.FromEuler(new Vector3(_pitch, _yaw, 0f));
        _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
        if (!_captured) return;
        Vector3 dir = Vector3.Zero;
        if (KBHeld("cam.fwd")) dir += -basis.Z;   // Keybinds.cs: same bindings as the fly camera in _Process
        if (KBHeld("cam.back")) dir += basis.Z;
        if (KBHeld("cam.left")) dir += -basis.X;
        if (KBHeld("cam.right")) dir += basis.X;
        if (KBHeld("cam.flyup")) dir += Vector3.Up;
        if (KBHeld("cam.flydown")) dir += Vector3.Down;
        if (dir != Vector3.Zero) dir = dir.Normalized();
        _cam.GlobalPosition += dir * _moveSpeed * (KBHeld("cam.fast") ? _camFastMult : 1f) * (float)delta;
    }
}
