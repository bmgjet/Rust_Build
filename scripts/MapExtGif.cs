using System.Collections.Generic;

namespace RustBuild;

// Minimal GIF87a/89a decoder (Godot's Image cannot read GIFs): LZW, global/local palettes, interlacing, transparency and the
// frame disposal methods, composited into full-canvas RGBA frames + their delay (1/100 s, like the file).
public static class GifDecoder
{
    public sealed class Frame { public byte[] Rgba; public int DelayCs; }

    public static bool IsGif(byte[] d) => d != null && d.Length > 6 && d[0] == 'G' && d[1] == 'I' && d[2] == 'F';

    public static List<Frame> Decode(byte[] d, out int w, out int h, int maxFrames = 1000)
    {
        var frames = new List<Frame>();
        w = h = 0;
        if (!IsGif(d) || d.Length < 13) return frames;
        int p = 6;
        w = d[p] | d[p + 1] << 8; h = d[p + 2] | d[p + 3] << 8;
        int flags = d[p + 4]; int bg = d[p + 5]; p += 7;
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) { w = h = 0; return frames; }
        byte[] gct = null;
        if ((flags & 0x80) != 0) { int n = 3 << ((flags & 7) + 1); gct = Slice(d, p, n); p += n; }
        var canvas = new byte[w * h * 4];
        byte[] prev = null;
        int delay = 0, transIndex = -1, disposal = 0;
        while (p < d.Length && frames.Count < maxFrames)
        {
            int b = d[p++];
            if (b == 0x3B) break;                       // trailer
            if (b == 0x21)                              // extension
            {
                if (p >= d.Length) break;
                int label = d[p++];
                if (label == 0xF9 && p + 5 < d.Length && d[p] >= 4)
                {
                    int pf = d[p + 1];
                    disposal = (pf >> 2) & 7;
                    delay = d[p + 2] | d[p + 3] << 8;
                    transIndex = (pf & 1) != 0 ? d[p + 4] : -1;
                }
                p = SkipBlocks(d, p);
                continue;
            }
            if (b != 0x2C) break;                       // image descriptor expected
            if (p + 9 > d.Length) break;
            int fx = d[p] | d[p + 1] << 8, fy = d[p + 2] | d[p + 3] << 8, fw = d[p + 4] | d[p + 5] << 8, fh = d[p + 6] | d[p + 7] << 8;
            int ff = d[p + 8]; p += 9;
            byte[] pal = gct;
            if ((ff & 0x80) != 0) { int n = 3 << ((ff & 7) + 1); pal = Slice(d, p, n); p += n; }
            bool interlaced = (ff & 0x40) != 0;
            if (p >= d.Length) break;
            int minCode = d[p++];
            var data = new List<byte>();
            while (p < d.Length) { int len = d[p++]; if (len == 0) break; for (int i = 0; i < len && p < d.Length; i++) data.Add(d[p++]); }
            var idx = Lzw(data, minCode, fw * fh);
            if (disposal == 3) prev = (byte[])canvas.Clone();
            if (pal != null)
            {
                int pass = 0, row = 0, step = interlaced ? 8 : 1;
                for (int k = 0; k < fh; k++)
                {
                    int y = fy + row;
                    if (y >= 0 && y < h)
                        for (int x = 0; x < fw; x++)
                        {
                            int ci = idx[k * fw + x];
                            if (ci == transIndex) continue;
                            int cx = fx + x; if (cx < 0 || cx >= w || ci * 3 + 2 >= pal.Length) continue;
                            int o = (y * w + cx) * 4;
                            canvas[o] = pal[ci * 3]; canvas[o + 1] = pal[ci * 3 + 1]; canvas[o + 2] = pal[ci * 3 + 2]; canvas[o + 3] = 255;
                        }
                    if (!interlaced) row++;
                    else
                    {
                        row += step;
                        while (row >= fh && pass < 3) { pass++; row = pass == 1 ? 4 : pass == 2 ? 2 : 1; step = pass == 1 ? 8 : pass == 2 ? 4 : 2; }
                    }
                }
            }
            frames.Add(new Frame { Rgba = (byte[])canvas.Clone(), DelayCs = delay });
            if (disposal == 2)
            {
                for (int y = fy; y < fy + fh && y < h; y++)
                    for (int x = fx; x < fx + fw && x < w; x++) { int o = (y * w + x) * 4; canvas[o] = canvas[o + 1] = canvas[o + 2] = canvas[o + 3] = 0; }
            }
            else if (disposal == 3 && prev != null) canvas = prev;
            delay = 0; transIndex = -1; disposal = 0;
        }
        _ = bg;
        return frames;
    }

    static byte[] Slice(byte[] d, int p, int n) { var r = new byte[n]; System.Array.Copy(d, p, r, 0, System.Math.Max(0, System.Math.Min(n, d.Length - p))); return r; }
    static int SkipBlocks(byte[] d, int p) { while (p < d.Length) { int len = d[p++]; if (len == 0) break; p += len; } return p; }

    static byte[] Lzw(List<byte> data, int minCode, int count)
    {
        var outp = new byte[count];
        if (minCode < 1 || minCode > 11) return outp;
        int clear = 1 << minCode, eoi = clear + 1, codeSize = minCode + 1, next = clear + 2, prevCode = -1;
        var prefix = new int[4096]; var suffix = new byte[4096]; var stack = new byte[4097];
        for (int i = 0; i < clear; i++) { prefix[i] = -1; suffix[i] = (byte)i; }
        int bits = 0, acc = 0, n = 0, bi = 0; byte first = 0;
        while (n < count)
        {
            while (bits < codeSize) { if (bi >= data.Count) return outp; acc |= data[bi++] << bits; bits += 8; }
            int code = acc & ((1 << codeSize) - 1); acc >>= codeSize; bits -= codeSize;
            if (code == clear) { codeSize = minCode + 1; next = clear + 2; prevCode = -1; continue; }
            if (code == eoi) break;
            int c = code, sp = 0;
            if (prevCode == -1) { if (code >= clear) break; outp[n++] = suffix[code]; first = suffix[code]; prevCode = code; continue; }
            if (code >= next) { stack[sp++] = first; c = prevCode; }
            while (c >= clear && sp < 4096) { stack[sp++] = suffix[c]; c = prefix[c]; }
            first = suffix[c]; stack[sp++] = first;
            while (sp > 0 && n < count) outp[n++] = stack[--sp];
            if (next < 4096) { prefix[next] = prevCode; suffix[next] = first; next++; if (next == (1 << codeSize) && codeSize < 12) codeSize++; }
            prevCode = code;
        }
        return outp;
    }
}
