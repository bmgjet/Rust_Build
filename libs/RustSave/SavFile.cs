using System.Buffers.Binary;
using System.Text;

namespace RustBuild.Save;

// A Rust server save (<map>.<protocol>.sav), as SaveRestore.Save writes it (no compression):
//   "SAVR"  ['J' + BinaryWriter string: JSON SaveExtraData {WipeId, DiscoveredLivestockSpecials}]  ['D' + int32 unix time]
//   uint32 save version (Rust.Protocol.save; 289 on the current server — older versions only log a warning on load)
//   then until EOF: uint32 length + ProtoBuf.Entity (one per saved entity, BaseEntity.saveList order).
// The loader skips an entity whose uid is already used and a second player with the same userid.
public sealed class SavFile
{
    public const uint CurrentSaveVersion = 291;   // Rust.Protocol.save of the server this was built against
    public string Path;
    public byte[] Data;                 // the file as read (entity records point into it)
    public bool HasJson, HasDate;
    public string Json;                 // raw JSON text (written back unchanged unless WipeId is edited)
    public int Date;                    // unix seconds (SaveCreatedTime)
    public uint Version;
    public int HeaderLength;
    public readonly List<SaveEntity> Entities = new();
    public Func<uint, string> PrefabPath;   // prefab id -> path (the game's string pool); used by Classify
    readonly Dictionary<ulong, SaveEntity> _byUid = new();
    ulong _maxUid;

    public string WipeId
    {
        get
        {
            if (Json == null) return null;
            try { using var d = System.Text.Json.JsonDocument.Parse(Json); return d.RootElement.TryGetProperty("WipeId", out var w) ? w.GetString() : null; } catch { return null; }
        }
    }

    public static SavFile Load(string path) { var f = Parse(File.ReadAllBytes(path)); f.Path = path; return f; }

    public static SavFile Parse(byte[] d)
    {
        var f = new SavFile { Data = d };
        if (d.Length < 8 || d[0] != 'S' || d[1] != 'A' || d[2] != 'V' || d[3] != 'R') throw new FormatException("not a Rust server save (missing SAVR header)");
        int p = 4;
        if (p < d.Length && d[p] == 'J')
        {
            p++;
            int n = 0, s = 0;   // BinaryReader 7-bit length
            while (true) { byte c = d[p++]; n |= (c & 0x7F) << s; if (c < 0x80) break; s += 7; }
            f.Json = Encoding.UTF8.GetString(d, p, n); p += n; f.HasJson = true;
        }
        if (p < d.Length && d[p] == 'D') { p++; f.Date = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(p)); p += 4; f.HasDate = true; }
        f.Version = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p)); p += 4;
        f.HeaderLength = p;
        while (p < d.Length)
        {
            if (p + 4 > d.Length) throw new FormatException($"truncated entity length at {p}");
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p)); p += 4;
            if (len < 0 || p + len > d.Length) throw new FormatException($"entity record past the end of the file at {p}");
            var e = new SaveEntity(f, d, p, len, f.Entities.Count);
            f.Entities.Add(e);
            p += len;
        }
        f.Reindex();
        return f;
    }

    public void Reindex()
    {
        _byUid.Clear(); _maxUid = 0;
        foreach (var e in Entities)
        {
            if (e.Uid != 0) _byUid.TryAdd(e.Uid, e);
            if (e.Uid > _maxUid) _maxUid = e.Uid;
        }
        foreach (var e in Entities) { e.Parent = e.ParentUid != 0 && _byUid.TryGetValue(e.ParentUid, out var p) ? p : null; e.Children.Clear(); }
        foreach (var e in Entities) e.Parent?.Children.Add(e);
    }

    // Category + ownership of every entity (needs PrefabPath; re-run after edits that change owners / blocks).
    public void Classify()
    {
        foreach (var e in Entities) e.Category = SaveClassify.Category(e, PrefabPath?.Invoke(e.PrefabId));
        foreach (var e in Entities) e.Ownership = SaveClassify.Ownership(e, e.Category, x => x.Category);
        // held entities / sub-entities of items players carry or store (Item.heldEntity, instanceData.subEntity) belong to them
        foreach (var e in Entities)
        {
            if (e.Ownership != SaveOwnership.Player || e.Deleted) continue;
            foreach (var uid in SaveScan.ItemEntityRefs(e))
                if (ByUid(uid) is SaveEntity h && h.Ownership == SaveOwnership.World) { h.Ownership = SaveOwnership.Player; foreach (var c in h.Children) c.Ownership = SaveOwnership.Player; }
        }
    }

    public int[] CategoryCounts()
    {
        var c = new int[SaveClassify.CategoryCount];
        foreach (var e in Entities) if (!e.Deleted) c[(int)e.Category]++;
        return c;
    }

    public SaveEntity ByUid(ulong uid) => _byUid.TryGetValue(uid, out var e) ? e : null;

    public byte[] HeaderBytes()
    {
        using var ms = new MemoryStream();
        WriteHeader(ms);
        return ms.ToArray();
    }

    void WriteHeader(Stream o)
    {
        o.Write("SAVR"u8);
        if (HasJson)
        {
            o.WriteByte((byte)'J');
            var js = Encoding.UTF8.GetBytes(Json ?? "");
            uint n = (uint)js.Length;
            while (n >= 0x80) { o.WriteByte((byte)(n | 0x80)); n >>= 7; }
            o.WriteByte((byte)n);
            o.Write(js);
        }
        Span<byte> b = stackalloc byte[4];
        if (HasDate) { o.WriteByte((byte)'D'); BinaryPrimitives.WriteInt32LittleEndian(b, Date); o.Write(b); }
        BinaryPrimitives.WriteUInt32LittleEndian(b, Version); o.Write(b);
    }

    public void WriteTo(Stream o)
    {
        WriteHeader(o);
        Span<byte> b = stackalloc byte[4];
        foreach (var e in Entities)
        {
            if (e.Deleted) continue;
            if (!e.IsDirty) { BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)e.SrcLen); o.Write(b); o.Write(e.Src, e.SrcOff, e.SrcLen); continue; }
            var body = e.Tree.ToBytes();
            BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)body.Length); o.Write(b); o.Write(body);
        }
    }

    public byte[] ToBytes() { using var ms = new MemoryStream(Data.Length + 1024); WriteTo(ms); return ms.ToArray(); }

    // Writes to a temp file then replaces the target (the original is never half-written).
    public void Save(string path)
    {
        string tmp = path + ".tmp";
        using (var fs = File.Create(tmp)) WriteTo(fs);
        File.Move(tmp, path, true);
        Path = path;
    }

    public bool IsDirty => Entities.Any(e => e.IsDirty || e.Deleted || e.IsNew);
    public int Count => Entities.Count(e => !e.Deleted);

    // ---------------------------------------------------------------- edits
    // Every networkable / item / container uid shares the server's one counter (Net.sv.TakeUID); new ids go above them all.
    ulong _maxAnyUid;
    public ulong NewUid()
    {
        if (_maxAnyUid == 0) _maxAnyUid = Math.Max(_maxUid, SaveScan.MaxUid(this));
        return ++_maxAnyUid;
    }

    // Entity + its descendants marked deleted (undo: Restore with the same list).
    public List<SaveEntity> Delete(SaveEntity e)
    {
        var list = new List<SaveEntity>();
        void Walk(SaveEntity x) { if (x.Deleted) return; list.Add(x); foreach (var c in x.Children) Walk(c); }
        Walk(e);
        foreach (var x in list) x.Deleted = true;
        return list;
    }
    public void Restore(IEnumerable<SaveEntity> list) { foreach (var x in list) x.Deleted = false; }

    // Deep copy of an entity and its children with fresh uids (entity, item, container ids); appended at the end.
    public List<SaveEntity> Duplicate(SaveEntity e)
    {
        var map = new Dictionary<ulong, ulong>();
        var src = new List<SaveEntity>();
        void Walk(SaveEntity x) { if (x.Deleted) return; src.Add(x); foreach (var c in x.Children) Walk(c); }
        Walk(e);
        foreach (var x in src) map[x.Uid] = NewUid();
        var made = new List<SaveEntity>();
        foreach (var x in src)
        {
            var t = x.EnsureTree().Clone();
            SaveScan.RenumberIds(t, map, this);
            var n = SaveEntity.FromTree(this, t, Entities.Count);
            n.IsNew = true;
            Entities.Add(n); made.Add(n);
        }
        Reindex();
        return made;
    }

    // New entity from a tree or raw ProtoBuf.Entity bytes (e.g. taken from another save), appended at the end. Its uid is
    // kept: give it NewUid() first (SaveScan.RenumberIds) when it may clash with this file.
    public SaveEntity Add(PbMessage tree) { var n = SaveEntity.FromTree(this, tree, Entities.Count); n.IsNew = true; Entities.Add(n); Reindex(); _maxAnyUid = 0; return n; }
    public SaveEntity AddBytes(byte[] entityBytes) => Add(PbMessage.Parse(entityBytes, 0, entityBytes.Length, SaveSchema.Entity));

    // An empty save with this one's header (wipe id, date, version): fill it with Add.
    public SavFile EmptyCopy()
    {
        var f = new SavFile { HasJson = HasJson, Json = Json, HasDate = HasDate, Date = Date, Version = Version, PrefabPath = PrefabPath };
        f.Data = f.HeaderBytes(); f.HeaderLength = f.Data.Length;
        return f;
    }

    // Undo of Duplicate.
    public void RemoveNew(IEnumerable<SaveEntity> list) { var s = new HashSet<SaveEntity>(list); Entities.RemoveAll(s.Contains); for (int i = 0; i < Entities.Count; i++) Entities[i].Index = i; Reindex(); }
    public void ReAdd(IEnumerable<SaveEntity> list) { foreach (var e in list) if (!Entities.Contains(e)) { e.Index = Entities.Count; Entities.Add(e); } Reindex(); }
}
