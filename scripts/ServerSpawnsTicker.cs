using Godot;

namespace RustBuild;

// Drives the Server Spawns view layer (ServerSpawns.cs) every frame without a hook in Main._Process; only exists while
// spawns are generated / shown and is freed by Clear.
public partial class ServerSpawnsTicker : Node
{
    public System.Action<double> OnTick;
    public System.Action OnExit;   // editor closing: free the RenderingServer objects (no RID leaks)
    public override void _Process(double delta) => OnTick?.Invoke(delta);
    public override void _ExitTree() => OnExit?.Invoke();
}
