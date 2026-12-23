using Godot;
using AssetStudio;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Prefab geometry fixes (branch geo).
public partial class Main
{
    // The game spawns a prefab with Instantiate(prefab, pos, rot), so a NEW instance keeps the prefab root's own
    // localScale until something sets it (map scale on load). lake.prefab ships its root at 0.01 with a 4000×3500
    // child plane: placed at scale 1 it covered 40 km. Library placements start from the root scale like other map editors.
    static Vector3 PrefabRootScale(GameObject go)
    {
        go = GoData(go);
        go?.EnsureLinks();
        var t = go?.m_Transform;
        if (t == null) return Vector3.One;
        var s = new Vector3(t.m_LocalScale.X, t.m_LocalScale.Y, t.m_LocalScale.Z);
        if (s.X <= 1e-6f || s.Y <= 1e-6f || s.Z <= 1e-6f || s.IsEqualApprox(Vector3.One)) return Vector3.One;
        return s;
    }

    // Spinning-rotor stand-ins (ch47 propellor_*_blurred, attack heli main/rear_rotor_blur_mesh, minicopter blur
    // discs) are only enabled by the helicopter scripts while the rotor turns; parked they drew a translucent disc
    // over the real blades.
    static bool IsMotionBlurProxy(GameObject go) => IsMotionBlurProxyName(go.m_Name);
    static bool IsMotionBlurProxyName(string n)
    {
        if (string.IsNullOrEmpty(n) || n.IndexOf("blur", System.StringComparison.OrdinalIgnoreCase) < 0) return false;
        return n.IndexOf("rotor", System.StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("propel", System.StringComparison.OrdinalIgnoreCase) >= 0
            || n.IndexOf("blade", System.StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
