using System;
using System.Security.Cryptography;
using System.Text;

namespace RustBuild.MapIO
{
    /// <summary>
    /// Entity-blob name crypto used by map files (AES-CBC, PBKDF2-SHA1 key derived from the prefab count).
    /// Entity blobs (loot/vending/IO/oceanpath/apcpath/vehicle/npc/anchorpath/customprefab) are
    /// stored as MapData whose NAME is AES(UTF16(identifier)) base64, with the key derived from the
    /// prefab COUNT at save time. So the name changes whenever prefabs.Count changes — a faithful
    /// editor must re-encrypt blob names with the new count on save, or the entities are orphaned
    /// on reload (they are looked up by a name computed from the loaded prefabs.Count).
    /// Verified against real maps: PBKDF2-SHA1, 1000 iterations, salt "Ivan Medvedev", key 32B, IV 16B,
    /// AES-CBC/PKCS7, plaintext UTF16 (Encoding.Unicode), output base64.
    /// </summary>
    public static class BlobCrypto
    {
        static readonly byte[] Salt = { 73, 118, 97, 110, 32, 77, 101, 100, 118, 101, 100, 101, 118 }; // "Ivan Medvedev"

        static Aes MakeAes(int count)
        {
            using var kdf = new Rfc2898DeriveBytes(count.ToString(), Salt, 1000, HashAlgorithmName.SHA1);
            var aes = Aes.Create();
            aes.Key = kdf.GetBytes(32);
            aes.IV = kdf.GetBytes(16);
            return aes; // CBC + PKCS7 padding are the defaults
        }

        /// <summary>Encrypt an identifier string into the base64 blob name for a given prefab count.</summary>
        public static string EncryptName(string identifier, int count)
        {
            byte[] bytes = Encoding.Unicode.GetBytes(identifier);
            using var aes = MakeAes(count);
            using var enc = aes.CreateEncryptor();
            return Convert.ToBase64String(enc.TransformFinalBlock(bytes, 0, bytes.Length));
        }

        /// <summary>
        /// Decrypt a base64 blob name back to its identifier, given the prefab count it was named with.
        /// Returns null if <paramref name="name"/> is not base64 or does not decrypt to valid UTF16
        /// (i.e. it is a plain blob name like "height"/"splat", or was named with a different count).
        /// </summary>
        public static string DecryptName(string name, int count)
        {
            if (string.IsNullOrEmpty(name)) return null;
            byte[] cipher;
            try { cipher = Convert.FromBase64String(name); }
            catch { return null; }
            if (cipher.Length == 0 || cipher.Length % 16 != 0) return null;
            try
            {
                using var aes = MakeAes(count);
                using var dec = aes.CreateDecryptor();
                byte[] plain = dec.TransformFinalBlock(cipher, 0, cipher.Length);
                // Validate strict UTF16 round-trip (wrong key → garbage → mismatch or invalid).
                string s = Encoding.Unicode.GetString(plain);
                byte[] re = Encoding.Unicode.GetBytes(s);
                if (re.Length != plain.Length) return null;
                for (int i = 0; i < re.Length; i++) if (re[i] != plain[i]) return null;
                // Identifiers are short printable ASCII-ish tokens.
                foreach (char c in s) if (c < 32 || c > 126) return null;
                return s;
            }
            catch { return null; }
        }

        /// <summary>
        /// Re-encrypt every entity-blob MapData name from oldCount to newCount, preserving data.
        /// Plain-named blobs (height/terrain/splat/alpha/biome/topology/water/buildingblocks) pass through.
        /// </summary>
        public static System.Collections.Generic.List<MapData> RenameBlobs(
            System.Collections.Generic.IEnumerable<MapData> maps, int oldCount, int newCount)
        {
            var outMaps = new System.Collections.Generic.List<MapData>();
            foreach (var m in maps)
            {
                string id = DecryptName(m.name, oldCount);
                if (id == null) { outMaps.Add(m); continue; }
                outMaps.Add(new MapData { name = EncryptName(id, newCount), data = m.data });
            }
            return outMaps;
        }

        /// <summary>
        /// Rust Build before 1.0.0 named the entity blobs of maps with a protected data block for more prefabs than the file
        /// has (the block holds the others), so the map password was not found. Finds that count and names them for the file's.
        /// </summary>
        public static void FixNames(WorldData w)
        {
            int n = w?.prefabs?.Count ?? 0;
            if (w?.maps == null || n == 0) return;
            string probe = null;
            foreach (var m in w.maps)
            {
                if (m?.name == null || m.name.Length < 24) continue;
                byte[] raw;
                try { raw = Convert.FromBase64String(m.name); } catch { continue; }
                if (raw.Length == 0 || raw.Length % 16 != 0) continue;
                if (DecryptName(m.name, n) != null) return;   // named for this file
                probe ??= m.name;
            }
            if (probe == null) return;
            for (int c = n + 1; c <= n + 3000; c++)
            {
                if (DecryptName(probe, c) == null) continue;
                w.maps = RenameBlobs(w.maps, c, n);
                return;
            }
        }
    }
}
