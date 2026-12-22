using Godot;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Scene Hierarchy: Select All selects every instance of the listed
// rows (so the search / Hidden / Locked filter decides what "all" is), Delete Selected removes the selection as one undo step.
public partial class Main
{
    Button _hierSelAllBtn, _hierDelBtn;
    void BuildHierSelectRow(VBoxContainer box)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 4);
        var all = new Button { Text = "Select All", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "Select every prefab in the list below (follows the search and the Hidden / Locked filter)" };
        all.Pressed += () => { if (_hierView == 1) HierSelectAllPaths(); else HierSelectAll(); };
        var del = new Button { Text = "Delete Selected", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "Delete the selected prefabs (Del; Ctrl+Z undoes)" };
        del.Pressed += () =>
        {
            if (_hierView == 1) { HierDeleteSelectedPaths(); return; }
            int n = ActiveSelection().Count;
            if (n == 0) { Notify("Nothing selected to delete"); return; }
            if (CoopViewOnly) { Notify("You are view-only in this co-op session", LogWarn); return; }
            DeleteSelected();
            RefreshHierarchy(_hierSearch?.Text);
            Notify($"Deleted {n:N0} prefab(s) — Ctrl+Z undoes");
        };
        _hierSelAllBtn = all; _hierDelBtn = del;
        row.AddChild(all); row.AddChild(del);
        box.AddChild(row);
    }

    int HierSelectAll()
    {
        if (_hierarchyViewList) return HierarchyViewSelectAll();   // HierarchyView.cs
        _hierSearch?.ReleaseFocus();   // Del then deletes (a focused search box would eat it)
        var paths = new HashSet<string>(_hierFiltered);
        var sel = new List<Inst>();
        foreach (var i in instances)
        {
            if (i.Deleted || i.Node == null || !i.Node.IsInsideTree() || EntProxySet.Contains(i)) continue;
            if (_hierFilterMode == 1 ? !_selHidden.Contains(i) : _hierFilterMode == 2 ? !_selLocked.Contains(i) : SelBlocked(i) || !HierarchyViewPass(i)) continue;
            string p = PathOf(i);
            if (p != null && paths.Contains(p)) sel.Add(i);
        }
        if (_hierFilterMode == 1) foreach (var i in sel) _selHiddenSel.Add(i);   // HiddenSelect.cs: selected, still hidden
        else if (_hierFilterMode == 2) SetLocked(sel, false);
        _selection.Clear(); foreach (var i in sel) _selection.Add(i);
        SetPrimaryBox(sel.Count > 0 ? sel[0] : null);
        if (_hierFilterMode != 0) RefreshHierarchy(_hierSearch?.Text);
        GD.Print($"[hier] select all -> {sel.Count} of {paths.Count} types");
        Notify(sel.Count == 0 ? "Nothing listed to select" : $"Selected {sel.Count:N0} prefab(s) in {paths.Count:N0} type(s) — Delete removes them");
        return sel.Count;
    }

}
