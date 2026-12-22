using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Web views. The editor draws several Rust shader features as extra passes on top of a
// material (StandardMaterial3D.NextPass); the page draws one texture × colour per material, so those passes were lost and
// gravel, spills and painted metal showed their raw, near-white base. Each pass is folded into the material's colour here:
//  • detail multiply (WhitesShaderPrograms.cs DetailMulShaderCode: d0/d1 × c0/c1, railway track gravel, ore, rocks): × lerp(1, mean(d) × c, c.a)
//  • layer blend (LayerBlend.cs: up to 4 masked dirt / rust / gravel layers): the layers' mean colour over the base by their
//    mean mask coverage
//  • terrain layer (TerrainLayerMat.cs: spills, dunes and terrain-blend rocks painted with the ground): the ground's colour
//    where the mesh stands (splat weights × layer colours × biome tints, as its shader)
// All in linear colour, like the shaders. The masked biome / detail tints in the material's own detail slot are baked into
// the texture instead (WebPrefabExport.cs WpTintImage).
public partial class Main
{
    readonly Dictionary<ulong, Vector3> _wpMean = new();

    // mean linear colour (sRGB texture) or mean raw value (data texture) of a texture, from a 16² copy
    Vector3 WpTexMean(Texture2D t, bool srgb = true)
    {
        if (t == null) return Vector3.One;
        ulong k = t.GetInstanceId() ^ (srgb ? 0UL : 1UL << 63);
        if (_wpMean.TryGetValue(k, out var v)) return v;
        v = Vector3.One;
        try
        {
            var im = t.GetImage();
            if (im != null && !im.IsEmpty())
            {
                im = (Image)im.Duplicate();
                if (im.IsCompressed()) im.Decompress();
                im.ClearMipmaps(); im.Convert(Image.Format.Rgba8);
                im.Resize(16, 16, Image.Interpolation.Bilinear);
                var px = im.GetData(); double r = 0, g = 0, b = 0; int n = 0;
                for (int i = 0; i + 3 < px.Length; i += 4, n++)
                {
                    if (srgb) { r += WpSrgbLut[px[i]]; g += WpSrgbLut[px[i + 1]]; b += WpSrgbLut[px[i + 2]]; }
                    else { r += px[i] / 255.0; g += px[i + 1] / 255.0; b += px[i + 2] / 255.0; }
                }
                if (n > 0) v = new Vector3((float)(r / n), (float)(g / n), (float)(b / n));
                im.Dispose();
            }
        }
        catch { }
        return _wpMean[k] = v;
    }

    // mean of w = min(pow(max(k × gain, 0), power), 1) over a mask (k = green channel), as LayerBlend's layer()
    readonly Dictionary<(ulong, float, float, bool, bool), float> _wpCover = new();
    float WpMaskCover(Texture2D m, float gain, float power, bool srgb, bool invert, float vertexSel)
    {
        float scale = vertexSel > 0.5f ? 0.5f : 1f;   // layers chosen by vertex colour: the colours are not known here
        if (m == null) return Mathf.Min(Mathf.Pow(Mathf.Max((invert ? 0f : 1f) * gain, 0f), power), 1f) * scale;
        var key = (m.GetInstanceId(), gain, power, srgb, invert);
        if (_wpCover.TryGetValue(key, out var c)) return c * scale;
        c = 0f;
        try
        {
            var im = m.GetImage();
            if (im != null && !im.IsEmpty())
            {
                im = (Image)im.Duplicate();
                if (im.IsCompressed()) im.Decompress();
                im.ClearMipmaps(); im.Convert(Image.Format.Rgba8);
                im.Resize(32, 32, Image.Interpolation.Bilinear);
                var px = im.GetData(); double s = 0; int n = 0;
                for (int i = 1; i < px.Length; i += 4, n++)
                {
                    float k = px[i] / 255f;
                    if (srgb) k = WpSrgbLut[px[i]];
                    if (invert) k = 1f - k;
                    s += Mathf.Min(Mathf.Pow(Mathf.Max(k * gain, 0f), power), 1f);
                }
                if (n > 0) c = (float)(s / n);
                im.Dispose();
            }
        }
        catch { }
        _wpCover[key] = c;
        return c * scale;
    }

    static Vector4 WpV4(Variant v, int i, Vector4 def)
    {
        try
        {
            switch (v.VariantType)
            {
                case Variant.Type.PackedVector4Array: { var a = v.AsVector4Array(); return i < a.Length ? a[i] : def; }
                case Variant.Type.PackedColorArray: { var a = v.AsColorArray(); return i < a.Length ? new Vector4(a[i].R, a[i].G, a[i].B, a[i].A) : def; }
                case Variant.Type.PackedVector3Array: { var a = v.AsVector3Array(); return i < a.Length ? new Vector4(a[i].X, a[i].Y, a[i].Z, 1f) : def; }
                case Variant.Type.Array: { var a = v.AsGodotArray(); if (i >= a.Count) return def; var e = a[i]; return e.VariantType == Variant.Type.Color ? new Vector4(e.AsColor().R, e.AsColor().G, e.AsColor().B, e.AsColor().A) : e.VariantType == Variant.Type.Vector4 ? e.AsVector4() : e.VariantType == Variant.Type.Vector3 ? new Vector4(e.AsVector3().X, e.AsVector3().Y, e.AsVector3().Z, 1f) : def; }
                case Variant.Type.Color: { var c = v.AsColor(); return new Vector4(c.R, c.G, c.B, c.A); }
                case Variant.Type.Vector4: return v.AsVector4();
                case Variant.Type.Vector3: { var c = v.AsVector3(); return new Vector4(c.X, c.Y, c.Z, 1f); }
            }
        }
        catch { }
        return def;
    }
    static readonly Dictionary<ulong, HashSet<string>> _wpUniforms = new();
    static bool WpHas(ShaderMaterial s, string n)
    {
        if (s.Shader == null) return false;
        ulong k = s.Shader.GetInstanceId();
        if (!_wpUniforms.TryGetValue(k, out var set))
        {
            set = new HashSet<string>();
            foreach (var v in s.Shader.GetShaderUniformList()) if (v.VariantType == Variant.Type.Dictionary && v.AsGodotDictionary().TryGetValue("name", out var nm)) set.Add(nm.AsString());
            _wpUniforms[k] = set;
        }
        return set.Contains(n);
    }
    static bool WpIsTerrainPass(Material p) => p is ShaderMaterial s && WpHas(s, "splat0") && WpHas(s, "tex0") && WpHas(s, "tints");


    // the colour of the material with its passes folded in (col: the material's albedo colour, sRGB)
    Color WpFoldPasses(StandardMaterial3D sm, Color col, Vector3? at)
    {
        var lin = new Vector3(SrgbToLin(col.R), SrgbToLin(col.G), SrgbToLin(col.B));
        var baseMean = sm.AlbedoTexture != null ? WpTexMean(sm.AlbedoTexture) : Vector3.One;
        for (var p = sm.NextPass; p != null; p = p.NextPass)
        {
            if (p is not ShaderMaterial s || s.Shader == null) continue;
            if (WpHas(s, "d0") && WpHas(s, "c0"))
            {
                // detail multiply over the lit result: albedo × Π lerp(1, mean(d) × c.rgb, c.a)
                var f = Vector3.One;
                for (int i = 0; i < 2; i++)
                {
                    var c = WpV4(s.GetShaderParameter("c" + i), 0, Vector4.Zero);
                    if (c.W <= 0f || s.GetShaderParameter("d" + i).Obj is not Texture2D d) continue;
                    var m = WpTexMean(d) * new Vector3(c.X, c.Y, c.Z);
                    f *= Vector3.One + (m - Vector3.One) * Mathf.Clamp(c.W, 0f, 1f);
                }
                lin *= f;
            }
            else if (WpHas(s, "alb0") && WpHas(s, "msk0") && WpHas(s, "count"))
            {
                // layer blend: c = mix(c, layer, w) per layer, then mix(base, c / a × tint, a)
                int n = Math.Clamp(s.GetShaderParameter("count").AsInt32(), 0, 4);
                var colA = s.GetShaderParameter("col"); var prm = s.GetShaderParameter("prm"); var vsel = s.GetShaderParameter("vsel");
                Vector3 c = Vector3.Zero; float a = 0f;
                for (int i = 0; i < n; i++)
                {
                    var pr = WpV4(prm, i, new Vector4(1, 1, 0, 0)); var cl = WpV4(colA, i, Vector4.One); var vs = WpV4(vsel, i, Vector4.Zero);
                    float w = WpMaskCover(s.GetShaderParameter("msk" + i).Obj as Texture2D, pr.X, pr.Y, pr.W > 0.5f, pr.Z > 0.5f, vs.X + vs.Y + vs.Z + vs.W);
                    if (w < 0.002f) continue;
                    var l = WpTexMean(s.GetShaderParameter("alb" + i).Obj as Texture2D) * new Vector3(cl.X, cl.Y, cl.Z);
                    c = c.Lerp(l, w); a = Mathf.Lerp(a, 1f, w);
                }
                if (a < 0.004f) continue;
                var tv = s.GetShaderParameter("tint");
                var tint = tv.VariantType == Variant.Type.Nil ? Vector3.One : new Vector3(WpV4(tv, 0, Vector4.One).X, WpV4(tv, 0, Vector4.One).Y, WpV4(tv, 0, Vector4.One).Z);
                var layer = c / a * tint;
                var b = lin * baseMean;
                var mixed = b.Lerp(layer, a);
                lin = new Vector3(b.X > 1e-4f ? lin.X * mixed.X / b.X : mixed.X, b.Y > 1e-4f ? lin.Y * mixed.Y / b.Y : mixed.Y, b.Z > 1e-4f ? lin.Z * mixed.Z / b.Z : mixed.Z);
            }
            else if (WpIsTerrainPass(s) && at is Vector3 wp && _splat != null && _splatRes > 1)
            {
                // terrain layer: the ground's colour at the mesh (splat-weighted layer colours × biome tints, at most 0.9)
                int res = _splatRes, plane = res * res; float mps = _heightSize / res;
                int col0 = Math.Clamp((int)MathF.Floor((wp.X + _heightSize * 0.5f) / mps), 0, res - 1), row = Math.Clamp((int)MathF.Floor((wp.Z + _heightSize * 0.5f) / mps), 0, res - 1);
                int idx = row * res + col0, bio = Math.Clamp(BiomeAt(wp.X, wp.Z), 0, 4);
                var tints = s.GetShaderParameter("tints");
                Vector3 g = Vector3.Zero; float sw = 0f;
                for (int l = 0; l < 8; l++)
                {
                    float w = _splat[l * plane + idx] / 255f; if (w < 0.002f) continue;
                    var tex = s.GetShaderParameter("tex" + l).Obj as Texture2D;
                    var tn = WpV4(tints, l * 5 + bio, Vector4.One);
                    g += WpTexMean(tex) * new Vector3(tn.X, tn.Y, tn.Z) * w; sw += w;
                }
                if (sw < 0.001f) continue;
                g = (g / sw).Clamp(Vector3.Zero, new Vector3(0.9f, 0.9f, 0.9f));
                // how much of the mesh the ground covers: all of a mesh with no texture of its own (spills, dunes), the tops of the rest
                float cover = sm.AlbedoTexture == null ? 0.9f : 0.4f;
                var b = lin * baseMean;
                var mixed = b.Lerp(g, cover);
                lin = new Vector3(b.X > 1e-4f ? lin.X * mixed.X / b.X : mixed.X, b.Y > 1e-4f ? lin.Y * mixed.Y / b.Y : mixed.Y, b.Z > 1e-4f ? lin.Z * mixed.Z / b.Z : mixed.Z);
            }
        }
        lin = lin.Clamp(Vector3.Zero, new Vector3(4f, 4f, 4f));
        return new Color(LinToSrgb(Mathf.Min(lin.X, 1f)), LinToSrgb(Mathf.Min(lin.Y, 1f)), LinToSrgb(Mathf.Min(lin.Z, 1f)), col.A);
    }
}
