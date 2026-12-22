using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace RustBuild;

// Crypto for the Rust Relay receiver (RelayRecv.cs): the server's key exchange is X25519 (RFC 7748) with the public keys
// Bech32-encoded (BIP-173, prefix "rk"), AES-256 key = SHA256(shared secret), packets AES-256-GCM (12-byte nonce, 16-byte tag).
// Also the profile secret store (RCON password, relay token): Windows DPAPI (current user), elsewhere AES-GCM with a random
// key file in the user data folder that only the user can read.
public static class RelayCrypto
{
    // ------------------------------------------------------------------ X25519 (RFC 7748 Montgomery ladder)
    static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
    static readonly BigInteger A24 = 121665;
    static BigInteger M(BigInteger x) { x %= P; return x.Sign < 0 ? x + P : x; }

    public static byte[] X25519(byte[] scalar, byte[] u)
    {
        if (scalar is not { Length: 32 } || u is not { Length: 32 }) throw new ArgumentException("X25519 keys are 32 bytes");
        var k = (byte[])scalar.Clone();
        k[0] &= 248; k[31] &= 127; k[31] |= 64;
        var ub = (byte[])u.Clone(); ub[31] &= 127;
        var kk = new BigInteger(k, isUnsigned: true, isBigEndian: false);
        var x1 = new BigInteger(ub, isUnsigned: true, isBigEndian: false) % P;
        BigInteger x2 = 1, z2 = 0, x3 = x1, z3 = 1; int swap = 0;
        for (int t = 254; t >= 0; t--)
        {
            int kt = (int)((kk >> t) & 1);
            swap ^= kt;
            if (swap != 0) { (x2, x3) = (x3, x2); (z2, z3) = (z3, z2); }
            swap = kt;
            var a = M(x2 + z2); var aa = M(a * a); var b = M(x2 - z2); var bb = M(b * b); var e = M(aa - bb);
            var c = M(x3 + z3); var d = M(x3 - z3); var da = M(d * a); var cb = M(c * b);
            x3 = M((da + cb) * (da + cb)); z3 = M(x1 * M((da - cb) * (da - cb)));
            x2 = M(aa * bb); z2 = M(e * M(aa + A24 * e));
        }
        if (swap != 0) { (x2, x3) = (x3, x2); (z2, z3) = (z3, z2); }
        var r = M(x2 * BigInteger.ModPow(z2, P - 2, P));
        var outb = new byte[32];
        var rb = r.ToByteArray(isUnsigned: true, isBigEndian: false);
        Array.Copy(rb, outb, Math.Min(32, rb.Length));
        return outb;
    }
    static readonly byte[] Base9 = Enumerable.Range(0, 32).Select(i => i == 0 ? (byte)9 : (byte)0).ToArray();
    public static (byte[] priv, byte[] pub) X25519KeyPair()
    {
        var priv = RandomNumberGenerator.GetBytes(32);
        return (priv, X25519(priv, Base9));
    }
    public static byte[] X25519Public(byte[] priv) => X25519(priv, Base9);

    // the relay's AES key: SHA256 of the shared secret (an all-zero secret = a bad peer key)
    public static byte[] RelayKey(byte[] myPriv, byte[] peerPub)
    {
        var s = X25519(myPriv, peerPub);
        try
        {
            if (s.All(x => x == 0)) throw new CryptographicException("the server's public key is not valid (shared secret is zero)");
            return SHA256.HashData(s);
        }
        finally { CryptographicOperations.ZeroMemory(s); }
    }

    // ------------------------------------------------------------------ Bech32 (BIP-173)
    const string Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    static readonly uint[] Gen = { 0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3 };
    static uint Polymod(ReadOnlySpan<byte> v)
    {
        uint c = 1;
        foreach (var b in v) { uint top = c >> 25; c = ((c & 0x1ffffff) << 5) ^ b; for (int i = 0; i < 5; i++) if (((top >> i) & 1) != 0) c ^= Gen[i]; }
        return c;
    }
    static byte[] HrpExpand(string hrp)
    {
        var r = new byte[hrp.Length * 2 + 1];
        for (int i = 0; i < hrp.Length; i++) { r[i] = (byte)(hrp[i] >> 5); r[i + hrp.Length + 1] = (byte)(hrp[i] & 31); }
        return r;
    }
    static byte[] Bits(ReadOnlySpan<byte> d, int from, int to, bool pad)
    {
        int acc = 0, bits = 0, max = (1 << to) - 1; var o = new System.Collections.Generic.List<byte>();
        foreach (var b in d)
        {
            if (b >> from != 0) throw new FormatException("bech32: value out of range");
            acc = (acc << from) | b; bits += from;
            while (bits >= to) { bits -= to; o.Add((byte)((acc >> bits) & max)); }
        }
        if (pad) { if (bits > 0) o.Add((byte)((acc << (to - bits)) & max)); }
        else if (bits >= from || ((acc << (to - bits)) & max) != 0) throw new FormatException("bech32: bad padding");
        return o.ToArray();
    }
    public static string BechEncode(string hrp, byte[] data)
    {
        var d5 = Bits(data, 8, 5, true);
        var chk = HrpExpand(hrp).Concat(d5).Concat(new byte[6]).ToArray();
        uint pm = Polymod(chk) ^ 1;
        var sb = new StringBuilder(hrp).Append('1');
        foreach (var b in d5) sb.Append(Charset[b]);
        for (int i = 0; i < 6; i++) sb.Append(Charset[(int)((pm >> (5 * (5 - i))) & 31)]);
        return sb.ToString();
    }
    public static byte[] BechDecode(string s, out string hrp)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length > 200) throw new FormatException("bech32: empty or too long");
        if (s.Any(char.IsUpper) && s.Any(char.IsLower)) throw new FormatException("bech32: mixed case");
        s = s.ToLowerInvariant();
        int sep = s.LastIndexOf('1');
        if (sep < 1 || sep + 7 > s.Length) throw new FormatException("bech32: no separator");
        hrp = s[..sep];
        var d = new byte[s.Length - sep - 1];
        for (int i = 0; i < d.Length; i++) { int v = Charset.IndexOf(s[sep + 1 + i]); if (v < 0) throw new FormatException("bech32: bad character"); d[i] = (byte)v; }
        if (Polymod(HrpExpand(hrp).Concat(d).ToArray()) != 1) throw new FormatException("bech32: bad checksum");
        return Bits(d.AsSpan(0, d.Length - 6), 5, 8, false);
    }

    // ------------------------------------------------------------------ AES-256-GCM (relay packets: type | nonce 12 | cipher | tag 16)
    public static bool GcmSupported => AesGcm.IsSupported;
    public static byte[] GcmOpen(byte[] key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> cipherAndTag)
    {
        if (cipherAndTag.Length < 16) throw new CryptographicException("encrypted packet too short");
        var pt = new byte[cipherAndTag.Length - 16];
        using var g = new AesGcm(key, 16);
        g.Decrypt(nonce, cipherAndTag[..^16], cipherAndTag[^16..], pt);
        return pt;
    }
    public static byte[] GcmSeal(byte[] key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plain)
    {
        var o = new byte[plain.Length + 16];
        using var g = new AesGcm(key, 16);
        g.Encrypt(nonce, plain, o.AsSpan(0, plain.Length), o.AsSpan(plain.Length));
        return o;
    }

    public static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static bool SameSecret(string a, string b)
    {
        if (a == null || b == null) return false;
        var x = SHA256.HashData(Encoding.UTF8.GetBytes(a)); var y = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(x, y);
    }

    // ------------------------------------------------------------------ secret store (profile passwords / tokens)
    [StructLayout(LayoutKind.Sequential)] struct Blob { public int Len; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref Blob dataIn, string desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob dataOut);
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref Blob dataIn, IntPtr desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob dataOut);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr h);

    static byte[] Dpapi(byte[] data, bool protect)
    {
        var h = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var i = new Blob { Len = data.Length, Data = h.AddrOfPinnedObject() }; var o = new Blob();
            bool ok = protect ? CryptProtectData(ref i, "Rust Build relay", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, ref o) : CryptUnprotectData(ref i, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, ref o);
            if (!ok) throw new CryptographicException($"Windows data protection failed ({Marshal.GetLastWin32Error()})");
            var r = new byte[o.Len]; Marshal.Copy(o.Data, r, 0, o.Len); LocalFree(o.Data);
            return r;
        }
        finally { h.Free(); }
    }

    // keyFile: path of the random key used where DPAPI is not available
    public static string Protect(string secret, string keyFile)
    {
        if (string.IsNullOrEmpty(secret)) return "";
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            if (OperatingSystem.IsWindows()) return "dpapi:" + Convert.ToBase64String(Dpapi(plain, true));
            var key = LocalKey(keyFile); var nonce = RandomNumberGenerator.GetBytes(12);
            return "aes:" + Convert.ToBase64String(nonce.Concat(GcmSeal(key, nonce, plain)).ToArray());
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public static string Unprotect(string stored, string keyFile)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try
        {
            if (stored.StartsWith("dpapi:")) return OperatingSystem.IsWindows() ? Encoding.UTF8.GetString(Dpapi(Convert.FromBase64String(stored[6..]), false)) : "";
            if (stored.StartsWith("aes:"))
            {
                var b = Convert.FromBase64String(stored[4..]);
                return Encoding.UTF8.GetString(GcmOpen(LocalKey(keyFile), b.AsSpan(0, 12), b.AsSpan(12)));
            }
        }
        catch { }
        return "";   // another user / machine, or a damaged entry: asked for again
    }
    static byte[] LocalKey(string path)
    {
        if (File.Exists(path)) { var k = File.ReadAllBytes(path); if (k.Length == 32) return k; }
        var nk = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        File.WriteAllBytes(path, nk);
        if (!OperatingSystem.IsWindows()) try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        return nk;
    }
}
