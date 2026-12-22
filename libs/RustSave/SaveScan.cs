using System.Buffers.Binary;
using System.Text;

namespace RustBuild.Save;

// Schema-driven walks over saved entities: uid ranges, id renumbering for copies, and tree comparison.
public static class SaveScan
{
    static bool IsIdCast(string c) => c is "NetworkableId" or "ItemId" or "ItemContainerId";

    // Highest networkable / item / container id anywhere in the file (walks the raw bytes; nothing is parsed into trees).
    public static ulong MaxUid(SavFile f)
    {
        ulong max = 0;
        foreach (var e in f.Entities)
        {
            if (e.HasTree) { WalkTree(e.Tree, (d, fl) => { if (IsIdCast(d.Cast) && fl.Raw > max && fl.Raw < (1UL << 40)) max = fl.Raw; }); continue; }
            try { WalkRaw(e.Src, e.SrcOff, e.SrcOff + e.SrcLen, SaveSchema.Entity, (d, v) => { if (IsIdCast(d.Cast) && v > max && v < (1UL << 40)) max = v; }, 0); } catch { }
        }
        return max;
    }

    // Entities an entity's items point at (Item.heldEntity / Item.worldEntity / InstanceData.subEntity).
    public static List<ulong> ItemEntityRefs(SaveEntity e)
    {
        var l = new List<ulong>();
        void Cb(FieldDef d, ulong v) { if (v != 0 && d.Cast == "NetworkableId" && (d.Name is "heldEntity" or "worldEntity" or "subEntity")) l.Add(v); }
        try
        {
            if (e.HasTree) WalkTree(e.Tree, (d, f) => Cb(d, f.Raw));
            else WalkRaw(e.Src, e.SrcOff, e.SrcOff + e.SrcLen, SaveSchema.Entity, Cb, 0);
        }
        catch { }
        return l;
    }

    static void WalkRaw(byte[] b, int i, int end, MessageDef def, Action<FieldDef, ulong> varint, int depth)
    {
        if (depth > 32) return;
        while (i < end)
        {
            ulong key = PbWire.ReadVarint(b, ref i, end);
            var fd = def?.Get((uint)(key >> 3)); var w = (Wire)(key & 7);
            switch (w)
            {
                case Wire.Varint: { ulong v = PbWire.ReadVarint(b, ref i, end); if (fd != null && fd.Wire == Wire.Varint) varint(fd, v); break; }
                case Wire.Fixed32: i += 4; break;
                case Wire.Fixed64: i += 8; break;
                case Wire.Len:
                    int n = (int)PbWire.ReadVarint(b, ref i, end);
                    if (fd?.Kind == K.Msg && fd.Sub != null) WalkRaw(b, i, i + n, fd.Sub, varint, depth + 1);
                    i += n; break;
                default: throw new FormatException("wire type");
            }
        }
    }

    // Every scalar field of a tree (parses sub-messages on the way).
    public static void WalkTree(PbMessage m, Action<FieldDef, PbField> cb, int depth = 0)
    {
        if (m == null || depth > 32) return;
        foreach (var f in m.Fields)
        {
            if (f.Def == null) continue;
            if (f.IsMessage) WalkTree(f.Msg, cb, depth + 1);
            else cb(f.Def, f);
        }
    }

    // Copy fix-up: entity ids of the copied set → their new ids (references outside the set are kept); every item /
    // container id gets a fresh id (the same old id maps to the same new one, so item references stay consistent).
    public static void RenumberIds(PbMessage t, Dictionary<ulong, ulong> entMap, SavFile file)
    {
        var itemMap = new Dictionary<ulong, ulong>();
        WalkTree(t, (d, f) =>
        {
            if (f.Wire != Wire.Varint || f.Raw == 0) return;
            if (d.Cast == "NetworkableId") { if (entMap.TryGetValue(f.Raw, out var n)) f.SetRaw(n); }
            else if (d.Cast is "ItemId" or "ItemContainerId") { if (!itemMap.TryGetValue(f.Raw, out var n)) itemMap[f.Raw] = n = file.NewUid(); f.SetRaw(n); }
        });
        // ParentInfo.uid / BaseNetworkable.uid are NetworkableId-cast fields too: covered above.
    }

    // ---------------------------------------------------------------- comparison (verifier)
    // Flat "path = value" lines of a tree (every field, sub-messages expanded; unknown length fields as hex).
    public static void Flatten(PbMessage m, string prefix, List<string> o, int depth = 0)
    {
        if (m == null || depth > 40) return;
        var counts = new Dictionary<uint, int>();
        foreach (var f in m.Fields)
        {
            counts[f.Num] = counts.TryGetValue(f.Num, out int c) ? c + 1 : 1;
            string p = prefix + f.Name + (f.Def?.Repeated == true || counts[f.Num] > 1 ? $"[{counts[f.Num] - 1}]" : "");
            if (f.IsMessage) { var sub = TryMsg(f); if (sub != null) { Flatten(sub, p + ".", o, depth + 1); continue; } }
            o.Add(p + " = " + f.Display());
        }
    }
    static PbMessage TryMsg(PbField f) { try { return f.Msg; } catch { return null; } }

    // Differences between two entity trees ("-" only in a, "+" only in b).
    public static List<string> Diff(PbMessage a, PbMessage b)
    {
        var la = new List<string>(); var lb = new List<string>();
        Flatten(a, "", la); Flatten(b, "", lb);
        var sa = new HashSet<string>(la); var sb = new HashSet<string>(lb);
        var d = new List<string>();
        foreach (var x in la) if (!sb.Contains(x)) d.Add("- " + x);
        foreach (var x in lb) if (!sa.Contains(x)) d.Add("+ " + x);
        return d;
    }
}
