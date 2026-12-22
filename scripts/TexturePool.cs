using Godot;
using AssetStudio;
using System;
using System.Buffers;
using System.Buffers.Binary;
using ASM2D = AssetStudio.Texture2D;

namespace RustBuild;

// Texture decoding with pooled buffers (about a third of the garbage). A block-compressed texture's DDS was made from the bytes read out
// of the bundle (one array), then built again as a DDS in a growing MemoryStream (more copies): now the header and the mips
// at or under the size cap are read from the bundle straight into one rented buffer and handed to Godot as a span. A normal
// map's RG pixels, its mip chain and its BC5 blocks are made in rented buffers too (the same box filter as
// Image.GenerateMipmaps, the same BC5 encoder), leaving one array per normal map (the pixels Godot hands back). The
// results are byte for byte those of DecodeNormalImage: RUSTBUILD_NRM_CHECK=1 decodes each normal map both ways and logs
// [nrmcheck] lines. GpuChoice.cs's CPU decode for drivers that draw block-compressed textures as noise still applies.
public partial class Main
{
    static readonly bool SbNormalCheck = System.Environment.GetEnvironmentVariable("RUSTBUILD_NRM_CHECK") == "1";
    public static int SbNormalChecked, SbNormalDiffer; public static long SbPooledBytes;

    /// <summary>
    /// The DDS of a block-compressed texture in a rented buffer (return it to ArrayPool&lt;byte&gt;.Shared): the header, then
    /// the mips at or under `cap` (at most `maxMips` of them when that is over 0). `len` is the DDS's length. Null: not a
    /// supported format or short data.
    /// </summary>
    static byte[] SbRentDds(ASM2D t2, int cap, ref int width, ref int height, ref int mipCount, int fmt, int maxMips, out int len)
    {
        len = 0;
        var rr = t2.image_data;
        if (rr == null || rr.Size <= 0) return null;
        string fourCC = fmt switch { 10 => "DXT1", 11 => "DXT3", 12 => "DXT5", _ => null };
        uint dxgi = fmt switch { 26 => 80u, 27 => 83u, 24 => 95u, 25 => 98u, _ => 0u };   // BC4, BC5, BC6H, BC7
        if (fourCC == null && dxgi == 0) return null;
        bool dx10 = fourCC == null;
        int bs = fmt is 10 or 26 ? 8 : 16;
        static long Lin(int w, int h, int b) => (long)Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * b;
        long skip = DdsBuilder.MipSkipBytes(cap, fmt, width, height, mipCount, out int w, out int h, out int mips);
        if (maxMips > 0 && mips > maxMips) mips = maxMips;
        long avail = rr.Size - skip;
        long top = Lin(w, h, bs), chain = 0;
        for (int i = 0, mw = w, mh = h; i < mips; i++, mw = Math.Max(1, mw / 2), mh = Math.Max(1, mh / 2)) chain += Lin(mw, mh, bs);
        if (avail < top) return null;
        if (chain > avail) mips = 1;   // only the top level is there
        long payload = mips == 1 ? top : chain;
        int hdr = dx10 ? 148 : 128;
        if (hdr + payload > int.MaxValue) return null;
        var dds = ArrayPool<byte>.Shared.Rent((int)(hdr + payload));
        var s = dds.AsSpan(0, hdr); s.Clear();
        uint flags = 0x1 | 0x2 | 0x4 | 0x1000 | 0x80000; if (mips > 1) flags |= 0x20000;
        BinaryPrimitives.WriteUInt32LittleEndian(s[0..], 0x20534444);   // 'DDS '
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], 124u); BinaryPrimitives.WriteUInt32LittleEndian(s[8..], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..], (uint)h); BinaryPrimitives.WriteUInt32LittleEndian(s[16..], (uint)w);
        BinaryPrimitives.WriteUInt32LittleEndian(s[20..], (uint)top); BinaryPrimitives.WriteUInt32LittleEndian(s[28..], (uint)mips);
        BinaryPrimitives.WriteUInt32LittleEndian(s[76..], 32u); BinaryPrimitives.WriteUInt32LittleEndian(s[80..], 0x4u);
        string cc = dx10 ? "DX10" : fourCC; for (int i = 0; i < 4; i++) s[84 + i] = (byte)cc[i];
        uint caps = 0x1000; if (mips > 1) caps |= 0x8 | 0x400000;
        BinaryPrimitives.WriteUInt32LittleEndian(s[108..], caps);
        if (dx10) { BinaryPrimitives.WriteUInt32LittleEndian(s[128..], dxgi); BinaryPrimitives.WriteUInt32LittleEndian(s[132..], 3u); BinaryPrimitives.WriteUInt32LittleEndian(s[140..], 1u); }
        if (!rr.ReadInto(skip, dds, hdr, (int)payload)) { ArrayPool<byte>.Shared.Return(dds); return null; }
        width = w; height = h; mipCount = mips; len = (int)(hdr + payload);
        System.Threading.Interlocked.Add(ref SbPooledBytes, len);
        return dds;
    }

    /// <summary>DdsLoad of the first `len` bytes of a (rented) buffer, without copying it when Godot can read it as it is.</summary>
    static Error SbDdsLoad(Image img, byte[] buf, int len)
    {
        int h = BitConverter.ToInt32(buf, 12), w = BitConverter.ToInt32(buf, 16);
        if ((w & 3) != 0 || (h & 3) != 0) return DdsLoad(img, buf.AsSpan(0, len).ToArray());   // (sizes not a multiple of 4: DdsLoadRaw handles them, rare)
        var e = img.LoadDdsFromBuffer(new ReadOnlySpan<byte>(buf, 0, len));
        if (e == Error.Ok && DdsCpuDecode && img.IsCompressed())   // as DdsLoad (GpuChoice.cs)
        {
            bool mips = img.HasMipmaps();
            if (img.Decompress() != Error.Ok) return e;
            if (mips && !img.HasMipmaps()) img.GenerateMipmaps();
        }
        return e;
    }

    /// <summary>A block-compressed texture at `cap` (BuildTexture / PerfDecodeTexture), the DDS in a rented buffer.</summary>
    static Image SbLoadCompressed(ASM2D t2, int cap, int maxMips, ref int w, ref int h, ref int mipCount, int fmt)
    {
        var dds = SbRentDds(t2, cap, ref w, ref h, ref mipCount, fmt, maxMips, out int len);
        if (dds == null) return null;
        try
        {
            var img = new Image();
            return SbDdsLoad(img, dds, len) == Error.Ok ? img : null;
        }
        finally { ArrayPool<byte>.Shared.Return(dds); }
    }

    /// <summary>
    /// The normal map as DecodeNormalImage makes it (RG at most MaxNormalTexSize, mips, BC5), with the large buffers rented.
    /// Safe on worker threads. Uncompressed sources go to DecodeNormalImage as before.
    /// </summary>
    static Image SbDecodeNormal(ASM2D t2)
    {
        int w = t2.m_Width, h = t2.m_Height, fmt = (int)t2.m_TextureFormat;
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null;
        int mipCount = Math.Max(1, t2.m_MipCount);
        if (DdsBuilder.Classify(fmt) != DdsBuilder.Kind.Compressed)
        {
            var raw = t2.image_data?.GetData();
            return raw == null || raw.Length == 0 ? null : DecodeNormalImage(raw, w, h, fmt, mipCount);
        }
        var img = SbLoadCompressed(t2, MaxNormalTexSize, 1, ref w, ref h, ref mipCount, fmt);
        if (img == null) return null;
        var r = SbNormalFromImage(img);
        if (SbNormalCheck && r != null) SbCheckNormal(t2, r);
        return r;
    }

    // DecodeNormalImage after its DDS load: the RG normal (x = R * A, y = G), mips, BC5
    static Image SbNormalFromImage(Image img)
    {
        if (img.IsCompressed()) img.Decompress();
        img.ClearMipmaps();
        int w = img.GetWidth(), h = img.GetHeight();
        static bool Po2(int n) => n > 0 && (n & (n - 1)) == 0;
        var f = img.GetFormat();
        if (w > MaxNormalTexSize || h > MaxNormalTexSize || !Po2(w) || !Po2(h) || w < 4 || h < 4 || (f != Image.Format.Rg8 && f != Image.Format.Rgba8 && f != Image.Format.Rgb8))
            return SbNormalOld(img);   // (resize / odd sizes: as before)
        int levels = 1; for (int lw = w, lh = h; lw > 1 || lh > 1; lw = Math.Max(1, lw / 2), lh = Math.Max(1, lh / 2)) levels++;
        long total = 0; for (int l = 0, lw = w, lh = h; l < levels; l++, lw = Math.Max(1, lw / 2), lh = Math.Max(1, lh / 2)) total += (long)lw * lh * 2;
        var chain = ArrayPool<byte>.Shared.Rent((int)total);
        byte[] blocks = null;
        try
        {
            byte[] px = img.GetData();   // (the one array left: Godot's decompressed pixels)
            int n = w * h;
            if (f == Image.Format.Rg8)
            {
                if (px.Length < n * 2) return SbNormalOld(img);
                Buffer.BlockCopy(px, 0, chain, 0, n * 2);   // (as RGBA8: A = 255, so x = R)
            }
            else
            {
                int bpp = f == Image.Format.Rgba8 ? 4 : 3;
                if (px.Length < n * bpp) return SbNormalOld(img);
                for (int i = 0, o = 0; i < n; i++, o += 2)
                {
                    int a = bpp == 4 ? px[i * 4 + 3] : 255;
                    chain[o] = (byte)((px[i * bpp] * a + 127) / 255); // x = R * A
                    chain[o + 1] = px[i * bpp + 1];                     // y = G
                }
            }
            // Image.GenerateMipmaps for RG8 (power-of-two box filter, (a+b+c+d+2)>>2, a side of 1 repeats)
            int so = 0, lvW = w, lvH = h;
            for (int l = 1; l < levels; l++)
            {
                int dw = Math.Max(1, lvW >> 1), dh = Math.Max(1, lvH >> 1), doff = so + lvW * lvH * 2;
                int right = lvW == 1 ? 0 : 2, down = lvH == 1 ? 0 : lvW * 2;
                for (int y = 0; y < dh; y++)
                {
                    int up = so + y * 2 * down, dn = up + down, d = doff + y * dw * 2;
                    for (int x = 0; x < dw; x++, up += right * 2, dn += right * 2, d += 2)
                        for (int c = 0; c < 2; c++)
                            chain[d + c] = (byte)((chain[up + c] + chain[up + right + c] + chain[dn + c] + chain[dn + right + c] + 2) >> 2);
                }
                so = doff; lvW = dw; lvH = dh;
            }
            if (_vramOff) return Image.CreateFromData(w, h, true, Image.Format.Rg8, new ReadOnlySpan<byte>(chain, 0, (int)total));   // VramNormalOut
            long bt = 0; for (int l = 0, lw = w, lh = h; l < levels; l++, lw = Math.Max(1, lw / 2), lh = Math.Max(1, lh / 2)) bt += (long)Math.Max(1, (lw + 3) / 4) * Math.Max(1, (lh + 3) / 4) * 16;
            blocks = ArrayPool<byte>.Shared.Rent((int)bt);
            int s0 = 0, d0 = 0;
            for (int l = 0, lw = w, lh = h; l < levels; l++, lw = Math.Max(1, lw / 2), lh = Math.Max(1, lh / 2))
            {
                int sz = lw * lh * 2, dz = Math.Max(1, (lw + 3) / 4) * Math.Max(1, (lh + 3) / 4) * 16;
                BcEncode.Level(new ReadOnlySpan<byte>(chain, s0, sz), lw, lh, new Span<byte>(blocks, d0, dz));
                s0 += sz; d0 += dz;
            }
            var outImg = Image.CreateFromData(w, h, true, Image.Format.RgtcRg, new ReadOnlySpan<byte>(blocks, 0, (int)bt));
            if (outImg != null && !outImg.IsEmpty()) return outImg;
            return Image.CreateFromData(w, h, true, Image.Format.Rg8, new ReadOnlySpan<byte>(chain, 0, (int)total));   // (BC5 failed: the RG image, as VramNormalOut)
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chain);
            if (blocks != null) ArrayPool<byte>.Shared.Return(blocks);
        }
    }

    // DecodeNormalImage's own tail, for sizes the pooled path does not take
    static Image SbNormalOld(Image img)
    {
        if (img.IsCompressed()) img.Decompress();
        if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
        img.ClearMipmaps();
        if (img.GetWidth() > MaxNormalTexSize || img.GetHeight() > MaxNormalTexSize)
        {
            float s = MaxNormalTexSize / (float)Math.Max(img.GetWidth(), img.GetHeight());
            img.Resize(Math.Max(1, (int)(img.GetWidth() * s)), Math.Max(1, (int)(img.GetHeight() * s)), Image.Interpolation.Bilinear);
        }
        int iw = img.GetWidth(), ih = img.GetHeight();
        byte[] px = img.GetData();
        var rg = new byte[iw * ih * 2];
        for (int i = 0, o = 0; o < rg.Length; i += 4, o += 2)
        {
            rg[o] = (byte)((px[i] * px[i + 3] + 127) / 255);
            rg[o + 1] = px[i + 1];
        }
        var outImg = Image.CreateFromData(iw, ih, false, Image.Format.Rg8, rg);
        outImg.GenerateMipmaps();
        return VramNormalOut(outImg);
    }

    // RUSTBUILD_NRM_CHECK=1: the old decode beside the new one, byte for byte (the log's [nrmcheck] lines)
    static void SbCheckNormal(ASM2D t2, Image got)
    {
        try
        {
            int w = t2.m_Width, h = t2.m_Height, fmt = (int)t2.m_TextureFormat, mips = Math.Max(1, t2.m_MipCount);
            var data = PerfReadMips(t2, MaxNormalTexSize, ref w, ref h, ref mips, fmt);
            var old = data == null ? null : DecodeNormalImage(data, w, h, fmt, mips);
            if (old == null) return;
            var a = old.GetData(); var b = got.GetData();
            int diff = 0, maxd = 0;
            if (a.Length != b.Length || old.GetFormat() != got.GetFormat()) diff = -1;
            else for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) { diff++; maxd = Math.Max(maxd, Math.Abs(a[i] - b[i])); }
            int n = System.Threading.Interlocked.Increment(ref SbNormalChecked);
            if (diff != 0) System.Threading.Interlocked.Increment(ref SbNormalDiffer);
            if (diff != 0 || n <= 3) GD.Print($"[nrmcheck] {t2.m_Name} {old.GetWidth()}x{old.GetHeight()} {old.GetFormat()}/{got.GetFormat()}: {(diff < 0 ? "SIZE/FORMAT DIFFER" : diff == 0 ? "same" : $"{diff} bytes differ (max {maxd})")}");
        }
        catch (Exception e) { GD.Print($"[nrmcheck] {t2.m_Name}: {e.Message}"); }
    }

}
