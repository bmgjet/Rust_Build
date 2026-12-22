using Godot;
using System;

namespace RustBuild;

// Block compression on the CPU (Godot's runtime has no BCn encoder in export templates): BC4 / BC5 (RGTC) for the
// two-channel normal maps, which were uploaded as RG8 — half the video memory at the same per-channel precision as the
// game's own BC5 / DXT5nm sources. Thread-safe (worker decode threads).
static class BcEncode
{
    // One BC4 block (8 bytes) from 16 values; 8-value mode with the block's own min / max as endpoints.
    static void Block(Span<byte> vals, Span<byte> dst)
    {
        byte lo = 255, hi = 0;
        for (int i = 0; i < 16; i++) { byte v = vals[i]; if (v < lo) lo = v; if (v > hi) hi = v; }
        dst[0] = hi; dst[1] = lo;
        ulong bits = 0;
        if (hi > lo)
        {
            float scale = 7f / (hi - lo);
            for (int i = 0; i < 16; i++)
            {
                int k = (int)((hi - vals[i]) * scale + 0.5f);   // 0 = hi … 7 = lo
                ulong code = k == 0 ? 0u : k == 7 ? 1u : (ulong)(k + 1);
                bits |= code << (3 * i);
            }
        }
        for (int b = 0; b < 6; b++) dst[2 + b] = (byte)(bits >> (8 * b));
    }

    // One mip level of interleaved RG8 → BC5 blocks (red block, then green block).
    internal static void Level(ReadOnlySpan<byte> rg, int w, int h, Span<byte> dst)   // (internal: TexturePool.cs)
    {
        int bw = Math.Max(1, (w + 3) / 4), bh = Math.Max(1, (h + 3) / 4);
        Span<byte> r = stackalloc byte[16], g = stackalloc byte[16];
        int o = 0;
        for (int by = 0; by < bh; by++)
            for (int bx = 0; bx < bw; bx++)
            {
                for (int y = 0; y < 4; y++)
                {
                    int sy = Math.Min(h - 1, by * 4 + y);
                    for (int x = 0; x < 4; x++)
                    {
                        int sx = Math.Min(w - 1, bx * 4 + x), s = (sy * w + sx) * 2;
                        r[y * 4 + x] = rg[s]; g[y * 4 + x] = rg[s + 1];
                    }
                }
                Block(r, dst.Slice(o, 8)); Block(g, dst.Slice(o + 8, 8));
                o += 16;
            }
    }

    // RG8 image (with or without mips) → RGTC_RG with the same mip chain; null when the input is not RG8 / under 4×4.
    public static Image Bc5(Image img)
    {
        if (img == null || img.GetFormat() != Image.Format.Rg8) return null;
        int w = img.GetWidth(), h = img.GetHeight();
        if (w < 4 || h < 4) return null;
        bool mips = img.HasMipmaps();
        int levels = mips ? img.GetMipmapCount() + 1 : 1;   // Godot's block chains also run to 1×1 (one block per level at least)
        byte[] src = img.GetData();
        long total = 0;
        for (int l = 0, lw = w, lh = h; l < levels; l++, lw = Math.Max(1, lw / 2), lh = Math.Max(1, lh / 2)) total += (long)Math.Max(1, (lw + 3) / 4) * Math.Max(1, (lh + 3) / 4) * 16;
        var dst = new byte[total];
        int so = 0, d = 0;
        for (int l = 0, lw = w, lh = h; l < levels; l++, lw = Math.Max(1, lw / 2), lh = Math.Max(1, lh / 2))
        {
            int sz = lw * lh * 2, dz = Math.Max(1, (lw + 3) / 4) * Math.Max(1, (lh + 3) / 4) * 16;
            if (so + sz > src.Length) return null;
            Level(new ReadOnlySpan<byte>(src, so, sz), lw, lh, new Span<byte>(dst, d, dz));
            so += sz; d += dz;
        }
        var outImg = Image.CreateFromData(w, h, mips, Image.Format.RgtcRg, dst);
        return outImg != null && !outImg.IsEmpty() ? outImg : null;
    }
}
