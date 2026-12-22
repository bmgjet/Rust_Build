using Godot;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Duplicate (Ctrl+D) and copy / paste (Ctrl+C, Ctrl+V): the parts of a prefab they used to leave behind.
//
// Why this file exists: duplicating or pasting a prefab copied its grade, skin and wallpapers (BuildingSkinsCopy.cs) and its
// IO settings and wires (IOEdit.cs), but three things were lost, so a copy behaved differently from its source in game:
//  1. Entity settings (_ext, MapExt.cs): the skin of a deployable, a code lock's code, a loot container's respawn time and a
//     sign's images. A copied coded door came out with no code, a copied sign came out blank.
//  2. Building block joins: copies of walls, floors and foundations kept the trims and corner caps of a lone block until
//     something else re-joined them, so a duplicated building showed gaps and stray caps where its blocks meet.
//  3. Four IO fields (IOApplyClip in IOEdit.cs): see the comment there.
// The AI assistant's prefab_duplicate already carries all of these; Ctrl+D and Ctrl+V now match it.
public partial class Main
{
    // Entity settings of the copied prefabs, captured at Ctrl+C so a paste still works after the sources are changed or deleted.
    readonly Dictionary<object, ExtRec> _extClip = new();

    void ExtClipCopy(object member, Inst src)
    {
        if (member == null) { _extClip.Clear(); return; }
        if (src != null && _ext.TryGetValue(src, out var rec) && rec != null && !rec.Empty) _extClip[member] = rec.Clone();
    }

    // Gives each placed copy the entity settings of its source, one ExtOp per copy, so undo takes them back with the copies.
    // recOf: the settings captured for a source key (an Inst for Ctrl+D, a ClipMember for Ctrl+V), or null.
    void ExtCarryApply(Dictionary<object, Inst> placed, System.Func<object, ExtRec> recOf, List<IUndoable> ops)
    {
        foreach (var (key, ins) in placed)
        {
            var rec = recOf(key);
            if (rec == null || rec.Empty || !IsExtInst(ins)) continue;
            ExtSet(ins, rec.Clone());
            ops.Add(new ExtOp(this, ins, null, rec.Clone(), "entity settings"));
        }
    }

    // Re-joins the copied building blocks with each other and with the blocks they now touch, the way a planner placement does
    // (BpPlaceOp), and wraps the step so undo and redo re-join them again. Returns the step unchanged when no block was copied.
    IUndoable BpRejoinCopies(IUndoable step, IEnumerable<Inst> copies)
    {
        var blocks = copies.Where(i => BpDefFor(InstPath(i)) != null).ToList();
        if (blocks.Count == 0) return step;
        _bpBlocksStamp = -1;
        var set = blocks.ToHashSet();
        var nb = blocks.SelectMany(BpLinkedBlocks).Where(i => !set.Contains(i)).Distinct().ToList();
        BpRefreshSkins(blocks.Concat(nb));
        return new BpRejoinCopiesOp(this, step, blocks, nb);
    }

    sealed class BpRejoinCopiesOp : IUndoable
    {
        readonly Main m; readonly IUndoable inner; readonly List<Inst> copies, nb;
        public string Label => inner.Label;
        public BpRejoinCopiesOp(Main m, IUndoable inner, List<Inst> copies, List<Inst> nb) { this.m = m; this.inner = inner; this.copies = copies; this.nb = nb; }
        public void DoUndo() { inner.DoUndo(); m._bpBlocksStamp = -1; m.BpRefreshSkins(nb); }
        public void DoRedo() { inner.DoRedo(); m._bpBlocksStamp = -1; m.BpRefreshSkins(nb.Concat(copies)); }
    }
}
