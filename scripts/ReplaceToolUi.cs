using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

public partial class Main
{
    string _repTargetPath;
    PanelContainer _repPickPanel;
    LineEdit _repPickSearch;
    ItemList _repPickList;
    Label _repPickCount;
    readonly List<string> _repPickPaths = new();

    string ReplaceTargetPath() => !string.IsNullOrEmpty(_repTargetPath) ? _repTargetPath : _placePath;

    void BuildInspectorReplaceRow(VBoxContainer vb)
    {
        var b = new Button
        {
            Text = "Replace Prefab...", FocusMode = Control.FocusModeEnum.None, Alignment = HorizontalAlignment.Left,
            TooltipText = "Open the replacement tool for the selected prefab(s). Choose the replacement inside the tool; the Prefab Library is not needed.",
        };
        b.Pressed += OpenReplaceToolForSelection;
        vb.AddChild(b);
    }

    void OpenReplaceToolForSelection()
    {
        if (_replacePanel == null) BuildReplacePanel();
        _replacePanel.Visible = true;
        _replacePanel.MoveToFront();
        SyncReplaceTarget();
        GD.Print($"[replace] tool opened from inspector, selection={_selection.Count}");
    }

    void SyncReplaceTarget()
    {
        if (_replaceTargetLabel == null) return;
        string p = ReplaceTargetPath();
        if (string.IsNullOrEmpty(p))
        {
            _replaceTargetLabel.Text = "Replacement: <none> - click Choose Replacement...";
            _replaceTargetLabel.TooltipText = "";
            return;
        }
        _replaceTargetLabel.Text = "Replacement: " + System.IO.Path.GetFileName(p);
        _replaceTargetLabel.TooltipText = p;
    }

    void OpenReplacePicker()
    {
        if (_repPickPanel == null) BuildReplacePicker();
        _repPickPanel.Visible = true;
        _repPickPanel.MoveToFront();
        RebuildReplacePickerList();
        if (_repPickSearch != null) { _repPickSearch.GrabFocus(); _repPickSearch.SelectAll(); }
        GD.Print("[replace] picker opened");
    }

    void BuildReplacePicker()
    {
        if (_repPickPanel != null) return;
        _repPickPanel = new PanelContainer { Name = "ReplacePicker", Visible = false };
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 6);
        vb.AddChild(new Label { Text = "Choose the prefab to use as the replacement." });
        _repPickSearch = new LineEdit { PlaceholderText = "Search prefabs by name or folder..." };
        _repPickSearch.TextChanged += _ => RebuildReplacePickerList();
        vb.AddChild(_repPickSearch);
        _repPickList = new ItemList
        {
            SelectMode = ItemList.SelectModeEnum.Single, SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(400, 420), AllowReselect = true,
            TooltipText = "Click one, then Use Selected; double-click also uses it.",
        };
        _repPickList.ItemSelected += _ => ReplacePickSelectedSync();
        _repPickList.ItemActivated += _ => UseReplacePick();
        vb.AddChild(_repPickList);
        _repPickCount = new Label { Text = "" };
        _repPickCount.AddThemeColorOverride("font_color", new Color(0.6f, 0.85f, 0.6f));
        vb.AddChild(_repPickCount);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        var use = new Button { Text = "Use Selected", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Set this prefab as the replacement target" };
        use.Pressed += UseReplacePick;
        var cancel = new Button { Text = "Cancel", TooltipText = "Close without changing the replacement target" };
        cancel.Pressed += () => { if (_repPickPanel != null) _repPickPanel.Visible = false; };
        row.AddChild(use); row.AddChild(cancel);
        vb.AddChild(row);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _repPickPanel.AddChild(vb);
        _uiLayer.AddChild(_repPickPanel);
        MakeFloating(_repPickPanel, "Choose Replacement", 430, 0);
    }

    void RebuildReplacePickerList()
    {
        if (_repPickList == null) return;
        _repPickList.Clear();
        _repPickPaths.Clear();
        string f = _repPickSearch?.Text ?? "";
        string[] toks = SearchTokens(f);
        if (_allPaths != null && _allPaths.Count > 0) LibEnsureSorted();
        if (_libSorted != null)
            foreach (var (p, text) in _libSorted)
            {
                if (!SearchMatch(p, toks) && !SearchMatch(text, toks)) continue;
                _repPickPaths.Add(p);
                _repPickList.AddItem(text);
                _repPickList.SetItemTooltip(_repPickList.ItemCount - 1, p);
            }
        CmScanDir();
        foreach (var m in _cmModels.Values.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!SearchMatch(m.Name, toks) && !SearchMatch(m.Path, toks)) continue;
            _repPickPaths.Add(m.Path);
            _repPickList.AddItem($"{m.Name}  (3D Model)");
            _repPickList.SetItemTooltip(_repPickList.ItemCount - 1, $"{m.Name}\n{m.Path}");
        }
        foreach (var kv in _cmLib.Where(kv => !_cmModels.ContainsKey(kv.Key)).OrderBy(kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase))
        {
            var m = kv.Value;
            if (!SearchMatch(m.Name, toks) && !SearchMatch(m.Path, toks)) continue;
            _repPickPaths.Add(m.Path);
            _repPickList.AddItem($"{m.Name}  (3D Model)");
            _repPickList.SetItemTooltip(_repPickList.ItemCount - 1, $"{m.Name}\n{m.Path}");
        }
        if (_repPickCount != null) _repPickCount.Text = $"{_repPickPaths.Count} prefab(s)";
        string want = ReplaceTargetPath();
        if (!string.IsNullOrEmpty(want))
        {
            int ix = _repPickPaths.FindIndex(p => string.Equals(p, want, StringComparison.OrdinalIgnoreCase));
            if (ix >= 0) _repPickList.Select(ix);
        }
    }

    void ReplacePickSelectedSync()
    {
        var sel = _repPickList?.GetSelectedItems();
        if (sel == null || sel.Length == 0) { if (_repPickCount != null) _repPickCount.Text = $"{_repPickPaths.Count} prefab(s)"; return; }
        int ix = sel[0];
        if (ix >= 0 && ix < _repPickPaths.Count && _repPickCount != null) _repPickCount.Text = $"{_repPickPaths.Count} prefab(s) - {System.IO.Path.GetFileName(_repPickPaths[ix])}";
    }

    void UseReplacePick()
    {
        if (_repPickList == null) return;
        var sel = _repPickList.GetSelectedItems();
        if (sel.Length == 0 || sel[0] < 0 || sel[0] >= _repPickPaths.Count) { GD.Print("[replace] pick a prefab first"); return; }
        _repTargetPath = _repPickPaths[sel[0]];
        SyncReplaceTarget();
        if (_repPickPanel != null) _repPickPanel.Visible = false;
        GD.Print($"[replace] replacement target -> {_repTargetPath}");
    }
}
