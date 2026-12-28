using Godot;
using System.Collections.Generic;
using ASMMat = AssetStudio.Material;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Rust's "_TERRAINLAYER_ON" materials (cliffs, rock formations) blend the terrain's own texture over the parts of
// the mesh that face up (dot(normal, _TerrainLayer_WorldDirection)), optionally limited by a blend mask
// (_TerrainLayer_BlendMask, "_TERRAINLAYER_BLEND_MASK"). Without it cliff tops showed bare pale rock that read as
// snow on green ground. Reproduced as a NextPass on the rock's StandardMaterial3D: a transparent pass that samples
// the same splat / biome / layer textures as the terrain shader at the fragment's world position, alpha = blend.
public partial class Main
{
    const string TerrainLayerShader = @"
shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back;

uniform bool enabled = false;
uniform sampler2D splat0 : filter_linear, repeat_disable;
uniform sampler2D splat1 : filter_linear, repeat_disable;
uniform sampler2D biome_map : filter_linear, repeat_disable;
uniform bool jungle_ch = false;   // map has the Jungle biome layer (WhitesHelpers.cs)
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
uniform float map_size = 8192.0;
uniform sampler2D blend_mask : filter_linear_mipmap, hint_default_white;
uniform bool use_mask = false;
uniform bool mask_invert = false;
uniform vec4 mask_st = vec4(1.0, 1.0, 0.0, 0.0);
uniform bool mask_uv2 = false;
uniform vec3 world_dir = vec3(0.0, 1.0, 0.0);
uniform float factor = 0.7;
uniform float falloff = 8.0;
uniform bool blend_detail = true;   // _TerrainLayer_BlendDetail: weight from the facing, else from the terrain layer's height detail
uniform float detail_t = 0.5;       // that height detail (the game reads the splat layers' height maps; mean value here)
uniform bool use_valpha = false;    // _TERRAINLAYER_BLEND_VERTEXALPHA
uniform bool triplanar = false;     // fix27: terrain blend cubes are terrain on every face: side faces project sideways (were stretched stripes)
uniform bool fades = false;         // plain _TERRAINLAYER_ON: height-above-terrain / steepness fades and the coat
uniform vec4 fade_a = vec4(0.0, 1000.0, 0.5, 0.5);   // DistanceFadeStart/Range (height above terrain), SteepnessFadeStart/Range
uniform vec2 fade_b = vec2(2.0, 1000.0);             // HeightFadeStart/Range
uniform vec2 coat = vec2(0.0, 1.0);                  // CoatBlendFactor/Falloff
uniform sampler2D terrain_height : filter_linear, repeat_disable;   // decimated world height grid (Rf)
uniform bool has_height = false;
uniform vec3 h_grid = vec3(4096.0, 4.0, 2049.0);     // half map size, metres per texel, texels per side

varying vec3 wpos;
varying vec3 wnrm;

void vertex() {
    wpos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    wnrm = (MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz;
}

vec4 tsamp(sampler2D t, float tile, vec3 p, vec3 nw) {
    vec4 top = texture(t, vec2(p.x, -p.z) / tile);
    if (!triplanar) return top;
    vec3 w = pow(abs(normalize(nw)), vec3(4.0)); w /= max(w.x + w.y + w.z, 1e-4);
    return top * w.y + texture(t, vec2(p.z, p.y) / tile) * w.x + texture(t, vec2(p.x, p.y) / tile) * w.z;
}

float terr_h(vec2 xz) { return texture(terrain_height, ((xz + h_grid.x) / h_grid.y + 0.5) / h_grid.z).r; }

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
" + TerrainOverlayGlsl + @"

void fragment() {
    if (!enabled) discard;
    // Game (Rust/Standard Terrain Blend (Specular setup), deferred programs): t = facing (BlendDetail) or terrain height detail.
    float facing = clamp(dot(normalize(wnrm), world_dir), 0.0, 1.0);
    float t = blend_detail ? facing : detail_t;
    float b;
    if (!fades) {   // _TERRAINLAYER_BLEND_MASK / _VERTEXALPHA: w = min(pow(t * mask * vertexAlpha * (factor + 1), falloff), 1)
        if (use_valpha) t *= COLOR.a;
        if (use_mask) {
            float m = texture(blend_mask, (mask_uv2 && any(notEqual(UV2, vec2(0.0))) ? UV2 : UV) * mask_st.xy + mask_st.zw).r;
            t *= mask_invert ? 1.0 - m : m;
        }
        b = min(pow(max(t * (factor + 1.0), 0.0), falloff), 1.0);
    } else {
        // plain _TERRAINLAYER_ON: three weights from the height above the terrain and the steepness, the terrain only
        // reaches HeightFadeStart+Range above the ground; the coat adds the up-facing part (whole rocks were terrain-coloured)
        float ha = has_height ? wpos.y - terr_h(wpos.xz) : 0.0;
        vec3 x = clamp((vec3(ha, facing, ha) - vec3(fade_a.x, fade_a.z, fade_b.x)) / max(vec3(fade_a.y, fade_a.w, fade_b.y), vec3(1e-4)), 0.0, 1.0);
        vec3 s = x * x * (3.0 - 2.0 * x);
        vec3 v = vec3(facing * (1.0 - s.x), s.y, 1.0 - s.z) * (1.0 + t) * (factor + 1.0);
        vec3 w = min(pow(max(v, vec3(0.0)), vec3(falloff)), vec3(1.0));
        float bl = min(w.x + w.y, 1.0) * w.z;
        float c = min(pow(facing * (coat.x + 1.0) + 1e-6, coat.y), 1.0) * w.z;
        b = 1.0 - (1.0 - c) * (1.0 - bl);
    }
    if (b < 0.01) discard;
    vec2 uv = clamp(wpos.xz / map_size + 0.5, vec2(0.0), vec2(1.0));   // beyond the terrain edge: the edge texel (WhitesShaderPrograms.cs)
    vec4 s0 = texture(splat0, uv);
    vec4 s1 = texture(splat1, uv);
    vec4 bw = texture(biome_map, uv);
    float bsum = bw.r + bw.g + bw.b + bw.a;
    float jg;
    if (bsum < 0.001) { bw = jungle_ch ? vec4(0.0) : vec4(0.0, 1.0, 0.0, 0.0); jg = jungle_ch ? 1.0 : 0.0; }   // 5-channel maps: R..A = 0 is pure Jungle
    else jg = max(0.0, 1.0 - bsum);
    vec3 a = vec3(0.0);
    if (s0.r > 0.002) a += lay(tsamp(tex0, tiling[0], wpos, wnrm), 0, bw, jg) * s0.r;
    if (s0.g > 0.002) a += lay(tsamp(tex1, tiling[1], wpos, wnrm), 1, bw, jg) * s0.g;
    if (s0.b > 0.002) a += lay(tsamp(tex2, tiling[2], wpos, wnrm), 2, bw, jg) * s0.b;
    if (s0.a > 0.002) a += lay(tsamp(tex3, tiling[3], wpos, wnrm), 3, bw, jg) * s0.a;
    if (s1.r > 0.002) a += lay(tsamp(tex4, tiling[4], wpos, wnrm), 4, bw, jg) * s1.r;
    if (s1.g > 0.002) a += lay(tsamp(tex5, tiling[5], wpos, wnrm), 5, bw, jg) * s1.g;
    if (s1.b > 0.002) a += lay(tsamp(tex6, tiling[6], wpos, wnrm), 6, bw, jg) * s1.b;
    if (s1.a > 0.002) a += lay(tsamp(tex7, tiling[7], wpos, wnrm), 7, bw, jg) * s1.a;
    float sw = s0.r + s0.g + s0.b + s0.a + s1.r + s1.g + s1.b + s1.a;
    if (sw < 0.001) discard;
    ALBEDO = min(a / sw, vec3(0.9));
    ROUGHNESS = 0.95;
    ALPHA = b;
}
";

    static Godot.Shader _terrainLayerShader;
    readonly List<ShaderMaterial> _terrainLayerMats = new();
    static readonly string[] TerrainLayerShared = { "splat0", "splat1", "biome_map", "tex0", "tex1", "tex2", "tex3", "tex4", "tex5", "tex6", "tex7", "tiling", "tints", "map_size", "jungle_ch", "ocol", "oprm", "overlay_on" };

    void ApplyTerrainLayer(StandardMaterial3D m, ASMMat um)
    {
        var kw = um.m_ValidKeywords;
        if (kw == null || !System.Array.Exists(kw, s => s.Equals("_TERRAINLAYER_ON", System.StringComparison.OrdinalIgnoreCase))) return;
        var sp = um.m_SavedProperties;
        float F(string k, float d)
        {
            if (sp?.m_Floats != null) foreach (var kv in sp.m_Floats) if (kv.Key.Equals(k, System.StringComparison.OrdinalIgnoreCase)) return kv.Value;
            return d;
        }
        var dir = new Vector3(0, 1, 0);
        if (sp?.m_Colors != null)
            foreach (var kv in sp.m_Colors)
                if (kv.Key.Equals("_TerrainLayer_WorldDirection", System.StringComparison.OrdinalIgnoreCase)) dir = new Vector3(kv.Value.R, kv.Value.G, -kv.Value.B);
        Godot.Texture2D mask = null;
        var maskSt = new Vector4(1f, 1f, 0f, 0f);
        bool maskKw = System.Array.Exists(kw, s => s.Equals("_TERRAINLAYER_BLEND_MASK", System.StringComparison.OrdinalIgnoreCase));
        bool valpha = System.Array.Exists(kw, s => s.Equals("_TERRAINLAYER_BLEND_VERTEXALPHA", System.StringComparison.OrdinalIgnoreCase));
        if (maskKw && sp?.m_TexEnvs != null)
            foreach (var kv in sp.m_TexEnvs)
                if (kv.Key.Equals("_TerrainLayer_BlendMask", System.StringComparison.OrdinalIgnoreCase) && kv.Value.m_Texture.m_PathID != 0)
                {
                    mask = GetGodotTexture(kv.Value.m_Texture, out _);
                    maskSt = new Vector4(kv.Value.m_Scale.X, kv.Value.m_Scale.Y, kv.Value.m_Offset.X, kv.Value.m_Offset.Y);
                }
        _terrainLayerShader ??= new Godot.Shader { Code = TerrainLayerShader };
        // drawn before the water (and every other transparent surface): the water composites the scene behind it from the
        // opaque pass, a pass sorted after it painted rocks / cliff tops on top of the sea (look9)
        var pass = new ShaderMaterial { Shader = _terrainLayerShader, ResourceName = (um.m_Name ?? "") + "_terrainlayer", RenderPriority = OverlayPriorityTerrain };
        pass.SetShaderParameter("world_dir", dir);
        pass.SetShaderParameter("factor", F("_TerrainLayer_BlendFactor", 0.7f));
        pass.SetShaderParameter("falloff", System.Math.Max(0.01f, F("_TerrainLayer_BlendFalloff", 8f)));
        pass.SetShaderParameter("use_mask", mask != null);
        pass.SetShaderParameter("mask_invert", F("_TerrainLayer_BlendMaskInvert", 0f) > 0.5f);
        pass.SetShaderParameter("mask_st", maskSt);
        pass.SetShaderParameter("mask_uv2", (int)F("_TerrainLayer_BlendMaskUVSet", 0f) == 1);
        pass.SetShaderParameter("blend_detail", F("_TerrainLayer_BlendDetail", 1f) > 0.5f);
        pass.SetShaderParameter("use_valpha", valpha);
        pass.SetShaderParameter("triplanar", valpha);
        // the game's mask / vertex-alpha programs use the bare weight; the plain one adds the height/steepness fades and the coat
        pass.SetShaderParameter("fades", !maskKw && !valpha);
        pass.SetShaderParameter("fade_a", new Vector4(F("_TerrainLayer_DistanceFadeStart", 0f), F("_TerrainLayer_DistanceFadeRange", 1000f), F("_TerrainLayer_SteepnessFadeStart", 0.5f), F("_TerrainLayer_SteepnessFadeRange", 0.5f)));
        pass.SetShaderParameter("fade_b", new Vector2(F("_TerrainLayer_HeightFadeStart", 2f), F("_TerrainLayer_HeightFadeRange", 1000f)));
        pass.SetShaderParameter("coat", new Vector2(F("_TerrainLayer_CoatBlendFactor", 0f), F("_TerrainLayer_CoatBlendFalloff", 1f)));
        if (mask != null) pass.SetShaderParameter("blend_mask", mask);
        m.NextPass = pass;
        _terrainLayerMats.Add(pass);
        SyncTerrainLayerMat(pass);
    }

    // Point a terrain-layer pass at the current terrain textures (they are recreated per map / on full re-packs).
    void SyncTerrainLayerMat(ShaderMaterial pass)
    {
        bool on = _terrainSplatMat != null && !_layerViewOn;
        pass.SetShaderParameter("enabled", on);
        if (!on) return;
        foreach (var p in TerrainLayerShared) pass.SetShaderParameter(p, _terrainSplatMat.GetShaderParameter(p));
        if (_tlHeightTex == null) TerrainLayerHeightUpdate();
        pass.SetShaderParameter("has_height", _tlHeightTex != null);
        if (_tlHeightTex != null) { pass.SetShaderParameter("terrain_height", _tlHeightTex); pass.SetShaderParameter("h_grid", new Vector3(_terrHalf, _terrScale, _terrSamples)); }
    }

    // Render priorities of the transparent overlay passes (layers composited over an opaque base at the same depth): below the
    // water (0) so a submerged surface's overlay is covered by the sea, in chain order (detail ×2 → blend layers → terrain →
    // blended decals, which the game blends after the G-buffer).
    const int OverlayPriorityDetail = -4, OverlayPriorityLayers = -3, OverlayPriorityTerrain = -2, OverlayPriorityDecal = -1;

    // World height grid for the plain terrain-layer programs (height above the terrain). The decimated terrain grid (_terrH,
    // ≤ 2k² floats) as an Rf texture, refreshed 0.5 s after terrain chunks stop being rebuilt (hook in TerrLodQueue/TerrLodTick).
    ImageTexture _tlHeightTex; int _tlHeightSamples; bool _tlHeightDirty; ulong _tlHeightEditMs;
    void TerrainLayerHeightDirty() { _tlHeightDirty = true; _tlHeightEditMs = Time.GetTicksMsec(); }
    int _tlHeightRev = -1; float[] _tlHeightOf;
    void TerrainLayerHeightTick()
    {
        UnderwaterSortTick();   // LookTestScenes.cs
        if (_tlHeightDirty && _tlHeightTex != null && _tlHeightRev == _terrHRev && ReferenceEquals(_tlHeightOf, _terrH)) _tlHeightDirty = false;   // painted, not sculpted
        if (!_tlHeightDirty || Time.GetTicksMsec() - _tlHeightEditMs < 500) return;
        bool had = _tlHeightTex != null;
        TerrainLayerHeightUpdate();
        if (!had && _tlHeightTex != null) foreach (var p in _terrainLayerMats) SyncTerrainLayerMat(p);
    }
    void TerrainLayerHeightUpdate()
    {
        _tlHeightDirty = false; _tlHeightRev = _terrHRev; _tlHeightOf = _terrH;
        int n = _terrSamples;
        if (_terrH == null || n < 2 || _terrH.Length < n * n) return;
        var bytes = new byte[n * n * 4];
        System.Buffer.BlockCopy(_terrH, 0, bytes, 0, bytes.Length);
        using var img = Image.CreateFromData(n, n, false, Image.Format.Rf, bytes);
        if (_tlHeightTex != null && _tlHeightSamples == n) { _tlHeightTex.Update(img); return; }
        _tlHeightTex = ImageTexture.CreateFromImage(img); _tlHeightSamples = n;
        var grid = new Vector3(_terrHalf, _terrScale, n);
        foreach (var p in _terrainLayerMats) { p.SetShaderParameter("terrain_height", _tlHeightTex); p.SetShaderParameter("h_grid", grid); p.SetShaderParameter("has_height", true); }
    }

    void SyncTerrainLayerMats() { foreach (var p in _terrainLayerMats) SyncTerrainLayerMat(p); SyncTerrainOverrideMats(); }
}
