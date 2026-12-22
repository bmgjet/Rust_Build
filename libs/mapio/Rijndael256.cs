namespace RustBuild.MapIO;

// Rijndael with a 256-bit block and a 256-bit key (14 rounds), CBC + PKCS7. .NET's Aes / Rijndael classes only support the
// 128-bit AES block, so protected map data written with the 256-bit block needs this small software version.
public static class Rijndael256
{
    const int Nb = 8, Nk = 8, Nr = 14, Block = 32;
    static readonly byte[] S = new byte[256], Si = new byte[256], M9 = new byte[256], M11 = new byte[256], M13 = new byte[256], M14 = new byte[256];
    static readonly int[] Shift = { 0, 1, 3, 4 };   // row shifts for an 8-column state

    static Rijndael256()
    {
        byte p = 1, q = 1;
        do
        {
            p = (byte)(p ^ (p << 1) ^ ((p & 0x80) != 0 ? 0x1B : 0));
            q ^= (byte)(q << 1); q ^= (byte)(q << 2); q ^= (byte)(q << 4);
            if ((q & 0x80) != 0) q ^= 0x09;
            byte x = (byte)(q ^ Rol(q, 1) ^ Rol(q, 2) ^ Rol(q, 3) ^ Rol(q, 4) ^ 0x63);
            S[p] = x; Si[x] = p;
        } while (p != 1);
        S[0] = 0x63; Si[0x63] = 0;
        for (int i = 0; i < 256; i++) { M9[i] = Mul((byte)i, 9); M11[i] = Mul((byte)i, 11); M13[i] = Mul((byte)i, 13); M14[i] = Mul((byte)i, 14); }
    }
    static byte Rol(byte v, int n) => (byte)((v << n) | (v >> (8 - n)));
    static byte X2(byte v) => (byte)((v << 1) ^ ((v & 0x80) != 0 ? 0x1B : 0));
    static byte Mul(byte a, byte b) { byte r = 0; while (b != 0) { if ((b & 1) != 0) r ^= a; a = X2(a); b >>= 1; } return r; }

    static byte[] Expand(byte[] key)
    {
        if (key == null || key.Length != 32) throw new ArgumentException("key must be 32 bytes");
        var w = new byte[4 * Nb * (Nr + 1)];
        Buffer.BlockCopy(key, 0, w, 0, 32);
        byte rcon = 1;
        var t = new byte[4];
        for (int i = Nk; i < Nb * (Nr + 1); i++)
        {
            for (int k = 0; k < 4; k++) t[k] = w[(i - 1) * 4 + k];
            if (i % Nk == 0)
            {
                byte f = t[0]; t[0] = (byte)(S[t[1]] ^ rcon); t[1] = S[t[2]]; t[2] = S[t[3]]; t[3] = S[f];
                rcon = X2(rcon);
            }
            else if (i % Nk == 4) for (int k = 0; k < 4; k++) t[k] = S[t[k]];
            for (int k = 0; k < 4; k++) w[i * 4 + k] = (byte)(w[(i - Nk) * 4 + k] ^ t[k]);
        }
        return w;
    }

    // state s[c * 4 + r] = byte c*4+r of the block (column-major, like the input order)
    static void AddKey(byte[] s, byte[] w, int round) { int o = round * Block; for (int i = 0; i < Block; i++) s[i] ^= w[o + i]; }

    static void EncryptBlock(byte[] s, byte[] w, byte[] tmp)
    {
        AddKey(s, w, 0);
        for (int round = 1; round <= Nr; round++)
        {
            for (int i = 0; i < Block; i++) s[i] = S[s[i]];
            for (int r = 1; r < 4; r++) { for (int c = 0; c < Nb; c++) tmp[c] = s[((c + Shift[r]) % Nb) * 4 + r]; for (int c = 0; c < Nb; c++) s[c * 4 + r] = tmp[c]; }
            if (round != Nr)
                for (int c = 0; c < Nb; c++)
                {
                    int o = c * 4; byte a0 = s[o], a1 = s[o + 1], a2 = s[o + 2], a3 = s[o + 3];
                    s[o] = (byte)(X2(a0) ^ X2(a1) ^ a1 ^ a2 ^ a3);
                    s[o + 1] = (byte)(a0 ^ X2(a1) ^ X2(a2) ^ a2 ^ a3);
                    s[o + 2] = (byte)(a0 ^ a1 ^ X2(a2) ^ X2(a3) ^ a3);
                    s[o + 3] = (byte)(X2(a0) ^ a0 ^ a1 ^ a2 ^ X2(a3));
                }
            AddKey(s, w, round);
        }
    }

    static void DecryptBlock(byte[] s, byte[] w, byte[] tmp)
    {
        AddKey(s, w, Nr);
        for (int round = Nr - 1; round >= 0; round--)
        {
            for (int r = 1; r < 4; r++) { for (int c = 0; c < Nb; c++) tmp[(c + Shift[r]) % Nb] = s[c * 4 + r]; for (int c = 0; c < Nb; c++) s[c * 4 + r] = tmp[c]; }
            for (int i = 0; i < Block; i++) s[i] = Si[s[i]];
            AddKey(s, w, round);
            if (round != 0)
                for (int c = 0; c < Nb; c++)
                {
                    int o = c * 4; byte a0 = s[o], a1 = s[o + 1], a2 = s[o + 2], a3 = s[o + 3];
                    s[o] = (byte)(M14[a0] ^ M11[a1] ^ M13[a2] ^ M9[a3]);
                    s[o + 1] = (byte)(M9[a0] ^ M14[a1] ^ M11[a2] ^ M13[a3]);
                    s[o + 2] = (byte)(M13[a0] ^ M9[a1] ^ M14[a2] ^ M11[a3]);
                    s[o + 3] = (byte)(M11[a0] ^ M13[a1] ^ M9[a2] ^ M14[a3]);
                }
        }
    }

    public static byte[] EncryptCbc(byte[] plain, byte[] key, byte[] iv)
    {
        if (iv == null || iv.Length != Block) throw new ArgumentException("iv must be 32 bytes");
        var w = Expand(key);
        int pad = Block - plain.Length % Block;
        var outp = new byte[plain.Length + pad];
        Buffer.BlockCopy(plain, 0, outp, 0, plain.Length);
        for (int i = plain.Length; i < outp.Length; i++) outp[i] = (byte)pad;
        var s = new byte[Block]; var tmp = new byte[Nb]; var prev = (byte[])iv.Clone();
        for (int o = 0; o < outp.Length; o += Block)
        {
            for (int i = 0; i < Block; i++) s[i] = (byte)(outp[o + i] ^ prev[i]);
            EncryptBlock(s, w, tmp);
            Buffer.BlockCopy(s, 0, outp, o, Block); Buffer.BlockCopy(s, 0, prev, 0, Block);
        }
        return outp;
    }

    // throws System.Security.Cryptography.CryptographicException on a bad length or padding (= wrong key)
    public static byte[] DecryptCbc(byte[] data, int offset, int count, byte[] key, byte[] iv)
    {
        if (iv == null || iv.Length != Block) throw new ArgumentException("iv must be 32 bytes");
        if (count <= 0 || count % Block != 0) throw new System.Security.Cryptography.CryptographicException("length is not a whole number of blocks");
        var w = Expand(key);
        var outp = new byte[count];
        var s = new byte[Block]; var tmp = new byte[Nb]; var prev = (byte[])iv.Clone(); var cur = new byte[Block];
        for (int o = 0; o < count; o += Block)
        {
            Buffer.BlockCopy(data, offset + o, s, 0, Block); Buffer.BlockCopy(s, 0, cur, 0, Block);
            DecryptBlock(s, w, tmp);
            for (int i = 0; i < Block; i++) outp[o + i] = (byte)(s[i] ^ prev[i]);
            Buffer.BlockCopy(cur, 0, prev, 0, Block);
        }
        int pad = outp[count - 1];
        if (pad < 1 || pad > Block) throw new System.Security.Cryptography.CryptographicException("bad padding");
        for (int i = count - pad; i < count; i++) if (outp[i] != pad) throw new System.Security.Cryptography.CryptographicException("bad padding");
        var r = new byte[count - pad];
        Buffer.BlockCopy(outp, 0, r, 0, r.Length);
        return r;
    }
}
