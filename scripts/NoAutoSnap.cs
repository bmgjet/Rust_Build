using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Nothing re-heights prefabs implicitly any more (oil rigs, fishing villages, harbours sit above the water / ground on
// purpose): dragging a prefab body keeps its height (it used to snap to the terrain under the new spot), Duplicate keeps
// the source's height, rotation and scale (was terrain height + yaw only), NPC spawner / vehicle duplicates keep theirs,
// Paste puts the copy under the cursor at the copied height, sculpting no longer shifts prefabs unless "Auto-adjust
// prefab height" is ticked (default off), and the terrain generator leaves prefabs alone. New placements from the library /
// brush still sit where the cursor hits; Edit ▸ Drop to Ground (Shift+G) / Move to cursor snap on request.
public partial class Main
{
    float? _clipCentroidY;
    Vector3 PasteAnchor(Vector3 hit) => new(hit.X, _clipCentroidY ?? hit.Y, hit.Z);

    static readonly string[] NoSnapProbes = { "oilrig_1", "fishing_village_a" };
    string _noSnapFile;


}
