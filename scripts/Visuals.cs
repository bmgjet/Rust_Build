using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Prefab visuals closer to the game:
//  • entity state containers for damaged / destroyed states (SAM DamageEffects smoke, tesla coil "Damaged" sparks) are
//    switched off by Rust's EntityFlag_Toggle while the entity is healthy — the editor skips them;
//  • BiomeVisuals picks its variant from the biome under the object itself (Rust: GetBiomeMaxType(transform.position)),
//    and an empty slot for that biome shows nothing (SetChoice(null) destroys every variant) — no temperate
//    creepers/shrubs inside desert monuments;
//  • tree / bush entities nested in a prefab (oasis palms, stables trees) draw the model their TreeEntity references;
//  • ACES white point: with white = 1 everything above 1.0 clipped to flat white (snow, sunlit props).
public partial class Main
{
    static readonly System.Text.RegularExpressions.Regex DamageStateRx = new(
        @"^(damageeffects.*|damaged|damage\d*|damage[ _]?(heavy|medium|light).*|.*\(damaged\)|destroyed|enginedestroyed|pfx_.*destroyed.*|destroyable_?sparks)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly System.Text.RegularExpressions.Regex DmgCounterRx = new(@"\s*\(\d+\)$", System.Text.RegularExpressions.RegexOptions.Compiled);

    // State containers carry no mesh of their own (decals named "damage (3)" do and are kept).
    // the balloons on crates (child "bday"): only shown in the game during the birthday event
    static bool IsBirthdayDecor(string name) => name != null && (name == "bday" || name.StartsWith("bday ", System.StringComparison.Ordinal));

    bool IsDamageStateGo(GameObject go)
    {
        string n = go?.m_Name;
        if (string.IsNullOrEmpty(n) || go.m_MeshFilter != null || go.m_SkinnedMeshRenderer != null) return false;
        return DamageStateRx.IsMatch(DmgCounterRx.Replace(n, ""));
    }

    bool ApplyBiomeVisuals(GameObject go) => ApplyBiomeVisuals(go, null, null);

    // Biome slot (0 Arid … 4 Jungle) at the world position of the object being built: parent chain × its local transform.
    int BiomeVisualsBiome(Node parent, Transform ut)
    {
        if (_debugForceBiome >= 0 || parent == null) return _curBiome;
        var xf = ut != null ? LocalTransform(ut) : Transform3D.Identity;
        for (Node n = parent; n is Node3D n3; n = n.GetParent()) xf = n3.Transform * xf;
        return PtBiome(xf.Origin);   // PlaceTpl.cs: BiomeAt, remembered for templates
    }

    int _nestedProxyDepth;
    static readonly HashSet<string> NestedEntityClasses = new() { "TreeEntity", "BushEntity", "ResourceEntity", "PlayerMetabolism" };   // + human NPCs (MissingPrefabFallbacks.cs)

    // Hook (Recurse): a tree entity placed inside a monument has only a server collider in the prefab; its model lives
    // in the GameObjectRef of its TreeEntity (same as a map-level tree, ServerData.cs VisualProxyPath).
    void NestedEntityProxy(GameObject go, Node3D node, bool isRoot)
    {
        if (isRoot || node == null || _nestedProxyDepth > 0 || go.m_MeshFilter != null || go.m_SkinnedMeshRenderer != null || go.m_Components == null) return;
        bool ent = false;
        foreach (var cp in go.m_Components)
            if (cp.TryGet(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && NestedEntityClasses.Contains(ms.m_ClassName)) { ent = true; break; }
        if (!ent) return;
        _nestedProxyDepth++;
        try { LodStateKeep(() => { if (AddVisualProxy(node, go, null)) _nestedProxies++; }); }   // MonumentEntities.cs: outer LOD state kept
        finally { _nestedProxyDepth--; }
    }
    int _nestedProxies;

    void ApplyToneCurve()
    {
        if (_env == null) return;
        // Godot ACES divides by aces(white): white 1 brightened mid-tones 1.28x and clipped every scene value >= 1.
        // White 6 keeps highlights (snow, sunlit concrete, hesco) graded; exposure 1.2 keeps mid-grey where it was.
        _env.TonemapWhite = 6f;
        _env.TonemapExposure = 1.2f;
    }


}
