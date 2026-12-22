using Godot;

namespace RustBuild;

// Sees every key / mouse press before the GUI does (Main has no _Input of its own), so the Ctrl = camera-down hold
// (UiStartAndCamera.cs) can tell a bare Ctrl hold from Ctrl+key shortcuts and Ctrl+click multi-select / gizmo snapping.
public partial class UiInputHook : Node
{
    public double CtrlDownAt = -1;
    public bool CtrlTainted;

    public override void _Ready() => ProcessMode = ProcessModeEnum.Always;

    public override void _Input(InputEvent e)
    {
        if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (k.Keycode == Key.Ctrl) { CtrlDownAt = Time.GetTicksMsec() / 1000.0; CtrlTainted = false; }
            else if (k.Keycode != Key.Shift && k.Keycode != Key.Space) CtrlTainted = true;
        }
        else if (e is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex is MouseButton.Left or MouseButton.Middle or MouseButton.Xbutton1 or MouseButton.Xbutton2)
            CtrlTainted = true;
    }
}
