using Godot;
using ASMMat = AssetStudio.Material;

namespace RustBuild;

// Rust's strand hair shader (horse manes and tails: horse_hair_<coat>.mat): _BaseColorMap is grey strands with the strand
// coverage in alpha; the colour comes from _DyeColor (the coat's hair colour, linear). Drawn as a plain lit material the
// grey strands came out white (white manes and tails on every horse, both clients). Now: albedo = the strands x the dye
// colour (lifted: the shader brightens it with its own scattering), cut out at _OpacityMaskClip, both sides.
public partial class Main
{
    void ApplyHairDye(StandardMaterial3D m, ASMMat um)
    {
        if (!MatColor(um, "_DyeColor", out var dye) || !MatHasFloat(um, "_OpacityMaskClip") || MatTex2D(um, "_BaseColorMap") == null) return;
        if (MatTex(um, "_BaseColorMap") is Godot.Texture2D bt) m.AlbedoTexture = bt;
        float k = MatFloat(um, "_Brightness", 1f) * 1.9f;
        var c = new Color(Mathf.Clamp(LinToSrgb(dye.R) * k, 0f, 1f), Mathf.Clamp(LinToSrgb(dye.G) * k, 0f, 1f), Mathf.Clamp(LinToSrgb(dye.B) * k, 0f, 1f));
        float lum = c.R * 0.3f + c.G * 0.59f + c.B * 0.11f;
        m.AlbedoColor = new Color(lum, lum, lum).Lerp(c, 0.7f);   // the strands' grey and root-to-tip shading soften the dye
        m.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
        m.AlphaScissorThreshold = Mathf.Clamp(MatFloat(um, "_OpacityMaskClip", 0.333f), 0.05f, 0.9f);
        m.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
        m.Metallic = 0f;
        m.Roughness = Mathf.Clamp(MatFloat(um, "_HairRoughness", 0.4f) + 0.3f, 0.3f, 1f);
        m.SetMeta("hair", true);
    }
}
