using Godot;
using System.Collections.Generic;
using System.Linq;
using ASMMat = AssetStudio.Material;

namespace RustBuild;

// Too-white / flickering prefab surfaces, second pass (branch whites2). Read from the client's compiled DX11 programs:
//  â€¢ Rust/Standard (+ Specular setup, Blend Layer, Blend 4-Way) take smoothness from the ALPHA of _MetallicGlossMap /
//    _SpecGlossMap Ã— _Glossiness (metal = R Ã— _Metallic, spec = RGB Ã— _SpecColor). GetMaterial could not invert the alpha and
//    used a flat 0.5 roughness, so rubble, gravel, stones and rock piles were glossy and mirrored the sky: white-blue sheen.
//    The map's mean smoothness now gives the roughness (and the spec map's mean the specular level).
//  â€¢ Blend layers carry their own metallic/smoothness (_BlendLayerN_MetallicGlossMap / _DetailMetallicGlossMap or the
//    _Metallic/_Glossiness constants); the layer pass drew them as rough dielectrics, so bare-steel / galvanised layers
//    (desert base pipes: white "Metal_base_b" steel over rusty paint) came out matte white. Masks are read from GREEN.
//  â€¢ Rust/Standard Decal (DeferredDecal, _DepthBias -1) is drawn by the game into the G-buffer with a depth bias; Godot drew
//    the coplanar quads with no bias and they z-fought (oil rig floor numbers, harbor / airfield text flickering while the
//    camera moved) and cast shadow acne onto their own wall. Decals get a z-clip-scale depth bias and no shadow.
public partial class Main
{
    // ------------------------------------------------------------------ smoothness from metallic/spec-gloss maps
    // Mean raw RGBA (0..1, no sRGB decode) of a small mip; w < 0 = format without alpha.
    readonly Dictionary<(AssetStudio.SerializedFile, long), Vector4> _texMeanRaw = new();
    Vector4 TexMeanRaw(AssetStudio.Texture2D t2)
    {
        var key = (t2.assetsFile, t2.m_PathID);
        if (_texMeanRaw.TryGetValue(key, out var v)) return v;
        v = new Vector4(0f, 0f, 0f, -1f);
        int f = (int)t2.m_TextureFormat;
        bool alpha = f is 4 or 5 or 11 or 12 or 14 or 25;   // RGBA32, ARGB32, DXT3, DXT5, BGRA32, BC7
        try
        {
            var img = SmallMip(t2, 16);
            if (img != null)
            {
                var px = img.GetData();
                double r = 0, g = 0, b = 0, a = 0; int n = 0;
                for (int i = 0; i + 3 < px.Length; i += 4, n++) { r += px[i]; g += px[i + 1]; b += px[i + 2]; a += px[i + 3]; }
                if (n > 0) v = new Vector4((float)(r / n / 255), (float)(g / n / 255), (float)(b / n / 255), alpha ? (float)(a / n / 255) : -1f);
            }
        }
        catch (System.Exception ex) { GD.Print($"[mat] raw mean '{t2.m_Name}': {ex.Message}"); }
        _texMeanRaw[key] = v;
        return v;
    }

    static float MatGloss(ASMMat um, float def)
    {
        float g = MatFloat(um, "_Glossiness", -1f);
        if (g < 0f) g = MatFloat(um, "_Smoothness", def);
        return System.Math.Clamp(g, 0f, 1f);
    }

    // Hook at the start of ApplyRustMatExtras (glass / foliage set their own roughness afterwards).
    void ApplyGlossMaps(StandardMaterial3D m, ASMMat um)
    {
        var mg = MatTex2D(um, "_MetallicGlossMap");
        var sg = mg == null ? MatTex2D(um, "_SpecGlossMap") : null;
        var t = mg ?? sg;
        if (t == null) return;
        var mean = TexMeanRaw(t);
        if (mean.W < 0f) return;
        float smooth = mean.W * MatGloss(um, 1f);
        m.Roughness = System.Math.Clamp(1f - smooth, 0.05f, 1f);
        if (sg != null)
        {
            MatColor(um, "_SpecColor", out var sc);
            bool srgb = sg.m_ColorSpace == 1;
            float F(float c) => srgb ? SrgbToLin(c) : c;
            float f0 = (F(mean.X) * sc.R + F(mean.Y) * sc.G + F(mean.Z) * sc.B) / 3f;
            m.MetallicSpecular = System.Math.Clamp(f0 / 0.08f, 0.05f, 1f);   // Godot F0 = 0.08 Ã— specular
        }
        m.SetMeta("gloss_map", smooth);
        _glossMapMats++;
    }
    int _glossMapMats;

    // Per-layer (metallic, smoothness) for the layer pass (LayerBlend.cs).
    Vector2 LayerPbr(ASMMat um, string mapKw, string mgSlot, string sgSlot, string metal, string gloss)
    {
        if (mapKw != null && MatKw(um, mapKw) && MatTex2D(um, mgSlot) is AssetStudio.Texture2D mt && TexMeanRaw(mt) is var a && a.W >= 0f) return new Vector2(a.X, a.W);
        if (sgSlot != null && MatTex2D(um, sgSlot) is AssetStudio.Texture2D st && TexMeanRaw(st) is var b && b.W >= 0f) return new Vector2(0f, b.W);
        return new Vector2(System.Math.Clamp(MatFloat(um, metal, 0f), 0f, 1f), System.Math.Clamp(MatFloat(um, gloss, 0.5f), 0f, 1f));
    }

    // Hook in BiomeMaterial: the 4-way shader multiplies the biome tint into the composited albedo, layers included.
    static void TintLayerPass(StandardMaterial3D v, float[] t)
    {
        if (!IsLayerPass(v.NextPass)) return;
        var p = (ShaderMaterial)v.NextPass.Duplicate();
        p.SetShaderParameter("tint", new Vector3(TintLin(t[0]), TintLin(t[1]), TintLin(t[2])));
        v.NextPass = p;
    }

    // Rust/Standard + Terrain Blend _SECONDARYDETAILLAYER_ON (rock formations, cliffs): a second MULX2 detail, weighted by
    // _SecondaryDetail_Color.a; folded to its mean like the first one (hook in ApplyDetailLayer).
    void FoldSecondaryDetail(ref Vector3 f, ASMMat um)
    {
        if (!MatKw(um, "_SECONDARYDETAILLAYER_ON") || MatFloat(um, "_SecondaryDetail_BlendType", 0f) > 0.5f) return;
        MatColor(um, "_SecondaryDetail_Color", out var sc);
        var t = MatTex2D(um, "_SecondaryDetail_AlbedoMap");
        var mean = t != null ? TexMeanLinear(t) : new Vector3(0.2158f, 0.2158f, 0.2158f);
        var g = mean * new Vector3(SrgbToLin(sc.R), SrgbToLin(sc.G), SrgbToLin(sc.B)) * 4.5947f;
        f *= Vector3.One + (g - Vector3.One) * System.Math.Clamp(sc.A, 0f, 1f);
    }

    // MULX2 detail layers without a mask (rock formations, cliffs: rock_cliff_a/b at 3-13× tiling, weight _DetailColor.a):
    // folded to a mean colour the rocks read as smooth pale plastic. Drawn instead as a multiply pass over the lit base
    // (albedo × lerp(1, detail × colour × 4.59, w), primary + secondary layer, each with its own UV set and tiling) before the
    // terrain-layer pass. Lighting is multiplied too, which is close enough on rough rock.
    const string DetailMulShaderCode = @"
shader_type spatial;
render_mode blend_mul, unshaded, depth_draw_never, fog_disabled, CULL;
uniform sampler2D d0 : source_color, hint_default_white, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D d1 : source_color, hint_default_white, filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4 st0 = vec4(1.0, 1.0, 0.0, 0.0);
uniform vec4 st1 = vec4(1.0, 1.0, 0.0, 0.0);
uniform vec4 c0 = vec4(1.0, 1.0, 1.0, 0.0);   // rgb linear colour × 4.59, a weight
uniform vec4 c1 = vec4(1.0, 1.0, 1.0, 0.0);
uniform vec2 uvset = vec2(0.0);                // 1 = UV2
void fragment() {
    vec3 f = vec3(1.0);
    if (c0.a > 0.0) f *= mix(vec3(1.0), texture(d0, (uvset.x > 0.5 && any(notEqual(UV2, vec2(0.0))) ? UV2 : UV) * st0.xy + st0.zw).rgb * c0.rgb, c0.a);
    if (c1.a > 0.0) f *= mix(vec3(1.0), texture(d1, (uvset.y > 0.5 && any(notEqual(UV2, vec2(0.0))) ? UV2 : UV) * st1.xy + st1.zw).rgb * c1.rgb, c1.a);
    ALBEDO = f;
}
";
    static Godot.Shader _detailMulBack, _detailMulTwo;
    int _detailMulMats;

    bool ApplyDetailMulPass(StandardMaterial3D m, ASMMat um, float dw)
    {
        if (m.Transparency != BaseMaterial3D.TransparencyEnum.Disabled || MatTex2D(um, "_DetailAlbedoMap") == null) return false;
        var pass = new ShaderMaterial { ResourceName = (um.m_Name ?? "") + "_detailmul", RenderPriority = OverlayPriorityDetail };
        bool two = m.CullMode == BaseMaterial3D.CullModeEnum.Disabled;
        pass.Shader = two ? (_detailMulTwo ??= new Godot.Shader { Code = DetailMulShaderCode.Replace("CULL", "cull_disabled") })
                          : (_detailMulBack ??= new Godot.Shader { Code = DetailMulShaderCode.Replace("CULL", "cull_back") });
        Vector4 C(Color c, float w) => new(SrgbToLin(c.R) * 4.5947f, SrgbToLin(c.G) * 4.5947f, SrgbToLin(c.B) * 4.5947f, w);
        MatColor(um, "_DetailColor", out var dc);
        pass.SetShaderParameter("d0", MatTexSt(um, "_DetailAlbedoMap", out var st0, out _));
        pass.SetShaderParameter("st0", st0);
        pass.SetShaderParameter("c0", C(dc, dw));
        float uv1 = (int)MatFloat(um, "_UVSec", 0f) == 1 ? 1f : 0f, uv2 = 0f;
        if (MatKw(um, "_SECONDARYDETAILLAYER_ON") && MatFloat(um, "_SecondaryDetail_BlendType", 0f) < 0.5f && MatTexSt(um, "_SecondaryDetail_AlbedoMap", out var st1, out _) is Godot.Texture2D t1)
        {
            MatColor(um, "_SecondaryDetail_Color", out var sc);
            pass.SetShaderParameter("d1", t1);
            pass.SetShaderParameter("st1", st1);
            pass.SetShaderParameter("c1", C(sc, System.Math.Clamp(sc.A, 0f, 1f)));
            uv2 = (int)MatFloat(um, "_SecondaryDetail_UVSet", 0f) == 1 ? 1f : 0f;
        }
        pass.SetShaderParameter("uvset", new Vector2(uv1, uv2));
        pass.NextPass = m.NextPass;   // terrain-layer pass (TerrainLayerMat) stays on top
        m.NextPass = pass;
        m.SetMeta("detail_mul", true);
        _detailMulMats++;
        return true;
    }

    // ------------------------------------------------------------------ decals
    const float DecalZClip = 1f - 3f * 5.9604645e-8f;   // 3 ulp below 1: ~0.1 mm at 5 m, 1 cm at 50 m, 15 cm at 200 m (near 0.05)
    int _decalMats;
    static bool IsDecalMat(ASMMat um)
    {
        if (MatHasFloat(um, "_DepthBias")) return true;   // Rust/Standard Decal (DeferredDecal)
        string n = um.m_Name ?? "";
        return n.Contains("decal", System.StringComparison.OrdinalIgnoreCase) || n.Contains("marking", System.StringComparison.OrdinalIgnoreCase);
    }

    // Hook in ApplyRustMatExtras.
    void ApplyDecalBias(StandardMaterial3D m, ASMMat um)
    {
        if (!IsDecalMat(um) || m.HasMeta("glass") || m.BlendMode == BaseMaterial3D.BlendModeEnum.Add) return;
        m.UseZClipScale = true;
        m.ZClipScale = DecalZClip;
        // blended decals write no depth: the surface's own layer / terrain-layer passes (transparent, priority 0) were drawn over
        // them (oil rig helipad markings hidden under the floor's rust layer); the game blends decals after the G-buffer.
        if (m.Transparency == BaseMaterial3D.TransparencyEnum.Alpha) m.RenderPriority = OverlayPriorityDecal;
        m.SetMeta("decal", true);
        _decalMats++;
    }

    // ------------------------------------------------------------------ DebugWhites additions (WhitesHelpers.cs)
    sealed class WhitesHelpersStats
    {
        public int Glossy, Decals, DecalNoBias, Sunken, LayerPbr, LayerNoPbr, GlossMaps;
        public readonly Dictionary<string, int> GlossyN = new(), DecalN = new(), SunkenN = new();
        public readonly HashSet<MeshInstance3D> SunkenMi = new();
        public int Bad => Glossy + DecalNoBias + LayerNoPbr;   // sunken = info only: some prefabs park decor 2.4 km under the map (excavator clutter)
        static string Top(Dictionary<string, int> d, int max) => string.Join("; ", d.OrderByDescending(kv => kv.Value).Take(max).Select(kv => $"{kv.Key}Ã—{kv.Value}"));
        public string Report(int max) => $" | glossMaps={GlossMaps} glossy={Glossy} decals={Decals} decalNoBias={DecalNoBias} layerPbr={LayerPbr} layerNoPbr={LayerNoPbr} sunken={Sunken}"
            + (GlossyN.Count > 0 ? $" | glossy: {Top(GlossyN, max)}" : "") + (DecalN.Count > 0 ? $" | decalNoBias: {Top(DecalN, max)}" : "") + (SunkenN.Count > 0 ? $" | sunken: {Top(SunkenN, max)}" : "");
    }

    // Per surface: map-glossiness not applied (flat 0.5 roughness), decals without depth bias, layer passes without per-layer
    // metallic/smoothness, meshes far below their prefab root (snapped somewhere under the map = "missing").
    void WhitesHelpers2Check(WhitesHelpersStats st, Inst ins, MeshInstance3D mi, StandardMaterial3D m)
    {
        string where = System.IO.Path.GetFileNameWithoutExtension(InstPath(ins));
        if (m.HasMeta("gloss_map")) st.GlossMaps++;
        if (_matSrc.TryGetValue(m, out var um))
        {
            if (!m.HasMeta("gloss_map") && !m.HasMeta("glass") && !m.HasMeta("foliage") && m.BlendMode == BaseMaterial3D.BlendModeEnum.Mix
                && (MatTex2D(um, "_MetallicGlossMap") ?? MatTex2D(um, "_SpecGlossMap")) is AssetStudio.Texture2D t && TexMeanRaw(t).W >= 0f)
            { st.Glossy++; var k = $"{m.ResourceName} @{where}"; st.GlossyN[k] = st.GlossyN.GetValueOrDefault(k) + 1; }
            if (IsDecalMat(um) && !m.HasMeta("glass") && m.BlendMode == BaseMaterial3D.BlendModeEnum.Mix)
            {
                st.Decals++;
                if (!m.UseZClipScale || m.ZClipScale >= 1f) { st.DecalNoBias++; var k = $"{m.ResourceName} @{where}"; st.DecalN[k] = st.DecalN.GetValueOrDefault(k) + 1; }
            }
        }
        for (var p = m.NextPass; p != null; p = p.NextPass)
            if (IsLayerPass(p)) { if (((ShaderMaterial)p).GetShaderParameter("pbr").VariantType == Variant.Type.Nil) st.LayerNoPbr++; else st.LayerPbr++; }
        if (mi.GlobalPosition.Y < ins.Node.GlobalPosition.Y - 400f && st.SunkenMi.Add(mi))
        { st.Sunken++; var k = $"{mi.Mesh?.ResourceName} @{where}"; st.SunkenN[k] = st.SunkenN.GetValueOrDefault(k) + 1; }
    }

    // ------------------------------------------------------------------ test helpers

    List<(Inst ins, MeshInstance3D mi, string mats)> W2Matches(string instFilter, string sub)
    {
        var r = new List<(Inst, MeshInstance3D, string)>();
        foreach (var ins in instances.Where(i => InstAlive(i) && (instFilter == "" || (InstPath(i) ?? "").Contains(instFilter, System.StringComparison.OrdinalIgnoreCase))))
            foreach (var mi in ins.Node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>())
            {
                if (mi.Mesh == null || !mi.IsVisibleInTree() || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly) continue;
                var names = new List<string>();
                for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++) names.Add(mi.GetActiveMaterial(s)?.ResourceName ?? "null");
                string mats = string.Join(",", names);
                if (sub == "" || mi.Name.ToString().Contains(sub, System.StringComparison.OrdinalIgnoreCase) || (mi.Mesh.ResourceName ?? "").Contains(sub, System.StringComparison.OrdinalIgnoreCase)
                    || mats.Contains(sub, System.StringComparison.OrdinalIgnoreCase)) r.Add((ins, mi, mats));
            }
        return r;
    }





}
