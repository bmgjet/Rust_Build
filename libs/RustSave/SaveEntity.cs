using System.Buffers.Binary;
using System.Numerics;

namespace RustBuild.Save;

// One saved entity. Loading only reads a summary (ids, transform, owner, health…); the full protobuf tree (Tree) is parsed
// on first use and edits go into it. An entity whose tree is unchanged is written back from its original bytes.
// Transforms are Unity space: Pos local to the parent entity (or its bone), Rot = euler degrees (Quaternion.Euler).
public sealed class SaveEntity
{
    public readonly SavFile File;
    internal byte[] Src; internal int SrcOff, SrcLen;
    public int Index;
    PbMessage _tree;

    public ulong Uid; public uint PrefabId;
    public Vector3 Pos, Rot; public Vector3? Scale;
    public ulong ParentUid; public uint ParentBone;
    public int Flags; public ulong SkinId;
    public ulong OwnerId;               // ownerInfo.steamid (0 = none)
    public uint BuildingId;             // decayEntity.buildingID (0 = none)
    public int Grade = -1;              // buildingBlock.grade (-1 = not a block)
    public ulong UserId; public string PlayerName;   // basePlayer
    public ulong CorpsePlayerId;        // lootableCorpse.playerID
    public float Health = float.NaN, MaxHealth = float.NaN;   // baseCombat / resource / basePlayer
    public ushort[] Parts = Array.Empty<ushort>();   // top-level Entity fields present (component messages)
    public string ParseError;           // summary / tree could not be read: the entity is kept verbatim and is read-only

    public SaveEntity Parent; public readonly List<SaveEntity> Children = new();
    public bool Deleted, IsNew;
    public SaveCategory Category = SaveCategory.Other; public SaveOwnership Ownership;
    public string Path => File.PrefabPath?.Invoke(PrefabId);
    public object Tag;                  // free slot for the host (editor node / proxy)

    internal SaveEntity(SavFile f, byte[] b, int off, int len, int index) { File = f; Src = b; SrcOff = off; SrcLen = len; Index = index; ReadSummary(); }
    SaveEntity(SavFile f, int index) { File = f; Index = index; }

    internal static SaveEntity FromTree(SavFile f, PbMessage t, int index)
    {
        var e = new SaveEntity(f, index) { _tree = t };
        var b = t.ToBytes();
        e.Src = b; e.SrcOff = 0; e.SrcLen = b.Length;
        e.ReadSummary();
        e._tree = PbMessage.Parse(b, 0, b.Length, SaveSchema.Entity);
        e._tree.Changed = true;   // never written from Src: it is a new record
        return e;
    }

    public bool HasTree => _tree != null;
    public PbMessage Tree => EnsureTree();
    public PbMessage EnsureTree() => _tree ??= PbMessage.Parse(Src, SrcOff, SrcLen, SaveSchema.Entity);
    public bool IsDirty => IsNew || (_tree != null && _tree.IsDirty);
    public bool Has(int part) => Array.IndexOf(Parts, (ushort)part) >= 0;
    public bool Has(string part) { var d = SaveSchema.Entity[part]; return d != null && Has((int)d.Num); }
    public ReadOnlySpan<byte> OriginalBytes => new(Src, SrcOff, SrcLen);
    public bool IsPlayer => Has(3);
    public bool IsBlock => Grade >= 0;
    public SaveEntity Root { get { var r = this; int g = 0; while (r.Parent != null && g++ < 64) r = r.Parent; return r; } }

    // Current encoding (edited tree or the original bytes) and its inverse, for undo snapshots: restoring the original
    // bytes makes the entity clean again (written verbatim).
    public byte[] CurrentBytes() => _tree != null ? _tree.ToBytes() : OriginalBytes.ToArray();
    public void RestoreBytes(byte[] b)
    {
        if (!IsNew && b.AsSpan().SequenceEqual(OriginalBytes)) _tree = null;
        else { _tree = PbMessage.Parse(b, 0, b.Length, SaveSchema.Entity); _tree.Changed = true; }
        var keep = (Src, SrcOff, SrcLen);
        Src = b; SrcOff = 0; SrcLen = b.Length;
        ReadSummary();
        (Src, SrcOff, SrcLen) = keep;
    }

    // An edited tree that encodes back to the original bytes (edit undone by hand) becomes clean again.
    public void CleanIfUnchanged() { if (!IsNew && _tree != null && _tree.ToBytes().AsSpan().SequenceEqual(OriginalBytes)) _tree = null; }

    // Rebuild the summary from the (edited) tree.
    public void RefreshSummary()
    {
        if (_tree == null) return;
        var b = _tree.ToBytes();
        var keep = (Src, SrcOff, SrcLen);
        Src = b; SrcOff = 0; SrcLen = b.Length;
        ReadSummary();
        (Src, SrcOff, SrcLen) = keep;
    }

    // ---------------------------------------------------------------- summary scan (no allocation per field)
    void ReadSummary()
    {
        Uid = 0; PrefabId = 0; Pos = Rot = default; Scale = null; ParentUid = 0; ParentBone = 0; Flags = 0; SkinId = 0; OwnerId = 0; BuildingId = 0; Grade = -1;
        UserId = 0; PlayerName = null; CorpsePlayerId = 0; Health = MaxHealth = float.NaN; ParseError = null;
        var parts = new List<ushort>(8);
        try
        {
            var b = Src; int i = SrcOff, end = SrcOff + SrcLen;
            while (i < end)
            {
                ulong key = PbWire.ReadVarint(b, ref i, end);
                uint num = (uint)(key >> 3); var w = (Wire)(key & 7);
                if (w != Wire.Len) { Skip(b, ref i, end, w); continue; }
                int n = (int)PbWire.ReadVarint(b, ref i, end);
                if (n < 0 || i + n > end) throw new FormatException("length past end");
                parts.Add((ushort)num);
                int s = i, e = i + n; i = e;
                switch (num)
                {
                    case 1: Scan(b, s, e, (f, v, ps, pe) => { if (f == 1) Uid = v; else if (f == 3) PrefabId = (uint)v; }); break;
                    case 2:
                        Scan(b, s, e, (f, v, ps, pe) =>
                        {
                            if (f == 1) Pos = Vec(b, ps, pe); else if (f == 2) Rot = Vec(b, ps, pe); else if (f == 8) Scale = Vec(b, ps, pe);
                            else if (f == 3) Flags = (int)(long)v; else if (f == 5) SkinId = v;
                        });
                        break;
                    case 3: Scan(b, s, e, (f, v, ps, pe) => { if (f == 2) UserId = v; else if (f == 1) PlayerName = System.Text.Encoding.UTF8.GetString(b, ps, pe - ps); else if (f == 9) Health = F32(v); }); break;
                    case 5: Scan(b, s, e, (f, v, ps, pe) => { if (f == 2) Health = F32(v); }); break;
                    case 6: Grade = 0; Scan(b, s, e, (f, v, ps, pe) => { if (f == 2) Grade = (int)(long)v; }); break;
                    case 10: Scan(b, s, e, (f, v, ps, pe) => { if (f == 1) ParentUid = v; else if (f == 2) ParentBone = (uint)v; }); break;
                    case 22: Scan(b, s, e, (f, v, ps, pe) => { if (f == 2) CorpsePlayerId = v; }); break;
                    case 24: Scan(b, s, e, (f, v, ps, pe) => { if (f == 2) Health = F32(v); else if (f == 3) MaxHealth = F32(v); }); break;
                    case 35: Scan(b, s, e, (f, v, ps, pe) => { if (f == 1) OwnerId = v; }); break;
                    case 36: Scan(b, s, e, (f, v, ps, pe) => { if (f == 2) BuildingId = (uint)v; }); break;
                }
            }
        }
        catch (Exception ex) { ParseError = ex.Message; }
        Parts = parts.ToArray();
        if ((IsPlayer || Has(24)) && float.IsNaN(Health)) Health = 0f;
    }

    static float F32(ulong v) => BitConverter.Int32BitsToSingle((int)(uint)v);

    static void Skip(byte[] b, ref int i, int end, Wire w)
    {
        switch (w)
        {
            case Wire.Varint: PbWire.ReadVarint(b, ref i, end); break;
            case Wire.Fixed32: i += 4; break;
            case Wire.Fixed64: i += 8; break;
            case Wire.Len: { int n = (int)PbWire.ReadVarint(b, ref i, end); i += n; break; }
            default: throw new FormatException($"wire type {(int)w}");
        }
        if (i > end) throw new FormatException("field past end");
    }

    // Callback per field of a sub-message: varint / fixed value, or payload range for length-delimited fields.
    delegate void FieldCb(uint num, ulong value, int ps, int pe);
    static void Scan(byte[] b, int i, int end, FieldCb cb)
    {
        while (i < end)
        {
            ulong key = PbWire.ReadVarint(b, ref i, end);
            uint num = (uint)(key >> 3); var w = (Wire)(key & 7);
            switch (w)
            {
                case Wire.Varint: cb(num, PbWire.ReadVarint(b, ref i, end), 0, 0); break;
                case Wire.Fixed32: if (i + 4 > end) throw new FormatException("fixed32 past end"); cb(num, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i)), 0, 0); i += 4; break;
                case Wire.Fixed64: if (i + 8 > end) throw new FormatException("fixed64 past end"); cb(num, BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(i)), 0, 0); i += 8; break;
                case Wire.Len:
                    int n = (int)PbWire.ReadVarint(b, ref i, end);
                    if (n < 0 || i + n > end) throw new FormatException("length past end");
                    cb(num, 0, i, i + n); i += n; break;
                default: throw new FormatException($"wire type {(int)w}");
            }
        }
    }

    static Vector3 Vec(byte[] b, int s, int e)
    {
        var v = Vector3.Zero;
        Scan(b, s, e, (f, x, ps, pe) => { if (f == 1) v.X = F32(x); else if (f == 2) v.Y = F32(x); else if (f == 3) v.Z = F32(x); });
        return v;
    }

    // ---------------------------------------------------------------- friendly edits (all go through the tree)
    static void SetVec(PbMessage m, Vector3 v) { m.SetFloat("x", v.X); m.SetFloat("y", v.Y); m.SetFloat("z", v.Z); }

    public void SetTransform(Vector3 pos, Vector3 rot)
    {
        var be = Tree.EnsureSub("baseEntity");
        if (pos != Pos) SetVec(be.EnsureSub("pos"), pos);
        if (rot != Rot) SetVec(be.EnsureSub("rot"), rot);
        Pos = pos; Rot = rot;
    }

    public void SetHealth(float hp)
    {
        if (IsPlayer) Tree.EnsureSub("basePlayer").SetFloat("health", hp);
        else if (Has(5) && !Has(24)) Tree.EnsureSub("resource").SetFloat("health", hp);
        else Tree.EnsureSub("baseCombat").SetFloat("health", hp);
        if (IsPlayer && Tree.Sub("basePlayer")?.Sub("metabolism") is PbMessage met && met.Get("health") != null) met.SetFloat("health", hp);
        Health = hp;
    }

    public void SetMaxHealth(float hp) { Tree.EnsureSub("baseCombat").SetFloat("maxHealth", hp); MaxHealth = hp; }

    public void SetOwner(ulong steamId)
    {
        if (steamId == 0) Tree.RemoveAll("ownerInfo"); else Tree.EnsureSub("ownerInfo").SetU64("steamid", steamId);
        OwnerId = steamId; RefreshParts();
    }

    public void SetGrade(int grade) { Tree.EnsureSub("buildingBlock").SetInt("grade", grade); Grade = grade; }
    public void SetFlags(int flags) { Tree.EnsureSub("baseEntity").SetInt("flags", flags); Flags = flags; }
    public void SetSkin(ulong skin) { Tree.EnsureSub("baseEntity").SetU64("skinid", skin); SkinId = skin; }
    public void SetBuildingId(uint id) { Tree.EnsureSub("decayEntity").SetU64("buildingID", id); BuildingId = id; }
    public void SetPlayerName(string name) { Tree.EnsureSub("basePlayer").SetString("name", name); PlayerName = name; }

    public void RefreshParts()
    {
        if (_tree == null) return;
        Parts = _tree.Fields.Where(f => f.Wire == Wire.Len).Select(f => (ushort)f.Num).Distinct().ToArray();
    }

    // Item containers this entity holds: (label, container message).
    public List<(string label, PbMessage container)> Containers(bool create = false)
    {
        var l = new List<(string, PbMessage)>();
        var t = Tree;
        void Add(string label, PbMessage m) { if (m != null) l.Add((label, m)); }
        if (t.Sub("basePlayer")?.Sub("inventory") is PbMessage inv)
        {
            Add("Main", inv.Sub("invMain")); Add("Belt", inv.Sub("invBelt")); Add("Wear", inv.Sub("invWear"));
        }
        Add("Storage", t.Sub("storageBox")?.Sub("contents"));
        if (t.Sub("lootableCorpse")?.Sub("privateData") is PbMessage pd) foreach (var f in pd.Fields) if (f.Def?.Kind == K.Msg && f.Def.SubName == "ProtoBuf.ItemContainer") Add("Corpse " + f.Name, f.Msg);
        foreach (var f in t.Fields)
        {
            if (f.Def?.Kind != K.Msg || f.Num is 3 or 15 or 22 or 4) continue;
            var m = f.Msg; if (m == null) continue;
            foreach (var g in m.Fields)
                if (g.Def?.Kind == K.Msg && g.Def.SubName == "ProtoBuf.ItemContainer") Add($"{f.Name}.{g.Name}", g.Msg);
        }
        return l;
    }

    public override string ToString() => $"#{Uid} prefab {PrefabId}";
}
