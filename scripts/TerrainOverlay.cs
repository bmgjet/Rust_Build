using Godot;
using System.Collections.Generic;

namespace RustBuild;

// Per-biome splat overlays of Rust's terrain shader ("Rust/Standard Terrain", read from the client's compiled DX11 deferred
// program): each layer's biome-tinted albedo is blended toward the biome's overlay colour where the layer texture is low
// (its height map, the "hm" channel of <layer>_metal_hm_ao_gloss):
//     w = min(pow(max((1 − height) · overlay.a · (BlendFactor + 1), 0), BlendFalloff), 1),  albedo = lerp(albedo · tint, overlay.rgb, w)
// with colour and parameters blended by the biome weights like the tints. This is what turns grass and forest ground in the
// arid biome into dry sand (it drew as green moss without it), dusts dirt, rock and gravel with snow in the arctic and
// greens temperate forest floor. Values: the game's TerrainConfig (SplatType.*Overlay), same source as BiomeTint.
// Colour space: the game hands the shader Overlay.Color.linear as a colour constant, which Unity converts sRGB → linear a
// second time, so the shader sees the colour linearised twice (OverlayLin). Linearised once (gen18) the arid overlay was
// ~2.5× brighter than any textured layer and drew as white, snow-like flecks on arid grass; twice it matches the arid sand
// (grass overlay .49/.42/.34 vs tinted sand .47/.42/.34 sRGB), and near-white snow dusting stays white.
public partial class Main
{
    // [layer][biome] = (r, g, b, a) sRGB colour + alpha; layers Dirt, Snow, Sand, Rock, Grass, Forest, Stones, Gravel; biomes Arid, Temperate, Tundra, Arctic, Jungle.
    static readonly float[][][] OverlayCol =
    {
        new[]{ new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ .1795656f, .184f, .139656f, 0f }, new[]{ .97f, .9861538f, 1f, 1f }, new[]{ 1f, 1f, 1f, 0f } },
        new[]{ new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f } },
        new[]{ new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f } },
        new[]{ new[]{ .75f, .7232143f, .6734694f, 1f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ .874f, .912f, .95f, 1f }, new[]{ 1f, 1f, 1f, 0f } },
        new[]{ new[]{ .7215686f, .675817f, .6117647f, 1f }, new[]{ .4784314f, .5803922f, .3764706f, 1f }, new[]{ 1f, 1f, 1f, 1f }, new[]{ .892562f, .946281f, 1f, 1f }, new[]{ .4784314f, .5803922f, .3764706f, 1f } },
        new[]{ new[]{ .7f, .6613065f, .5944723f, .9490196f }, new[]{ .3491461f, .4509804f, 0f, .9019608f }, new[]{ .6f, .5401961f, .3607843f, .5019608f }, new[]{ .9f, .9434782f, 1f, 1f }, new[]{ .6298f, .67f, .402f, 1f } },
        new[]{ new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ .93f, .9608f, 1f, .8039216f }, new[]{ 1f, 1f, 1f, 0f } },
        new[]{ new[]{ .348f, .3042722f, .2605445f, 1f }, new[]{ .638f, .6161273f, .560802f, 1f }, new[]{ 1f, 1f, 1f, 0f }, new[]{ .93f, .9766666f, 1f, .4196078f }, new[]{ .638f, .6161273f, .560802f, 1f } },
    };
    // [layer][biome] = (BlendFactor, BlendFalloff)
    static readonly float[][][] OverlayPrm =
    {
        new[]{ new[]{ .5f, .5f }, new[]{ .5f, .5f }, new[]{ 1f, 32f }, new[]{ .64f, 6.1f }, new[]{ .5f, .5f } },
        new[]{ new[]{ .5f, .5f }, new[]{ .5f, .5f }, new[]{ .5f, .5f }, new[]{ .5f, .5f }, new[]{ .5f, .5f } },
        new[]{ new[]{ .5f, .5f }, new[]{ .5f, .5f }, new[]{ .5f, .5f }, new[]{ .5f, .5f }, new[]{ .5f, .5f } },
        new[]{ new[]{ .5f, 16f }, new[]{ .5f, .5f }, new[]{ .5f, .5f }, new[]{ .6f, 20f }, new[]{ .5f, .5f } },
        new[]{ new[]{ .75f, 10f }, new[]{ 0f, 16f }, new[]{ 0f, 16f }, new[]{ .66f, 8f }, new[]{ 0f, 16f } },
        new[]{ new[]{ .5f, 16f }, new[]{ .2f, 4f }, new[]{ .2f, 4f }, new[]{ .3f, 6f }, new[]{ .46f, 32f } },
        new[]{ new[]{ .5f, .5f }, new[]{ .5f, .5f }, new[]{ .5f, .5f }, new[]{ .4f, 16f }, new[]{ .5f, .5f } },
        new[]{ new[]{ .1f, 4f }, new[]{ 0f, 16f }, new[]{ .5f, .5f }, new[]{ 2f, 24f }, new[]{ 0f, 16f } },
    };

    // Shader code shared by the terrain and the terrain-layer (cliff top) shaders: biome-blended overlay on one layer sample
    // (rgb albedo, a = layer height).
    const string TerrainOverlayGlsl = @"
uniform vec4 ocol[40];   // overlay colour (rgb linearised twice like the game, a) [layer*5 + biome]
uniform vec2 oprm[40];   // overlay (BlendFactor, BlendFalloff)
uniform bool overlay_on = false;
vec3 lay(vec4 t, int l, vec4 bw, float jg) {
    vec3 c = t.rgb * tint(l, bw, jg);
    if (!overlay_on) return c;
    int o = l * 5;
    vec4 oc = ocol[o] * bw.r + ocol[o + 1] * bw.g + ocol[o + 2] * bw.b + ocol[o + 3] * bw.a + ocol[o + 4] * jg;
    vec2 op = oprm[o] * bw.r + oprm[o + 1] * bw.g + oprm[o + 2] * bw.b + oprm[o + 3] * bw.a + oprm[o + 4] * jg;
    float w = min(pow(max((1.0 - t.a) * oc.a * (op.x + 1.0), 0.0), max(op.y, 0.001)), 1.0);
    return mix(c, lin_tint(oc.rgb), w);
}
";

    byte[][] _layerHeight; int _layerHeightCap = -1;

    // Layer albedo with the layer's height in alpha (the overlay mask); unchanged when the height maps are missing.
    // The layers' heights, read once per texture cap (main thread: it decodes textures).
    void TerrainLayerHeights()
    {
        int cap = System.Math.Clamp(System.Math.Min(_gfx.TerrainTex, VramTerrainCap), 128, 4096);
        if (_layerHeight == null || _layerHeightCap != cap)
        {
            _layerHeightCap = cap;
            var raw = new byte[8][]; var size = new int[8];
            _layerHeight = DecodeLayerSet(LayerMaskNames, raw, size) == 8 ? new byte[8][] : null;
            if (_layerHeight != null)
                for (int k = 0; k < 8; k++)
                {
                    int s = size[k]; var h = new byte[s * s + 4];
                    for (int p = 0; p < s * s; p++) h[p] = raw[k][p * 4 + 1];   // metal / HM / ao / gloss: G = height
                    System.BitConverter.GetBytes(s).CopyTo(h, s * s);
                    _layerHeight[k] = h;
                }
            GD.Print($"terrain tex: layer heights {(_layerHeight != null ? "8/8 (overlays on)" : "missing (overlays off)")}");
        }
    }

    // The layer's height into its alpha, from the heights TerrainLayerHeights read: plain arrays, worker-safe.
    byte[] TerrainLayerWithHeight(int j, byte[] d, int sz)
    {
        if (_layerHeight == null) return d;
        var hm = _layerHeight[j]; int hs = System.BitConverter.ToInt32(hm, hm.Length - 4);
        var o = (byte[])d.Clone();
        for (int y = 0; y < sz; y++)
        {
            int hy = (int)((long)y * hs / sz) * hs;
            for (int x = 0; x < sz; x++) o[(y * sz + x) * 4 + 3] = hm[hy + (int)((long)x * hs / sz)];
        }
        return o;
    }

    static float OverlayLin(float c) => SrgbToLin(SrgbToLin(c));

    void ApplyTerrainOverlay(ShaderMaterial mat)
    {
        if (mat == null) return;
        var col = new Godot.Collections.Array(); var prm = new Godot.Collections.Array();
        for (int l = 0; l < 8; l++)
            for (int b = 0; b < 5; b++)
            {
                var c = OverlayCol[l][b];
                col.Add(new Vector4(OverlayLin(c[0]), OverlayLin(c[1]), OverlayLin(c[2]), c[3]));
                prm.Add(new Vector2(OverlayPrm[l][b][0], OverlayPrm[l][b][1]));
            }
        mat.SetShaderParameter("ocol", col);
        mat.SetShaderParameter("oprm", prm);
        mat.SetShaderParameter("overlay_on", _layerHeight != null);
    }
}
