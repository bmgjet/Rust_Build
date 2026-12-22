using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Close-range picking verifier: real clicks at the screen centre on prefabs seen from 0.3–6 m and from inside a building's
// bounds. "truth" = the centre ray meets a visible triangle of the target (PickRefine); "box>0" = the old PickAll rule that
// dropped every prefab whose bounding box contains the camera.
public partial class Main
{
    // GzClickHit keeps an already-selected prefab under the cursor even with another one in front (grab it through foliage);
    // not when the selected one is a building / monument many times the size of the prefab in front: from close range or
    // inside it, its walls and floor are behind everything you click.
    bool ClickBehindBig(Inst sel, Inst front)
    {
        if (sel == front || !InstanceAabb(sel, out var a) || !InstanceAabb(front, out var b)) return false;
        float da = a.Size.Length(), db = b.Size.Length();
        return da > 20f && da > 4f * db;
    }

}
