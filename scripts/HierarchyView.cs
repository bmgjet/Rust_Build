using Godot;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Scene Hierarchy (ui41): View "Grouped" (one row per prefab type, as before) or "List" (every prefab on its own row, nearest to
// the camera first; ↻ re-sorts after flying; at most 5,000 rows, the nearest). More filters next to All / Hidden only / Locked only:
//   Grouped only        prefabs that are in a group (Edit ▸ Group)
//   Entities only       prefabs that spawn as entities in the game (loot, vending, doors, deployables, building blocks…) or carry
//                       entity data (skin, sign picture, code, scale)
//   World prefabs only  everything else: plain world prefabs (monuments, rocks, cliffs, decor, roads' props…)
public partial class Main
{
    bool _hierarchyViewList;   // prefs [hier] list
    OptionButton _hierarchyViewOpt;
    readonly List<Inst> _hierarchyViewRows = new();
    const int HierarchyViewMaxRows = 5000;
    static readonly string[] HierarchyViewFilterTips =
    {
        "All prefabs",
        "Hidden prefabs only: click a row to unhide and select them",
        "Locked prefabs only: click a row to unlock and select them",
        "Prefabs that are in a group (Edit ▸ Group)",
        "Prefabs that spawn as entities in the game (loot, vending, doors, deployables, building blocks…) or carry entity data (skin, sign picture, code, scale)",
        "Plain world prefabs: everything that is not an entity (monuments, rocks, cliffs, decor…)",
    };

    bool HierarchyViewIsEntity(Inst i) => _ext.ContainsKey(i) || IsEntityPath(PathOf(i));

    // Extra filters (modes 3–5); modes 0–2 are handled where they were.
    bool HierarchyViewPass(Inst i) => _hierFilterMode switch
    {
        3 => i.GroupId != 0,
        4 => HierarchyViewIsEntity(i),
        5 => !HierarchyViewIsEntity(i),
        _ => true,
    };
    bool HierarchyViewPassAll(Inst i) => _hierFilterMode switch { 1 => _selHidden.Contains(i), 2 => _selLocked.Contains(i), _ => HierarchyViewPass(i) };
    string HierarchyViewTag() => _hierFilterMode switch { 1 => " hidden", 2 => " locked", 3 => " grouped", 4 => " entity", 5 => " world", _ => "" };

    void HierarchyViewBuildView(HBoxContainer row)
    {
        _hierarchyViewOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Grouped: one row per prefab type (click selects them all)\nList: every prefab on its own row, nearest to the camera first (↻ re-sorts)" };
        _hierarchyViewOpt.AddItem("Grouped"); _hierarchyViewOpt.AddItem("List");
        _hierarchyViewOpt.Selected = _hierarchyViewList ? 1 : 0;
        _hierarchyViewOpt.ItemSelected += ix => HierarchyViewSetList(ix == 1, true);
        row.AddChild(_hierarchyViewOpt); row.MoveChild(_hierarchyViewOpt, 0);
        if (row.GetParent() is VBoxContainer box && box.GetChildren().OfType<Label>().FirstOrDefault(l => l.Text.StartsWith("Scene Hierarchy")) is Label head)
            head.Visible = false;   // the title bar already names the window; F1 is in the menu
        if (_hierFilterOpt != null)
        {
            _hierFilterOpt.TooltipText = "Which prefabs are listed (hover an entry for details)";
            for (int k = 0; k < _hierFilterOpt.ItemCount && k < HierarchyViewFilterTips.Length; k++) _hierFilterOpt.SetItemTooltip(k, HierarchyViewFilterTips[k]);
            _hierFilterOpt.ItemSelected += ix => { if (_hierFilterOpt != null) _hierFilterOpt.TooltipText = HierarchyViewFilterTips[System.Math.Clamp((int)ix, 0, HierarchyViewFilterTips.Length - 1)]; };
        }
        HierarchyViewSyncSort();
    }

    void HierarchyViewSetList(bool list, bool save)
    {
        _hierarchyViewList = list;
        if (_hierarchyViewOpt != null && _hierarchyViewOpt.Selected != (list ? 1 : 0)) _hierarchyViewOpt.Selected = list ? 1 : 0;
        HierarchyViewSyncSort();
        if (_hierSearch != null && _hierView == 0) _hierSearch.PlaceholderText = list ? "Filter prefabs..." : "Filter prefab types...";
        RefreshHierarchy(_hierSearch?.Text);
        if (save) SavePrefs();
    }

    void HierarchyViewSyncSort()
    {
        if (_hierSortOpt == null) return;
        _hierSortOpt.Disabled = _hierarchyViewList;
        _hierSortOpt.TooltipText = _hierarchyViewList ? "List view is sorted by distance to the camera (nearest first)" : "Row order: name, nearest instance to the camera, or placement order";
    }

    void HierarchyViewRefreshList(string filter)
    {
        _hierList.Clear(); _hierFiltered.Clear(); _hierarchyViewRows.Clear();
        var tokens = SearchTokens((filter ?? "").Trim().ToLowerInvariant());
        bool any = (filter ?? "").Trim().Length > 0;
        var cam = _cam != null ? _cam.GlobalPosition : Vector3.Zero;
        var rows = new List<(Inst ins, float d, string path)>();
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !GodotObject.IsInstanceValid(ins.Node)) continue;
            if (!HierarchyViewPassAll(ins)) continue;
            string path = PathOf(ins);
            if (string.IsNullOrEmpty(path)) continue;
            if (any && !SearchMatch(path, tokens)) continue;
            rows.Add((ins, (ins.Node.GlobalPosition - cam).LengthSquared(), path));
        }
        rows.Sort((a, b) => a.d.CompareTo(b.d));
        int n = System.Math.Min(rows.Count, HierarchyViewMaxRows);
        for (int k = 0; k < n; k++)
        {
            var (ins, d, path) = rows[k];
            var p = ins.Node.GlobalPosition;
            string flags = (_selHidden.Contains(ins) ? " [hidden]" : "") + (_selLocked.Contains(ins) ? " [locked]" : "") + (ins.GroupId != 0 ? $" [group {ins.GroupId}]" : "");
            _hierarchyViewRows.Add(ins); _hierFiltered.Add(path);
            int r = _hierList.AddItem($"{System.IO.Path.GetFileNameWithoutExtension(path)}  {Mathf.Sqrt(d):0} m{flags}", null, false);
            _hierList.SetItemTooltip(r, $"{path}\nposition {p.X:0.0}, {p.Y:0.0}, {-p.Z:0.0}\nclick: select and frame{(_selHidden.Contains(ins) ? " (it stays hidden)" : _selLocked.Contains(ins) ? " (unlocks it)" : "")}");
        }
        if (_hierCount != null)
        {
            _hierCount.Text = rows.Count > n ? $"nearest {n:N0} of {rows.Count:N0}{HierarchyViewTag()} prefabs" : $"{rows.Count:N0}{HierarchyViewTag()} prefabs";
            _hierCount.TooltipText = "List view: nearest to the camera first. ↻ re-sorts after you fly somewhere else.";
        }
    }

    // HierActivateRow hook: a List row selects that one prefab (unhiding / unlocking it when needed) and frames it.
    bool HierarchyViewActivate(int ix)
    {
        if (!_hierarchyViewList || _hierView != 0) return false;
        if (ix < 0 || ix >= _hierarchyViewRows.Count) return true;
        var ins = _hierarchyViewRows[ix];
        if (ins.Deleted || ins.Node == null || !GodotObject.IsInstanceValid(ins.Node)) { RefreshHierarchy(_hierSearch?.Text); return true; }
        bool blocked = _selLocked.Contains(ins);
        SelectFromList(ins, true);   // HiddenSelect.cs: its group; a hidden one stays hidden
        if (blocked) RefreshHierarchy(_hierSearch?.Text);
        return true;
    }

    // HierSelectAll hook (List view): every listed row.
    int HierarchyViewSelectAll()
    {
        _hierSearch?.ReleaseFocus();
        var sel = _hierarchyViewRows.Where(i => !i.Deleted && i.Node != null && i.Node.IsInsideTree() && !EntProxySet.Contains(i)).ToList();
        if (_hierFilterMode == 1) foreach (var i in sel) _selHiddenSel.Add(i);   // HiddenSelect.cs: selected, still hidden
        else if (_hierFilterMode == 2) SetLocked(sel, false);
        else sel = sel.Where(i => !SelBlocked(i)).ToList();
        _selection.Clear(); foreach (var i in sel) _selection.Add(i);
        SetPrimaryBox(sel.Count > 0 ? sel[0] : null);
        if (_hierFilterMode == 1 || _hierFilterMode == 2) RefreshHierarchy(_hierSearch?.Text);
        GD.Print($"[hier] select all (list) -> {sel.Count}");
        Notify(sel.Count == 0 ? "Nothing listed to select" : $"Selected {sel.Count:N0} prefab(s) — Delete removes them");
        return sel.Count;
    }

    void LoadPrefsHierView(ConfigFile cf) { _hierarchyViewList = (bool)cf.GetValue("hier", "list", false); if (_hierarchyViewOpt != null) HierarchyViewSetList(_hierarchyViewList, false); }
    void SavePrefsHierView(ConfigFile cf) => cf.SetValue("hier", "list", _hierarchyViewList);

}
