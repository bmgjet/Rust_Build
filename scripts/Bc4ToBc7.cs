using Ferrite.Content;
using Ferrite.Content.Format;
using System;

namespace RustBuild;

// Ferrite's one-channel textures without unpacking them. Grey maps and alpha masks are cooked as BC4 (half a
// byte a pixel) with a swizzle that spreads the channel (R R R 1: grey; 0 0 0 R: a mask in the alpha). Godot materials have no
// swizzle, so they were unpacked to RGBA8 (eight times the size) with a new mip chain. A BC4 block is a line between two values
// with 8 steps, a BC7 mode 6 block a line between two RGBA colours with 16: each block is rewritten as one, and the pack's own
// mip chain is kept. One byte a pixel, no decoding.

static class Bc4ToBc7
{
    static readonly int[] W4 = { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };

    /// <summary>What each output channel is: the BC4 value, 0 or 255. False: a swizzle this can't do (then it is unpacked as before).</summary>
    public static bool Plan(GpuSwizzle r, GpuSwizzle g, GpuSwizzle b, GpuSwizzle a, out bool rgbValue, out byte rgbConst, out bool alphaValue)
    {
        rgbValue = false; rgbConst = 0; alphaValue = false;
        if (r != g || g != b) return false;
        if (r == GpuSwizzle.R) rgbValue = true; else if (r == GpuSwizzle.One) rgbConst = 255; else if (r != GpuSwizzle.Zero) return false;
        if (a == GpuSwizzle.R) alphaValue = true; else if (a != GpuSwizzle.One) return false;
        return true;
    }

    /// <summary>One mip level: 8-byte BC4 blocks in, 16-byte BC7 (mode 6) blocks out.</summary>
    public static void Level(ReadOnlySpan<byte> src, Span<byte> dst, bool rgbValue, byte rgbConst, bool alphaValue)
    {
        int n = Math.Min(src.Length / 8, dst.Length / 16);
        Span<int> pal = stackalloc int[8]; Span<int> idx = stackalloc int[16]; Span<int> map = stackalloc int[8];
        for (int k = 0; k < n; k++)
        {
            var s = src.Slice(k * 8, 8);
            int r0 = s[0], r1 = s[1];
            pal[0] = r0; pal[1] = r1;
            if (r0 > r1) for (int i = 1; i < 7; i++) pal[i + 1] = ((7 - i) * r0 + i * r1 + 3) / 7;
            else { for (int i = 1; i < 5; i++) pal[i + 1] = ((5 - i) * r0 + i * r1 + 2) / 5; pal[6] = 0; pal[7] = 255; }
            ulong bits = s[2] | (ulong)s[3] << 8 | (ulong)s[4] << 16 | (ulong)s[5] << 24 | (ulong)s[6] << 32 | (ulong)s[7] << 40;
            int used = 0; for (int i = 0; i < 16; i++) { idx[i] = (int)(bits >> (i * 3)) & 7; used |= 1 << idx[i]; }
            int lo = 255, hi = 0; for (int i = 0; i < 8; i++) if ((used & 1 << i) != 0) { lo = Math.Min(lo, pal[i]); hi = Math.Max(hi, pal[i]); }
            // the endpoints share their lowest bit over the channels: 1 (a constant 255 stays 255, a constant 0 becomes 1)
            int e0 = lo | 1, e1 = hi | 1, range = e1 - e0;
            for (int i = 0; i < 8; i++)
            {
                if ((used & 1 << i) == 0) continue;
                int best = 0, bd = int.MaxValue;
                if (range > 0) for (int w = 0; w < 16; w++) { int d = Math.Abs(e0 * 64 + range * W4[w] - pal[i] * 64); if (d < bd) { bd = d; best = w; } }
                map[i] = best;
            }
            bool flip = map[idx[0]] >= 8;   // the first pixel's index has no top bit: turn the line round
            if (flip) (e0, e1) = (e1, e0);
            int c0 = rgbValue ? e0 : rgbConst | 1, c1 = rgbValue ? e1 : rgbConst | 1, a0 = alphaValue ? e0 : 255, a1 = alphaValue ? e1 : 255;
            // mode 6: 1 at bit 6, then R0 R1 G0 G1 B0 B1 A0 A1 (7 bits each), P0 P1, 63 bits of indices
            ulong x = 1UL << 6 | (ulong)(c0 >> 1) << 7 | (ulong)(c1 >> 1) << 14 | (ulong)(c0 >> 1) << 21 | (ulong)(c1 >> 1) << 28 | (ulong)(c0 >> 1) << 35 | (ulong)(c1 >> 1) << 42 | (ulong)(a0 >> 1) << 49 | (ulong)(a1 >> 1) << 56 | 1UL << 63;
            ulong y = 1UL; int at = 1;
            for (int i = 0; i < 16; i++) { int v = map[idx[i]]; if (flip) v = 15 - v; y |= (ulong)v << at; at += i == 0 ? 3 : 4; }
            var o = dst.Slice(k * 16, 16);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(o, x); System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(o[8..], y);
        }
    }

}
