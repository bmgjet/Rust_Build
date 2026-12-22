using Godot;
using System.Collections.Generic;
using ASMMat = AssetStudio.Material;
using ASM2D = AssetStudio.Texture2D;

namespace RustBuild;

// Prefab terrain meshes that carry their own terrain maps (deep-sea islands: Tropical1_TerrainMesh, ...): the material has
// no albedo, only _TerrainOverride_Control0/1 (splat), _TerrainOverride_Biome (+ height/normal/alpha) that the game's
// terrain shader reads instead of the world terrain. The Standard mapping drew them plain white. Drawn as a NextPass that
// composites terrain layer textures and biome tints with the mesh's own splat/biome maps over UV0 (the tiles' UVs span
// the island 0..1). These islands use the client's "Terrain4-Tropical" TerrainConfig: splat 1/2 are "Sand Flat" /
// "Sand Waves" (sand2_bc / sand3_bc, white tints) instead of Snow / Sand — with the world config the beaches and the
// sea floor ring were snow-white. Tints/tiling below are that asset's values (Arid, Temperate, Tundra, Arctic, Jungle).
public partial class Main
{
    const string TerrainOverrideShader = @"
shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back;

uniform bool enabled = false;
uniform sampler2D ov_splat0 : filter_linear;
uniform sampler2D ov_splat1 : filter_linear;
uniform sampler2D ov_biome : filter_linear;
uniform bool has_biome = false;
uniform sampler2D tex0 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex1 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex2 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex3 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex4 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex5 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex6 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex7 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform float tiling[8];
uniform vec3 tints[40];
uniform vec3 fallback = vec3(0.01);

varying vec3 wpos;

void vertex() {
    wpos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

// Compatibility (OpenGL) lights in sRGB space and samples source_color textures unconverted: the LINEAR tints and
// constants are re-encoded there, else the terrain came out about half as bright as on Forward+ (gfx7).
vec3 lin_tint(vec3 c) {
#if CURRENT_RENDERER == RENDERER_COMPATIBILITY
    return pow(max(c, vec3(0.0)), vec3(1.0 / 2.2));
#else
    return c;
#endif
}

vec3 tint(int l, vec4 bw, float jg) {
    int o = l * 5;
    return lin_tint(tints[o] * bw.r + tints[o + 1] * bw.g + tints[o + 2] * bw.b + tints[o + 3] * bw.a + tints[o + 4] * jg);
}

void fragment() {
    if (!enabled) discard;
    vec4 s0 = texture(ov_splat0, UV);
    vec4 s1 = texture(ov_splat1, UV);
    vec4 bw = has_biome ? texture(ov_biome, UV) : vec4(0.0, 1.0, 0.0, 0.0);
    float bsum = bw.r + bw.g + bw.b + bw.a;
    float jg;
    if (bsum < 0.001) { bw = vec4(0.0); jg = 1.0; }
    else jg = max(0.0, 1.0 - bsum);
    vec2 tuv = vec2(wpos.x, -wpos.z);
    vec3 a = vec3(0.0);
    if (s0.r > 0.002) a += texture(tex0, tuv / tiling[0]).rgb * tint(0, bw, jg) * s0.r;
    if (s0.g > 0.002) a += texture(tex1, tuv / tiling[1]).rgb * tint(1, bw, jg) * s0.g;
    if (s0.b > 0.002) a += texture(tex2, tuv / tiling[2]).rgb * tint(2, bw, jg) * s0.b;
    if (s0.a > 0.002) a += texture(tex3, tuv / tiling[3]).rgb * tint(3, bw, jg) * s0.a;
    if (s1.r > 0.002) a += texture(tex4, tuv / tiling[4]).rgb * tint(4, bw, jg) * s1.r;
    if (s1.g > 0.002) a += texture(tex5, tuv / tiling[5]).rgb * tint(5, bw, jg) * s1.g;
    if (s1.b > 0.002) a += texture(tex6, tuv / tiling[6]).rgb * tint(6, bw, jg) * s1.b;
    if (s1.a > 0.002) a += texture(tex7, tuv / tiling[7]).rgb * tint(7, bw, jg) * s1.a;
    float sw = s0.r + s0.g + s0.b + s0.a + s1.r + s1.g + s1.b + s1.a;
    ALBEDO = sw < 0.001 ? fallback : min(a / sw, vec3(0.9));
    ROUGHNESS = 0.95;
    ALPHA = 1.0;
}
";

    static readonly float[] TropicalTiling = { 4f, 5f, 4.5f, 7.5f, 4f, 5f, 5.5f, 3.2f };
    static readonly float[][][] TropicalTint =
    {
        new[]{ new[]{ 1f, 1f, 1f }, new[]{ .700f, .685f, .660f }, new[]{ .773f, .740f, .740f }, new[]{ .704f, .739f, .745f }, new[]{ .700f, .685f, .660f } },
        new[]{ new[]{ 1f, 1f, 1f }, new[]{ 1f, 1f, 1f }, new[]{ 1f, 1f, 1f }, new[]{ 1f, 1f, 1f }, new[]{ 1f, 1f, 1f } },
        new[]{ new[]{ 1f, 1f, 1f }, new[]{ 1f, 1f, 1f }, new[]{ 1f, 1f, 1f }, new[]{ 1f, 1f, 1f }, new[]{ 1f, 1f, 1f } },
        new[]{ new[]{ .858f, .797f, .727f }, new[]{ .651f, .614f, .566f }, new[]{ .650f, .605f, .522f }, new[]{ .636f, .662f, .670f }, new[]{ .651f, .614f, .566f } },
        new[]{ new[]{ .659f, .750f, .601f }, new[]{ .478f, .580f, .376f }, new[]{ .620f, .578f, .372f }, new[]{ .759f, .805f, .843f }, new[]{ .478f, .580f, .376f } },
        new[]{ new[]{ 1f, 1f, 1f }, new[]{ .680f, .680f, .545f }, new[]{ .600f, .523f, .360f }, new[]{ .851f, .847f, .785f }, new[]{ .600f, .489f, .390f } },
        new[]{ new[]{ .878f, .830f, .763f }, new[]{ .720f, .683f, .605f }, new[]{ .700f, .649f, .562f }, new[]{ .558f, .584f, .600f }, new[]{ .720f, .683f, .605f } },
        new[]{ new[]{ .837f, .807f, .751f }, new[]{ .640f, .619f, .594f }, new[]{ .600f, .575f, .539f }, new[]{ .650f, .650f, .650f }, new[]{ .640f, .619f, .594f } },
    };
    static readonly string[] TropicalLayerTex = { null, "sand2_bc", "sand3_bc", null, null, null, null, null };   // null = world layer texture
    Godot.Texture2D[] _tropicalTex;

    static Godot.Shader _terrainOverrideShader;
    readonly List<ShaderMaterial> _terrainOverrideMats = new();
    static readonly string[] TerrainOverrideShared = { "tex0", "tex1", "tex2", "tex3", "tex4", "tex5", "tex6", "tex7" };

    // Hook at the end of ApplyRustMatExtras.
    void ApplyTerrainOverride(StandardMaterial3D m, ASMMat um)
    {
        var c0 = MatTex(um, "_TerrainOverride_Control0");
        if (c0 == null) return;
        var c1 = MatTex(um, "_TerrainOverride_Control1");
        var bio = MatTex(um, "_TerrainOverride_Biome");
        _terrainOverrideShader ??= new Godot.Shader { Code = TerrainOverrideShader };
        var pass = new ShaderMaterial { Shader = _terrainOverrideShader, ResourceName = (um.m_Name ?? "") + "_terrainoverride", RenderPriority = OverlayPriorityLayers };
        pass.SetShaderParameter("ov_splat0", c0);
        var til = new Godot.Collections.Array(); foreach (var t in TropicalTiling) til.Add(t);
        var tints = new Godot.Collections.Array();
        for (int l = 0; l < 8; l++) for (int b = 0; b < 5; b++) tints.Add(new Vector3(TintLin(TropicalTint[l][b][0]), TintLin(TropicalTint[l][b][1]), TintLin(TropicalTint[l][b][2])));
        pass.SetShaderParameter("tiling", til);
        pass.SetShaderParameter("tints", tints);
        if (c1 != null) pass.SetShaderParameter("ov_splat1", c1);
        if (bio != null) { pass.SetShaderParameter("ov_biome", bio); pass.SetShaderParameter("has_biome", true); }
        if (MatColor(um, "_LayerFallback_Albedo", out var fb)) pass.SetShaderParameter("fallback", new Vector3(SrgbToLin(fb.R), SrgbToLin(fb.G), SrgbToLin(fb.B)));
        pass.NextPass = m.NextPass;
        m.NextPass = pass;
        m.SetMeta("terrain_override", true);
        _terrainOverrideMats.Add(pass);
        SyncTerrainOverrideMat(pass);
    }

    void SyncTerrainOverrideMat(ShaderMaterial pass)
    {
        bool on = _terrainSplatMat != null;
        pass.SetShaderParameter("enabled", on);
        if (!on) return;
        if (_tropicalTex == null)
        {
            _tropicalTex = new Godot.Texture2D[8];
            var names = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            foreach (var n in TropicalLayerTex) if (n != null) names.Add(n);
            var found = bundles.FindTexturesByName(names);
            for (int j = 0; j < 8; j++)
                if (TropicalLayerTex[j] != null && found.TryGetValue(TropicalLayerTex[j], out var e) && bundles.Manager.LoadObjectByPathID(e.sf, e.pathID) is ASM2D t2)
                    _tropicalTex[j] = BuildTexture(t2);
        }
        for (int j = 0; j < 8; j++) pass.SetShaderParameter(TerrainOverrideShared[j], _tropicalTex[j] ?? _terrainSplatMat.GetShaderParameter(TerrainOverrideShared[j]));
    }

    // Hook in SyncTerrainLayerMats (terrain textures recreated per map / on full re-packs).
    void SyncTerrainOverrideMats() { foreach (var p in _terrainOverrideMats) SyncTerrainOverrideMat(p); }
}
