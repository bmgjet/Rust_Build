using Godot;

namespace RustBuild;

// Building planner input tap (child of Main while the planner panel exists): records the last mouse position from
// every input event (so synthetic bridge events aim the ghost like the real mouse) and offers unhandled wheel events
// first (Shift+wheel = free-placement height) before Main turns them into fly-speed changes.
public partial class BpMouseTap : Node
{
    public System.Action<Vector2> Aim;
    public System.Func<InputEventMouseButton, bool> Wheel;

    public override void _Input(InputEvent e)
    {
        if (e is InputEventMouse m) Aim?.Invoke(m.Position);
    }

    public override void _UnhandledInput(InputEvent e)
    {
        if (e is InputEventMouseButton b && b.Pressed && b.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown && Wheel != null && Wheel(b))
            GetViewport().SetInputAsHandled();
    }
}
