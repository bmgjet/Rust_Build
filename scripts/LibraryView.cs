using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Prefab Library "View as": Tree (folders as in the game files), List (every prefab in one alphabetical list; a name
// used in several folders gets its folder in brackets), or Icons (a grid of rendered prefab pictures; hover shows the
// name, icon size is a preference). Recent and Custom stay as groups at the top of the list; the icon grid puts them
// first too. Search, type filter, click / double-click / drag / right-click work the same in every view. Remembered
// ([library] view, iconSize).
public partial class Main
{
    int _libView;   // 0 tree, 1 list, 2 icons
    OptionButton _libViewOpt;
    string _libSelPath;
    List<(string path, string text)> _libSorted; int _libSortedFor = -1;

    string LibViewName => _libView == 1 ? "list" : _libView == 2 ? "icons" : "tree";

    void LibViewRow()
    {
        if (_tree == null || _libViewOpt != null || _tree.GetParent() is not Control box) return;
        var row = new HBoxContainer { Name = "ViewAs" };
        row.AddThemeConstantOverride("separation", 6);
        row.AddChild(new Label { Text = "View as" });
        _libViewOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Tree: prefabs in their folders.  List: every prefab in one alphabetical list.  Icons: rendered pictures in a grid; hover for the name. Icon size is in Preferences." };
        _libViewOpt.AddItem("Tree", 0);
        _libViewOpt.AddItem("List", 1);
        _libViewOpt.AddItem("Icons", 2);
        _libViewOpt.Select(Mathf.Clamp(_libView, 0, 2));
        _libViewOpt.ItemSelected += ix => SetLibView((int)ix);
        row.AddChild(_libViewOpt);
        box.AddChild(row);
        box.MoveChild(row, _tree.GetIndex());
        LibViewVisible();
        if (_libView != 0) RebuildPrefabTree(_search?.Text ?? "");
    }

    void SetLibView(int mode)
    {
        mode = Mathf.Clamp(mode, 0, 2);
        if (_libViewOpt != null && _libViewOpt.Selected != mode) _libViewOpt.Select(mode);
        if (_libView == mode) { LibViewVisible(); return; }
        _libView = mode;
        SavePrefs();
        LibViewVisible();
        RebuildPrefabTree(_search?.Text ?? "");
        GD.Print($"[library] view as {LibViewName}");
    }

    void LibViewVisible()
    {
        if (_tree != null) _tree.Visible = _libView != 2;
        if (_libIcons != null) _libIcons.Visible = _libView == 2;
        if (_libView != 2) LibIconTrimAll();   // leaving Icons view releases every icon texture (LibraryIcons.cs)
    }

    void RebuildPrefabList(string filter)
    {
        _tree.Clear();
        var root = _tree.CreateItem();
        filter = (filter ?? "").Trim().ToLowerInvariant();
        bool filtering = filter.Length > 0 || LibTypesActive;   // LibraryFilter.cs
        AddRecentNode(root, filter);
        AddCustomNode(root, filter);
        CmAddLibraryNode(root, filter);   // CustomModels.cs: imported 3D models + Import 3D Model…
        foreach (var g in root.GetChildren().ToList())   // Recent / Custom: drop empty groups while searching, Custom starts folded
        {
            if (filtering && g.GetChildCount() == 0) { root.RemoveChild(g); g.Free(); }
            else if (g.GetText(0) == "Custom") g.Collapsed = !filtering;
        }
        LibEnsureSorted();
        foreach (var (p, text) in _libSorted)
        {
            if (filtering && !LibMatch(p, filter)) continue;
            var leaf = root.CreateChild();
            leaf.SetText(0, text);
            leaf.SetMetadata(0, p);
            leaf.SetTooltipText(0, p);
            leaf.SetSelectable(0, true);
        }
    }

    // Every prefab once, alphabetical; a name used in several folders gets its folder in brackets. Shared by List and
    // Icons (the icon grid never depends on List having been opened first).
    void LibEnsureSorted()
    {
        if (_allPaths == null || (_libSorted != null && _libSortedFor == _allPaths.Count)) return;
        _libSortedFor = _allPaths.Count;
        var names = _allPaths.Select(p => (path: p, name: System.IO.Path.GetFileName(p))).ToList();
        var dup = names.GroupBy(n => n.name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _libSorted = names
            .Select(n => (n.path, text: dup.Contains(n.name) ? $"{n.name}  ({System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(n.path))})" : n.name))
            .OrderBy(n => n.text, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.path, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
