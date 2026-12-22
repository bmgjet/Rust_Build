using Godot;
using System.Linq;
using System.Collections.Generic;
using ASMMat = AssetStudio.Material;

namespace RustBuild;

// Material / lighting fidelity of Rust prefabs (glass, lamps, decals, detail-tinted props) + debug helpers.
public partial class Main
{
    readonly Dictionary<StandardMaterial3D, ASMMat> _matSrc = new();

    // Hook at the end of GetMaterial.
    void ApplyRustMatExtras(StandardMaterial3D m, ASMMat um)
    {
        _matSrc[m] = um;
        // Grazing-angle detail on monument walls/floors: plain trilinear blurred them into mush.
        m.TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic;
        if (m.BlendMode == BaseMaterial3D.BlendModeEnum.Add) { CalibrateGlow(m, um); return; }   // particle glow (ApplyParticleBlend)
        ApplyGlossMaps(m, um);   // WhitesShaderPrograms.cs
        ApplyGlass(m, um);
        ApplyFoliageCutout(m, um);   // MaterialsFoliageWater.cs
        bool detailSlotUsed = ApplyDetailLayer(m, um);
        if (!detailSlotUsed && m.HasMeta("biome_splat") && MatTex(um, "_BiomeLayer_TintMask") is Godot.Texture2D bm) m.SetMeta("biome_mask", bm);
        ApplyLayerBlend(m, um);   // LayerBlend.cs
        ApplyHairDye(m, um);   // HairMaterial.cs
        ApplyDecalBias(m, um);   // WhitesShaderPrograms.cs
        if (IsWaterMaskMat(um)) m.SetMeta("water_mask", true);
        ApplyTerrainOverride(m, um);   // TerrainOverride.cs
    }

    // Static copies of entity props whose renderer kept a stale material order (the entity prefab's LOD0 renderer has
    // the right one): hobobarrel_static(_alwayson) lists [barrel_black, charcoal_refinery] for hobobarrel_LOD0, whose
    // submesh 0 is the coal and submesh 1 the barrel — the barrel body was drawn as glowing charcoal.
    static readonly Dictionary<string, (string first, string second)> MaterialOrderFixes = new()
    {
        ["hobobarrel_LOD0"] = ("charcoal_refinery", "barrel_black"),
        ["hobobarrel_LOD1"] = ("charcoal_refinery", "barrel_black"),
    };

    // Per-renderer fix-ups after ApplyMaterials (hook in Recurse).
    static void FixMaterialOrder(MeshInstance3D mi)
    {
        if (mi.Mesh == null) return;
        if (WaterMaskOnly(mi)) { mi.Mesh = null; return; }   // LayerBlend.cs
        bool allGlow = true, anyGlow = false, noShadow = true;
        for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
        {
            var sm = mi.GetSurfaceOverrideMaterial(s) as StandardMaterial3D;
            bool glow = sm != null && sm.BlendMode == BaseMaterial3D.BlendModeEnum.Add;
            anyGlow |= glow; allGlow &= glow && sm.HasMeta("glow_solid");
            noShadow &= sm != null && (glow || sm.HasMeta("glass") || sm.HasMeta("decal"));   // decals: WhitesShaderPrograms.cs
        }
        if (anyGlow && allGlow) { mi.Mesh = null; return; }   // hard-edged additive sprite: the white box / blob around lamps
        if (noShadow) mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;   // glows and glass cast no shadow
        SwapMaterialOrder(mi);
        FoliageNormals(mi);   // MaterialsFoliageWater.cs
    }

    static void SwapMaterialOrder(MeshInstance3D mi)
    {
        if (mi.Mesh is not ArrayMesh am || am.GetSurfaceCount() != 2 || !MaterialOrderFixes.TryGetValue(am.ResourceName, out var want)) return;
        var a = mi.GetSurfaceOverrideMaterial(0); var b = mi.GetSurfaceOverrideMaterial(1);
        if (a == null || b == null) return;
        if (a.ResourceName.StartsWith(want.second, System.StringComparison.OrdinalIgnoreCase) && b.ResourceName.StartsWith(want.first, System.StringComparison.OrdinalIgnoreCase))
        { mi.SetSurfaceOverrideMaterial(0, b); mi.SetSurfaceOverrideMaterial(1, a); }
    }

    // radiationsphere.prefab is an empty GameObject in the client bundles; on the server its root holds a
    // SphereCollider (radius 0.5, i.e. a unit sphere scaled by the instance) + TriggerRadiation. Drawn as a subtle
    // translucent sphere of that size instead of the magenta "no model" diamond; the name label follows the gizmo-label view.
    StandardMaterial3D _radSphereMat;
    bool AddRadiationSphereGizmo(Node3D root, string path)
    {
        if (path == null || !path.EndsWith("/radiationsphere.prefab", System.StringComparison.OrdinalIgnoreCase)) return false;
        _radSphereMat ??= new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.62f, 1f, 0.2f, 0.07f),
            CullMode = BaseMaterial3D.CullModeEnum.Front,   // inner faces: stays visible when the camera is inside
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled,
            DisableReceiveShadows = true,
        };
        var sphere = new MeshInstance3D { Name = "RadiationSphere", Mesh = new SphereMesh { Radius = 0.5f, Height = 1f, RadialSegments = 32, Rings = 16 }, MaterialOverride = _radSphereMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        var rim = new MeshInstance3D { Name = "RadiationSphereRim", Mesh = sphere.Mesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, AlbedoColor = new Color(0.62f, 1f, 0.2f, 0.04f), DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled, DisableReceiveShadows = true } };
        root.AddChild(sphere); root.AddChild(rim);
        root.AddChild(new Label3D
        {
            Name = "GizmoLabel", Text = "radiationsphere", FontSize = 64, PixelSize = 0.01f, OutlineSize = 8, VisibilityRangeEnd = 250f,
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Modulate = new Color(0.62f, 1f, 0.2f), Position = new Vector3(0, 0.55f, 0), Visible = _gizmoLabels,
            Scale = Vector3.One / Mathf.Max(0.01f, root.Transform.Basis.Scale.X),   // keep the tag readable on a 30 m sphere
        });
        return true;
    }

    // Rail paths are drawn with train_track_procgen (_BIOMELAYER_ON, gravel tint under a mask) but bypassed BiomeMaterial,
    // so their gravel kept the raw near-white texture. Tinted with the biome at the path's middle node.
    readonly HashSet<Godot.Material> _pathBiomeMats = new();
    Godot.Material PathBiomeMaterial(Godot.Material mat, RustBuild.MapIO.PathData pd)
    {
        if (mat is not StandardMaterial3D sm || !sm.HasMeta("biome_splat") || pd?.nodes == null || pd.nodes.Length == 0) return mat;
        var n = pd.nodes[pd.nodes.Length / 2];
        int keep = _curBiome;
        _curBiome = BiomeAt(n.x, -n.z);
        var v = BiomeMaterial(sm);
        _curBiome = keep;
        _pathBiomeMats.Add(v);
        return v;
    }

    // Rust's flare / glow sprites are driven at runtime (LightFlare occlusion, view-angle fade, auto exposure); drawn as
    // static additive quads they were blinding and their HDR multipliers (_ColorMultiplier up to 10) blew them into white
    // blobs. Colour is normalised to <= 1, scaled by time of day (dim at noon, full at night), and sprites whose texture does
    // not fade out towards its border (solid "white" HDR spheres, opaque quads) are dropped — additively they draw a box.
    readonly List<(StandardMaterial3D m, Color c)> _glowMats = new();
    float _glowDay = -1f;
    void CalibrateGlow(StandardMaterial3D m, ASMMat um)
    {
        var c = m.AlbedoColor;
        float mx = System.Math.Max(c.R, System.Math.Max(c.G, c.B));
        if (mx > 1f) c = new Color(c.R / mx, c.G / mx, c.B / mx, c.A);
        c = new Color(c.R * GlowGain, c.G * GlowGain, c.B * GlowGain, c.A);
        _glowMats.Add((m, c));
        m.AlbedoColor = GlowColor(c, _glowDay < 0f ? 1f : _glowDay);
        var t2 = MatTex2D(um, "_MainTex");
        if (t2 == null || TexBorderRatio(t2) > 0.3f) m.SetMeta("glow_solid", true);
    }
    const float GlowGain = 0.8f;
    static Color GlowColor(Color c, float day) { float k = Mathf.Lerp(1f, 0.3f, day); return new Color(c.R * k, c.G * k, c.B * k, c.A); }

    // Hook in ApplyTimeOfDay.
    void UpdateGlowMaterials(float day)
    {
        if (System.Math.Abs(day - _glowDay) < 0.01f) return;
        _glowDay = day;
        foreach (var (m, c) in _glowMats) m.AlbedoColor = GlowColor(c, day);
    }

    // Brightness (rgb × alpha) on the texture border relative to its brightest texel, from a small mip.
    readonly Dictionary<(AssetStudio.SerializedFile, long), float> _texBorder = new();
    float TexBorderRatio(AssetStudio.Texture2D t2)
    {
        var key = (t2.assetsFile, t2.m_PathID);
        if (_texBorder.TryGetValue(key, out var v)) return v;
        v = 0f;
        try
        {
            var img = SmallMip(t2, 32);
            if (img != null)
            {
                int w = img.GetWidth(), h = img.GetHeight();
                float max = 0f, border = 0f; int nb = 0;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        var p = img.GetPixel(x, y); float e = (p.R + p.G + p.B) / 3f * p.A;
                        max = System.Math.Max(max, e);
                        if (x == 0 || y == 0 || x == w - 1 || y == h - 1) { border += e; nb++; }
                    }
                v = max > 0.001f && nb > 0 ? border / nb / max : 1f;
            }
        }
        catch (System.Exception ex) { GD.Print($"[mat] border '{t2.m_Name}': {ex.Message}"); }
        _texBorder[key] = v;
        return v;
    }

    static Image SmallMip(AssetStudio.Texture2D t2, int size)
    {
        if (t2.assetsFile == null && FerriteSynthTex(t2.m_PathID, out var fg)) return FerriteSmallImage(fg, size);   // FerriteAssets.cs
        int w = t2.m_Width, h = t2.m_Height, fmt = (int)t2.m_TextureFormat, mips = System.Math.Max(1, t2.m_MipCount);
        byte[] data = PerfReadMips(t2, size, ref w, ref h, ref mips, fmt);   // place15: only the small mips (was the whole texture)
        if (data == null) return null;
        Image img;
        switch (DdsBuilder.Classify(fmt))
        {
            case DdsBuilder.Kind.Compressed:
                DdsBuilder.SkipMipsTo(size, fmt, ref w, ref h, ref mips, ref data);
                var dds = DdsBuilder.BuildCompressed(w, h, 1, fmt, data);
                img = new Image();
                if (dds == null || DdsLoad(img, dds) != Error.Ok) return null;
                break;
            case DdsBuilder.Kind.Rgba:
                if (fmt == 5) DdsBuilder.SwizzleBgraToRgba(data);
                img = CreateUncompressed(w, h, 4, Image.Format.Rgba8, data, mips);
                break;
            case DdsBuilder.Kind.Rgb:
                img = CreateUncompressed(w, h, 3, Image.Format.Rgb8, data, mips);
                break;
            default: return null;
        }
        if (img == null) return null;
        if (img.IsCompressed()) img.Decompress();
        if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
        if (img.GetWidth() > size) img.Resize(size, System.Math.Max(1, img.GetHeight() * size / img.GetWidth()));
        return img;
    }

    static bool MatKw(ASMMat um, string k) => um.m_ValidKeywords != null && System.Array.Exists(um.m_ValidKeywords, s => s.Equals(k, System.StringComparison.OrdinalIgnoreCase));

    Godot.Texture2D MatTex(ASMMat um, string slot)
    {
        var te = um.m_SavedProperties?.m_TexEnvs;
        if (te != null) foreach (var kv in te) if (kv.Key.Equals(slot, System.StringComparison.OrdinalIgnoreCase) && kv.Value.m_Texture.m_PathID != 0) return GetGodotTexture(kv.Value.m_Texture, out _);
        return null;
    }

    static AssetStudio.Texture2D MatTex2D(ASMMat um, string slot)
    {
        var te = um.m_SavedProperties?.m_TexEnvs;
        if (te != null)
            foreach (var kv in te)
                if (kv.Key.Equals(slot, System.StringComparison.OrdinalIgnoreCase) && kv.Value.m_Texture.m_PathID != 0)
                {
                    if (FerriteSynthTex(kv.Value.m_Texture.m_PathID, out _)) return FerriteSynthT2d(kv.Value.m_Texture.m_PathID);   // FerriteAssets.cs
                    if (kv.Value.m_Texture.TryGet(out AssetStudio.Texture t) && t is AssetStudio.Texture2D t2) return t2;
                }
        return null;
    }

    // Unity "Transparent" (_Mode 3, _ALPHAPREMULTIPLY_ON) is the glass mode: the diffuse part fades with _Color.a but
    // reflections stay. Rust glass sets no texture, a dark _Color and _Metallic 0.9 — Godot drew that as an opaque
    // black mirror (ApplyBlendMode needs an albedo texture, and _Color's alpha was dropped). "Fade" (_Mode 2,
    // _ALPHABLEND_ON) fades everything.
    static void ApplyGlass(StandardMaterial3D m, ASMMat um)
    {
        float mode = MatFloat(um, "_Mode", 0f);
        bool premul = MatKw(um, "_ALPHAPREMULTIPLY_ON") || mode == 3f;
        bool fade = MatKw(um, "_ALPHABLEND_ON") || mode == 2f;
        if (!premul && !fade) return;
        if (!StandardTransparentReal(m, um)) return;   // MaterialsFoliageWater.cs: stale _Mode on foliage/nature shaders (blue see-through bushes)
        MatColor(um, "_Color", out var c);
        var ac = m.AlbedoColor;
        m.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
        m.DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.OpaqueOnly;
        if (!premul) { m.AlbedoColor = new Color(ac.R, ac.G, ac.B, System.Math.Clamp(c.A, 0f, 1f)); return; }
        // Glass: see-through tint + sky reflections. A metallic surface in Godot only reflects (and reads black under a
        // dim sky), so the reflection is carried by a smooth dielectric with a strong specular instead.
        m.AlbedoColor = new Color(ac.R, ac.G, ac.B, System.Math.Clamp(c.A * GlassAlpha, 0.1f, 0.7f));
        m.MetallicTexture = null;
        m.Metallic = 0f;
        m.MetallicSpecular = 0.8f;
        m.Roughness = System.Math.Min(m.Roughness, 0.12f);
        m.SetMeta("glass", true);
    }
    static float GlassAlpha = 0.6f;

    // Rust Standard detail layer (_DETAILLAYER_ON): albedo *= lerp(1, detailAlbedo × 2 × _DetailColor, mask) for
    // MULX2 (_DetailBlendType 0) or lerp(albedo, detailAlbedo × _DetailColor, mask) for LERP (1); an unassigned detail
    // albedo is Unity "grey" (×2 = neutral) and an unassigned mask is white. The detail albedo is a 10-30× micro tile, so
    // it is folded to its mean colour. Painted props (hobo barrel = black-painted loot barrel) use only mask + colour.
    // With a mask the Godot detail slot does the masked multiply/mix; without one MULX2 is folded into AlbedoColor.
    // Returns true when the detail slot is taken.
    bool ApplyDetailLayer(StandardMaterial3D m, ASMMat um)
    {
        if (!MatKw(um, "_DETAILLAYER_ON") || m.AlbedoTexture == null) return false;
        bool lerp = MatFloat(um, "_DetailBlendType", 0f) > 0.5f;
        MatColor(um, "_DetailColor", out var dc);
        var dt = MatTex2D(um, "_DetailAlbedoMap");
        var mean = dt != null ? TexMeanLinear(dt) : new Vector3(0.2158f, 0.2158f, 0.2158f);   // sRGB 0.5
        var dcl = new Vector3(SrgbToLin(dc.R), SrgbToLin(dc.G), SrgbToLin(dc.B));
        var f = mean * dcl * (lerp ? 1f : 4.5947f);   // Unity linear-space ColorSpaceDouble
        float dw = System.Math.Clamp(dc.A, 0f, 1f);   // the game weights the layer by mask � _DetailColor.a (WhitesShaderPrograms.cs)
        var mask = MatTex(um, "_DetailMask");
        if (mask == null && !lerp)
        {
            if (ApplyDetailMulPass(m, um, dw)) return false;   // WhitesShaderPrograms.cs: tiled detail textures (rocks, cliffs)
            f = Vector3.One + (f - Vector3.One) * dw;
            FoldSecondaryDetail(ref f, um);   // WhitesShaderPrograms.cs
            var a = m.AlbedoColor;
            m.AlbedoColor = new Color(LinToSrgb(SrgbToLin(a.R) * f.X), LinToSrgb(SrgbToLin(a.G) * f.Y), LinToSrgb(SrgbToLin(a.B) * f.Z), a.A);
            return false;
        }
        m.DetailEnabled = true;
        m.DetailBlendMode = lerp ? BaseMaterial3D.BlendModeEnum.Mix : BaseMaterial3D.BlendModeEnum.Mul;
        m.DetailUVLayer = BaseMaterial3D.DetailUV.UV1;
        m.DetailAlbedo = SolidTex(new Color(LinToSrgb(f.X), LinToSrgb(f.Y), LinToSrgb(f.Z), dw));
        if (mask != null) m.DetailMask = mask;
        return true;
    }

    readonly Dictionary<uint, ImageTexture> _solidTex = new();
    ImageTexture SolidTex(Color c)
    {
        uint k = c.ToRgba32();
        if (_solidTex.TryGetValue(k, out var t)) return t;
        var img = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        img.SetPixel(0, 0, c);
        return _solidTex[k] = ImageTexture.CreateFromImage(img);
    }

    // Mean linear colour of a (sRGB) texture from one of its smallest mips.
    readonly Dictionary<(AssetStudio.SerializedFile, long), Vector3> _texMean = new();
    Vector3 TexMeanLinear(AssetStudio.Texture2D t2)
    {
        var key = (t2.assetsFile, t2.m_PathID);
        if (_texMean.TryGetValue(key, out var v)) return v;
        v = new Vector3(0.2158f, 0.2158f, 0.2158f);
        try
        {
            int w = t2.m_Width, h = t2.m_Height, fmt = (int)t2.m_TextureFormat, mips = System.Math.Max(1, t2.m_MipCount);
            bool synth = t2.assetsFile == null && FerriteSynthTex(t2.m_PathID, out _);   // FerriteAssets.cs: bridged Ferrite texture
            byte[] data = synth ? null : PerfReadMips(t2, 16, ref w, ref h, ref mips, fmt);   // place15: only the small mips (was the whole texture)
            Image img = synth ? SmallMip(t2, 16) : null;
            if (img != null) { w = img.GetWidth(); h = img.GetHeight(); }
            if (data != null && DdsBuilder.Classify(fmt) == DdsBuilder.Kind.Compressed)
            {
                DdsBuilder.SkipMipsTo(16, fmt, ref w, ref h, ref mips, ref data);
                var dds = DdsBuilder.BuildCompressed(w, h, 1, fmt, data);
                img = new Image();
                if (dds == null || DdsLoad(img, dds) != Error.Ok) img = null;
                else if (img.IsCompressed()) img.Decompress();
            }
            if (img != null)
            {
                if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
                var px = img.GetData();
                double r = 0, g = 0, b = 0; int n = 0;
                for (int i = 0; i + 3 < px.Length && n < w * h; i += 4, n++) { r += SrgbToLin(px[i] / 255f); g += SrgbToLin(px[i + 1] / 255f); b += SrgbToLin(px[i + 2] / 255f); }
                if (n > 0) v = new Vector3((float)(r / n), (float)(g / n), (float)(b / n));
            }
        }
        catch (System.Exception ex) { GD.Print($"[mat] detail mean '{t2.m_Name}': {ex.Message}"); }
        _texMean[key] = v;
        return v;
    }

    // _BIOMELAYER_ON with a _BiomeLayer_TintMask: tint only the masked part (railway gravel, not the sleepers and rails).
    static bool ApplyBiomeTintMask(StandardMaterial3D v, float[] t, Main main)
    {
        if (!v.HasMeta("biome_mask")) return false;
        v.DetailEnabled = true;
        v.DetailBlendMode = BaseMaterial3D.BlendModeEnum.Mul;
        v.DetailUVLayer = BaseMaterial3D.DetailUV.UV1;
        v.DetailMask = (Godot.Texture2D)v.GetMeta("biome_mask");
        v.DetailAlbedo = main.SolidTex(new Color(t[0], t[1], t[2]));
        return true;
    }










}

public partial class Main
{
}

public partial class Main
{
}

public partial class Main
{
}

public partial class Main
{
    // Rust monuments carry a baked far-distance proxy of the whole site (LODMasterMesh, "<name>_hlod": one low-res atlas
    // mesh hugging every roof, wall and road). The game swaps it in beyond ~100-300 m; drawn together with the detailed
    // pieces it z-fought with all of them (arctic_research_base flicker) and smeared its blurry atlas over the surfaces.
    readonly Dictionary<(AssetStudio.SerializedFile, long), bool> _lodProxyCache = new();
    int _lodProxySkipped;
    bool IsLodProxy(AssetStudio.GameObject go)
    {
        if (go.m_MeshRenderer == null && (_fShimFile == null || go.assetsFile != _fShimFile)) return false;
        var key = (go.assetsFile, go.m_PathID);
        if (_lodProxyCache.TryGetValue(key, out bool r)) { if (r) _lodProxySkipped++; return r; }
        r = false;
        foreach (var cp in go.m_Components)
            if (cp.TryGet(out var c) && c is AssetStudio.MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == "LODMasterMesh") { r = true; break; }
        _lodProxyCache[key] = r;
        if (r) _lodProxySkipped++;
        return r;
    }
}

public partial class Main
{
}
