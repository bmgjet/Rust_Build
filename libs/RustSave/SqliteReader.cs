using System.Buffers.Binary;
using System.Text;

namespace RustBuild.Save;

// Read-only SQLite 3 reader for the server's small side databases (player.identities, sv.files, player.states …):
// rowid tables only, with the -wal file applied (the newest committed frame of each page wins; frames past the last
// valid commit are ignored). The files are read into memory; nothing is ever written or locked.
public sealed class SqliteReader
{
    readonly byte[] _db; readonly int _pageSize, _usable;
    readonly Dictionary<uint, (byte[] buf, int off)> _wal = new();
    public int WalFrames { get; private set; }

    public SqliteReader(string path)
    {
        _db = ReadShared(path);
        if (_db.Length < 100 || Encoding.ASCII.GetString(_db, 0, 15) != "SQLite format 3") throw new FormatException("not an SQLite 3 database");
        int ps = BinaryPrimitives.ReadUInt16BigEndian(_db.AsSpan(16)); _pageSize = ps == 1 ? 65536 : ps;
        _usable = _pageSize - _db[20];
        if (File.Exists(path + "-wal")) LoadWal(ReadShared(path + "-wal"));
    }

    static byte[] ReadShared(string p)
    {
        using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var b = new byte[fs.Length]; int n = 0; while (n < b.Length) { int r = fs.Read(b, n, b.Length - n); if (r <= 0) break; n += r; }
        return b;
    }

    void LoadWal(byte[] w)
    {
        if (w.Length < 32) return;
        uint magic = BinaryPrimitives.ReadUInt32BigEndian(w);
        if (magic != 0x377f0682 && magic != 0x377f0683) return;
        bool be = magic == 0x377f0683;
        int ps = (int)BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(8));
        if (ps != _pageSize) return;
        uint salt1 = BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(16)), salt2 = BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(20));
        uint s1 = 0, s2 = 0;
        Checksum(w, 0, 24, be, ref s1, ref s2);
        if (s1 != BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(24)) || s2 != BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(28))) return;
        var pending = new List<(uint pg, int off)>();
        for (int f = 32; f + 24 + ps <= w.Length; f += 24 + ps)
        {
            uint pg = BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(f)), commit = BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(f + 4));
            if (BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(f + 8)) != salt1 || BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(f + 12)) != salt2) break;
            Checksum(w, f, 8, be, ref s1, ref s2); Checksum(w, f + 24, ps, be, ref s1, ref s2);
            if (s1 != BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(f + 16)) || s2 != BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(f + 20))) break;
            pending.Add((pg, f + 24));
            if (commit != 0) { foreach (var (p, o) in pending) _wal[p] = (w, o); WalFrames += pending.Count; pending.Clear(); }
        }
    }

    static void Checksum(byte[] b, int off, int len, bool be, ref uint s1, ref uint s2)
    {
        for (int i = off; i < off + len; i += 8)
        {
            uint x0 = be ? BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(i)) : BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i));
            uint x1 = be ? BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(i + 4)) : BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i + 4));
            s1 += x0 + s2; s2 += x1 + s1;
        }
    }

    (byte[] buf, int off) Page(uint n)
    {
        if (_wal.TryGetValue(n, out var p)) return p;
        long o = (long)(n - 1) * _pageSize;
        if (n == 0 || o + _pageSize > _db.Length) throw new FormatException($"page {n} past the end");
        return (_db, (int)o);
    }

    static long Varint(byte[] b, ref int i)
    {
        long v = 0;
        for (int k = 0; k < 8; k++) { byte c = b[i++]; v = (v << 7) | (long)(c & 0x7F); if (c < 0x80) return v; }
        return (v << 8) | b[i++];
    }

    // Every row of a rowid table: (rowid, column values: null / long / double / string / byte[]).
    public IEnumerable<(long rowid, object[] cols)> Rows(string table)
    {
        uint root = 0;
        foreach (var (_, c) in Walk(1)) if (c.Length >= 5 && c[0] as string == "table" && string.Equals(c[1] as string, table, StringComparison.OrdinalIgnoreCase)) root = (uint)(long)c[3];
        if (root == 0) yield break;
        foreach (var r in Walk(root)) yield return r;
    }

    public List<string> Tables() => Walk(1).Where(r => r.cols.Length >= 5 && r.cols[0] as string == "table").Select(r => r.cols[1] as string).ToList();

    IEnumerable<(long rowid, object[] cols)> Walk(uint pageNo, int depth = 0)
    {
        if (depth > 32) yield break;
        var (b, po) = Page(pageNo);
        int h = po + (pageNo == 1 ? 100 : 0);
        byte type = b[h];
        int cells = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(h + 3));
        int ptrs = h + (type == 0x05 ? 12 : 8);
        if (type == 0x05)
        {
            for (int k = 0; k < cells; k++)
            {
                int c = po + BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(ptrs + 2 * k));
                foreach (var r in Walk(BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(c)), depth + 1)) yield return r;
            }
            foreach (var r in Walk(BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(h + 8)), depth + 1)) yield return r;
            yield break;
        }
        if (type != 0x0D) yield break;   // index / WITHOUT ROWID pages are not read
        for (int k = 0; k < cells; k++)
        {
            int c = po + BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(ptrs + 2 * k));
            long plen = Varint(b, ref c); long rowid = Varint(b, ref c);
            yield return (rowid, Record(Payload(b, c, (int)plen)));
        }
    }

    byte[] Payload(byte[] b, int c, int p)
    {
        int x = _usable - 35;
        if (p <= x) return b.AsSpan(c, p).ToArray();
        int m = (_usable - 12) * 32 / 255 - 23, kk = m + (p - m) % (_usable - 4), local = kk <= x ? kk : m;
        var outb = new byte[p];
        Array.Copy(b, c, outb, 0, local);
        int got = local; uint next = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(c + local));
        int guard = 0;
        while (got < p && next != 0 && guard++ < 1_000_000)
        {
            var (ob, oo) = Page(next);
            next = BinaryPrimitives.ReadUInt32BigEndian(ob.AsSpan(oo));
            int n = Math.Min(p - got, _usable - 4);
            Array.Copy(ob, oo + 4, outb, got, n); got += n;
        }
        return outb;
    }

    static object[] Record(byte[] r)
    {
        int i = 0; long hlen = Varint(r, ref i);
        var types = new List<long>();
        while (i < hlen) types.Add(Varint(r, ref i));
        int d = (int)hlen;
        var cols = new object[types.Count];
        for (int k = 0; k < types.Count; k++)
        {
            long t = types[k];
            switch (t)
            {
                case 0: cols[k] = null; break;
                case 1: cols[k] = (long)(sbyte)r[d]; d += 1; break;
                case 2: cols[k] = (long)BinaryPrimitives.ReadInt16BigEndian(r.AsSpan(d)); d += 2; break;
                case 3: cols[k] = (long)((r[d] << 16 | r[d + 1] << 8 | r[d + 2]) << 8 >> 8); d += 3; break;
                case 4: cols[k] = (long)BinaryPrimitives.ReadInt32BigEndian(r.AsSpan(d)); d += 4; break;
                case 5: { long v = 0; for (int q = 0; q < 6; q++) v = (v << 8) | r[d + q]; cols[k] = v << 16 >> 16; d += 6; break; }
                case 6: cols[k] = BinaryPrimitives.ReadInt64BigEndian(r.AsSpan(d)); d += 8; break;
                case 7: cols[k] = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(r.AsSpan(d))); d += 8; break;
                case 8: cols[k] = 0L; break;
                case 9: cols[k] = 1L; break;
                default:
                    int n = (int)((t - (t % 2 == 0 ? 12 : 13)) / 2);
                    cols[k] = t % 2 == 0 ? r.AsSpan(d, n).ToArray() : Encoding.UTF8.GetString(r, d, n);
                    d += n; break;
            }
        }
        return cols;
    }
}

// The server's side databases in its identity folder, next to the .sav (all optional, read-only):
//   player.identities.<n>.db  userid → last known name        player.states.<protocol>.db  PlayerState per userid
//   player.blueprints.<n>.db  PersistantPlayer (unlocked)      player.deaths.<n>.db          PlayerLifeStory of deaths
//   player.tokens.db          companion app tokens             relationship.<protocol>.db    team id counter
//   clans.<protocol>.db       clans, roles, members            sv.files.<protocol>.db        images / audio by entity id
public sealed class SaveServerData
{
    public string Folder;
    public readonly Dictionary<ulong, string> Names = new();
    public readonly Dictionary<ulong, byte[]> States = new(), Blueprints = new();
    public readonly List<(uint crc, ulong entity, int type, int part, byte[] data)> Files = new();
    public readonly List<string> Found = new(), Errors = new();

    static string Pick(string folder, string prefix) =>
        Directory.EnumerateFiles(folder, prefix + "*.db").Where(f => !f.EndsWith("-wal") && !f.EndsWith("-shm")).OrderByDescending(f => f.Length > 0 ? File.GetLastWriteTimeUtc(f) : DateTime.MinValue).FirstOrDefault();

    public static SaveServerData Load(string folder)
    {
        var d = new SaveServerData { Folder = folder };
        if (folder == null || !Directory.Exists(folder)) return d;
        void Each(string prefix, Action<SqliteReader> read)
        {
            var p = Pick(folder, prefix);
            if (p == null) return;
            try { var r = new SqliteReader(p); read(r); d.Found.Add(Path.GetFileName(p) + (r.WalFrames > 0 ? $" (+{r.WalFrames} wal pages)" : "")); }
            catch (Exception ex) { d.Errors.Add($"{Path.GetFileName(p)}: {ex.Message}"); }
        }
        static ulong U(object o) => o is long l ? (ulong)l : o is string s && ulong.TryParse(s, out var u) ? u : 0;
        Each("player.identities.", r => { foreach (var (_, c) in r.Rows("data")) if (c.Length >= 2 && U(c[0]) != 0) d.Names[U(c[0])] = c[1] as string; });
        Each("player.states.", r => { foreach (var (_, c) in r.Rows("data")) if (c.Length >= 2 && c[1] is byte[] b) d.States[U(c[0])] = b; });
        Each("player.blueprints.", r => { foreach (var (_, c) in r.Rows("data")) if (c.Length >= 2 && c[1] is byte[] b) d.Blueprints[U(c[0])] = b; });
        // data ( crc INTEGER PRIMARY KEY (= rowid), data BLOB, updated, entid, filetype, part )
        Each("sv.files.", r => { foreach (var (rowid, c) in r.Rows("data")) if (c.Length >= 6 && c[1] is byte[] b) d.Files.Add(((uint)(int)rowid, U(c[3]), (int)(c[4] as long? ?? 0), (int)(c[5] as long? ?? 0), b)); });
        return d;
    }

    public string NameOf(ulong id) => Names.TryGetValue(id, out var n) ? n : null;
    public PbMessage State(ulong id) => States.TryGetValue(id, out var b) ? PbMessage.Parse(b, 0, b.Length, SaveSchema.Find("PlayerState")) : null;
    public PbMessage BlueprintInfo(ulong id) => Blueprints.TryGetValue(id, out var b) ? PbMessage.Parse(b, 0, b.Length, SaveSchema.Find("PersistantPlayer")) : null;
    // FileStorage rows of an entity (signs: one per image part; crc = the sign's image id).
    public IEnumerable<(uint crc, int type, int part, byte[] data)> FilesOf(ulong entity) => Files.Where(f => f.entity == entity).OrderBy(f => f.part).Select(f => (f.crc, f.type, f.part, f.data));
}
