using Godot;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Monuments that ship as lettered layouts (swamp_a/_b/_c…): the inspector shows a Layout row whose buttons swap the
// selected instance to the previous/next layout in place (same transform, one undo step). Monuments whose server
// spawners fill them (desert_military_base_*) cycle those spawned layouts instead (MonumentSpawns.cs).
// The terrain stamp is not re-applied — use the inspector's Prefab terrain "All" button afterwards if wanted.
public partial class Main
{
    HBoxContainer _layoutRow; Label _layoutLbl; Inst _layoutFor; string _layoutForPath; Button _layoutPrev, _layoutNext;
    readonly Dictionary<string, List<string>> _layoutSibs = new();
    static readonly System.Text.RegularExpressions.Regex LayoutRx = new(@"^(.*/monument/.*_)([a-z])\.prefab$", System.Text.RegularExpressions.RegexOptions.Compiled);

    // Sibling layouts of a monument path (sorted), or null when it has none.
    List<string> LayoutSiblings(string path)
    {
        if (string.IsNullOrEmpty(path) || pool == null) return null;
        path = path.ToLowerInvariant();
        if (_layoutSibs.TryGetValue(path, out var l)) return l;
        var m = LayoutRx.Match(path);
        if (m.Success)
        {
            l = new List<string>();
            for (char c = 'a'; c <= 'z'; c++) { string p = m.Groups[1].Value + c + ".prefab"; if (pool.TryGetId(p) != null) l.Add(p); }
            if (l.Count < 2 || !l.Contains(path)) l = null;
        }
        _layoutSibs[path] = l;
        return l;
    }

    // Hook (BuildInspector): the Layout row (hidden unless the selection is a multi-layout monument).
    void BuildLayoutRow(VBoxContainer vb)
    {
        _layoutRow = new HBoxContainer { Visible = false };
        _layoutRow.AddChild(new Label { Text = "Layout" });
        var prev = _layoutPrev = new Button { Text = "◀", TooltipText = "Previous layout of this monument (Ctrl+Z to undo)" };
        prev.Pressed += () => CycleLayout(_selected, -1);
        _layoutRow.AddChild(prev);
        _layoutLbl = new Label { Text = "", HorizontalAlignment = HorizontalAlignment.Center, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _layoutRow.AddChild(_layoutLbl);
        var next = _layoutNext = new Button { Text = "Next layout ▶", TooltipText = "Swap this monument to its next layout in place (Ctrl+Z to undo). Prefab terrain is not re-applied." };
        next.Pressed += () => CycleLayout(_selected, 1);
        _layoutRow.AddChild(next);
        vb.AddChild(_layoutRow);
    }

    // Called from FxTick: keep the row in sync with the selection.
    void LayoutRowTick()
    {
        SpawnLayoutTick();   // MonumentSpawns.cs
        if (_layoutRow == null) return;
        var ins = InstAlive(_selected) && _selection.Count <= 1 ? _selected : null;
        string path = ins != null ? InstPath(ins) : null;
        if (ins == _layoutFor && path == _layoutForPath) return;
        _layoutFor = ins; _layoutForPath = path;
        if (HasSpawnLayout(path))   // the monument's server spawns (MLRS, dwellings, NPCs…), not a different prefab
        {
            _layoutRow.Visible = true;
            _layoutLbl.Text = SpawnLayoutLabel(ins);
            _layoutNext.Text = "Next layout ▶";
            _layoutNext.TooltipText = "Show another fill of what this monument spawns on the server (seeded with the server's spawn rules; view only, the server rolls its own). Last step = empty lot.";
            _layoutPrev.TooltipText = "Previous spawn layout";
            return;
        }
        var sibs = LayoutSiblings(path);
        _layoutRow.Visible = sibs != null;
        if (sibs != null)
        {
            int i = sibs.IndexOf(path.ToLowerInvariant());
            _layoutLbl.Text = $"{(char)('A' + LayoutRx.Match(sibs[i]).Groups[2].Value[0] - 'a')}  ({i + 1}/{sibs.Count})";
            _layoutNext.TooltipText = "Swap this monument to its next layout in place (Ctrl+Z to undo). Prefab terrain is not re-applied.";
            _layoutPrev.TooltipText = "Previous layout of this monument (Ctrl+Z to undo)";
        }
    }

    sealed class LayoutOp : IUndoable
    {
        readonly Main m; readonly Inst ins; readonly Node3D oldNode, newNode;
        readonly uint oldId, newId; readonly int oldMapIndex; readonly bool oldIsNew, oldModified; readonly string oldNewPath, newPath;
        readonly RustBuild.MapIO.PrefabData oldOrig;
        public string Label => "layout";
        public LayoutOp(Main m, Inst ins, Node3D newNode, uint newId, string newPath)
        {
            this.m = m; this.ins = ins; this.newNode = newNode; this.newId = newId; this.newPath = newPath;
            oldNode = ins.Node; oldId = ins.Id; oldMapIndex = ins.MapIndex; oldIsNew = ins.IsNew; oldModified = ins.Modified; oldNewPath = ins.NewPath; oldOrig = ins.Orig;
        }
        public void DoRedo()
        {
            if (oldNode.IsInsideTree()) m.world.RemoveChild(oldNode);
            if (!newNode.IsInsideTree()) m.world.AddChild(newNode);
            ins.Node = newNode; ins.Id = newId; ins.IsNew = true; ins.NewPath = newPath; ins.Modified = true; ins.MapIndex = -1; ins.Orig = null;
            if (oldMapIndex >= 0) m.deletedMapIndices.Add(oldMapIndex);   // the map's original entry is replaced, not kept beside it
            if (oldIsNew) m._newPlacements.Remove(oldNewPath);
            m._newPlacements.Add(newPath);
            if (m._selected == ins) m.Select(ins);
        }
        public void DoUndo()
        {
            if (newNode.IsInsideTree()) m.world.RemoveChild(newNode);
            if (!oldNode.IsInsideTree()) m.world.AddChild(oldNode);
            ins.Node = oldNode; ins.Id = oldId; ins.IsNew = oldIsNew; ins.NewPath = oldNewPath; ins.Modified = oldModified; ins.MapIndex = oldMapIndex; ins.Orig = oldOrig;
            if (oldMapIndex >= 0) m.deletedMapIndices.Remove(oldMapIndex);
            m._newPlacements.Remove(newPath);
            if (oldIsNew) m._newPlacements.Add(oldNewPath);
            if (m._selected == ins) m.Select(ins);
        }
    }

    bool CycleLayout(Inst ins, int dir)
    {
        if (!InstAlive(ins)) return false;
        if (CycleSpawnLayout(ins, dir)) return true;   // MonumentSpawns.cs
        string path = InstPath(ins);
        var sibs = LayoutSiblings(path);
        if (sibs == null) return false;
        int i = sibs.IndexOf(path.ToLowerInvariant());
        string target = sibs[((i + dir) % sibs.Count + sibs.Count) % sibs.Count];
        var go = ResolveDataGo(target);
        uint tid = pathToId.TryGetValue(target, out var pid) ? pid : (pool.TryGetId(target) ?? 0u);
        if (go == null || tid == 0) { GD.Print($"[layout] cannot resolve {target}"); return false; }
        var xf = ins.Node.GlobalTransform;
        var node = PlacePrefabXf(go, target, xf);
        if (node == null) { GD.Print($"[layout] build failed {target}"); return false; }
        var op = new LayoutOp(this, ins, node, tid, target);
        op.DoRedo();
        node.GlobalTransform = xf;
        Push(op);
        _mapPaths.Add(target); pathToId[target] = tid;
        GD.Print($"[layout] {System.IO.Path.GetFileName(path)} -> {System.IO.Path.GetFileName(target)}");
        return true;
    }

}
