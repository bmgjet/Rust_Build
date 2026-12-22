using Godot;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RustBuild.MapIO;

namespace RustBuild;

// Building skins + wallpapers, part 3: duplicate (Ctrl+D), copy / paste and custom prefabs carry each block's grade, skin,
// container colour and wallpapers. Custom prefabs keep them in port-only members 20-23 of the block entry (PBBlockData;
// other tools skip them, old files have none = normal look).
public partial class Main
{
    sealed class BsClip { public int Grade; public BsRec Rec; }
    readonly ConditionalWeakTable<object, BsClip> _bsClip = new();          // clipboard member → source block state
    readonly ConditionalWeakTable<PrefabData, BsRec> _bsCustom = new();     // custom prefab block member → its record

    void BsCopyTo(Inst ins, int grade, BsRec rec)
    {
        if (!InstAlive(ins) || !IsBlockInst(ins)) return;
        bool boat = IsBoatBlockPath(InstPath(ins));
        _blockGrade[ins] = grade;
        if (!boat && rec != null && !rec.Empty) BsSetRaw(ins, rec.Clone(), false);
        ApplyBlockGrade(ins, grade);
    }

    // Hook (DuplicateSelected): source instance → copy
    void BuildingSkinsCopyDup(Dictionary<object, Inst> map)
    {
        foreach (var (src, copy) in map) if (src is Inst s && IsBlockInst(s)) BsCopyTo(copy, BlockGrade(s), BsOf(s));
    }

    // Hooks (CopySelected / PasteClipboard)
    void BuildingSkinsCopyClipCopy(object member, Inst ins)
    {
        if (member == null || !IsBlockInst(ins)) return;
        _bsClip.AddOrUpdate(member, new BsClip { Grade = BlockGrade(ins), Rec = BsOf(ins)?.Clone() });
    }
    void BuildingSkinsCopyClipPaste(Dictionary<object, Inst> placed)
    {
        foreach (var (m, ins) in placed) if (m != null && _bsClip.TryGetValue(m, out var c)) BsCopyTo(ins, c.Grade, c.Rec);
    }

    // Hooks (custom prefabs): save → block entry, load → member, place → instance
    PBBlockData BuildingSkinsCopyToBlockData(Inst ins, PBBlockData bd)
    {
        var r = BsOf(ins);
        if (r != null && BsBlock(ins)) { bd.rbSkin = r.Skin; bd.rbColour = r.Colour; bd.rbWall0 = r.W0 >= 0 ? (ulong)r.W0 + 1 : 0; bd.rbWall1 = r.W1 >= 0 ? (ulong)r.W1 + 1 : 0; }
        return bd;
    }
    void BuildingSkinsCopyFromBlockData(PBBlockData b)
    {
        if (b?.prefabData == null) return;
        var r = new BsRec { Skin = b.rbSkin, Colour = b.rbColour, W0 = b.rbWall0 > 0 ? (long)(b.rbWall0 - 1) : -1, W1 = b.rbWall1 > 0 ? (long)(b.rbWall1 - 1) : -1 };
        if (!r.Empty) _bsCustom.AddOrUpdate(b.prefabData, r); else _bsCustom.Remove(b.prefabData);
    }
    void BuildingSkinsCopyCustomPlaced(Inst ins, PrefabData e)
    {
        if (e != null && _bsCustom.TryGetValue(e, out var r) && BsBlock(ins)) BsCopyTo(ins, BlockGrade(ins), r);
    }
}
