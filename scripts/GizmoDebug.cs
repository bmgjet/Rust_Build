using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Bridge helpers for testing the gizmo with REAL input (Input.ParseInputEvent → viewport → GUI → _UnhandledInput),
// so UI layers that could eat or pass clicks are part of the test.
public partial class Main
{


}
