using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Node = Godot.Node;

namespace RustBuild;

// Fat wire_prefab on real maps: CableParams found a material's Unity source by NAME and stopped at the first hit. Rust has
// several materials called "cable"; on a map with props using a plain one (ThemePark Island) that one came first, the
// result (no wire) was cached for the name, and every wire_prefab kept its plain material: the unit tube drawn as is,
// 1 m thick at scale 1 (16× the game's 6 cm). Test maps holding only wires never saw it. Each Godot material now carries
// its own Unity wire parameters (meta, copied with Duplicate into biome / tint variants).
public partial class Main
{
    const string CableMetaKey = "cable_unity";

    CableP CableFromUnity(AssetStudio.Material um)
    {
        float t = MatFloat(um, "_WireThickness", -1f);
        if (t <= 0f || StaleWireProps(um)) return null;   // PlayModeDoorsBarricades.cs
        return new CableP { Wt = t, Drop = MatFloat(um, "_Drop", 0f), Radius = Mathf.Max(MatFloat(um, "_Radius", 0.01f), 0f), Pix = MatFloat(um, "_PixelScale", 0.0005f),
            Alpha = MatColorUsed(um, "_Color", out var col) ? col.A : 1f };
    }

    // GetMaterial hook: every built material says whether it is a wire material (empty array = plain).
    void CableTag(StandardMaterial3D m, AssetStudio.Material um)
    {
        var p = CableFromUnity(um);
        m.SetMeta(CableMetaKey, p == null ? new float[0] : new[] { p.Wt, p.Drop, p.Radius, p.Pix, p.Alpha });
    }

    CableP CableTagged(Godot.Material m)
    {
        if (!m.HasMeta(CableMetaKey) || m.GetMeta(CableMetaKey).AsFloat32Array() is not { Length: 5 } a) return null;
        return new CableP { Wt = a[0], Drop = a[1], Radius = a[2], Pix = a[3], Alpha = a[4] };
    }


}
