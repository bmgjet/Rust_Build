using System.Security.Cryptography;
using System.Text;
using ProtoBuf;

namespace RustBuild.MapIO;

// Protected map data written by the other editor: one extra map blob (ProtectedData.BlockName) holding a protobuf container
// {1 size, 2 terrain res, 3 texture res, 4 repeated {1 name, 2 data}}. Named blocks inside: entities and worldPrefabs (JSON),
// lootprofiles / vendingprofiles / loadoutprofiles / ServerPaths / CustomTopologyLayer (protobuf), tropical (1 byte) and
// validator. Unprotected: validator = ASCII "validator", every block plain. Protected: validator = EncryptBytes("validator"),
// the two JSON blocks = EncryptJson, every other block = EncryptBytes. A password is right when the validator decrypts to
// "validator" (bad padding = wrong).
//   EncryptBytes: AES-256-CBC PKCS7, key = SHA256(UTF8(password)), random 16-byte IV in front.
//   EncryptJson: Rijndael 256-bit block CBC PKCS7, key = PBKDF2-SHA1(password, 32-byte salt, 1000).GetBytes(32), 32-byte IV;
//                ASCII(Base64(salt | iv | ciphertext)).
[ProtoContract]
public class ProtectedEntry
{
    [ProtoMember(1)] public string name;
    [ProtoMember(2)] public byte[] data = Array.Empty<byte>();
}

[ProtoContract]
public class ProtectedContainer
{
    [ProtoMember(1)] public uint size = 4000u;
    [ProtoMember(2)] public uint terrainRes;
    [ProtoMember(3)] public uint textureRes;
    [ProtoMember(4)] public List<ProtectedEntry> entries = new();
}

public static class ProtectedData
{
    // the blob's name in the map file
    public static readonly string BlockName = Encoding.ASCII.GetString(new byte[] { 114, 117, 115, 116, 101, 100, 105, 116 });
    public const string Validator = "validator", Entities = "entities", WorldPrefabs = "worldPrefabs", LootProfiles = "lootprofiles",
        VendingProfiles = "vendingprofiles", LoadoutProfiles = "loadoutprofiles", ServerPaths = "ServerPaths",
        CustomTopology = "CustomTopologyLayer", Tropical = "tropical";
    public static bool IsJsonBlock(string name) => name == Entities || name == WorldPrefabs;

    public static MapData FindBlob(WorldData w) => w?.maps?.FirstOrDefault(m => m != null && m.name == BlockName && m.data != null);

    public static ProtectedContainer Parse(byte[] blob)
    {
        using var ms = new MemoryStream(blob, false);
        MapProto.Warm(); var c = Serializer.Deserialize<ProtectedContainer>(ms);
        c.entries ??= new();
        c.entries.RemoveAll(e => e == null || e.name == null);
        foreach (var e in c.entries) e.data ??= Array.Empty<byte>();
        return c;
    }
    public static byte[] Serialize(ProtectedContainer c)
    {
        using var ms = new MemoryStream();
        MapProto.Warm(); Serializer.Serialize(ms, c);
        return ms.ToArray();
    }

    static byte[] Get(ProtectedContainer c, string name) => c.entries.LastOrDefault(e => e.name == name)?.data;
    public static bool HasValidator(ProtectedContainer c) => Get(c, Validator) != null;
    public static bool IsLocked(ProtectedContainer c) { var v = Get(c, Validator); return v != null && Encoding.ASCII.GetString(v) != Validator; }

    public static bool CheckPassword(ProtectedContainer c, string password)
    {
        var v = Get(c, Validator);
        if (v == null || string.IsNullOrEmpty(password)) return false;
        try { return Encoding.ASCII.GetString(DecryptBytes(v, password)) == Validator; }
        catch (Exception ex) when (ex is CryptographicException || ex is ArgumentException) { return false; }
    }

    // Plain copy of every block (in file order). Locked containers need the right password (throws on a wrong one).
    public static List<ProtectedEntry> Decrypt(ProtectedContainer c, string password)
    {
        bool locked = IsLocked(c);
        if (locked && !CheckPassword(c, password)) throw new CryptographicException("wrong password");
        var r = new List<ProtectedEntry>(c.entries.Count);
        foreach (var e in c.entries)
        {
            byte[] d = !locked ? e.data : IsJsonBlock(e.name) ? DecryptJson(e.data, password) : DecryptBytes(e.data, password);
            r.Add(new ProtectedEntry { name = e.name, data = locked && e.name == Validator ? Encoding.ASCII.GetBytes(Validator) : d });
        }
        return r;
    }

    // Container from plain blocks; password null / empty = unprotected. A validator block is added (first) when missing.
    public static ProtectedContainer Build(IEnumerable<ProtectedEntry> plain, string password, uint size, uint terrainRes, uint textureRes)
    {
        var c = new ProtectedContainer { size = size, terrainRes = terrainRes, textureRes = textureRes };
        bool prot = !string.IsNullOrEmpty(password);
        var list = plain.Where(e => e?.name != null).ToList();
        if (!list.Any(e => e.name == Validator)) list.Insert(0, new ProtectedEntry { name = Validator });
        foreach (var e in list)
        {
            byte[] d = e.name == Validator ? Encoding.ASCII.GetBytes(Validator) : e.data ?? Array.Empty<byte>();
            if (prot) d = IsJsonBlock(e.name) ? EncryptJson(d, password) : EncryptBytes(d, password);
            c.entries.Add(new ProtectedEntry { name = e.name, data = d });
        }
        return c;
    }

    public static byte[] EncryptBytes(byte[] plain, string password)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
        aes.Key = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        aes.GenerateIV();
        using var enc = aes.CreateEncryptor();
        var ct = enc.TransformFinalBlock(plain, 0, plain.Length);
        var r = new byte[16 + ct.Length];
        Buffer.BlockCopy(aes.IV, 0, r, 0, 16); Buffer.BlockCopy(ct, 0, r, 16, ct.Length);
        return r;
    }
    public static byte[] DecryptBytes(byte[] data, string password)
    {
        if (data == null || data.Length < 16) throw new ArgumentException("block is shorter than its IV");
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
        aes.Key = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        aes.IV = data.AsSpan(0, 16).ToArray();
        using var dec = aes.CreateDecryptor();
        return dec.TransformFinalBlock(data, 16, data.Length - 16);
    }

    static byte[] JsonKey(string password, byte[] salt)
    {
        using var kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(password), salt, 1000, HashAlgorithmName.SHA1);
        return kdf.GetBytes(32);
    }
    public static byte[] EncryptJson(byte[] plain, string password) => EncryptJson(plain, password, RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
    public static byte[] EncryptJson(byte[] plain, string password, byte[] salt, byte[] iv)
    {
        var ct = Rijndael256.EncryptCbc(plain, JsonKey(password, salt), iv);
        var blob = new byte[64 + ct.Length];
        Buffer.BlockCopy(salt, 0, blob, 0, 32); Buffer.BlockCopy(iv, 0, blob, 32, 32); Buffer.BlockCopy(ct, 0, blob, 64, ct.Length);
        return Encoding.ASCII.GetBytes(Convert.ToBase64String(blob));
    }
    public static byte[] DecryptJson(byte[] data, string password)
    {
        byte[] blob;
        try { blob = Convert.FromBase64String(Encoding.ASCII.GetString(data)); }
        catch (FormatException) { throw new ArgumentException("block is not base64"); }
        if (blob.Length < 64) throw new ArgumentException("block is shorter than its salt and IV");
        var salt = blob.AsSpan(0, 32).ToArray(); var iv = blob.AsSpan(32, 32).ToArray();
        return Rijndael256.DecryptCbc(blob, 64, blob.Length - 64, JsonKey(password, salt), iv);
    }
}
