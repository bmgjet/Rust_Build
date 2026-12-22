using Godot;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using ASMMat = AssetStudio.Material;

namespace RustBuild;

// Rust's layered surface shaders, read from the client's compiled DX11 programs (deferred pass):
//  • "Rust/Standard Blend Layer" (detail blend layer, always compiled in): albedo = lerp(base, _DetailAlbedoMap × _DetailColor, w),
//    w = min(pow(mask × vertex(_DetailBlendMaskVertexSource 0 = alpha, else red) × _DetailColor.a × (_DetailBlendFactor + 1),
//    _DetailBlendFalloff), 1). Shipping containers get their paint colour only from this layer (the _snow variants have no
//    _MainTex at all: white), the satellite dish its rusty panels over the clean white paint.
//  • "Rust/Standard Blend 4-Way" (_BLENDLAYER1..3_ON): base → layer 1 → 2 → 3, layer i masked by vertex colour R/G/B ×
//    _BlendLayer{i}_BlendMaskMap, same pow/min curve; colour = albedo × _BlendLayer{i}_Color (tinted by albedo alpha when
//    _AlbedoTintMask). Diggers, dump trucks, launch-site/compound metal, pavements and painted walls are white/clean
//    without their rust, dirt, brick and gravel layers.
// The base stays the StandardMaterial3D; the layers are a transparent NextPass that composites them (C, A with
// result = base·(1−A) + C) at the same depth, like TerrainLayerMat. Meshes carry COLOR and UV2 for the masks.
public partial class Main
{
    const string LayerBlendShaderCode = @"
shader_type spatial;
render_mode blend_mix, depth_draw_never, CULL;

uniform int count = 0;
uniform sampler2D alb0 : source_color, hint_default_white, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D alb1 : source_color, hint_default_white, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D alb2 : source_color, hint_default_white, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D alb3 : source_color, hint_default_white, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D msk0 : hint_default_white, filter_linear_mipmap, repeat_enable;
uniform sampler2D msk1 : hint_default_white, filter_linear_mipmap, repeat_enable;
uniform sampler2D msk2 : hint_default_white, filter_linear_mipmap, repeat_enable;
uniform sampler2D msk3 : hint_default_white, filter_linear_mipmap, repeat_enable;
uniform sampler2D nrm0 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D nrm1 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D nrm2 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D nrm3 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4 col[4];    // linear rgb, a = albedo-alpha tint mask
uniform vec4 ast[4];    // albedo ST
uniform vec4 mst[4];    // mask ST
uniform vec4 prm[4];    // x (factor + 1) * strength, y falloff, z invert, w mask is sRGB (unused: Rust's blend masks read raw — the
                        // digger only matches its own baked LOD texture without decoding)
uniform vec4 vsel[4];   // vertex colour channel weights (all 0 = no vertex mask)
uniform vec4 opt[4];    // x albedo UV2, y mask UV2, z albedo from world XZ, w normal scale (0 = no normal map)
uniform vec4 pbr[4];    // x metallic, y smoothness of the layer (WhitesShaderPrograms.cs: layer metal/gloss maps or constants)
uniform vec3 tint = vec3(1.0);   // biome tint of _BIOMELAYER_ON copies (multiplies the composited albedo, layers included)
uniform sampler2D base_alb : source_color, hint_default_white, filter_linear_mipmap, repeat_enable;
uniform vec4 base_st = vec4(1.0, 1.0, 0.0, 0.0);
uniform float cutoff = -1.0;

varying vec3 wpos;

void vertex() {
    wpos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

float srgb(float c) { return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }

void layer(int i, sampler2D a, sampler2D m, sampler2D n, vec4 vc, vec2 uv, vec2 uv2, vec2 wxz, inout vec3 c, inout float wsum, inout vec2 nsum, inout vec2 ms) {
    vec2 uvm = (opt[i].y > 0.5 ? uv2 : uv) * mst[i].xy + mst[i].zw;
    float k = texture(m, uvm).g;   // the game samples the blend mask's green channel
    if (prm[i].w > 0.5) k = srgb(k);
    if (prm[i].z > 0.5) k = 1.0 - k;
    float vs = vsel[i].x + vsel[i].y + vsel[i].z + vsel[i].w;
    if (vs > 0.5) k *= dot(vc, vsel[i]);
    float w = min(pow(max(k * prm[i].x, 0.0), prm[i].y), 1.0);
    if (w < 0.002) return;
    vec2 uva = opt[i].z > 0.5 ? wxz : (opt[i].x > 0.5 ? uv2 : uv);
    uva = uva * ast[i].xy + ast[i].zw;
    vec4 t = texture(a, uva);
    vec3 l = col[i].a > 0.5 ? mix(t.rgb, t.rgb * col[i].rgb, t.a) : t.rgb * col[i].rgb;
    vec2 nn = opt[i].w > 0.0 ? (texture(n, uva).rg * 2.0 - 1.0) * opt[i].w : vec2(0.0);
    c = mix(c, l, w);
    nsum = mix(nsum, nn, w);
    ms = mix(ms, pbr[i].xy, w);
    wsum = mix(wsum, 1.0, w);
}

void fragment() {
    if (cutoff > 0.0 && texture(base_alb, UV * base_st.xy + base_st.zw).a < cutoff) discard;
    vec3 c = vec3(0.0); float a = 0.0; vec2 n = vec2(0.0); vec2 ms = vec2(0.0);
    vec4 vc = COLOR;
    vec2 wxz = vec2(wpos.x, -wpos.z);
    // Meshes built without a second UV set (Unity stripped it: the game's shader never reads one for them, e.g. the tunnel
    // entrance pads) arrive with UV2 = 0 everywhere; sampling the layer at one texel drew flat grey patches. Use UV0 there.
    vec2 uv2 = all(equal(UV2, vec2(0.0))) ? UV : UV2;
    if (count > 0) layer(0, alb0, msk0, nrm0, vc, UV, uv2, wxz, c, a, n, ms);
    if (count > 1) layer(1, alb1, msk1, nrm1, vc, UV, uv2, wxz, c, a, n, ms);
    if (count > 2) layer(2, alb2, msk2, nrm2, vc, UV, uv2, wxz, c, a, n, ms);
    if (count > 3) layer(3, alb3, msk3, nrm3, vc, UV, uv2, wxz, c, a, n, ms);
    if (a < 0.004) discard;
    ALBEDO = c / a * tint;
    ALPHA = a;
    METALLIC = clamp(ms.x / a, 0.0, 1.0);
    ROUGHNESS = clamp(1.0 - ms.y / a, 0.05, 1.0);
    NORMAL_MAP = vec3(clamp(n / a, -1.0, 1.0) * 0.5 + 0.5, 1.0);
}
";

    static Godot.Shader _layerShaderBack, _layerShaderTwo;
    int _layerBlendMats;

    sealed class BlendLayerDef
    {
        public Godot.Texture2D Alb, Mask, Nrm;
        public Vector4 AlbSt = new(1, 1, 0, 0), MaskSt = new(1, 1, 0, 0), Vsel;
        public Color Col = Colors.White;
        public bool TintMask, Invert, AlbUv2, MaskUv2, WorldXZ;
        public float K = 1f, Falloff = 1f, NrmScale;
        public Vector2 Pbr = new(0f, 0.5f);   // metallic, smoothness
    }

    // Hook at the end of ApplyRustMatExtras (opaque / cut-out lit materials only).
    void ApplyLayerBlend(StandardMaterial3D m, ASMMat um)
    {
        if (m.Transparency == BaseMaterial3D.TransparencyEnum.Alpha || m.HasMeta("glass") || m.BlendMode != BaseMaterial3D.BlendModeEnum.Mix) return;
        var layers = new List<BlendLayerDef>();
        bool fourWay = false;
        for (int i = 1; i <= 3; i++)
        {
            if (!MatKw(um, $"_BLENDLAYER{i}_ON")) continue;
            fourWay = true;
            string p = $"_BlendLayer{i}_";
            var d = new BlendLayerDef();
            d.Alb = MatTexSt(um, p + "AlbedoMap", out d.AlbSt, out _);
            d.Mask = MatTexSt(um, p + "BlendMaskMap", out d.MaskSt, out _);
            d.Nrm = MatNormalTex(um, p + "NormalMap");
            d.NrmScale = d.Nrm != null ? MatFloat(um, p + "NormalMapScale", 1f) : 0f;
            MatColor(um, p + "Color", out d.Col);
            d.TintMask = MatFloat(um, p + "AlbedoTintMask", 0f) > 0.5f;
            d.K = MatFloat(um, p + "BlendFactor", 8f) + 1f;
            d.Falloff = System.Math.Max(0.01f, MatFloat(um, p + "BlendFalloff", 1f));
            d.Invert = MatFloat(um, p + "BlendMaskMapInvert", 0f) > 0.5f;
            d.MaskUv2 = (int)MatFloat(um, p + "BlendMaskUVSet", 0f) == 1;
            d.AlbUv2 = (int)MatFloat(um, p + "UVSet", 0f) == 1;
            d.Vsel = i == 1 ? new Vector4(1, 0, 0, 0) : i == 2 ? new Vector4(0, 1, 0, 0) : new Vector4(0, 0, 1, 0);
            d.Pbr = MatKw(um, $"_LAYER{i}_METALLICGLOSSMAP") ? LayerPbr(um, $"_LAYER{i}_METALLICGLOSSMAP", p + "MetallicGlossMap", null, p + "Metallic", p + "Glossiness")
                  : LayerPbr(um, null, null, MatKw(um, $"_LAYER{i}_SPECGLOSSMAP") ? p + "SpecGlossMap" : null, p + "Metallic", p + "Glossiness");   // WhitesShaderPrograms.cs
            layers.Add(d);
        }
        // Blend Layer shader: every compiled variant has the detail blend layer, so materials that lost the keyword still use it
        // (_DetailBlendMaskVertexSource only exists on that shader).
        bool detailBlend = !fourWay && (MatKw(um, "_DETAILBLENDLAYER_ON")
            || (MatHasFloat(um, "_DetailBlendMaskVertexSource") && MatFloat(um, "_DetailBlendLayer", 0f) > 0.5f && MatTex2D(um, "_DetailBlendMaskMap") != null));
        if (detailBlend)
        {
            var d = new BlendLayerDef();
            d.Alb = MatTexSt(um, "_DetailAlbedoMap", out d.AlbSt, out _);
            d.Mask = MatTexSt(um, "_DetailBlendMaskMap", out d.MaskSt, out _);
            d.Nrm = MatNormalTex(um, "_DetailNormalMap");
            d.NrmScale = d.Nrm != null ? MatFloat(um, "_DetailNormalMapScale", 1f) : 0f;
            MatColor(um, "_DetailColor", out var dc);
            d.Col = new Color(dc.R, dc.G, dc.B);
            d.K = (MatFloat(um, "_DetailBlendFactor", 1f) + 1f) * System.Math.Clamp(dc.A, 0f, 1f);
            d.Falloff = System.Math.Max(0.01f, MatFloat(um, "_DetailBlendFalloff", 1f));
            d.Invert = MatFloat(um, "_DetailBlendMaskMapInvert", 0f) > 0.5f;
            d.MaskUv2 = (int)MatFloat(um, "_DetailBlendMaskUVSet", 0f) == 1;
            d.AlbUv2 = (int)MatFloat(um, "_UVSec", 0f) == 1;
            d.WorldXZ = MatFloat(um, "_DetailUseWorldXZ", 0f) > 0.5f;
            d.Vsel = MatFloat(um, "_DetailBlendMaskVertexSource", 0f) < 0.5f ? new Vector4(0, 0, 0, 1) : new Vector4(1, 0, 0, 0);
            d.Pbr = LayerPbr(um, "_DETAIL_METALLICGLOSSMAP", "_DetailMetallicGlossMap", null, "_DetailMetallic", "_DetailGlossiness");   // WhitesShaderPrograms.cs
            layers.Add(d);
        }
        // Shader defaults: albedo "grey", blend mask "black" (no mask = layer off unless inverted).
        layers.RemoveAll(d => d.Mask == null && !d.Invert);
        foreach (var d in layers) { if (d.Mask == null) d.Invert = false; d.Alb ??= SolidTex(new Color(0.5f, 0.5f, 0.5f)); }
        if (layers.Count == 0) return;
        bool two = m.CullMode == BaseMaterial3D.CullModeEnum.Disabled;
        var sh = two ? (_layerShaderTwo ??= new Godot.Shader { Code = LayerBlendShaderCode.Replace("CULL", "cull_disabled") })
                     : (_layerShaderBack ??= new Godot.Shader { Code = LayerBlendShaderCode.Replace("CULL", "cull_back") });
        var pass = new ShaderMaterial { Shader = sh, ResourceName = (um.m_Name ?? "") + "_layers", RenderPriority = OverlayPriorityLayers };   // before the water (TerrainLayerMat.cs)
        var col = new Godot.Collections.Array(); var ast = new Godot.Collections.Array(); var mst = new Godot.Collections.Array();
        var prm = new Godot.Collections.Array(); var vsel = new Godot.Collections.Array(); var opt = new Godot.Collections.Array(); var pbr = new Godot.Collections.Array();
        for (int i = 0; i < 4; i++)
        {
            var d = i < layers.Count ? layers[i] : new BlendLayerDef();
            if (i < layers.Count)
            {
                if (d.Alb != null) pass.SetShaderParameter("alb" + i, d.Alb);
                if (d.Mask != null) pass.SetShaderParameter("msk" + i, d.Mask);
                if (d.Nrm != null) pass.SetShaderParameter("nrm" + i, d.Nrm);
            }
            col.Add(new Vector4(SrgbToLin(d.Col.R), SrgbToLin(d.Col.G), SrgbToLin(d.Col.B), d.TintMask ? 1f : 0f));
            ast.Add(d.AlbSt); mst.Add(d.MaskSt);
            prm.Add(new Vector4(d.K, d.Falloff, d.Invert ? 1f : 0f, 0f));   // w: sRGB mask (no layer has one)
            vsel.Add(d.Vsel);
            opt.Add(new Vector4(d.AlbUv2 ? 1f : 0f, d.MaskUv2 ? 1f : 0f, d.WorldXZ ? 1f : 0f, d.NrmScale));
            pbr.Add(new Vector4(d.Pbr.X, d.Pbr.Y, 0f, 0f));
        }
        pass.SetShaderParameter("count", layers.Count);
        pass.SetShaderParameter("col", col); pass.SetShaderParameter("ast", ast); pass.SetShaderParameter("mst", mst);
        pass.SetShaderParameter("prm", prm); pass.SetShaderParameter("vsel", vsel); pass.SetShaderParameter("opt", opt);
        pass.SetShaderParameter("pbr", pbr);
        if (m.Transparency == BaseMaterial3D.TransparencyEnum.AlphaScissor && m.AlbedoTexture != null)
        {
            pass.SetShaderParameter("base_alb", m.AlbedoTexture);
            pass.SetShaderParameter("base_st", new Vector4(m.Uv1Scale.X, m.Uv1Scale.Y, m.Uv1Offset.X, m.Uv1Offset.Y));
            pass.SetShaderParameter("cutoff", m.AlphaScissorThreshold);
        }
        pass.NextPass = m.NextPass;   // terrain layer (TerrainLayerMat) draws on top of the layers
        m.NextPass = pass;
        m.SetMeta("layer_blend", layers.Count);
        _layerBlendMats++;
    }

    // "Water/DepthMask" (boat hulls, tutorial cinematic boats): writes depth only so the ocean is not drawn inside the hull.
    // It has no properties, so the Standard mapping drew it as a plain white mesh.
    static bool IsWaterMaskMat(ASMMat um)
    {
        var n = um.m_Name ?? "";
        return n.Contains("WaterDepthMask", System.StringComparison.OrdinalIgnoreCase) || n.Equals("WaterMask", System.StringComparison.OrdinalIgnoreCase);
    }

    static bool WaterMaskOnly(MeshInstance3D mi)
    {
        int n = mi.Mesh.GetSurfaceCount();
        if (n == 0) return false;
        for (int s = 0; s < n; s++) if (mi.GetSurfaceOverrideMaterial(s) is not StandardMaterial3D m || !m.HasMeta("water_mask")) return false;
        return true;
    }

    Godot.Texture2D MatTexSt(ASMMat um, string slot, out Vector4 st, out int colorSpace)
    {
        st = new Vector4(1, 1, 0, 0); colorSpace = 0;
        var te = um.m_SavedProperties?.m_TexEnvs;
        if (te != null)
            foreach (var kv in te)
                if (kv.Key.Equals(slot, System.StringComparison.OrdinalIgnoreCase) && kv.Value.m_Texture.m_PathID != 0)
                {
                    st = new Vector4(kv.Value.m_Scale.X, kv.Value.m_Scale.Y, kv.Value.m_Offset.X, kv.Value.m_Offset.Y);
                    return GetGodotTexture(kv.Value.m_Texture, out colorSpace);
                }
        return null;
    }

    Godot.Texture2D MatNormalTex(ASMMat um, string slot)
    {
        var te = um.m_SavedProperties?.m_TexEnvs;
        if (te != null)
            foreach (var kv in te)
                if (kv.Key.Equals(slot, System.StringComparison.OrdinalIgnoreCase) && kv.Value.m_Texture.m_PathID != 0) return GetNormalTexture(kv.Value.m_Texture);
        return null;
    }

    // Vertex colours / second UV set for the layer masks (raw values, as Unity passes them to the shader). One mesh is
    // converted surface by surface, so the last result is reused per thread.
    [System.ThreadStatic] static ASM _lbColMesh, _lbUvMesh;
    [System.ThreadStatic] static Color[] _lbCol;
    [System.ThreadStatic] static Vector2[] _lbUv;

    static Color[] MeshColors(ASM m, int n)
    {
        if (ReferenceEquals(m, _lbColMesh)) return _lbCol;
        Color[] r = null;
        var c = m.m_Colors;
        if (c != null && c.Length >= n * 4 && n > 0)
        {
            r = new Color[n];
            for (int i = 0; i < n; i++) r[i] = new Color(c[i * 4], c[i * 4 + 1], c[i * 4 + 2], c[i * 4 + 3]);
        }
        _lbColMesh = m; _lbCol = r;
        return r;
    }

    static Vector2[] MeshUv2(ASM m, int n)
    {
        if (ReferenceEquals(m, _lbUvMesh)) return _lbUv;
        Vector2[] r = null;
        var u = m.m_UV1;
        if (u != null && u.Length >= n * 2 && n > 0)
        {
            r = new Vector2[n];
            for (int i = 0; i < n; i++) r[i] = new Vector2(u[i * 2], u[i * 2 + 1]);
        }
        _lbUvMesh = m; _lbUv = r;
        return r;
    }

    static T[] RemapArr<T>(T[] a, int[] remap, int count)
    {
        if (a == null) return null;
        var r = new T[count];
        for (int i = 0; i < remap.Length && i < a.Length; i++) if (remap[i] >= 0) r[remap[i]] = a[i];
        return r;
    }
}
