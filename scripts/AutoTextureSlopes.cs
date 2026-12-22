using Godot;
using System;
using System.Threading.Tasks;

namespace RustBuild;

// Auto-texture crosshatch: the height/slope model read
// SampleTerrain — the nearest sample of the decimated mesh grid (every 4th height texel, ~4 m) — and its slope from ±2 m
// differences of that, so the slope jumped between 0 and 1 grid cells with the texel phase: a 4-texel grid of rock / stones
// stripes in both directions. Now height and slope come from the full-resolution heightmap, bilinearly interpolated, with the
// same ±2 m central difference, and the whole-map fill runs on all cores.
public partial class Main
{
    float HeightBilinear(float x, float z)
    {
        int res = _heightRes; var hr = _heightRaw;
        float m = (res - 1) / (float)_heightSize, hh = _heightSize * 0.5f;
        float fx = System.Math.Clamp((x + hh) * m, 0f, res - 1), fz = System.Math.Clamp((z + hh) * m, 0f, res - 1);
        int x0 = (int)fx, z0 = (int)fz, x1 = System.Math.Min(x0 + 1, res - 1), z1 = System.Math.Min(z0 + 1, res - 1);
        float u = fx - x0, v = fz - z0;
        float a = hr[z0 * res + x0] + (hr[z0 * res + x1] - hr[z0 * res + x0]) * u;
        float b = hr[z1 * res + x0] + (hr[z1 * res + x1] - hr[z1 * res + x0]) * u;
        return YOff + (a + (b - a) * v) / 32766f * MaxH;
    }

    // Height (m) and slope (1 − normal.Y, as TerrainNormal with eps 2 m) for the auto-texture model.
    void AutoTexHeightSlope(float x, float z, out float h, out float slope)
    {
        if (_heightRaw == null || _heightRes < 2) { h = SampleTerrain(x, z); slope = 1f - TerrainNormal(new Vector3(x, h, z), 2f).Y; return; }
        const float e = 2f;
        h = HeightBilinear(x, z);
        float gx = HeightBilinear(x - e, z) - HeightBilinear(x + e, z), gz = HeightBilinear(x, z - e) - HeightBilinear(x, z + e);
        slope = 1f - 2f * e / Mathf.Sqrt(gx * gx + 4f * e * e + gz * gz);
    }

    // AutoTextureTerrain's texel loop: writes the model weights into nw over the splat rect; returns texels changed.
    int AutoTexFill(byte[] nw, int sr, int c0, int c1, int r0, int r1, bool onlyEmpty, float snowLine, float snowRamp)
    {
        int plane = sr * sr, changed = 0;
        float mps = _splatSize / (float)sr, half = _splatSize * 0.5f;
        Parallel.For(r0, r1 + 1, () => 0, (row, _, local) =>
        {
            Span<float> w = stackalloc float[8];
            for (int col = c0; col <= c1; col++)
            {
                int baseIdx = row * sr + col;
                float sum = 0f; for (int j = 0; j < 8; j++) sum += nw[j * plane + baseIdx];
                if (onlyEmpty && sum > 40f) continue;   // already textured
                AutoTexHeightSlope(col * mps - half, row * mps - half, out float h, out float slope);
                AutoTextureWeights(h, slope, snowLine, snowRamp, w);
                bool anyDiff = false;
                for (int j = 0; j < 8; j++)
                {
                    byte b = (byte)System.Math.Clamp(w[j] * 255f, 0f, 255f);
                    int abs = j * plane + baseIdx;
                    if (nw[abs] != b) { nw[abs] = b; anyDiff = true; }
                }
                if (anyDiff) local++;
            }
            return local;
        }, l => System.Threading.Interlocked.Add(ref changed, l));
        return changed;
    }
}
