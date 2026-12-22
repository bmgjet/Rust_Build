namespace RustWorldGen.Data;

// usings inside the namespace: they take precedence over global-namespace types of the ported game code (e.g. its Enum, StringPool)
using System;
using System.Collections;
using System.Collections.Generic;
using AssetStudio;

// Texture lookup + software decoding of the first mip level to TextureData (row 0 = bottom, as Unity stores it).
// Values are unorm floats: 8-bit formats → b / 255f, 16-bit formats (R16, RG32, RGB48, RGBA64) → v / 65535f,
// half/float formats as stored. Channels: 1 for single-channel formats (Alpha8, R8, R16, RHalf, RFloat, BC4),
// 3 for RGB and two-channel formats (RG → r, g, 0), 4 for RGBA formats (incl. DXT1/DXT5/BC7).
public sealed partial class ServerPrefabSource
{
    /// <summary>Texture key for a field value: {"texture"}, {"path"}, {"guid"} dictionaries or a plain key string.</summary>
    string TextureKey(object field)
    {
        switch (field)
        {
            case null: return null;
            case string s: return s.Length == 0 ? null : (s.Contains(':') ? s : s.ToLowerInvariant());
            case IDictionary d:
                {
                    if (d.Contains("texture") && d["texture"] is string t && t.Length > 0) return TextureKey(t);
                    if (d.Contains("path") && d["path"] is string p && p.Length > 0) return p.ToLowerInvariant();
                    if (d.Contains("guid") && d["guid"] is string g && g.Length > 0) return GuidToPath(g)?.ToLowerInvariant();
                    return null;
                }
        }
        return null;
    }

    /// <summary>A Texture2D read through its TypeTree (authoritative layout; AssetStudio's hand-written Unity 6
    /// Texture2D parser is one byte off for inline image data in these bundles).</summary>
    sealed class TexInfo
    {
        public string Name, File;
        public int Width, Height, MipCount;
        public TextureFormat Format;
        public SerializedFile Sf;
        public byte[] Inline;
        public long StreamOffset;
        public uint StreamSize;
        public string StreamPath;

        public byte[] GetData()
        {
            if (Inline != null && Inline.Length > 0) return Inline;
            if (string.IsNullOrEmpty(StreamPath) || StreamSize == 0) return null;
            return new ResourceReader(StreamPath, Sf, StreamOffset, StreamSize).GetData();
        }
    }

    /// <summary>"file:pathID" or an asset path (server bundle containers).</summary>
    TexInfo FindTexture(string key)
    {
        SerializedFile sf = null;
        long pid = 0;
        int colon = key.LastIndexOf(':');
        if (colon > 0 && long.TryParse(key.AsSpan(colon + 1), out pid))
        {
            string file = key.Substring(0, colon);
            if (!_fileByName.TryGetValue(file, out sf)) sf = ResolveByName(file);
        }
        else if (!_bundles.TryResolve(key, out sf, out pid)) sf = null;
        if (sf == null) return null;
        if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
        if (!sf.m_ObjectsDic.TryGetValue(pid, out var info) || info.classID != ClassTexture2D) return null;
        var tt = info.serializedType?.m_Type;
        if (tt == null || tt.m_Nodes == null || tt.m_Nodes.Count == 0)
        {
            // no TypeTree: fall back to AssetStudio's parser
            if (sf.TryInstantiate(pid) is not Texture2D t2) return null;
            return new TexInfo
            {
                Name = t2.m_Name, File = sf.fileName, Sf = sf, Width = t2.m_Width, Height = t2.m_Height, MipCount = t2.m_MipCount,
                Format = t2.m_TextureFormat, Inline = t2.m_StreamData == null || string.IsNullOrEmpty(t2.m_StreamData.path) ? t2.image_data?.GetData() : null,
                StreamPath = t2.m_StreamData?.path, StreamOffset = t2.m_StreamData?.offset ?? 0, StreamSize = t2.m_StreamData?.size ?? 0,
            };
        }
        var raw = new FieldReader(this, sf, info, null).ReadRoot(tt);
        var ti = new TexInfo
        {
            Name = raw.GetValueOrDefault("m_Name") as string,
            File = sf.fileName,
            Sf = sf,
            Width = (int)ToLong(raw.GetValueOrDefault("m_Width")),
            Height = (int)ToLong(raw.GetValueOrDefault("m_Height")),
            MipCount = (int)ToLong(raw.GetValueOrDefault("m_MipCount")),
            Format = (TextureFormat)(int)ToLong(raw.GetValueOrDefault("m_TextureFormat")),
            Inline = raw.GetValueOrDefault("image data") as byte[],
        };
        if (raw.GetValueOrDefault("m_StreamData") is Dictionary<string, object> sd)
        {
            ti.StreamOffset = ToLong(sd.GetValueOrDefault("offset"));
            ti.StreamSize = (uint)ToLong(sd.GetValueOrDefault("size"));
            ti.StreamPath = sd.GetValueOrDefault("path") as string;
        }
        return ti;
    }

    SerializedFile ResolveByName(string name)
    {
        var mgr = _bundles.Manager;
        mgr.TryLoadNode(name);
        foreach (var sf in mgr.assetsFileList)
            if (string.Equals(sf.fileName, name, StringComparison.OrdinalIgnoreCase))
            {
                if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
                _fileByName[name] = sf;
                return sf;
            }
        return null;
    }

    readonly HashSet<string> _formatsSeen = new();
    /// <summary>Unity texture formats decoded so far (diagnostics).</summary>
    public IReadOnlyCollection<string> TextureFormatsSeen => _formatsSeen;

    TextureData DecodeTextureByKey(string key, out string format)
    {
        format = null;
        TexInfo tex;
        try { tex = FindTexture(key); }
        catch (Exception ex) { _log($"[prefabs] texture {key}: {ex.Message}"); return null; }
        if (tex == null) { _log($"[prefabs] texture {key} not found in the server bundles"); return null; }
        format = tex.Format.ToString();
        byte[] data;
        try { data = tex.GetData(); }
        catch (Exception ex) { _log($"[prefabs] texture {key}: image data unreadable: {ex.Message}"); return null; }
        if (data == null || data.Length == 0) { _log($"[prefabs] texture {key}: no image data"); return null; }
        var t = Decode(tex.Format, tex.Width, tex.Height, data);
        if (t == null) _log($"[prefabs] texture {key}: unsupported format {tex.Format}");
        else _formatsSeen.Add(format);
        return t;
    }

    /// <summary>Decodes mip 0 of raw Unity texture data.</summary>
    public static TextureData Decode(TextureFormat fmt, int w, int h, byte[] d)
    {
        int n = w * h;
        TextureData T(int ch) => new TextureData { Width = w, Height = h, Channels = ch, Pixels = new float[n * ch] };
        TextureData t;
        switch (fmt)
        {
            case TextureFormat.Alpha8:
            case TextureFormat.R8:
                t = T(1);
                for (int i = 0; i < n; i++) t.Pixels[i] = d[i] / 255f;
                return t;
            case TextureFormat.R16:
                t = T(1);
                for (int i = 0; i < n; i++) t.Pixels[i] = BitConverter.ToUInt16(d, i * 2) / 65535f;
                return t;
            case TextureFormat.RHalf:
                t = T(1);
                for (int i = 0; i < n; i++) t.Pixels[i] = (float)BitConverter.ToHalf(d, i * 2);
                return t;
            case TextureFormat.RFloat:
                t = T(1);
                Buffer.BlockCopy(d, 0, t.Pixels, 0, n * 4);
                return t;
            case TextureFormat.RG16:
                t = T(3);
                for (int i = 0; i < n; i++) { t.Pixels[i * 3] = d[i * 2] / 255f; t.Pixels[i * 3 + 1] = d[i * 2 + 1] / 255f; }
                return t;
            case TextureFormat.RG32:
                t = T(3);
                for (int i = 0; i < n; i++) { t.Pixels[i * 3] = BitConverter.ToUInt16(d, i * 4) / 65535f; t.Pixels[i * 3 + 1] = BitConverter.ToUInt16(d, i * 4 + 2) / 65535f; }
                return t;
            case TextureFormat.RGHalf:
                t = T(3);
                for (int i = 0; i < n; i++) { t.Pixels[i * 3] = (float)BitConverter.ToHalf(d, i * 4); t.Pixels[i * 3 + 1] = (float)BitConverter.ToHalf(d, i * 4 + 2); }
                return t;
            case TextureFormat.RGFloat:
                t = T(3);
                for (int i = 0; i < n; i++) { t.Pixels[i * 3] = BitConverter.ToSingle(d, i * 8); t.Pixels[i * 3 + 1] = BitConverter.ToSingle(d, i * 8 + 4); }
                return t;
            case TextureFormat.RGB24:
                t = T(3);
                for (int i = 0; i < n * 3; i++) t.Pixels[i] = d[i] / 255f;
                return t;
            case TextureFormat.RGB48:
                t = T(3);
                for (int i = 0; i < n * 3; i++) t.Pixels[i] = BitConverter.ToUInt16(d, i * 2) / 65535f;
                return t;
            case TextureFormat.RGB565:
                t = T(3);
                for (int i = 0; i < n; i++)
                {
                    int v = BitConverter.ToUInt16(d, i * 2);
                    t.Pixels[i * 3] = ((v >> 11) & 31) / 31f; t.Pixels[i * 3 + 1] = ((v >> 5) & 63) / 63f; t.Pixels[i * 3 + 2] = (v & 31) / 31f;
                }
                return t;
            case TextureFormat.RGBA32:
                t = T(4);
                for (int i = 0; i < n * 4; i++) t.Pixels[i] = d[i] / 255f;
                return t;
            case TextureFormat.ARGB32:
                t = T(4);
                for (int i = 0; i < n; i++)
                {
                    t.Pixels[i * 4] = d[i * 4 + 1] / 255f; t.Pixels[i * 4 + 1] = d[i * 4 + 2] / 255f;
                    t.Pixels[i * 4 + 2] = d[i * 4 + 3] / 255f; t.Pixels[i * 4 + 3] = d[i * 4] / 255f;
                }
                return t;
            case TextureFormat.BGRA32:
                t = T(4);
                for (int i = 0; i < n; i++)
                {
                    t.Pixels[i * 4] = d[i * 4 + 2] / 255f; t.Pixels[i * 4 + 1] = d[i * 4 + 1] / 255f;
                    t.Pixels[i * 4 + 2] = d[i * 4] / 255f; t.Pixels[i * 4 + 3] = d[i * 4 + 3] / 255f;
                }
                return t;
            case TextureFormat.RGBA4444:
            case TextureFormat.ARGB4444:
                t = T(4);
                for (int i = 0; i < n; i++)
                {
                    int v = BitConverter.ToUInt16(d, i * 2);
                    float a = ((v >> 12) & 15) / 15f, b = ((v >> 8) & 15) / 15f, c = ((v >> 4) & 15) / 15f, e = (v & 15) / 15f;
                    if (fmt == TextureFormat.RGBA4444) { t.Pixels[i * 4] = a; t.Pixels[i * 4 + 1] = b; t.Pixels[i * 4 + 2] = c; t.Pixels[i * 4 + 3] = e; }
                    else { t.Pixels[i * 4 + 3] = a; t.Pixels[i * 4] = b; t.Pixels[i * 4 + 1] = c; t.Pixels[i * 4 + 2] = e; }
                }
                return t;
            case TextureFormat.RGBA64:
                t = T(4);
                for (int i = 0; i < n * 4; i++) t.Pixels[i] = BitConverter.ToUInt16(d, i * 2) / 65535f;
                return t;
            case TextureFormat.RGBAHalf:
                t = T(4);
                for (int i = 0; i < n * 4; i++) t.Pixels[i] = (float)BitConverter.ToHalf(d, i * 2);
                return t;
            case TextureFormat.RGBAFloat:
                t = T(4);
                Buffer.BlockCopy(d, 0, t.Pixels, 0, n * 16);
                return t;
            case TextureFormat.DXT1:
            case TextureFormat.DXT3:
            case TextureFormat.DXT5:
            case TextureFormat.BC7:
                t = T(4);
                DecodeBlocks(fmt, w, h, d, t.Pixels, 4);
                return t;
            case TextureFormat.BC4:
                t = T(1);
                DecodeBlocks(fmt, w, h, d, t.Pixels, 1);
                return t;
            case TextureFormat.BC5:
                t = T(3);
                DecodeBlocks(fmt, w, h, d, t.Pixels, 3);
                return t;
        }
        return null;
    }

    // ------------------------------------------------------------------------------------------------ block formats

    static void DecodeBlocks(TextureFormat fmt, int w, int h, byte[] d, float[] outp, int ch)
    {
        int bw = (w + 3) / 4, bh = (h + 3) / 4;
        int blockBytes = fmt == TextureFormat.DXT1 || fmt == TextureFormat.BC4 ? 8 : 16;
        var rgba = new byte[16 * 4];
        var a = new byte[16];
        var b = new byte[16];
        for (int by = 0; by < bh; by++)
            for (int bx = 0; bx < bw; bx++)
            {
                int off = (by * bw + bx) * blockBytes;
                if (off + blockBytes > d.Length) return;
                switch (fmt)
                {
                    case TextureFormat.DXT1: DecodeBC1(d, off, rgba, true); break;
                    case TextureFormat.DXT3:
                        DecodeBC1(d, off + 8, rgba, false);
                        for (int i = 0; i < 16; i++) rgba[i * 4 + 3] = (byte)(((d[off + i / 2] >> (4 * (i & 1))) & 15) * 17);
                        break;
                    case TextureFormat.DXT5:
                        DecodeBC1(d, off + 8, rgba, false);
                        DecodeBC4(d, off, a);
                        for (int i = 0; i < 16; i++) rgba[i * 4 + 3] = a[i];
                        break;
                    case TextureFormat.BC4: DecodeBC4(d, off, a); break;
                    case TextureFormat.BC5: DecodeBC4(d, off, a); DecodeBC4(d, off + 8, b); break;
                    case TextureFormat.BC7: DecodeBC7(d, off, rgba); break;
                }
                for (int py = 0; py < 4; py++)
                {
                    int y = by * 4 + py;
                    if (y >= h) break;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px;
                        if (x >= w) break;
                        int p = py * 4 + px, o = (y * w + x) * ch;
                        if (ch == 1) outp[o] = a[p] / 255f;
                        else if (ch == 3) { outp[o] = a[p] / 255f; outp[o + 1] = b[p] / 255f; }
                        else for (int c = 0; c < 4; c++) outp[o + c] = rgba[p * 4 + c] / 255f;
                    }
                }
            }
    }

    static void DecodeBC1(byte[] d, int off, byte[] rgba, bool allowAlpha)
    {
        int c0 = d[off] | d[off + 1] << 8, c1 = d[off + 2] | d[off + 3] << 8;
        Span<int> r = stackalloc int[4], g = stackalloc int[4], b = stackalloc int[4], al = stackalloc int[4];
        r[0] = (c0 >> 11 & 31) * 255 / 31; g[0] = (c0 >> 5 & 63) * 255 / 63; b[0] = (c0 & 31) * 255 / 31;
        r[1] = (c1 >> 11 & 31) * 255 / 31; g[1] = (c1 >> 5 & 63) * 255 / 63; b[1] = (c1 & 31) * 255 / 31;
        al[0] = al[1] = al[2] = al[3] = 255;
        if (c0 > c1 || !allowAlpha)
        {
            r[2] = (2 * r[0] + r[1]) / 3; g[2] = (2 * g[0] + g[1]) / 3; b[2] = (2 * b[0] + b[1]) / 3;
            r[3] = (r[0] + 2 * r[1]) / 3; g[3] = (g[0] + 2 * g[1]) / 3; b[3] = (b[0] + 2 * b[1]) / 3;
        }
        else
        {
            r[2] = (r[0] + r[1]) / 2; g[2] = (g[0] + g[1]) / 2; b[2] = (b[0] + b[1]) / 2;
            r[3] = g[3] = b[3] = 0; al[3] = 0;
        }
        uint idx = BitConverter.ToUInt32(d, off + 4);
        for (int i = 0; i < 16; i++)
        {
            int k = (int)(idx >> (2 * i) & 3);
            rgba[i * 4] = (byte)r[k]; rgba[i * 4 + 1] = (byte)g[k]; rgba[i * 4 + 2] = (byte)b[k]; rgba[i * 4 + 3] = (byte)al[k];
        }
    }

    static void DecodeBC4(byte[] d, int off, byte[] outp)
    {
        int a0 = d[off], a1 = d[off + 1];
        Span<int> v = stackalloc int[8];
        v[0] = a0; v[1] = a1;
        if (a0 > a1) for (int i = 1; i < 7; i++) v[i + 1] = ((7 - i) * a0 + i * a1) / 7;
        else
        {
            for (int i = 1; i < 5; i++) v[i + 1] = ((5 - i) * a0 + i * a1) / 5;
            v[6] = 0; v[7] = 255;
        }
        ulong bits = 0;
        for (int i = 0; i < 6; i++) bits |= (ulong)d[off + 2 + i] << (8 * i);
        for (int i = 0; i < 16; i++) outp[i] = (byte)v[(int)(bits >> (3 * i) & 7)];
    }

    // ---- BC7 (all 8 modes), per the D3D11 / KHR_texture_compression_bptc specification

    static readonly byte[] BC7Partitions2 =
    {
        0,0,1,1,0,0,1,1,0,0,1,1,0,0,1,1, 0,0,0,1,0,0,0,1,0,0,0,1,0,0,0,1, 0,1,1,1,0,1,1,1,0,1,1,1,0,1,1,1, 0,0,0,1,0,0,1,1,0,0,1,1,0,1,1,1,
        0,0,0,0,0,0,0,1,0,0,0,1,0,0,1,1, 0,0,1,1,0,1,1,1,0,1,1,1,1,1,1,1, 0,0,0,1,0,0,1,1,0,1,1,1,1,1,1,1, 0,0,0,0,0,0,0,1,0,0,1,1,0,1,1,1,
        0,0,0,0,0,0,0,0,0,0,0,1,0,0,1,1, 0,0,1,1,0,1,1,1,1,1,1,1,1,1,1,1, 0,0,0,0,0,0,0,1,0,1,1,1,1,1,1,1, 0,0,0,0,0,0,0,0,0,0,0,1,0,1,1,1,
        0,0,0,1,0,1,1,1,1,1,1,1,1,1,1,1, 0,0,0,0,0,0,0,0,1,1,1,1,1,1,1,1, 0,0,0,0,1,1,1,1,1,1,1,1,1,1,1,1, 0,0,0,0,0,0,0,0,0,0,0,0,1,1,1,1,
        0,0,0,0,1,0,0,0,1,1,1,0,1,1,1,1, 0,1,1,1,0,0,0,1,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,1,0,0,0,1,1,1,0, 0,1,1,1,0,0,1,1,0,0,0,1,0,0,0,0,
        0,0,1,1,0,0,0,1,0,0,0,0,0,0,0,0, 0,0,0,0,1,0,0,0,1,1,0,0,1,1,1,0, 0,0,0,0,0,0,0,0,1,0,0,0,1,1,0,0, 0,1,1,1,0,0,1,1,0,0,1,1,0,0,0,1,
        0,0,1,1,0,0,0,1,0,0,0,1,0,0,0,0, 0,0,0,0,1,0,0,0,1,0,0,0,1,1,0,0, 0,1,1,0,0,1,1,0,0,1,1,0,0,1,1,0, 0,0,1,1,0,1,1,0,0,1,1,0,1,1,0,0,
        0,0,0,1,0,1,1,1,1,1,1,0,1,0,0,0, 0,0,0,0,1,1,1,1,1,1,1,1,0,0,0,0, 0,1,1,1,0,0,0,1,1,0,0,0,1,1,1,0, 0,0,1,1,1,0,0,1,1,0,0,1,1,1,0,0,
        0,1,0,1,0,1,0,1,0,1,0,1,0,1,0,1, 0,0,0,0,1,1,1,1,0,0,0,0,1,1,1,1, 0,1,0,1,1,0,1,0,0,1,0,1,1,0,1,0, 0,0,1,1,0,0,1,1,1,1,0,0,1,1,0,0,
        0,0,1,1,1,1,0,0,0,0,1,1,1,1,0,0, 0,1,0,1,0,1,0,1,1,0,1,0,1,0,1,0, 0,1,1,0,1,0,0,1,0,1,1,0,1,0,0,1, 0,1,0,1,1,0,1,0,1,0,1,0,0,1,0,1,
        0,1,1,1,0,0,1,1,1,1,0,0,1,1,1,0, 0,0,0,1,0,0,1,1,1,1,0,0,1,0,0,0, 0,0,1,1,0,0,1,0,0,1,0,0,1,1,0,0, 0,0,1,1,1,0,1,1,1,1,0,1,1,1,0,0,
        0,1,1,0,1,0,0,1,1,0,0,1,0,1,1,0, 0,0,1,1,1,1,0,0,1,1,0,0,0,0,1,1, 0,1,1,0,0,1,1,0,1,0,0,1,1,0,0,1, 0,0,0,0,0,1,1,0,0,1,1,0,0,0,0,0,
        0,1,0,0,1,1,1,0,0,1,0,0,0,0,0,0, 0,0,1,0,0,1,1,1,0,0,1,0,0,0,0,0, 0,0,0,0,0,0,1,0,0,1,1,1,0,0,1,0, 0,0,0,0,0,1,0,0,1,1,1,0,0,1,0,0,
        0,1,1,0,1,1,0,0,1,0,0,1,0,0,1,1, 0,0,1,1,0,1,1,0,1,1,0,0,1,0,0,1, 0,1,1,0,0,0,1,1,1,0,0,1,1,1,0,0, 0,0,1,1,1,0,0,1,1,1,0,0,0,1,1,0,
        0,1,1,0,1,1,0,0,1,1,0,0,1,0,0,1, 0,1,1,0,0,0,1,1,0,0,1,1,1,0,0,1, 0,1,1,1,1,1,1,0,1,0,0,0,0,0,0,1, 0,0,0,1,1,0,0,0,1,1,1,0,0,1,1,1,
        0,0,0,0,1,1,1,1,0,0,1,1,0,0,1,1, 0,0,1,1,0,0,1,1,1,1,1,1,0,0,0,0, 0,0,1,0,0,0,1,0,1,1,1,0,1,1,1,0, 0,1,0,0,0,1,0,0,0,1,1,1,0,1,1,1,
    };

    static readonly byte[] BC7Partitions3 =
    {
        0,0,1,1,0,0,1,1,0,2,2,1,2,2,2,2, 0,0,0,1,0,0,1,1,2,2,1,1,2,2,2,1, 0,0,0,0,2,0,0,1,2,2,1,1,2,2,1,1, 0,2,2,2,0,0,2,2,0,0,1,1,0,1,1,1,
        0,0,0,0,0,0,0,0,1,1,2,2,1,1,2,2, 0,0,1,1,0,0,1,1,0,0,2,2,0,0,2,2, 0,0,2,2,0,0,2,2,1,1,1,1,1,1,1,1, 0,0,1,1,0,0,1,1,2,2,1,1,2,2,1,1,
        0,0,0,0,0,0,0,0,1,1,1,1,2,2,2,2, 0,0,0,0,1,1,1,1,1,1,1,1,2,2,2,2, 0,0,0,0,1,1,1,1,2,2,2,2,2,2,2,2, 0,0,1,2,0,0,1,2,0,0,1,2,0,0,1,2,
        0,1,1,2,0,1,1,2,0,1,1,2,0,1,1,2, 0,1,2,2,0,1,2,2,0,1,2,2,0,1,2,2, 0,0,1,1,0,1,1,2,1,1,2,2,1,2,2,2, 0,0,1,1,2,0,0,1,2,2,0,0,2,2,2,0,
        0,0,0,1,0,0,1,1,0,1,1,2,1,1,2,2, 0,1,1,1,0,0,1,1,2,0,0,1,2,2,0,0, 0,0,0,0,1,1,2,2,1,1,2,2,1,1,2,2, 0,0,2,2,0,0,2,2,0,0,2,2,1,1,1,1,
        0,1,1,1,0,1,1,1,0,2,2,2,0,2,2,2, 0,0,0,1,0,0,0,1,2,2,2,1,2,2,2,1, 0,0,0,0,0,0,1,1,0,1,2,2,0,1,2,2, 0,0,0,0,1,1,0,0,2,2,1,0,2,2,1,0,
        0,1,2,2,0,1,2,2,0,0,1,1,0,0,0,0, 0,0,1,2,0,0,1,2,1,1,2,2,2,2,2,2, 0,1,1,0,1,2,2,1,1,2,2,1,0,1,1,0, 0,0,0,0,0,1,1,0,1,2,2,1,1,2,2,1,
        0,0,2,2,1,1,0,2,1,1,0,2,0,0,2,2, 0,1,1,0,0,1,1,0,2,0,0,2,2,2,2,2, 0,0,1,1,0,1,2,2,0,1,2,2,0,0,1,1, 0,0,0,0,2,0,0,0,2,2,1,1,2,2,2,1,
        0,0,0,0,0,0,0,2,1,1,2,2,1,2,2,2, 0,2,2,2,0,0,2,2,0,0,1,2,0,0,1,1, 0,0,1,1,0,0,1,2,0,0,2,2,0,2,2,2, 0,1,2,0,0,1,2,0,0,1,2,0,0,1,2,0,
        0,0,0,0,1,1,1,1,2,2,2,2,0,0,0,0, 0,1,2,0,1,2,0,1,2,0,1,2,0,1,2,0, 0,1,2,0,2,0,1,2,1,2,0,1,0,1,2,0, 0,0,1,1,2,2,0,0,1,1,2,2,0,0,1,1,
        0,0,1,1,1,1,2,2,2,2,0,0,0,0,1,1, 0,1,0,1,0,1,0,1,2,2,2,2,2,2,2,2, 0,0,0,0,0,0,0,0,2,1,2,1,2,1,2,1, 0,0,2,2,1,1,2,2,0,0,2,2,1,1,2,2,
        0,0,2,2,0,0,1,1,0,0,2,2,0,0,1,1, 0,2,2,0,1,2,2,1,0,2,2,0,1,2,2,1, 0,1,0,1,2,2,2,2,2,2,2,2,0,1,0,1, 0,0,0,0,2,1,2,1,2,1,2,1,2,1,2,1,
        0,1,0,1,0,1,0,1,0,1,0,1,2,2,2,2, 0,2,2,2,0,1,1,1,0,2,2,2,0,1,1,1, 0,0,0,2,1,1,1,2,0,0,0,2,1,1,1,2, 0,0,0,0,2,1,1,2,2,1,1,2,2,1,1,2,
        0,2,2,2,0,1,1,1,0,1,1,1,0,2,2,2, 0,0,0,2,1,1,1,2,1,1,1,2,0,0,0,2, 0,1,1,0,0,1,1,0,0,1,1,0,2,2,2,2, 0,0,0,0,0,0,0,0,2,1,1,2,2,1,1,2,
        0,1,1,0,0,1,1,0,2,2,2,2,2,2,2,2, 0,0,2,2,0,0,1,1,0,0,1,1,0,0,2,2, 0,0,2,2,1,1,2,2,1,1,2,2,0,0,2,2, 0,0,0,0,0,0,0,0,0,0,0,0,2,1,1,2,
        0,0,0,2,0,0,0,1,0,0,0,2,0,0,0,1, 0,2,2,2,1,2,2,2,0,2,2,2,1,2,2,2, 0,1,0,1,2,2,2,2,2,2,2,2,2,2,2,2, 0,1,1,1,2,0,1,1,2,2,0,1,2,2,2,0,
    };

    static readonly byte[] BC7Anchor2 =
    {
        15,15,15,15,15,15,15,15,15,15,15,15,15,15,15,15, 15, 2, 8, 2, 2, 8, 8,15, 2, 8, 2, 2, 8, 8, 2, 2,
        15,15, 6, 8, 2, 8,15,15, 2, 8, 2, 2, 2,15,15, 6, 6, 2, 6, 8,15,15, 2, 2,15,15,15,15,15, 2, 2,15,
    };
    static readonly byte[] BC7Anchor3a =
    {
         3, 3,15,15, 8, 3,15,15, 8, 8, 6, 6, 6, 5, 3, 3, 3, 3, 8,15, 3, 3, 6,10, 5, 8, 8, 6, 8, 5,15,15,
         8,15, 3, 5, 6,10, 8,15,15, 3,15, 5,15,15,15,15, 3,15, 5, 5, 5, 8, 5,10, 5,10, 8,13,15,12, 3, 3,
    };
    static readonly byte[] BC7Anchor3b =
    {
        15, 8, 8, 3,15,15, 3, 8,15,15,15,15,15,15,15, 8,15, 8,15, 3,15, 8,15, 8, 3,15, 6,10,15,15,10, 8,
        15, 3,15,10,10, 8, 9,10, 6,15, 8,15, 3, 6, 6, 8,15, 3,15,15,15,15,15,15,15,15,15,15, 3,15,15, 8,
    };
    static readonly int[] BC7W2 = { 0, 21, 43, 64 };
    static readonly int[] BC7W3 = { 0, 9, 18, 27, 37, 46, 55, 64 };
    static readonly int[] BC7W4 = { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };

    ref struct Bits
    {
        readonly ReadOnlySpan<byte> _d;
        int _pos;
        public Bits(ReadOnlySpan<byte> d) { _d = d; _pos = 0; }
        public int Read(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++, _pos++) v |= ((_d[_pos >> 3] >> (_pos & 7)) & 1) << i;
            return v;
        }
    }

    static void DecodeBC7(byte[] d, int off, byte[] rgba)
    {
        var bits = new Bits(new ReadOnlySpan<byte>(d, off, 16));
        int mode = 0;
        while (mode < 8 && bits.Read(1) == 0) mode++;
        if (mode == 8) { Array.Clear(rgba); return; }
        int[] ns = { 3, 2, 3, 2, 1, 1, 1, 2 }, pb = { 4, 6, 6, 6, 0, 0, 0, 6 }, rb = { 0, 0, 0, 0, 2, 2, 0, 0 },
              isb = { 0, 0, 0, 0, 1, 0, 0, 0 }, cb = { 4, 6, 5, 7, 5, 7, 7, 5 }, ab = { 0, 0, 0, 0, 6, 8, 7, 5 },
              epb = { 1, 0, 0, 1, 0, 0, 1, 1 }, spb = { 0, 1, 0, 0, 0, 0, 0, 0 }, ib = { 3, 3, 2, 2, 2, 2, 4, 2 }, ib2 = { 0, 0, 0, 0, 3, 2, 0, 0 };
        int subsets = ns[mode];
        int partition = bits.Read(pb[mode]);
        int rotation = bits.Read(rb[mode]);
        int idxSel = bits.Read(isb[mode]);
        int nEp = subsets * 2;
        Span<int> ep = stackalloc int[6 * 4];   // [endpoint][channel]
        for (int c = 0; c < 3; c++)
            for (int e = 0; e < nEp; e++) ep[e * 4 + c] = bits.Read(cb[mode]);
        if (ab[mode] > 0) for (int e = 0; e < nEp; e++) ep[e * 4 + 3] = bits.Read(ab[mode]);
        else for (int e = 0; e < nEp; e++) ep[e * 4 + 3] = 255;
        int cbits = cb[mode], abits = ab[mode];
        if (epb[mode] != 0)
        {
            for (int e = 0; e < nEp; e++)
            {
                int p = bits.Read(1);
                for (int c = 0; c < 4; c++) if (c < 3 || abits > 0) ep[e * 4 + c] = ep[e * 4 + c] << 1 | p;
            }
            cbits++; if (abits > 0) abits++;
        }
        else if (spb[mode] != 0)
        {
            for (int s = 0; s < subsets; s++)
            {
                int p = bits.Read(1);
                for (int e = s * 2; e < s * 2 + 2; e++)
                    for (int c = 0; c < 3; c++) ep[e * 4 + c] = ep[e * 4 + c] << 1 | p;
            }
            cbits++;
        }
        for (int e = 0; e < nEp; e++)
        {
            for (int c = 0; c < 3; c++) { int v = ep[e * 4 + c] << (8 - cbits); ep[e * 4 + c] = v | (v >> cbits); }
            if (abits > 0) { int v = ep[e * 4 + 3] << (8 - abits); ep[e * 4 + 3] = v | (v >> abits); }
        }
        Span<int> idx = stackalloc int[16], idx2 = stackalloc int[16];
        for (int i = 0; i < 16; i++)
        {
            int subset = subsets == 2 ? BC7Partitions2[partition * 16 + i] : subsets == 3 ? BC7Partitions3[partition * 16 + i] : 0;
            bool anchor = i == 0 || (subsets == 2 && subset == 1 && i == BC7Anchor2[partition])
                          || (subsets == 3 && ((subset == 1 && i == BC7Anchor3a[partition]) || (subset == 2 && i == BC7Anchor3b[partition])));
            idx[i] = bits.Read(ib[mode] - (anchor ? 1 : 0));
        }
        if (ib2[mode] > 0)
            for (int i = 0; i < 16; i++) idx2[i] = bits.Read(ib2[mode] - (i == 0 ? 1 : 0));
        for (int i = 0; i < 16; i++)
        {
            int subset = subsets == 2 ? BC7Partitions2[partition * 16 + i] : subsets == 3 ? BC7Partitions3[partition * 16 + i] : 0;
            int e0 = subset * 2 * 4, e1 = e0 + 4;
            int[] wc = Weights(ib[mode]), wa = ib2[mode] > 0 ? Weights(ib2[mode]) : wc;
            int ic = idx[i], ia = ib2[mode] > 0 ? idx2[i] : idx[i];
            if (idxSel == 1) { (ic, ia) = (ia, ic); (wc, wa) = (wa, wc); }
            int r = Interp(ep[e0], ep[e1], wc[ic]), g = Interp(ep[e0 + 1], ep[e1 + 1], wc[ic]), b = Interp(ep[e0 + 2], ep[e1 + 2], wc[ic]);
            int a = Interp(ep[e0 + 3], ep[e1 + 3], wa[ia]);
            switch (rotation)
            {
                case 1: (a, r) = (r, a); break;
                case 2: (a, g) = (g, a); break;
                case 3: (a, b) = (b, a); break;
            }
            rgba[i * 4] = (byte)r; rgba[i * 4 + 1] = (byte)g; rgba[i * 4 + 2] = (byte)b; rgba[i * 4 + 3] = (byte)a;
        }
    }

    static int[] Weights(int n) => n == 2 ? BC7W2 : n == 3 ? BC7W3 : BC7W4;
    static int Interp(int e0, int e1, int w) => ((64 - w) * e0 + w * e1 + 32) >> 6;
}
