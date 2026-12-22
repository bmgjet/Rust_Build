using Godot;
using System.Linq;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Play mode spawns on the terrain under the screen centre. Where a cliff or rock formation lies over that terrain
// (coastal cliffs: their tops float up to ~10 m above the height map, in the game's own maps too) the player started
// inside the rock and the third-person camera looked at the underside of its top surface: terrain-coloured ribbons in
// the sky. Rocks are solid in the game (terrain under them is never reachable), so once the colliders around the player
// exist, a rock / cliff collider straight above the feet moves the player onto the top of that rock.
public partial class Main
{
    void PlaySpawnLiftStart() => _ = PlaySpawnLift();

    bool IsRockBody(GodotObject col)
    {
        if (col is not StaticBody3D b) return false;
        var spec = _playBodies.FirstOrDefault(kv => kv.Value == b).Key;
        if (spec == null || !GodotObject.IsInstanceValid(spec.Host)) return false;
        string path = spec.Host.GetPath().ToString().ToLowerInvariant();
        return path.Contains("cliff") || path.Contains("rock_formation") || path.Contains("/rock_");
    }

    async Task PlaySpawnLift()
    {
        for (int i = 0; i < 2; i++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        if (!_playMode || _player == null || !GodotObject.IsInstanceValid(_player)) return;
        var space = _player.GetWorld3D().DirectSpaceState;
        var p0 = _player.GlobalPosition;
        var up = PhysicsRayQueryParameters3D.Create(p0 + Vector3.Up * 0.3f, p0 + Vector3.Up * 60f);
        up.Exclude = new Godot.Collections.Array<Rid> { _player.GetRid() };
        var r = space.IntersectRay(up);
        if (r.Count == 0 || !IsRockBody(r["collider"].AsGodotObject())) return;
        // top of the rock: cast down from above, skipping anything that is not a rock (trees, props)
        var ex = new Godot.Collections.Array<Rid> { _player.GetRid() };
        var from = p0 + Vector3.Up * 80f;
        for (int k = 0; k < 8; k++)
        {
            var dn = PhysicsRayQueryParameters3D.Create(from, p0 + Vector3.Up * 0.3f);
            dn.Exclude = ex;
            var h = space.IntersectRay(dn);
            if (h.Count == 0) return;
            if (!IsRockBody(h["collider"].AsGodotObject())) { ex.Add(h["rid"].AsRid()); continue; }
            var p = h["position"].AsVector3() + Vector3.Up * 0.05f;
            _player.GlobalPosition = p; _player.Velocity = Vector3.Zero;
            RefreshPlayBodies(true);
            GD.Print($"[play] spawn was inside a rock: moved {p.Y - p0.Y:F1} m up to {p}");
            return;
        }
    }

}
