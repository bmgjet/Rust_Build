using System;
using System.IO;

namespace RustBuild;

/// <summary>
/// Wraps raw Unity texture pixel data into a minimal in-memory DDS buffer so Godot's
/// Image.LoadDdsFromBuffer can upload BC-compressed textures GPU-native (no software decode).
/// Compressed formats (DXT1/3/5, BC4/5/6H/7) -> DDS (legacy fourCC or DX10 header).
/// Uncompressed formats return null; caller uses Image.CreateFromData directly.
/// Unity TextureFormat enum values (AssetStudio TextureFormat): DXT1=10 DXT3=11 DXT5=12
/// BC6H=24 BC7=25 BC4=26 BC5=27 RGBA32=4 ARGB32=5 RGB24=3 BGRA32=13.
/// </summary>
public static class DdsBuilder
{
    // Unity TextureFormat ints (AssetStudio TextureFormat enum — authoritative): RGBA4444=13, BGRA32=14.
    // NOTE: Unity "BGRA32" memory is actually R,G,B,A (AssetStudio DecodeBGRA32 = straight copy), so no swizzle needed.
    // "ARGB32" memory IS B,G,R,A (uint 0xAARRGGBB little-endian) → needs an R/B swap.
    const int U_RGB24 = 3, U_RGBA32 = 4, U_ARGB32 = 5, U_BGRA32 = 14;
    const int U_DXT1 = 10, U_DXT3 = 11, U_DXT5 = 12;
    const int U_BC6H = 24, U_BC7 = 25, U_BC4 = 26, U_BC5 = 27;

    // DXGI formats (for DX10 header)
    const uint DXGI_BC4_UNORM = 80, DXGI_BC5_UNORM = 83, DXGI_BC6H_UF16 = 95, DXGI_BC7_UNORM = 98;

    public enum Kind { Unsupported, Compressed, Rgba, Rgb }

    /// <summary>Classify a Unity TextureFormat for the Godot path.</summary>
    public static Kind Classify(int unityFormat) => unityFormat switch
    {
        U_DXT1 or U_DXT3 or U_DXT5 or U_BC4 or U_BC5 or U_BC6H or U_BC7 => Kind.Compressed,
        U_RGBA32 or U_ARGB32 or U_BGRA32 => Kind.Rgba,
        U_RGB24 => Kind.Rgb,
        _ => Kind.Unsupported,
    };

    /// <summary>Build a DDS buffer for a compressed Unity texture. Returns null if not a supported compressed format.</summary>
    public static byte[] BuildCompressed(int width, int height, int mipCount, int unityFormat, byte[] data)
    {
        string fourCC = unityFormat switch
        {
            U_DXT1 => "DXT1", U_DXT3 => "DXT3", U_DXT5 => "DXT5",
            _ => null,
        };
        uint dxgi = unityFormat switch
        {
            U_BC4 => DXGI_BC4_UNORM, U_BC5 => DXGI_BC5_UNORM,
            U_BC6H => DXGI_BC6H_UF16, U_BC7 => DXGI_BC7_UNORM,
            _ => 0,
        };
        if (fourCC == null && dxgi == 0) return null;

        bool dx10 = fourCC == null;
        int bs = (unityFormat == U_DXT1 || unityFormat == U_BC4) ? 8 : 16; // bytes per 4x4 block

        // Top-level (mip0) linear size — Godot validates dwPitchOrLinearSize against this.
        long topSize = MipLinear(width, height, bs);
        if (data.Length < topSize) return null; // not enough data even for mip0

        // Determine how many mip levels the data actually contains.
        if (mipCount < 1) mipCount = 1;
        long total = 0; int mw = width, mh = height;
        for (int i = 0; i < mipCount; i++)
        {
            total += MipLinear(mw, mh, bs);
            mw = System.Math.Max(1, mw / 2); mh = System.Math.Max(1, mh / 2);
        }
        if (total > data.Length) mipCount = 1; // data has only mip0 (or partial) -> single level

        int payload = mipCount == 1 ? (int)topSize : data.Length;

        // one exact-size array (a growing MemoryStream plus ToArray made about three more copies of every texture)
        var dds = new byte[(dx10 ? 148 : 128) + payload];
        using var ms = new MemoryStream(dds);
        using var w = new BinaryWriter(ms);
        w.Write(0x20534444); // 'DDS '

        uint flags = 0x1 | 0x2 | 0x4 | 0x1000 | 0x80000; // CAPS|HEIGHT|WIDTH|PIXELFORMAT|LINEARSIZE
        if (mipCount > 1) flags |= 0x20000;              // MIPMAPCOUNT
        w.Write((uint)124);                              // dwSize
        w.Write(flags);
        w.Write((uint)height);
        w.Write((uint)width);
        w.Write((uint)topSize);                          // dwPitchOrLinearSize = TOP-LEVEL linear size
        w.Write((uint)0);                                // dwDepth
        w.Write((uint)mipCount);
        for (int i = 0; i < 11; i++) w.Write((uint)0);   // reserved1

        // DDS_PIXELFORMAT (32 bytes)
        w.Write((uint)32);                               // dwSize
        w.Write((uint)0x4);                              // dwFlags = DDPF_FOURCC
        if (dx10) WriteFourCC(w, "DX10");
        else WriteFourCC(w, fourCC);
        w.Write((uint)0); w.Write((uint)0); w.Write((uint)0); w.Write((uint)0); w.Write((uint)0);

        uint caps = 0x1000;                              // DDSCAPS_TEXTURE
        if (mipCount > 1) caps |= 0x8 | 0x400000;        // COMPLEX|MIPMAP
        w.Write(caps);
        w.Write((uint)0); w.Write((uint)0); w.Write((uint)0); w.Write((uint)0); // caps2-4, reserved2

        if (dx10)
        {
            w.Write(dxgi);
            w.Write((uint)3); // resourceDimension = TEXTURE2D
            w.Write((uint)0); // miscFlag
            w.Write((uint)1); // arraySize
            w.Write((uint)0); // miscFlags2
        }

        w.Write(data, 0, payload);
        w.Flush();
        if (ms.Position != dds.Length) throw new InvalidOperationException($"DDS header size {ms.Position - payload}");
        return dds;
    }

    /// <summary>
    /// Drop leading mip levels of a block-compressed chain until the top level is at most maxSize, so
    /// callers that must CPU-decode a texture only decode the size they keep. Returns false (inputs
    /// untouched) when nothing needs skipping or the chain is too short.
    /// </summary>
    public static bool SkipMipsTo(int maxSize, int unityFormat, ref int width, ref int height, ref int mipCount, ref byte[] data)
    {
        if (Classify(unityFormat) != Kind.Compressed) return false;
        int bs = (unityFormat == U_DXT1 || unityFormat == U_BC4) ? 8 : 16;
        int w = width, h = height, mips = mipCount; long off = 0;
        while ((w > maxSize || h > maxSize) && mips > 1)
        {
            off += MipLinear(w, h, bs);
            w = System.Math.Max(1, w / 2); h = System.Math.Max(1, h / 2); mips--;
        }
        if (off == 0 || off + MipLinear(w, h, bs) > data.Length) return false;
        data = data[(int)off..];
        width = w; height = h; mipCount = mips;
        return true;
    }

    /// <summary>Bytes of the leading mips SkipMipsTo would drop (0 = none), and the remaining chain's size.</summary>
    public static long MipSkipBytes(int maxSize, int unityFormat, int width, int height, int mipCount, out int w, out int h, out int mips)
    {
        w = width; h = height; mips = mipCount;
        if (Classify(unityFormat) != Kind.Compressed) return 0;
        int bs = (unityFormat == U_DXT1 || unityFormat == U_BC4) ? 8 : 16;
        long off = 0;
        while ((w > maxSize || h > maxSize) && mips > 1)
        {
            off += MipLinear(w, h, bs);
            w = System.Math.Max(1, w / 2); h = System.Math.Max(1, h / 2); mips--;
        }
        return off;
    }

    static long MipLinear(int w, int h, int blockSize)
    {
        long bw = (w + 3) / 4, bh = (h + 3) / 4;
        if (bw < 1) bw = 1; if (bh < 1) bh = 1;
        return bw * bh * blockSize;
    }

    /// <summary>For BGRA32 -> RGBA8 swizzle in place (Unity BGRA32 byte order is B,G,R,A; Godot Rgba8 wants R,G,B,A).</summary>
    public static void SwizzleBgraToRgba(byte[] data)
    {
        for (int i = 0; i + 3 < data.Length; i += 4)
            (data[i], data[i + 2]) = (data[i + 2], data[i]);
    }

    static void WriteFourCC(BinaryWriter w, string s)
    {
        w.Write((byte)s[0]); w.Write((byte)s[1]); w.Write((byte)s[2]); w.Write((byte)s[3]);
    }
}
