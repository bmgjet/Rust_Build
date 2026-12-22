using System;
using System.Collections.Generic;
using System.Text;

namespace RustBuild;

// Small QR code encoder for the Remote Control address (byte mode, error correction level M, versions 1-10 = up to 213
// bytes). Follows the QR standard step by step: data bits, Reed-Solomon blocks, interleave, function patterns, zig-zag
// placement, lowest-penalty mask, format / version bits.
public static class RemoteControlQr
{
    static readonly int[] EccPerBlock = { 0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26 };
    static readonly int[] Blocks = { 0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5 };

    static int RawModules(int v)
    {
        int r = (16 * v + 128) * v + 64;
        if (v >= 2) { int na = v / 7 + 2; r -= (25 * na - 10) * na - 55; if (v >= 7) r -= 36; }
        return r;
    }
    static int DataCodewords(int v) => RawModules(v) / 8 - EccPerBlock[v] * Blocks[v];

    // Returns modules[y, x] (true = dark), or null when the text is too long.
    public static bool[,] Encode(string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text ?? "");
        int ver = 1;
        while (ver <= 10 && 4 + (ver < 10 ? 8 : 16) + data.Length * 8 > DataCodewords(ver) * 8) ver++;
        if (ver > 10) return null;
        int cap = DataCodewords(ver) * 8;
        var bits = new List<bool>();
        void Put(int val, int n) { for (int i = n - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0); }
        Put(4, 4); Put(data.Length, ver < 10 ? 8 : 16);
        foreach (var b in data) Put(b, 8);
        Put(0, Math.Min(4, cap - bits.Count));
        Put(0, (8 - bits.Count % 8) % 8);
        for (int pad = 0xEC; bits.Count < cap; pad ^= 0xEC ^ 0x11) Put(pad, 8);
        var cw = new byte[bits.Count / 8];
        for (int i = 0; i < bits.Count; i++) if (bits[i]) cw[i >> 3] |= (byte)(0x80 >> (i & 7));
        byte[] all = Interleave(cw, ver);

        int size = ver * 4 + 17;
        var m = new bool[size, size]; var fn = new bool[size, size];
        void F(int x, int y, bool d) { m[y, x] = d; fn[y, x] = true; }
        for (int i = 0; i < size; i++) { F(6, i, i % 2 == 0); F(i, 6, i % 2 == 0); }
        foreach (var (cx, cy) in new[] { (3, 3), (size - 4, 3), (3, size - 4) })
            for (int dy = -4; dy <= 4; dy++) for (int dx = -4; dx <= 4; dx++)
            {
                int x = cx + dx, y = cy + dy; if (x < 0 || y < 0 || x >= size || y >= size) continue;
                int d = Math.Max(Math.Abs(dx), Math.Abs(dy)); F(x, y, d != 2 && d != 4);
            }
        if (ver > 1)
        {
            int na = ver / 7 + 2, step = (ver * 4 + na * 2 + 1) / (na * 2 - 2) * 2;
            var pos = new int[na]; pos[0] = 6;
            for (int i = na - 1, p = size - 7; i >= 1; i--, p -= step) pos[i] = p;
            for (int i = 0; i < na; i++) for (int j = 0; j < na; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == na - 1) || (i == na - 1 && j == 0)) continue;
                for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++) F(pos[i] + dx, pos[j] + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
        }
        DrawFormat(m, fn, size, 0);   // reserve the format areas
        if (ver >= 7)
        {
            int rem = ver; for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            int vb = ver << 12 | rem;
            for (int i = 0; i < 18; i++) { bool d = ((vb >> i) & 1) != 0; int a = size - 11 + i % 3, b = i / 3; F(a, b, d); F(b, a, d); }
        }
        int k = 0;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j; bool up = ((right + 1) & 2) == 0; int y = up ? size - 1 - vert : vert;
                    if (fn[y, x] || k >= all.Length * 8) continue;
                    m[y, x] = ((all[k >> 3] >> (7 - (k & 7))) & 1) != 0; k++;
                }
        }
        int best = 0; long bestP = long.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            ApplyMask(m, fn, size, mask); DrawFormat(m, fn, size, mask);
            long p = Penalty(m, size);
            if (p < bestP) { bestP = p; best = mask; }
            ApplyMask(m, fn, size, mask);
        }
        ApplyMask(m, fn, size, best); DrawFormat(m, fn, size, best);
        return m;
    }

    static byte[] Interleave(byte[] data, int ver)
    {
        int nb = Blocks[ver], ecl = EccPerBlock[ver], raw = RawModules(ver) / 8;
        int nShort = nb - raw % nb, shortLen = raw / nb;
        var div = RsDivisor(ecl);
        var blocks = new List<byte[]>();
        for (int i = 0, k = 0; i < nb; i++)
        {
            int len = shortLen - ecl + (i < nShort ? 0 : 1);
            var dat = new byte[len]; Array.Copy(data, k, dat, 0, len); k += len;
            var ecc = RsRemainder(dat, div);
            var blk = new byte[shortLen + 1];
            Array.Copy(dat, blk, len);
            Array.Copy(ecc, 0, blk, shortLen + 1 - ecl, ecl);
            blocks.Add(blk);
        }
        var res = new List<byte>();
        for (int i = 0; i < shortLen + 1; i++)
            for (int j = 0; j < nb; j++)
                if (i != shortLen - ecl || j >= nShort) res.Add(blocks[j][i]);
        return res.ToArray();
    }

    static byte Mul(int x, int y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--) { z = (z << 1) ^ ((z >> 7) * 0x11D); z ^= ((y >> i) & 1) * x; }
        return (byte)z;
    }
    static byte[] RsDivisor(int deg)
    {
        var r = new byte[deg]; r[deg - 1] = 1; int root = 1;
        for (int i = 0; i < deg; i++)
        {
            for (int j = 0; j < deg; j++) { r[j] = Mul(r[j], root); if (j + 1 < deg) r[j] ^= r[j + 1]; }
            root = Mul(root, 2);
        }
        return r;
    }
    static byte[] RsRemainder(byte[] data, byte[] div)
    {
        var r = new byte[div.Length];
        foreach (var b in data)
        {
            int f = b ^ r[0];
            Array.Copy(r, 1, r, 0, r.Length - 1); r[^1] = 0;
            for (int i = 0; i < r.Length; i++) r[i] ^= Mul(div[i], f);
        }
        return r;
    }

    static void ApplyMask(bool[,] m, bool[,] fn, int size, int mask)
    {
        for (int y = 0; y < size; y++) for (int x = 0; x < size; x++)
        {
            if (fn[y, x]) continue;
            bool inv = mask switch
            {
                0 => (x + y) % 2 == 0, 1 => y % 2 == 0, 2 => x % 3 == 0, 3 => (x + y) % 3 == 0,
                4 => (x / 3 + y / 2) % 2 == 0, 5 => x * y % 2 + x * y % 3 == 0, 6 => (x * y % 2 + x * y % 3) % 2 == 0,
                _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
            };
            if (inv) m[y, x] = !m[y, x];
        }
    }

    static void DrawFormat(bool[,] m, bool[,] fn, int size, int mask)
    {
        int data = (0 << 3) | mask;   // level M = 00
        int rem = data; for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = (data << 10 | rem) ^ 0x5412;
        bool B(int i) => ((bits >> i) & 1) != 0;
        void F(int x, int y, bool d) { m[y, x] = d; fn[y, x] = true; }
        for (int i = 0; i <= 5; i++) F(8, i, B(i));
        F(8, 7, B(6)); F(8, 8, B(7)); F(7, 8, B(8));
        for (int i = 9; i < 15; i++) F(14 - i, 8, B(i));
        for (int i = 0; i < 8; i++) F(size - 1 - i, 8, B(i));
        for (int i = 8; i < 15; i++) F(8, size - 15 + i, B(i));
        F(8, size - 8, true);
    }

    static long Penalty(bool[,] m, int size)
    {
        long p = 0; int dark = 0;
        for (int pass = 0; pass < 2; pass++)
            for (int a = 0; a < size; a++)
            {
                int run = 1;
                for (int b = 1; b <= size; b++)
                {
                    bool same = b < size && (pass == 0 ? m[a, b] == m[a, b - 1] : m[b, a] == m[b - 1, a]);
                    if (same) run++;
                    else { if (run >= 5) p += 3 + run - 5; run = 1; }
                }
            }
        for (int y = 0; y < size; y++) for (int x = 0; x < size; x++)
        {
            if (m[y, x]) dark++;
            if (x + 1 < size && y + 1 < size && m[y, x] == m[y, x + 1] && m[y, x] == m[y + 1, x] && m[y, x] == m[y + 1, x + 1]) p += 3;
        }
        int total = size * size;
        p += (Math.Abs(dark * 20 - total * 10) + total - 1) / total * 10 - 10;
        return p;
    }
}
