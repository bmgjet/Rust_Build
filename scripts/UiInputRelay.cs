using Godot;

namespace RustBuild;

// Input hooks for code outside a scene: OnInput sees every event of its viewport before the GUI (return true = handled),
// OnUnhandledKey the keys no control used. TornWindows.cs: swallows the root window's mouse while a torn-out window is
// dragged, and passes shortcut keys from a torn-out window to the editor.
public partial class UiInputRelay : Node
{
    public System.Func<InputEvent, bool> OnInput;
    public System.Action<InputEvent> OnUnhandledKey;
    public override void _Input(InputEvent e) { if (OnInput != null && OnInput(e)) GetViewport()?.SetInputAsHandled(); }
    public override void _UnhandledKeyInput(InputEvent e) => OnUnhandledKey?.Invoke(e);
}
