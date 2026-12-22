using Godot;
using System;
using System.Collections.Generic;
using System.IO;

namespace RustBuild;

// Animated GIF and animated WebP writers for Cinematic Mode (CinemaAnim.cs), no external tools. The ideas of the best
// encoders that still play in every browser:
//   • GIF (after gifski / gifsicle): a palette per frame by median cut over the colours that changed (up to 256), ordered
//     (Bayer) dithering, which stays still from frame to frame and packs better than error diffusion, or Floyd–Steinberg;
//     every frame after the first only stores the rectangle that changed, unchanged pixels inside it transparent, and
//     "Lossy" treats small changes as no change (gifski's motion quality / gifsicle's lossy) so more of the frame is
//     transparent and the LZW runs get longer;
//   • WebP (after img2webp -min_size / -mixed / -kmax): an ANIM container of per-frame WebP bitstreams; a frame stores the
//     changed rectangle with the unchanged pixels transparent and is blended over the last one; a full key frame every N
//     frames so the error of the lossy deltas never builds up; "Smallest" encodes each frame lossy and lossless and keeps
//     the smaller one.
public static class AnimEncode
{
    // ------------------------------------------------------------------ change detection (shared)
    // Changed rectangle of cur against prev (RGB, w×h): a pixel counts as changed when a channel differs by more than thr.
    public static bool ChangedRect(byte[] cur, byte[] prev, int w, int h, int thr, out int x0, out int y0, out int x1, out int y1, bool[] mask)
    {
        x0 = w; y0 = h; x1 = -1; y1 = -1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int i = (row + x) * 3;
                bool ch = Math.Abs(cur[i] - prev[i]) > thr || Math.Abs(cur[i + 1] - prev[i + 1]) > thr || Math.Abs(cur[i + 2] - prev[i + 2]) > thr;
                if (mask != null) mask[row + x] = ch;
                if (!ch) continue;
                if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y;
            }
        }
        return x1 >= 0;
    }

    // ------------------------------------------------------------------ GIF
    public sealed class Gif
    {
        public int Colors = 256, Dither = 1, Threshold = 0, Lossy = 0;   // dither 0 none, 1 ordered, 2 Floyd–Steinberg; Lossy: RGB distance (lossy LZW)
        readonly Stream _o; readonly int _w, _h; byte[] _canvas; bool _first = true; double _delayAcc;
        public long Bytes => _o.Position;

        public Gif(Stream o, int w, int h, bool loop)
        {
            _o = o; _w = w; _h = h;
            Wr("GIF89a"); U16(w); U16(h); _o.WriteByte(0x70); _o.WriteByte(0); _o.WriteByte(0);   // no global colour table
            if (loop) { _o.WriteByte(0x21); _o.WriteByte(0xFF); _o.WriteByte(11); Wr("NETSCAPE2.0"); _o.WriteByte(3); _o.WriteByte(1); U16(0); _o.WriteByte(0); }
        }

        void Wr(string s) { foreach (char c in s) _o.WriteByte((byte)c); }
        void U16(int v) { _o.WriteByte((byte)v); _o.WriteByte((byte)(v >> 8)); }

        /// <summary>One frame (RGB, w×h) shown for seconds; key = whole frame, no change detection.</summary>
        public void Add(byte[] rgb, double seconds, bool key = false)
        {
            // GIF delays are centiseconds: carry the rounding so the average speed stays right
            _delayAcc += seconds * 100.0; int delay = Math.Max(2, (int)Math.Round(_delayAcc)); _delayAcc -= delay;
            int x0 = 0, y0 = 0, x1 = _w - 1, y1 = _h - 1; bool[] mask = null; bool delta = !_first && !key;
            if (delta)
            {
                mask = new bool[_w * _h];
                if (!ChangedRect(rgb, _canvas, _w, _h, Threshold, out x0, out y0, out x1, out y1, mask)) { x0 = y0 = x1 = y1 = 0; mask[0] = false; }
            }
            int rw = x1 - x0 + 1, rh = y1 - y0 + 1, n = rw * rh;
            // palette of the pixels that are drawn
            int maxCol = Math.Clamp(Colors, 2, 256) - (delta ? 1 : 0);
            var hist = new int[32768]; long[] sr = new long[32768], sg = new long[32768], sb = new long[32768]; int drawn = 0;
            for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++)
            {
                int p = y * _w + x; if (mask != null && !mask[p]) continue;
                int i = p * 3, b = (rgb[i] >> 3) << 10 | (rgb[i + 1] >> 3) << 5 | rgb[i + 2] >> 3;
                hist[b]++; sr[b] += rgb[i]; sg[b] += rgb[i + 1]; sb[b] += rgb[i + 2]; drawn++;
            }
            var pal = drawn > 0 ? MedianCut(hist, sr, sg, sb, maxCol) : new List<(byte r, byte g, byte b)> { (0, 0, 0) };
            int trans = delta ? pal.Count : -1;
            int palN = pal.Count + (delta ? 1 : 0), bits = 1; while ((1 << bits) < palN) bits++;
            var lut = new short[32768]; Array.Fill(lut, (short)-1);
            int Near(int r, int g, int b)
            {
                int key5 = (r >> 3) << 10 | (g >> 3) << 5 | b >> 3; int c = lut[key5];
                if (c >= 0) return c;
                int best = 0, bd = int.MaxValue; int cr = (r & ~7) | 4, cg = (g & ~7) | 4, cb = (b & ~7) | 4;
                for (int k = 0; k < pal.Count; k++) { int dr = cr - pal[k].r, dg = cg - pal[k].g, db = cb - pal[k].b, d = dr * dr * 2 + dg * dg * 4 + db * db * 3; if (d < bd) { bd = d; best = k; } }
                lut[key5] = (short)best; return best;
            }
            var idx = new byte[n];
            float spread = Dither == 1 ? 255f / MathF.Max(2f, MathF.Cbrt(pal.Count)) * 0.55f : 0f;
            float[] err = Dither == 2 ? new float[(rw + 2) * 2 * 3] : null;
            for (int y = y0; y <= y1; y++)
            {
                if (err != null) { Array.Copy(err, (rw + 2) * 3, err, 0, (rw + 2) * 3); Array.Clear(err, (rw + 2) * 3, (rw + 2) * 3); }
                for (int x = x0; x <= x1; x++)
                {
                    int p = y * _w + x, o = (y - y0) * rw + (x - x0);
                    if (mask != null && !mask[p]) { idx[o] = (byte)trans; continue; }
                    int i = p * 3; float r = rgb[i], g = rgb[i + 1], b = rgb[i + 2];
                    if (Dither == 1) { float d = (Bayer[(y & 7) * 8 + (x & 7)] / 64f - 0.5f) * spread; r += d; g += d; b += d; }
                    else if (err != null) { int e = (x - x0 + 1) * 3; r += err[e]; g += err[e + 1]; b += err[e + 2]; }
                    int ri = Math.Clamp((int)(r + 0.5f), 0, 255), gi = Math.Clamp((int)(g + 0.5f), 0, 255), bi = Math.Clamp((int)(b + 0.5f), 0, 255);
                    int c = Near(ri, gi, bi); idx[o] = (byte)c;
                    if (err != null)
                    {
                        float er = r - pal[c].r, eg = g - pal[c].g, eb = b - pal[c].b; int e = (x - x0 + 1) * 3, nx = (rw + 2) * 3;
                        void Add(int at, float f) { err[at] += er * f; err[at + 1] += eg * f; err[at + 2] += eb * f; }
                        Add(e + 3, 7 / 16f); Add(nx + e - 3, 3 / 16f); Add(nx + e, 5 / 16f); Add(nx + e + 3, 1 / 16f);
                    }
                }
            }
            // graphic control extension: delay, transparency, keep the frame under the next one
            _o.WriteByte(0x21); _o.WriteByte(0xF9); _o.WriteByte(4); _o.WriteByte((byte)((1 << 2) | (trans >= 0 ? 1 : 0))); U16(delay); _o.WriteByte((byte)Math.Max(0, trans)); _o.WriteByte(0);
            // image descriptor + local colour table
            _o.WriteByte(0x2C); U16(x0); U16(y0); U16(rw); U16(rh); _o.WriteByte((byte)(0x80 | (bits - 1)));
            for (int k = 0; k < (1 << bits); k++) { var c = k < pal.Count ? pal[k] : ((byte)0, (byte)0, (byte)0); _o.WriteByte(c.Item1); _o.WriteByte(c.Item2); _o.WriteByte(c.Item3); }
            // lossy LZW wants each pixel's true colour (packed RGB, -1 = transparent)
            int[] want = null;
            if (Lossy > 0)
            {
                want = new int[n];
                for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++)
                {
                    int o = (y - y0) * rw + (x - x0); if (idx[o] == trans && trans >= 0) { want[o] = -1; continue; }
                    int i = (y * _w + x) * 3; want[o] = rgb[i] << 16 | rgb[i + 1] << 8 | rgb[i + 2];
                }
            }
            var shown = Lzw(idx, Math.Max(2, bits), want, pal, trans);
            // what the viewer now sees (next frame's change test compares to it)
            _canvas ??= new byte[_w * _h * 3];
            for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++)
            {
                int o = (y - y0) * rw + (x - x0); int c = shown[o]; if (c == trans) continue;
                int i = (y * _w + x) * 3; _canvas[i] = pal[c].r; _canvas[i + 1] = pal[c].g; _canvas[i + 2] = pal[c].b;
            }
            _first = false;
        }

        public void Finish() { _o.WriteByte(0x3B); _o.Flush(); }

        // GIF LZW (variable code size, clear code when the table is full), output in sub-blocks of 255 bytes. The table is a
        // trie (first child / next sibling). Lossy (gifsicle's lossy LZW): where the exact next pixel ends the current string,
        // a child whose colour is close to the pixel's true colour continues it instead, so strings get longer; returns the
        // palette index each pixel really shows.
        byte[] Lzw(byte[] data, int minBits, int[] want, List<(byte r, byte g, byte b)> pal, int trans)
        {
            var shown = (byte[])data.Clone();
            _o.WriteByte((byte)minBits);
            var blk = new byte[256]; int bl = 0; int acc = 0, accBits = 0;
            void Byte(int b) { blk[bl++] = (byte)b; if (bl == 255) { _o.WriteByte(255); _o.Write(blk, 0, 255); bl = 0; } }
            int clear = 1 << minBits, eoi = clear + 1, next = eoi + 1, size = minBits + 1;
            void Code(int c) { acc |= c << accBits; accBits += size; while (accBits >= 8) { Byte(acc & 0xFF); acc >>= 8; accBits -= 8; } }
            var first = new short[4096]; var sib = new short[4096]; var val = new byte[4096];
            Array.Fill(first, (short)-1);
            int lim = Lossy * Lossy;   // squared RGB distance a substitute pixel may be off
            Code(clear);
            if (data.Length == 0) { Code(eoi); if (accBits > 0) Byte(acc & 0xFF); if (bl > 0) { _o.WriteByte((byte)bl); _o.Write(blk, 0, bl); } _o.WriteByte(0); return shown; }
            int cur = data[0];
            for (int i = 1; i < data.Length; i++)
            {
                int px = data[i], c = first[cur];
                while (c >= 0 && val[c] != px) c = sib[c];
                if (c < 0 && want != null && want[i] >= 0)
                {
                    int wr = want[i] >> 16, wg = (want[i] >> 8) & 255, wb = want[i] & 255, best = -1, bd = lim + 1;
                    for (int k = first[cur]; k >= 0; k = sib[k])
                    {
                        int v = val[k]; if (v == trans || v >= pal.Count) continue;
                        int dr = pal[v].r - wr, dg = pal[v].g - wg, db = pal[v].b - wb, dd = dr * dr + dg * dg + db * db;
                        if (dd < bd) { bd = dd; best = k; }
                    }
                    c = best;
                    if (c >= 0) shown[i] = val[c];
                }
                if (c >= 0) { cur = c; continue; }
                Code(cur);
                if (next < 4096) { val[next] = (byte)px; sib[next] = first[cur]; first[cur] = (short)next; next++; if (next > (1 << size) && size < 12) size++; }
                else { Code(clear); Array.Fill(first, (short)-1); next = eoi + 1; size = minBits + 1; }
                cur = px;
            }
            Code(cur); Code(eoi);
            if (accBits > 0) Byte(acc & 0xFF);
            if (bl > 0) { _o.WriteByte((byte)bl); _o.Write(blk, 0, bl); }
            _o.WriteByte(0);
            return shown;
        }

        static readonly int[] Bayer =
        {
             0, 32,  8, 40,  2, 34, 10, 42, 48, 16, 56, 24, 50, 18, 58, 26, 12, 44,  4, 36, 14, 46,  6, 38, 60, 28, 52, 20, 62, 30, 54, 22,
             3, 35, 11, 43,  1, 33,  9, 41, 51, 19, 59, 27, 49, 17, 57, 25, 15, 47,  7, 39, 13, 45,  5, 37, 63, 31, 55, 23, 61, 29, 53, 21,
        };

        // median cut over the 15-bit histogram: split the box with the most pixels × widest channel at its weighted median
        static List<(byte r, byte g, byte b)> MedianCut(int[] hist, long[] sr, long[] sg, long[] sb, int k)
        {
            var bins = new List<int>(); for (int i = 0; i < hist.Length; i++) if (hist[i] > 0) bins.Add(i);
            var res = new List<(byte, byte, byte)>();
            if (bins.Count <= k) { foreach (int b in bins) res.Add(((byte)(sr[b] / hist[b]), (byte)(sg[b] / hist[b]), (byte)(sb[b] / hist[b]))); return res; }
            var boxes = new List<List<int>> { bins };
            static int Ch(int b, int c) => c == 0 ? b >> 10 : c == 1 ? (b >> 5) & 31 : b & 31;
            while (boxes.Count < k)
            {
                int bi = -1; double bs = -1; int bc = 0;
                for (int i = 0; i < boxes.Count; i++)
                {
                    var bx = boxes[i]; if (bx.Count < 2) continue;
                    long cnt = 0; int[] lo = { 31, 31, 31 }, hi = { 0, 0, 0 };
                    foreach (int b in bx) { cnt += hist[b]; for (int c = 0; c < 3; c++) { int v = Ch(b, c); if (v < lo[c]) lo[c] = v; if (v > hi[c]) hi[c] = v; } }
                    int wc = 0, wr = -1; for (int c = 0; c < 3; c++) { int r = (hi[c] - lo[c]) * (c == 1 ? 4 : c == 0 ? 3 : 2); if (r > wr) { wr = r; wc = c; } }
                    double score = wr * Math.Sqrt(cnt);
                    if (score > bs) { bs = score; bi = i; bc = wc; }
                }
                if (bi < 0) break;
                var box = boxes[bi]; int cc = bc;
                box.Sort((a, b) => Ch(a, cc).CompareTo(Ch(b, cc)));
                long total = 0; foreach (int b in box) total += hist[b];
                long half = total / 2, run = 0; int cut = 1;
                for (int i = 0; i < box.Count - 1; i++) { run += hist[box[i]]; if (run >= half) { cut = i + 1; break; } }
                boxes[bi] = box.GetRange(0, cut); boxes.Add(box.GetRange(cut, box.Count - cut));
            }
            foreach (var bx in boxes)
            {
                long n = 0, r = 0, g = 0, b = 0; foreach (int i in bx) { n += hist[i]; r += sr[i]; g += sg[i]; b += sb[i]; }
                if (n > 0) res.Add(((byte)(r / n), (byte)(g / n), (byte)(b / n)));
            }
            return res;
        }
    }

    // ------------------------------------------------------------------ animated WebP
    public sealed class WebpAnim
    {
        public float Quality = 0.75f; public int Mode;   // 0 lossy, 1 lossless, 2 smallest of both per frame
        public int Threshold = 3, KeyEvery = 60;
        readonly int _w, _h; readonly bool _loop; byte[] _prev; int _n; bool _alpha;
        readonly List<(int x, int y, int w, int h, int ms, bool blend, byte[] data)> _frames = new();
        double _msAcc;
        public long Bytes { get; private set; }
        public WebpAnim(int w, int h, bool loop) { _w = w; _h = h; _loop = loop; }

        /// <summary>Prepares the frame (RGB, w×h): its rectangle and pixels to encode. Thread-safe to Encode afterwards.</summary>
        public (int x, int y, int w, int h, int ms, bool blend, byte[] rgba, bool key) Prepare(byte[] rgb, double seconds)
        {
            _msAcc += seconds * 1000.0; int ms = Math.Max(1, (int)Math.Round(_msAcc)); _msAcc -= ms;
            bool key = _prev == null || (KeyEvery > 0 && _n % KeyEvery == 0);
            _n++;
            if (key)
            {
                _prev = (byte[])rgb.Clone();
                var full = new byte[_w * _h * 4];
                for (int i = 0, j = 0; i < rgb.Length; i += 3, j += 4) { full[j] = rgb[i]; full[j + 1] = rgb[i + 1]; full[j + 2] = rgb[i + 2]; full[j + 3] = 255; }
                return (0, 0, _w, _h, ms, false, full, true);
            }
            var mask = new bool[_w * _h];
            if (!ChangedRect(rgb, _prev, _w, _h, Threshold, out int x0, out int y0, out int x1, out int y1, mask)) { x0 = y0 = 0; x1 = y1 = 1; }
            x0 &= ~1; y0 &= ~1;   // ANMF offsets are stored halved
            int rw = Math.Min(_w - x0, x1 - x0 + 1), rh = Math.Min(_h - y0, y1 - y0 + 1);
            var px = new byte[rw * rh * 4];
            for (int y = 0; y < rh; y++) for (int x = 0; x < rw; x++)
            {
                int p = (y + y0) * _w + x + x0, i = p * 3, o = (y * rw + x) * 4;
                if (mask[p]) { px[o] = rgb[i]; px[o + 1] = rgb[i + 1]; px[o + 2] = rgb[i + 2]; px[o + 3] = 255; _prev[i] = rgb[i]; _prev[i + 1] = rgb[i + 1]; _prev[i + 2] = rgb[i + 2]; }
            }
            return (x0, y0, rw, rh, ms, true, px, false);
        }

        public byte[] Encode(int w, int h, byte[] rgba, bool key)
        {
            using var img = Image.CreateFromData(w, h, false, Image.Format.Rgba8, rgba);
            if (key) img.Convert(Image.Format.Rgb8);
            byte[] a = Mode != 1 ? img.SaveWebpToBuffer(true, Quality) : null;
            byte[] b = Mode != 0 ? img.SaveWebpToBuffer(false, 1f) : null;
            return a == null ? b : b == null ? a : (a.Length <= b.Length ? a : b);
        }

        public void AddEncoded((int x, int y, int w, int h, int ms, bool blend, byte[] rgba, bool key) f, byte[] webp)
        {
            var data = Chunks(webp, out bool alpha);
            _alpha |= alpha || f.blend;
            _frames.Add((f.x, f.y, f.w, f.h, f.ms, f.blend, data));
            Bytes += data.Length + 24;
        }

        // a single-image WebP file without its RIFF header and VP8X chunk: the ALPH / VP8 / VP8L chunks an ANMF carries
        static byte[] Chunks(byte[] f, out bool alpha)
        {
            alpha = false;
            using var ms = new MemoryStream();
            int p = 12;
            while (p + 8 <= f.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(f, p, 4); int len = BitConverter.ToInt32(f, p + 4), full = 8 + len + (len & 1);
                if (id == "ALPH") alpha = true;
                if (id == "VP8L" && p + 12 < f.Length && ((f[p + 8 + 4] >> 4) & 1) == 1) alpha = true;   // VP8L header: alpha_is_used bit
                if (id != "VP8X") ms.Write(f, p, Math.Min(full, f.Length - p));
                p += full;
            }
            return ms.ToArray();
        }

        public byte[] Build()
        {
            using var o = new MemoryStream();
            void U32(uint v) { o.WriteByte((byte)v); o.WriteByte((byte)(v >> 8)); o.WriteByte((byte)(v >> 16)); o.WriteByte((byte)(v >> 24)); }
            void U24(int v) { o.WriteByte((byte)v); o.WriteByte((byte)(v >> 8)); o.WriteByte((byte)(v >> 16)); }
            void Id(string s) { foreach (char c in s) o.WriteByte((byte)c); }
            Id("RIFF"); U32(0); Id("WEBP");
            Id("VP8X"); U32(10); o.WriteByte((byte)(0x02 | (_alpha ? 0x10 : 0))); o.WriteByte(0); o.WriteByte(0); o.WriteByte(0); U24(_w - 1); U24(_h - 1);
            Id("ANIM"); U32(6); U32(0); o.WriteByte((byte)(_loop ? 0 : 1)); o.WriteByte(0);   // background, loop count (0 = forever)
            foreach (var f in _frames)
            {
                Id("ANMF"); U32((uint)(16 + f.data.Length));
                U24(f.x / 2); U24(f.y / 2); U24(f.w - 1); U24(f.h - 1); U24(Math.Min(f.ms, 0xFFFFFF));
                o.WriteByte((byte)(f.blend ? 0 : 0x02));   // bit 1 = do not blend (key frames); disposal: none
                o.Write(f.data);
                if ((f.data.Length & 1) == 1) o.WriteByte(0);
            }
            var b = o.ToArray();
            BitConverter.GetBytes((uint)(b.Length - 8)).CopyTo(b, 4);
            return b;
        }
    }
}
