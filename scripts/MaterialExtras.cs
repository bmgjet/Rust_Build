using Godot;
using System.Collections.Generic;
using ASMMat = AssetStudio.Material;
using GameObject = AssetStudio.GameObject;

namespace RustBuild;

// Rust material features that need more than the Standard-shader mapping in GetMaterial:
//  • light flares — particle shaders (One / OneMinusSrcAlpha with _TintColor, ZWrite off) drawn as additive glows;
//    "DistanceFlare" quads are only shown by Rust far away (DistanceFlareLOD), so the editor hides them. Drawn as
//    opaque/alpha quads they were the black boxes around lamps.
//  • _BIOMELAYER_ON — a neutral texture tinted with the terrain's biome colour of one splat layer
//    (_BiomeLayer_TintSplatIndex), e.g. gravel / coal piles. Without it they rendered snow-white.
public partial class Main
{
    static float MatFloat(ASMMat um, string key, float def)
    {
        var f = um.m_SavedProperties?.m_Floats;
        if (f != null) foreach (var kv in f) if (kv.Key.Equals(key, System.StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return def;
    }

    static bool MatColor(ASMMat um, string key, out Color c)
    {
        c = Colors.White;
        var cs = um.m_SavedProperties?.m_Colors;
        if (cs != null) foreach (var kv in cs) if (kv.Key.Equals(key, System.StringComparison.OrdinalIgnoreCase)) { c = new Color(kv.Value.R, kv.Value.G, kv.Value.B, kv.Value.A); return true; }
        return false;
    }

    static bool IsDistanceFlare(string matName) => matName != null && matName.StartsWith("distanceflare", System.StringComparison.OrdinalIgnoreCase);

    const string PickIgnoreMeta = "rb_pick_ignore";

    static bool IsFlareGo(GameObject go)
    {
        if (go == null) return false;
        foreach (var cp in go.m_Components)
            if (cp.TryGet(out var c) && c is AssetStudio.MonoBehaviour mb && mb.m_Script.TryGet(out var ms)
                && ms.m_ClassName != null && ms.m_ClassName.IndexOf("Flare", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        return false;
    }

    static bool PickIgnoreMesh(MeshInstance3D mi) => mi != null && mi.GetMeta(PickIgnoreMeta, false).AsBool();

    // True when the material is a particle-style glow; the material is switched to an unshaded additive one.
    static bool ApplyParticleBlend(StandardMaterial3D m, ASMMat um)
    {
        float src = MatFloat(um, "_SrcBlend", -1f), dst = MatFloat(um, "_DstBlend", -1f);
        bool zwrite = MatFloat(um, "_ZWrite", 1f) > 0.5f;
        bool hasTint = MatColor(um, "_TintColor", out var tint);
        bool additive = src == 1f && (dst == 1f || (dst == 10f && hasTint && !zwrite));
        if (!additive) return false;
        if (!MatColorUsed(um, "_TintColor", out tint) && !MatColorUsed(um, "_Color", out tint)) tint = Colors.White;   // MaterialTint.cs: the colour the shader reads
        float mult = MatFloat(um, "_ColorMultiplier", 1f);
        m.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
        m.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
        m.BlendMode = BaseMaterial3D.BlendModeEnum.Add;
        m.DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled;
        m.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
        m.EmissionEnabled = false;
        m.NormalEnabled = false;
        m.AlbedoColor = new Color(tint.R * mult, tint.G * mult, tint.B * mult, 1f);
        m.DisableReceiveShadows = true;
        return true;
    }

    // _BIOMELAYER_ON: remember which splat layer tints this material; ApplyMaterials swaps in a per-biome copy.
    static void MarkBiomeLayer(StandardMaterial3D m, ASMMat um)
    {
        var kw = um.m_ValidKeywords;
        if (kw == null || !System.Array.Exists(kw, s => s.Equals("_BIOMELAYER_ON", System.StringComparison.OrdinalIgnoreCase))) { MarkFoliageBiomeTint(m, um); return; }   // FoliageTint.cs
        int idx = (int)MatFloat(um, "_BiomeLayer_TintSplatIndex", -1f);
        if (idx >= 0 && idx < 8) m.SetMeta("biome_splat", idx);
    }

    readonly Dictionary<(StandardMaterial3D, int), StandardMaterial3D> _biomeMatCache = new();

    StandardMaterial3D BiomeMaterial(StandardMaterial3D gm)
    {
        if (gm == null || !gm.HasMeta("biome_splat")) return gm;
        int layer = (int)gm.GetMeta("biome_splat"), b = System.Math.Clamp(_curBiome, 0, 4);
        if (_biomeMatCache.TryGetValue((gm, b), out var v)) return v;
        var t = BiomeTint[layer][b];
        v = (StandardMaterial3D)gm.Duplicate();
        var c = gm.AlbedoColor;
        if (!ApplyBiomeTintMask(v, t, this)) v.AlbedoColor = new Color(c.R * t[0], c.G * t[1], c.B * t[2], c.A);
        TintLayerPass(v, t);   // WhitesShaderPrograms.cs
        _biomeMatCache[(gm, b)] = v;
        return v;
    }
}

public partial class Main
{
    // Rust prefabs keep every state of a prop (bulb on/off, card reader red/green/blue/off…) as active siblings at
    // the same spot and a game script shows one. Drawn together they z-fight, so later exact copies are dropped:
    // same mesh at the same root-relative transform. Shadow-only proxies are left alone.
    static void DedupeOverlaps(Node3D root)
    {
        var seen = new System.Collections.Generic.HashSet<(ulong, long, long, long, long, long, long)>();
        var drop = new System.Collections.Generic.List<MeshInstance3D>();
        void Walk(Node n, Transform3D xf)
        {
            foreach (var c in n.GetChildren())
            {
                if (c is not Node3D c3) continue;
                var cxf = xf * c3.Transform;
                if (c3 is MeshInstance3D mi && mi.Mesh != null && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly)
                {
                    static long Q(float v) => (long)System.Math.Round(v * 100f);
                    var o = cxf.Origin; var b = cxf.Basis;
                    var key = (mi.Mesh.GetInstanceId(), Q(o.X), Q(o.Y), Q(o.Z), Q(b.X.X + b.Y.Y * 3f), Q(b.Z.X - b.X.Z), Q(b.X.Y + b.Z.Y * 5f));
                    if (!seen.Add(key)) drop.Add(mi);
                }
                Walk(c3, cxf);
            }
        }
        Walk(root, Transform3D.Identity);
        foreach (var mi in drop) mi.Mesh = null;   // keep the node (children / colliders may hang off it)
    }
}
