using Godot;
using AssetStudio;
using ASMMat = AssetStudio.Material;
using Vector2 = Godot.Vector2;
using Vector4 = Godot.Vector4;
using Color = Godot.Color;

namespace RustBuild;

// Heat shimmer / refraction particles (engine exhausts, fires, explosions, lava, flamethrower): Rust's distortion shaders
// grab the screen behind the sprite and offset it by the sprite's normal map (_BumpMap) times _BumpAmt (_DistortionStrength,
// _RefractionStrength …), adding no colour. They used to be skipped (drawn as they were, they were opaque squares). Now the
// same particle vertex code draws them with a screen-texture fragment: the picture behind bends, faded by the particle's
// alpha and the sprite's own mask, so the shimmer is there and nothing is painted over it.
public partial class Main
{
    const string FxDistortFrag = @"uniform sampler2D screen_tex : hint_screen_texture, filter_linear_mipmap, repeat_disable;
uniform sampler2D bump_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform bool has_bump = false;
uniform float strength = 0.02;
void fragment() {
	vec4 t = texture(tex, v_uv);
	vec2 n = has_bump ? texture(bump_tex, v_uv).rg * 2.0 - 1.0 : (t.rg * 2.0 - 1.0);
	float mask = clamp(COLOR.a * tint.a * (has_bump ? max(t.a, 0.0) : 1.0), 0.0, 1.0);
	vec2 off = n * strength * mask;
	vec3 bg = textureLod(screen_tex, clamp(SCREEN_UV + off, vec2(0.001), vec2(0.999)), 0.0).rgb;
	ALBEDO = bg;
	ALPHA = mask * smoothstep(0.0, 0.08, length(n));
}";

    static readonly string[] DistortStrengthProps = { "_BumpAmt", "_DistortionStrength", "_Distortion", "_RefractionStrength", "_HeatHaze", "_Strength" };

    ShaderMaterial FxDistortMaterial(FxSpec s, ASMMat um)
    {
        bool mesh = s.Align == 6;
        string key = "distort" + (mesh ? "_mesh" : "");
        if (!_fxDrawShaders.TryGetValue(key, out var shader))
            _fxDrawShaders[key] = shader = new Godot.Shader { Code = FxDrawCode("blend_mix", false, mesh, true) };
        var m = new ShaderMaterial { Shader = shader };
        Godot.Texture2D tex = null, bump = null; Vector4 st = new(1, 1, 0, 0);
        var envs = um.m_SavedProperties?.m_TexEnvs;
        if (envs != null)
            foreach (var kv in envs)
            {
                if (kv.Value.m_Texture.m_PathID == 0) continue;
                if (bump == null && kv.Key is "_BumpMap" or "_DistortionMap" or "_NormalMap" or "_DistortTex")
                {
                    bump = GetGodotTexture(kv.Value.m_Texture, out _);
                    if (bump != null) st = new Vector4(kv.Value.m_Scale.X, kv.Value.m_Scale.Y, kv.Value.m_Offset.X, kv.Value.m_Offset.Y);
                }
                else if (tex == null && kv.Key is "_MainTex" or "_BaseMap" or "_MaskTex" or "_AlphaTex")
                {
                    tex = GetGodotTexture(kv.Value.m_Texture, out _);
                    if (tex != null && bump == null) st = new Vector4(kv.Value.m_Scale.X, kv.Value.m_Scale.Y, kv.Value.m_Offset.X, kv.Value.m_Offset.Y);
                }
            }
        if (tex == null && bump == null) return null;
        if (tex == null) { var w = Image.CreateEmpty(4, 4, false, Image.Format.Rgba8); w.Fill(Colors.White); tex = ImageTexture.CreateFromImage(w); }
        float amt = 0f;
        foreach (var p in DistortStrengthProps) { float v = MatFloat(um, p, -1f); if (v > 0f) { amt = v; break; } }
        // _BumpAmt is in grab-texture pixels (typ. 10-128) times the normal; the editor offsets in screen UV (0.004-0.04)
        float strength = amt <= 0f ? 0.015f : amt > 2f ? System.Math.Clamp(amt / 3000f, 0.003f, 0.04f) : System.Math.Clamp(amt * 0.03f, 0.003f, 0.04f);
        m.SetShaderParameter("tex", tex);
        m.SetShaderParameter("tex_st", st);
        if (bump != null) { m.SetShaderParameter("bump_tex", bump); m.SetShaderParameter("has_bump", true); }
        m.SetShaderParameter("strength", strength);
        MatColorUsed(um, "_TintColor", out var tint);
        m.SetShaderParameter("tint", new Color(1f, 1f, 1f, tint.A > 0.01f ? System.Math.Min(1f, tint.A * 2f) : 1f));
        m.SetShaderParameter("sheet", s.Sheet);
        m.SetShaderParameter("max_screen", s.MaxScreen);
        m.SetShaderParameter("min_screen", s.MinScreen);
        m.SetShaderParameter("align", s.Align);
        m.SetShaderParameter("pivot", s.Pivot);
        s.BlendUsed = "distort"; s.MatName = um.m_Name ?? "";
        return m;
    }
}
