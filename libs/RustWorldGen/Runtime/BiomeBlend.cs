using System;
using System.Threading.Tasks;
using UnityEngine;

namespace RustWorldGen
{
    // Softer biome borders. The game's native splat generation picks the ground layers per biome, so while the biome map
    // itself fades over ~50 m, the splat switches within a few metres where the dominant biome flips (sand → grass, grass →
    // snow): a hard line across the map. Right after the Splat Map step (before monuments, rivers and roads paint their own
    // ground) the splat is cross-faded with a blurred copy inside the biome transition band only: weight 0 where one biome
    // is pure, 1 where two biomes are mixed half and half. The interior of each biome keeps the game's detail, rock (cliffs)
    // keeps its own weight, and the biome map is not changed. Width 0 = the game's own output.
    public static class BiomeBlend
    {
        public static int Apply(float widthMetres)
        {
            var sp = TerrainMeta.SplatMap; var bi = TerrainMeta.BiomeMap;
            if (sp == null || bi == null || widthMetres <= 0f || World.Size <= 0) return 0;
            int res = sp.res, bres = bi.res, num = sp.num, bnum = bi.num;
            if (res < 8 || num < 8) return 0;
            byte[] s = sp.dst.Array, b = bi.dst.Array;
            int plane = res * res, bplane = bres * bres;
            int rad = Math.Clamp((int)Math.Round(widthMetres * 0.5f / ((float)World.Size / res)), 1, 64);
            // transition weight per splat texel from the biome mix (nearest biome texel)
            var t = new float[plane]; int band = 0;
            Parallel.For(0, res, z =>
            {
                int bz = Math.Min(bres - 1, z * bres / res);
                for (int x = 0; x < res; x++)
                {
                    int bx = Math.Min(bres - 1, x * bres / res), bi0 = bz * bres + bx, mx = 0;
                    for (int c = 0; c < bnum; c++) mx = Math.Max(mx, b[c * bplane + bi0]);
                    float m = 1f - mx / 255f;
                    t[z * res + x] = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.02f, 0.35f, m));
                }
            });
            foreach (float v in t) if (v > 0f) band++;
            if (band == 0) return 0;
            // separable box blur (two passes ≈ Gaussian) of every layer but rock
            const int Rock = 3;
            var blur = new float[num][];
            Parallel.For(0, num, c =>
            {
                if (c == Rock) return;
                var a = new float[plane]; var tmp = new float[plane];
                for (int i = 0; i < plane; i++) a[i] = s[c * plane + i] / 255f;
                for (int pass = 0; pass < 2; pass++) { BoxRows(a, tmp, res, rad); BoxCols(tmp, a, res, rad); }
                blur[c] = a;
            });
            Parallel.For(0, res, z =>
            {
                Span<float> v = stackalloc float[8];
                for (int x = 0; x < res; x++)
                {
                    int i = z * res + x; float w = t[i];
                    if (w <= 0f) continue;
                    float rock = s[Rock * plane + i] / 255f, sum = 0f;
                    for (int c = 0; c < num; c++)
                    {
                        if (c == Rock) continue;
                        v[c] = Mathf.Lerp(s[c * plane + i] / 255f, blur[c][i], w);
                        sum += v[c];
                    }
                    float scale = sum > 1e-5f ? (1f - rock) / sum : 0f;
                    for (int c = 0; c < num; c++)
                        if (c != Rock) s[c * plane + i] = BitUtility.Float2Byte(v[c] * scale);
                }
            });
            if (!ReferenceEquals(sp.src.Array, s)) Array.Copy(s, sp.src.Array, s.Length);
            return band;
        }

        static void BoxRows(float[] src, float[] dst, int res, int r)
        {
            Parallel.For(0, res, z =>
            {
                int o = z * res; float acc = 0f; int n = 0;
                for (int x = -r; x < res; x++)
                {
                    int add = x + r, rem = x - r - 1;
                    if (add < res) { acc += src[o + add]; n++; }
                    if (rem >= 0) { acc -= src[o + rem]; n--; }
                    if (x >= 0) dst[o + x] = acc / n;
                }
            });
        }

        static void BoxCols(float[] src, float[] dst, int res, int r)
        {
            Parallel.For(0, res, x =>
            {
                float acc = 0f; int n = 0;
                for (int z = -r; z < res; z++)
                {
                    int add = z + r, rem = z - r - 1;
                    if (add < res) { acc += src[add * res + x]; n++; }
                    if (rem >= 0) { acc -= src[rem * res + x]; n--; }
                    if (z >= 0) dst[z * res + x] = acc / n;
                }
            });
        }
    }
}
