using Godot;
using System;

namespace RustBuild;

// skin37: picture import + crop / scale / rotate / flip into the game's square texture (CPU, RGBA8, bilinear).
public partial class Main
{
    sealed class SkSrc { public byte[] Rgba; public int W, H; }

    // file bytes → source picture (largest side ≤ 2048)
    static SkSrc SkDecode(byte[] file, out string err)
    {
        err = null;
        if (file == null || file.Length < 8) { err = "empty file"; return null; }
        var im = new Image();
        Error e = file[0] == 0x89 && file[1] == 0x50 ? im.LoadPngFromBuffer(file)
            : file[0] == 0xFF && file[1] == 0xD8 ? im.LoadJpgFromBuffer(file)
            : file[0] == 'R' && file[1] == 'I' && file.Length > 12 && file[8] == 'W' ? im.LoadWebpFromBuffer(file)
            : file[0] == 'B' && file[1] == 'M' ? im.LoadBmpFromBuffer(file)
            : file[0] == 'G' && file[1] == 'I' && file[2] == 'F' ? SkGifFirst(file, im) : Error.FileUnrecognized;
        if (e != Error.Ok || im.IsEmpty()) { err = "not a picture this editor reads (PNG, JPG, WebP, BMP, GIF)"; return null; }
        return SkSrcOf(im);
    }
    static Error SkGifFirst(byte[] file, Image into)
    {
        try
        {
            var fr = GifDecoder.Decode(file, out int gw, out int gh, 1);
            if (fr == null || fr.Count == 0) return Error.FileCorrupt;
            into.CopyFrom(Image.CreateFromData(gw, gh, false, Image.Format.Rgba8, fr[0].Rgba));
            return Error.Ok;
        }
        catch { return Error.FileCorrupt; }
    }
    static SkSrc SkSrcOf(Image im)
    {
        im = (Image)im.Duplicate();
        if (im.IsCompressed()) im.Decompress();
        im.Convert(Image.Format.Rgba8);
        int s = Math.Max(im.GetWidth(), im.GetHeight());
        if (s > 2048) im.Resize(Math.Max(1, im.GetWidth() * 2048 / s), Math.Max(1, im.GetHeight() * 2048 / s), Image.Interpolation.Cubic);
        return new SkSrc { Rgba = im.GetData(), W = im.GetWidth(), H = im.GetHeight() };
    }

    // The source placed into w×h: fill (cover) or fit (contain), then zoom, rotation (degrees clockwise), offset (fraction of the
    // output size) and horizontal flip; outside the picture is transparent.
    static Image SkCompose(SkSrc src, int w, int h, bool fill, float zoom, float rotDeg, float offX, float offY, bool flip)
    {
        var dst = new byte[w * h * 4];
        if (src != null && src.W > 0 && src.H > 0)
        {
            float bs = fill ? Math.Max((float)w / src.W, (float)h / src.H) : Math.Min((float)w / src.W, (float)h / src.H);
            float s = bs * Math.Clamp(zoom, 0.05f, 20f);
            float a = Mathf.DegToRad(rotDeg), ca = Mathf.Cos(a), sa = Mathf.Sin(a);
            float cx = w * 0.5f + offX * w, cy = h * 0.5f + offY * h, scx = src.W * 0.5f, scy = src.H * 0.5f;
            var sp = src.Rgba; int sw = src.W, sh = src.H;
            System.Threading.Tasks.Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    float dx = x + 0.5f - cx, dy = y + 0.5f - cy;
                    float rx = (dx * ca + dy * sa) / s, ry = (-dx * sa + dy * ca) / s;   // inverse of a clockwise turn (y down)
                    if (flip) rx = -rx;
                    float u = rx + scx - 0.5f, v = ry + scy - 0.5f;
                    if (u < -0.5f || v < -0.5f || u > sw - 0.5f || v > sh - 0.5f) continue;
                    int x0 = (int)Math.Floor(u), y0 = (int)Math.Floor(v); float fx = u - x0, fy = v - y0;
                    int o = (y * w + x) * 4;
                    for (int c = 0; c < 4; c++)
                    {
                        float p00 = Px(x0, y0, c), p10 = Px(x0 + 1, y0, c), p01 = Px(x0, y0 + 1, c), p11 = Px(x0 + 1, y0 + 1, c);
                        dst[o + c] = (byte)Math.Clamp((p00 * (1 - fx) + p10 * fx) * (1 - fy) + (p01 * (1 - fx) + p11 * fx) * fy + 0.5f, 0, 255);
                    }
                }
            });
            float Px(int x, int y, int c) => sp[((Math.Clamp(y, 0, sh - 1) * sw) + Math.Clamp(x, 0, sw - 1)) * 4 + c];
        }
        return Image.CreateFromData(w, h, false, Image.Format.Rgba8, dst);
    }

    // PNG for the map: shrinks until it fits SkMaxPng
    static byte[] SkPng(Image im, out int w, out int h)
    {
        im = (Image)im.Duplicate();
        while (true)
        {
            w = im.GetWidth(); h = im.GetHeight();
            var png = im.SavePngToBuffer();
            if (png.Length <= SkMaxPng || w <= 128) return png;
            im.Resize(w / 2, h / 2, Image.Interpolation.Cubic);
        }
    }

    // Checkerboard behind transparent pictures (UI)
    static ImageTexture _skChecker;
    static ImageTexture SkChecker()
    {
        if (_skChecker != null) return _skChecker;
        var im = Image.CreateEmpty(16, 16, false, Image.Format.Rgba8);
        for (int y = 0; y < 16; y++) for (int x = 0; x < 16; x++) im.SetPixel(x, y, ((x / 8) + (y / 8)) % 2 == 0 ? new Color(0.32f, 0.32f, 0.34f) : new Color(0.22f, 0.22f, 0.24f));
        return _skChecker = ImageTexture.CreateFromImage(im);
    }
}
