using Godot;
using System.Threading.Tasks;

namespace RustBuild;

// Heightmap PNG sources for File ▸ Import Heightmap and the direct import (look9, user bug "crosshatch pattern on imported
// heightmaps"). Three causes, all fixed here:
//  • Godot's PNG loader turns 16-bit images into 8-bit: a 16-bit heightmap came in with 256 levels → terraces (≈ 3.9 m in Raw
//    mode, 0.8 m in Island mode) that auto-texture then painted as rock/grass stripes. 16-bit PNGs are decoded here.
//  • 8-bit images really have only 256 levels: they are de-quantized (the smoothest surface that stays within half a level
//    of every pixel), so ramps are ramps instead of stairs and peaks / coastlines move by less than half a level.
//  • Resizing was bilinear: its slope jumps at every source pixel edge, so an image smaller than the map drew a grid of creases
//    over the terrain (lighting + slope-based auto-texture). Now Catmull-Rom (smooth slopes, exact at pixel centres — our
//    packed export still round-trips byte-exact), with a box pre-filter when the image is larger than the map.
public partial class Main
{
    // Source as floats on the 0…255 grey scale (packed RGB24 → u/32766·255, 16-bit → v/65535·255), plus a description.
    float[] HmLoadSource(string path, out int w, out int h, out string kind)
    {
        w = h = 0; kind = null; _hmExactSrc = null; _hmTopoRgb = null;   // HeightMapImportChecks.cs: the file's own values for "As is"
        var s35 = StartHeightMapLoadExtra(path, out w, out h, out kind); if (s35 != null) return s35;   // StartHeightMap.cs: RAW / R16, TIFF, .redata
        var p16 = HmReadPng16(path, out int w16, out int h16, out bool colour16);
        if (p16 != null) { w = w16; h = h16; kind = colour16 ? "16-bit colour → grey" : "16-bit grayscale"; if (colour16) { _hmTopoRgb = _topographicHeightMapsRgb; p16 = HmiTopoGray(_hmTopoRgb, w * h, _hmTopo, null, w); } _topographicHeightMapsRgb = null; return p16; }   // TopographicHeightMaps.cs
        var img = Image.LoadFromFile(path);
        if (img == null || img.GetWidth() < 2) return null;
        img.Convert(Image.Format.Rgb8);
        w = img.GetWidth(); h = img.GetHeight();
        byte[] d = img.GetData();
        // packed RGB24 (our own export: R = high byte, G = low byte, B = 0) vs. a grayscale / colour picture
        bool gray = true; int step = System.Math.Max(1, w * h / 4096);
        // a JPG is lossy: a grey picture saved as colour JPG has a little colour noise (blocks), and it can never be our packed export
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant(); bool jpg = ext == ".jpg" || ext == ".jpeg";
        if (jpg)
        {
            int n = 0, off = 0;
            for (int p = 0; p < w * h; p += step) { int o = p * 3; n++; if (System.Math.Abs(d[o] - d[o + 1]) > 12 || System.Math.Abs(d[o + 1] - d[o + 2]) > 12) off++; }
            gray = off <= n / 50;   // 98 % of the samples grey
        }
        else for (int p = 0; p < w * h && gray; p += step) { int o = p * 3; if (System.Math.Abs(d[o] - d[o + 1]) > 5 || System.Math.Abs(d[o + 1] - d[o + 2]) > 5) gray = false; }
        bool packed = !gray && !jpg;
        if (packed) { for (int p = 0; p < w * h; p += step) if (d[p * 3 + 2] != 0) { packed = false; break; } }
        if (packed)
        {
            var s = new float[w * h];
            for (int p = 0; p < w * h; p++) s[p] = System.Math.Clamp(d[p * 3] * 256 + d[p * 3 + 1], 0, 32766) / 32766f * 255f;
            kind = "packed 16-bit"; return s;
        }
        float[] src;
        if (!gray) { _hmTopoRgb = d; src = HmiTopoGray(d, w * h, _hmTopo, null, w); kind = "colour scale → grey"; return src; }   // TopographicHeightMaps.cs: topographic colours, float heights
        else
        {
            src = new float[w * h];
            for (int p = 0; p < w * h; p++) { int o = p * 3; src[p] = (d[o] + d[o + 1] + d[o + 2]) / 3f; }
            kind = "8-bit grayscale";
        }
        if (gray) _hmExactSrc = (float[])src.Clone();
        HmDequantize(src, w, h, 0.5f);
        return src;
    }

    // ---- 16-bit PNG decoder (non-paletted, any filter, Adam7 too). Null for anything else (8-bit → Godot's loader).
    static float[] HmReadPng16(string path, out int w, out int h, out bool colour)
    {
        w = h = 0; colour = false;
        byte[] f;
        try { f = System.IO.File.ReadAllBytes(path); } catch { return null; }
        if (f.Length < 33 || f[0] != 0x89 || f[1] != 'P' || f[2] != 'N' || f[3] != 'G') return null;
        static int BE(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
        int width = BE(f, 16), height = BE(f, 20), depth = f[24], ctype = f[25], interlace = f[28];
        if (depth != 16 || width < 2 || height < 2 || (long)width * height > 16384L * 16384L) return null;
        int ch = ctype switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        if (ch == 0) return null;
        var idat = new System.IO.MemoryStream();
        for (int o = 8; o + 12 <= f.Length;)
        {
            int len = BE(f, o); string type = System.Text.Encoding.ASCII.GetString(f, o + 4, 4);
            if (len < 0 || o + 12 + len > f.Length) break;
            if (type == "IDAT") idat.Write(f, o + 8, len);
            if (type == "IEND") break;
            o += 12 + len;
        }
        byte[] raw;
        try
        {
            idat.Position = 0;
            using var z = new System.IO.Compression.ZLibStream(idat, System.IO.Compression.CompressionMode.Decompress);
            using var outMs = new System.IO.MemoryStream();
            z.CopyTo(outMs);
            raw = outMs.ToArray();
        }
        catch { return null; }
        int bpp = ch * 2;
        var px = new ushort[(long)width * height * ch];
        int pos = 0;
        bool Pass(int x0, int y0, int dx, int dy)
        {
            int pw = (width - x0 + dx - 1) / dx, ph = (height - y0 + dy - 1) / dy;
            if (pw <= 0 || ph <= 0) return true;
            int stride = pw * bpp;
            var prev = new byte[stride]; var cur = new byte[stride];
            for (int y = 0; y < ph; y++)
            {
                if (pos + 1 + stride > raw.Length) return false;
                int ft = raw[pos++];
                System.Buffer.BlockCopy(raw, pos, cur, 0, stride); pos += stride;
                for (int i = 0; i < stride; i++)
                {
                    int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                    int v = ft switch
                    {
                        1 => a, 2 => b, 3 => (a + b) >> 1,
                        4 => PaethPred(a, b, c),
                        _ => 0,
                    };
                    cur[i] = (byte)(cur[i] + v);
                }
                int row = y0 + y * dy;
                for (int x = 0; x < pw; x++)
                {
                    long o = ((long)row * width + x0 + x * dx) * ch;
                    for (int k = 0; k < ch; k++) px[o + k] = (ushort)((cur[x * bpp + k * 2] << 8) | cur[x * bpp + k * 2 + 1]);
                }
                (prev, cur) = (cur, prev);
            }
            return true;
        }
        bool ok = interlace == 0 ? Pass(0, 0, 1, 1)
            : Pass(0, 0, 8, 8) && Pass(4, 0, 8, 8) && Pass(0, 4, 4, 8) && Pass(2, 0, 4, 4) && Pass(0, 2, 2, 4) && Pass(1, 0, 2, 2) && Pass(0, 1, 1, 2);
        if (!ok) return null;
        w = width; h = height;
        int n = width * height;
        var src = new float[n];
        bool col = false;
        if (ch >= 3)
            for (int p = 0; p < n && !col; p += System.Math.Max(1, n / 4096))
            {
                int r = px[p * ch], g = px[p * ch + 1], b = px[p * ch + 2];
                if (System.Math.Abs(r - g) > 1280 || System.Math.Abs(g - b) > 1280) col = true;
            }
        if (col)
        {
            // a coloured elevation picture: MapGenny's colour scale works on 8-bit RGB
            var d8 = new byte[n * 3];
            for (int p = 0; p < n; p++) for (int k = 0; k < 3; k++) d8[p * 3 + k] = (byte)(px[p * ch + k] >> 8);
            colour = true;
            _topographicHeightMapsRgb = d8; return src;   // TopographicHeightMaps.cs converts it (with the window's colour scale)
        }
        for (int p = 0; p < n; p++)
            src[p] = (ch >= 3 ? (px[p * ch] + px[p * ch + 1] + px[p * ch + 2]) / 3f : px[p * ch]) / 65535f * 255f;
        return src;
    }
    static int PaethPred(int a, int b, int c)
    {
        int p = a + b - c, pa = System.Math.Abs(p - a), pb = System.Math.Abs(p - b), pc = System.Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    // Constrained smoothing: box blurs of shrinking radius, each clamped to ±half a level of the original pixel — removes the
    // 8-bit staircase (terraces) without moving any pixel by more than half a level (flat areas and peaks stay put).
    static void HmDequantize(float[] v, int w, int h, float half)
    {
        var orig = (float[])v.Clone();
        var tmp = new float[v.Length];
        foreach (int r in new[] { 16, 16, 8, 8, 4, 4, 2, 2, 1, 1 })
        {
            if (r * 4 > System.Math.Min(w, h)) continue;
            BoxBlurRows(v, tmp, w, h, r);
            BoxBlurCols(tmp, v, w, h, r);
            Parallel.For(0, h, y =>
            {
                for (int x = 0, i = y * w; x < w; x++, i++) v[i] = System.Math.Clamp(v[i], orig[i] - half, orig[i] + half);
            });
        }
    }
    static void BoxBlurRows(float[] src, float[] dst, int w, int h, int r)
    {
        Parallel.For(0, h, y =>
        {
            int b = y * w; double s = 0; int n = 0;
            for (int x = 0; x <= System.Math.Min(r, w - 1); x++) { s += src[b + x]; n++; }
            for (int x = 0; x < w; x++)
            {
                dst[b + x] = (float)(s / n);
                int add = x + r + 1, rem = x - r;
                if (add < w) { s += src[b + add]; n++; }
                if (rem >= 0) { s -= src[b + rem]; n--; }
            }
        });
    }
    static void BoxBlurCols(float[] src, float[] dst, int w, int h, int r)
    {
        Parallel.For(0, w, x =>
        {
            double s = 0; int n = 0;
            for (int y = 0; y <= System.Math.Min(r, h - 1); y++) { s += src[y * w + x]; n++; }
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = (float)(s / n);
                int add = y + r + 1, rem = y - r;
                if (add < h) { s += src[add * w + x]; n++; }
                if (rem >= 0) { s -= src[rem * w + x]; n--; }
            }
        });
    }

    // Resize to res×res (texel centres; editor layout row 0 = image top = north). Catmull-Rom; images larger than the map
    // are box-filtered to the target spacing first so the downsample does not alias.
    static float[] HmResample(float[] src, int w, int h, int res, bool flipV)
    {
        float k = System.Math.Max(w, h) / (float)res;
        if (k > 1.5f)
        {
            int r = (int)System.Math.Round(k * 0.5f);
            var a = new float[src.Length]; var b = new float[src.Length];
            BoxBlurRows(src, a, w, h, r); BoxBlurCols(a, b, w, h, r);
            src = b;
        }
        var g = new float[res * res];
        Parallel.For(0, res, ti =>
        {
            float sy = (ti + 0.5f) / res * h - 0.5f;
            if (flipV) sy = h - 1 - sy;
            for (int tj = 0; tj < res; tj++) g[ti * res + tj] = SampleCubic(src, w, h, (tj + 0.5f) / res * w - 0.5f, sy);
        });
        return g;
    }

    static float SampleCubic(float[] s, int w, int h, float x, float y)
    {
        int x0 = (int)System.Math.Floor(x), y0 = (int)System.Math.Floor(y);
        float fx = x - x0, fy = y - y0;
        static void W(float t, out float a, out float b, out float c, out float d)
        {
            float t2 = t * t, t3 = t2 * t;
            a = 0.5f * (-t3 + 2f * t2 - t); b = 0.5f * (3f * t3 - 5f * t2 + 2f); c = 0.5f * (-3f * t3 + 4f * t2 + t); d = 0.5f * (t3 - t2);
        }
        W(fx, out float wx0, out float wx1, out float wx2, out float wx3);
        W(fy, out float wy0, out float wy1, out float wy2, out float wy3);
        float Row(int yy)
        {
            int r = System.Math.Clamp(yy, 0, h - 1) * w;
            return wx0 * s[r + System.Math.Clamp(x0 - 1, 0, w - 1)] + wx1 * s[r + System.Math.Clamp(x0, 0, w - 1)]
                 + wx2 * s[r + System.Math.Clamp(x0 + 1, 0, w - 1)] + wx3 * s[r + System.Math.Clamp(x0 + 2, 0, w - 1)];
        }
        return wy0 * Row(y0 - 1) + wy1 * Row(y0) + wy2 * Row(y0 + 1) + wy3 * Row(y0 + 2);
    }
}
