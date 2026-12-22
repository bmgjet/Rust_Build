using Godot;
using System.Linq;
using System.Collections.Generic;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Selection tools 2:
//   • Hide / Lock selection (Edit menu, H / Alt+H). Editor-only state kept in two HashSet<Inst> (never saved in the
//     .map). Hidden = Node.Visible off + not pickable; locked = visible but not pickable / movable / deletable.
//     Blocked instances are skipped by Pick/PickAll + ActiveSelection + the gizmo, and SelectionToolsTick purges them from
//     _selection every frame (covers every select-all / pattern / marquee / hierarchy path without per-site hooks) and
//     re-asserts Visible=false so the Visibility Filter / View ▸ Prefabs toggles never resurrect a hidden prefab.
//   • Hierarchy: sort A–Z / distance to camera / newest / oldest + "Hidden only" / "Locked only" filters.
//   • Inspector transform tools: copy/paste pos/rot/scale (editor clipboard), move to terrain under cursor, quick
//     ±90° about Rust X/Y/Z, configurable gizmo Ctrl-snap steps (prefs). Every edit is one TransformOp/CompositeOp.
//   • Prefab Brush spawn filter (splat / biome / topology any|all|none) + JSON palettes in user://brush_palettes.
public partial class Main
{
    // ================= Hide / Lock =================
    readonly HashSet<Inst> _selHidden = new();   // editor-only: hidden prefabs (Visible=false, not pickable)
    readonly HashSet<Inst> _selLocked = new();   // editor-only: locked prefabs (visible, not pickable/movable/deletable)

    bool SelBlocked(Inst ins) => ins != null && ins != _selHiddenKeep && !_selHiddenSel.Contains(ins) && (_selHidden.Contains(ins) || _selLocked.Contains(ins));   // _selHiddenKeep: hidden from the inspector, still selected

    // Visibility an un-hidden prefab returns to: honours View ▸ Prefabs and the Visibility Filter.
    bool SelDefaultVisible(Inst ins) => _prefabsVisible && !_hiddenByFilter.Contains(ins);

    int SetHidden(IEnumerable<Inst> list, bool hide)
    {
        int n = 0;
        foreach (var ins in list)
        {
            if (ins == null) continue;
            if (hide) { if (_selHidden.Add(ins)) n++; if (ins.Node != null && GodotObject.IsInstanceValid(ins.Node)) ins.Node.Visible = false; }
            else if (_selHidden.Remove(ins)) { n++; if (ins.Node != null && GodotObject.IsInstanceValid(ins.Node)) ins.Node.Visible = SelDefaultVisible(ins); }
        }
        return n;
    }

    int SetLocked(IEnumerable<Inst> list, bool locked)
    {
        int n = 0;
        foreach (var ins in list) { if (ins == null) continue; if (locked ? _selLocked.Add(ins) : _selLocked.Remove(ins)) n++; }
        return n;
    }

    void HideSelected()
    {
        var targets = ActiveSelection();
        if (targets.Count == 0) { GD.Print("[hide] nothing selected"); return; }
        int n = SetHidden(targets, true);
        Select(null);
        SelectionToolsChanged();
        GD.Print($"[hide] hid {n} prefab(s) (hidden total {_selHidden.Count}; Alt+H unhides all)");
    }

    void UnhideAll()
    {
        int n = SetHidden(_selHidden.ToList(), false);
        SelectionToolsChanged();
        GD.Print($"[hide] unhid {n} prefab(s)");
    }

    void LockSelected()
    {
        var targets = ActiveSelection();
        if (targets.Count == 0) { GD.Print("[lock] nothing selected"); return; }
        int n = SetLocked(targets, true);
        Select(null);
        SelectionToolsChanged();
        GD.Print($"[lock] locked {n} prefab(s) (locked total {_selLocked.Count})");
    }

    void UnlockAll()
    {
        int n = _selLocked.Count; _selLocked.Clear();
        SelectionToolsChanged();
        GD.Print($"[lock] unlocked {n} prefab(s)");
    }

    void SelectionToolsChanged()
    {
        if (_hier != null && _hier.Visible && (_hierFilterMode != 0)) RefreshHierarchy(_hierSearch?.Text);
    }

    // Remove hidden/locked instances from the selection set (keeps the "_selection contains _selected" invariant).
    void PurgeBlockedSelection()
    {
        int removed = _selection.Count > 0 ? _selection.RemoveAll(SelBlocked) : 0;
        if ((_selected != null && SelBlocked(_selected)) || (removed > 0 && _selected != null && !_selection.Contains(_selected)))
            SetPrimaryBox(_selection.Count > 0 ? _selection[0] : null);
    }

    // Per-frame (from _Process): drop stale entries (map reload frees the nodes), keep hidden prefabs hidden, purge selection.
    void SelectionToolsTick()
    {
        if (_selHidden.Count == 0 && _selLocked.Count == 0) return;
        if (_selHidden.Count > 0)
        {
            _selHidden.RemoveWhere(i => i == null || i.Node == null || !GodotObject.IsInstanceValid(i.Node));
            foreach (var i in _selHidden) if (i.Node.Visible) i.Node.Visible = false;
        }
        if (_selLocked.Count > 0) _selLocked.RemoveWhere(i => i == null || i.Node == null || !GodotObject.IsInstanceValid(i.Node));
        PurgeBlockedSelection();
    }

    // Edit ▸ Hide / Lock items (ids 140-143, Menus.cs).
    bool OnMenuEditSelTools2(long id)
    {
        switch (id)
        {
            case 140: HideSelected(); return true;
            case 141: UnhideAll(); return true;
            case 142: LockSelected(); return true;
            case 143: UnlockAll(); return true;
        }
        return false;
    }

    // Key hook (first thing in the _UnhandledInput key branch). H hides the selection (falls through to the old
    // golden-hour H when nothing is selected), Alt+H unhides all, Ctrl+Shift+T moves the selection to the cursor.
    bool SelectionToolsKey(InputEventKey k)
    {
        if (KB("edit.escape", k) && _mtcArmed) { _mtcArmed = false; RefreshTransformTools(); return false; }   // Keybinds.cs
        if (KB("edit.escape", k)) RegionPickCancel();
        if (KB("sel.unhide", k)) { UnhideAll(); return true; }
        if (KB("sel.hide", k) && !k.ShiftPressed && !_sculptMode && !_paintMode && ActiveSelection().Count > 0) { HideSelected(); return true; }
        if (KB("sel.tocursor", k)) { MoveSelectionToCursor(GetViewport().GetMousePosition()); return true; }
        return false;
    }

    // LMB hook: "Move to cursor" armed from the inspector → this click picks the terrain target.
    bool SelectionToolsMouseDown(Vector2 mouse)
    {
        if (RegionPickClick(mouse)) return true;   // Capture Region "Pick point on map" (CaptureRegionAndDrop.cs)
        if (UwPickClick(mouse)) return true;   // UnderwaterLabsUi.cs: Underwater Lab Generator "Pick"
        if (!_mtcArmed) return false;
        _mtcArmed = false;
        MoveSelectionToCursor(mouse);
        RefreshTransformTools();
        return true;
    }

    // ================= Hierarchy sort / filter =================
    int _hierSortMode;     // 0 A–Z, 1 distance to camera, 2 newest first, 3 oldest first
    int _hierFilterMode;   // 0 all, 1 hidden only, 2 locked only
    OptionButton _hierSortOpt, _hierFilterOpt;
    static readonly string[] HierSortNames = { "Sort: A–Z", "Sort: Distance", "Sort: Newest", "Sort: Oldest" };
    static readonly string[] HierFilterNames = { "All", "Hidden only", "Locked only", "Grouped only", "Entities only", "World prefabs only" };   // 3–5: HierarchyView.cs

    void BuildHierarchyExtras(VBoxContainer box)
    {
        BuildHierTabs(box);   // HierarchyLive.cs: Prefabs / Paths switch + auto refresh
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 4);
        _hierSortOpt = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "Row order: name, nearest instance to the camera, or placement order" };
        foreach (var s in HierSortNames) _hierSortOpt.AddItem(s);
        _hierSortOpt.Selected = _hierSortMode;
        _hierSortOpt.ItemSelected += ix => { _hierSortMode = (int)ix; RefreshHierarchy(_hierSearch?.Text); };
        _hierFilterOpt = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "Hidden only / Locked only: click a row to unhide/unlock + select those prefabs" };
        foreach (var s in HierFilterNames) _hierFilterOpt.AddItem(s);
        _hierFilterOpt.Selected = _hierFilterMode;
        _hierFilterOpt.ItemSelected += ix => { _hierFilterMode = (int)ix; RefreshHierarchy(_hierSearch?.Text); };
        var refresh = new Button { Text = "↻", FocusMode = Control.FocusModeEnum.None, TooltipText = "Refresh (distance sort follows the camera)" };
        refresh.Pressed += () => RefreshHierarchy(_hierSearch?.Text);
        row.AddChild(_hierSortOpt); row.AddChild(_hierFilterOpt); row.AddChild(refresh);
        HierarchyViewBuildView(row);   // HierarchyView.cs: Grouped / List view
        box.AddChild(row);
        BuildHierSelectRow(box);   // HierSelectAll.cs: Select All / Delete Selected
        // Type rows are added non-selectable, so ItemSelected never fires for them — route clicks here.
        if (_hierList == null) Callable.From(() => HookHierClicks()).CallDeferred(); else HookHierClicks();
    }

    bool _hierClickHooked;
    void HookHierClicks()
    {
        if (_hierClickHooked || _hierList == null) return;
        _hierClickHooked = true;
        _hierList.ItemClicked += (long idx, Vector2 at, long btn) =>
        {
            if (btn != (long)MouseButton.Left) return;
            int ix = (int)idx;
            if (ix < 0 || ix >= _hierList.ItemCount || _hierList.IsItemSelectable(ix)) return;   // selectable rows go via ItemSelected
            HierActivateRow(ix);
        };
    }

    void HierActivateRow(int ix)
    {
        if (ix < 0 || ix >= _hierFiltered.Count) return;
        if (HierarchyViewActivate(ix)) return;   // HierarchyView.cs: List view row
        string path = _hierFiltered[ix];
        if (!HierRowClickedExt(path)) SelectInstancesOfPath(path);
        FocusSelected();
    }

    // Hierarchy click with hide/lock awareness. Hidden/Locked-only views reveal (unhide/unlock) that type's blocked
    // instances and select them; the All view selects only the type's non-blocked instances. false = use the default.
    bool HierRowClickedExt(string path)
    {
        if (_hierFilterMode == 0 && _selHidden.Count == 0 && _selLocked.Count == 0) return false;
        var sel = new List<Inst>();
        foreach (var i in instances)
        {
            if (i.Deleted || i.Node == null || !i.Node.IsInsideTree() || PathOf(i) != path) continue;
            if (_hierFilterMode == 1) { if (_selHidden.Contains(i)) sel.Add(i); }
            else if (_hierFilterMode == 2) { if (_selLocked.Contains(i)) sel.Add(i); }
            else if (!SelBlocked(i) && HierarchyViewPass(i)) sel.Add(i);
        }
        if (_hierFilterMode == 1) foreach (var i in sel) _selHiddenSel.Add(i);   // HiddenSelect.cs: selected, still hidden
        else if (_hierFilterMode == 2) SetLocked(sel, false);
        _selection.Clear(); foreach (var i in sel) _selection.Add(i);
        SetPrimaryBox(sel.Count > 0 ? sel[0] : null);
        GD.Print($"[hier] {(_hierFilterMode == 1 ? "hidden, " : _hierFilterMode == 2 ? "unlocked+" : "")}selected {sel.Count} of '{System.IO.Path.GetFileName(path)}'");
        if (_hierFilterMode != 0) RefreshHierarchy(_hierSearch?.Text);
        return true;
    }

    // Non-default sort/filter rendering of the grouped type list. false = default (A–Z, All) → original code path.
    bool RefreshHierarchyExt(string filter)
    {
        HierNoteRefresh(-1);   // HierarchyLive.cs: list now matches the map
        if (_hierView == 1) { RefreshHierPaths(filter); return true; }
        if (_hierarchyViewList) { HierarchyViewRefreshList(filter); return true; }   // HierarchyView.cs
        if (_hierSortMode == 0 && _hierFilterMode == 0) return false;
        _hierList.Clear();
        _hierFiltered.Clear();
        filter = (filter ?? "").Trim().ToLowerInvariant();
        var counts = new Dictionary<string, int>();
        var dist = new Dictionary<string, float>();
        var newest = new Dictionary<string, int>();
        var oldest = new Dictionary<string, int>();
        var camPos = _cam != null ? _cam.GlobalPosition : Vector3.Zero;
        int total = 0;
        for (int ix = 0; ix < instances.Count; ix++)
        {
            var ins = instances[ix];
            if (ins.Deleted) continue;
            if (_hierFilterMode == 1 && !_selHidden.Contains(ins)) continue;
            if (_hierFilterMode == 2 && !_selLocked.Contains(ins)) continue;
            if (!HierarchyViewPass(ins)) continue;
            string path = PathOf(ins);
            if (string.IsNullOrEmpty(path)) continue;
            counts[path] = counts.TryGetValue(path, out int c) ? c + 1 : 1;
            total++;
            if (_hierSortMode == 1 && ins.Node != null && GodotObject.IsInstanceValid(ins.Node))
            {
                float d = (ins.Node.GlobalPosition - camPos).LengthSquared();
                if (!dist.TryGetValue(path, out float od) || d < od) dist[path] = d;
            }
            newest[path] = ix;                       // ascending walk → last write = highest index
            if (!oldest.ContainsKey(path)) oldest[path] = ix;
        }
        var keys = new List<string>(counts.Keys);
        switch (_hierSortMode)
        {
            case 1: keys.Sort((a, b) => dist.GetValueOrDefault(a, float.MaxValue).CompareTo(dist.GetValueOrDefault(b, float.MaxValue))); break;
            case 2: keys.Sort((a, b) => newest[b].CompareTo(newest[a])); break;
            case 3: keys.Sort((a, b) => oldest[a].CompareTo(oldest[b])); break;
            default: keys.Sort(System.StringComparer.OrdinalIgnoreCase); break;
        }
        string tag = HierarchyViewTag();
        int shown = 0;
        foreach (var path in keys)
        {
            string file = System.IO.Path.GetFileName(path);
            if (filter.Length > 0 && !SearchMatch(path, SearchTokens(filter))) continue;   // Console.cs: words in any order
            _hierFiltered.Add(path);
            string extra = _hierSortMode == 1 && dist.TryGetValue(path, out float d2) ? $"  {Mathf.Sqrt(d2):F0} m" : "";
            _hierList.AddItem($"{file}  ×{counts[path]}{tag}{extra}", null, false);
            string action = _hierFilterMode == 1 ? "unhide + select" : _hierFilterMode == 2 ? "unlock + select" : "select all";
            _hierList.SetItemTooltip(_hierList.ItemCount - 1, $"{path}\nclick: {action} {counts[path]} of this type");
            shown++;
        }
        if (_hierCount != null) _hierCount.Text = $"{shown} types · {total}{tag} instances";
        return true;
    }

    // ================= Transform utilities =================
    float _snapMove = 1f, _snapRot = 15f, _snapScale = 0.1f;   // gizmo Ctrl-snap steps (prefs [gizmo])
    Vector3 _xfClipPos; Basis _xfClipRot = Basis.Identity; Vector3 _xfClipScale = Vector3.One;
    bool _xfClipHasPos, _xfClipHasRot, _xfClipHasScale;
    bool _mtcArmed;   // "Move to cursor": next viewport LMB picks the terrain point
    VBoxContainer _ttBox; Button _ttToggle, _ttMtcBtn; Label _ttClipLabel;
    SpinBox _ttSnapMove, _ttSnapRot, _ttSnapScale;

    float GzSnapScale(float f) => Mathf.Max(Mathf.Max(0.01f, _snapScale), Snap(f, _snapScale));

    void LoadPrefsSelTools2(ConfigFile cf)
    {
        _snapMove = Mathf.Max(0.001f, (float)(double)cf.GetValue("gizmo", "snapMove", (double)_snapMove));
        _snapRot = Mathf.Max(0.01f, (float)(double)cf.GetValue("gizmo", "snapRot", (double)_snapRot));
        _snapScale = Mathf.Max(0.001f, (float)(double)cf.GetValue("gizmo", "snapScale", (double)_snapScale));
        if (_ttSnapMove != null) { _ttSnapMove.SetValueNoSignal(_snapMove); _ttSnapRot.SetValueNoSignal(_snapRot); _ttSnapScale.SetValueNoSignal(_snapScale); }
        LoadPrefsHierLive(cf);
    }

    void SavePrefsSelTools2(ConfigFile cf)
    {
        cf.SetValue("gizmo", "snapMove", (double)_snapMove);
        cf.SetValue("gizmo", "snapRot", (double)_snapRot);
        cf.SetValue("gizmo", "snapScale", (double)_snapScale);
        SavePrefsHierLive(cf);
    }

    Button TtBtn(string text, string tip, System.Action a)
    {
        var b = new Button { Text = text, TooltipText = tip, FocusMode = Control.FocusModeEnum.None };
        b.Pressed += a;
        return b;
    }

    // Appended to the selection inspector (collapsible so the bottom-anchored panel stays compact).
    void BuildInspectorTools2(VBoxContainer vb)
    {
        _ttToggle = new Button { Text = "Transform tools ▸", ToggleMode = true, FocusMode = Control.FocusModeEnum.None, Alignment = HorizontalAlignment.Left };
        vb.AddChild(_ttToggle);
        _ttBox = new VBoxContainer { Visible = false };
        _ttBox.AddThemeConstantOverride("separation", 3);
        vb.AddChild(_ttBox);
        _ttToggle.Toggled += on =>
        {
            _ttBox.Visible = on; _ttToggle.Text = on ? "Transform tools ▾" : "Transform tools ▸";
            if (_insp != null) { _insp.ResetSize(); Callable.From(() => ClampInspectorOnScreen()).CallDeferred(); }
        };
        var r1 = new HBoxContainer(); r1.AddThemeConstantOverride("separation", 3);
        r1.AddChild(new Label { Text = "Copy" });
        r1.AddChild(TtBtn("Pos", "Copy the primary's position", () => CopyTransformPart(0)));
        r1.AddChild(TtBtn("Rot", "Copy the primary's rotation", () => CopyTransformPart(1)));
        r1.AddChild(TtBtn("Scl", "Copy the primary's scale", () => CopyTransformPart(2)));
        r1.AddChild(new Label { Text = " Paste" });
        r1.AddChild(TtBtn("Pos", "Paste position (multi-selection moves as a group: the primary lands on it)", () => PasteTransformPart(0)));
        r1.AddChild(TtBtn("Rot", "Paste rotation onto every selected prefab (keeps their scale)", () => PasteTransformPart(1)));
        r1.AddChild(TtBtn("Scl", "Paste scale onto every selected prefab (keeps their rotation)", () => PasteTransformPart(2)));
        _ttBox.AddChild(r1);
        _ttClipLabel = new Label { Text = "" };
        _ttClipLabel.AddThemeColorOverride("font_color", new Color(0.6f, 0.75f, 0.9f));
        _ttBox.AddChild(_ttClipLabel);
        var r2 = new HBoxContainer(); r2.AddThemeConstantOverride("separation", 3);
        r2.AddChild(new Label { Text = "Rot 90°" });
        string[] ax = { "X", "Y", "Z" };
        for (int a = 0; a < 3; a++)
        {
            int axis = a;
            r2.AddChild(TtBtn(ax[a] + "−", $"Rotate the selection −90° about Rust {ax[a]}", () => QuickRotate(axis, -90f)));
            r2.AddChild(TtBtn(ax[a] + "+", $"Rotate the selection +90° about Rust {ax[a]}", () => QuickRotate(axis, 90f)));
        }
        _ttBox.AddChild(r2);
        var r3 = new HBoxContainer(); r3.AddThemeConstantOverride("separation", 3);
        _ttMtcBtn = TtBtn("Move to cursor", "Click, then click the terrain: the selection moves there (Ctrl+Shift+T = terrain under the mouse now). Esc cancels.", () => { _mtcArmed = !_mtcArmed; RefreshTransformTools(); });
        r3.AddChild(_ttMtcBtn);
        r3.AddChild(TtBtn("Hide (H)", "Hide the selection (Alt+H unhides all)", HideSelected));
        r3.AddChild(TtBtn("Lock", "Lock the selection (Edit ▸ Hide / Lock ▸ Unlock All)", LockSelected));
        _ttBox.AddChild(r3);
        var r4 = new HBoxContainer(); r4.AddThemeConstantOverride("separation", 3);
        r4.AddChild(new Label { Text = "Ctrl-snap", TooltipText = "Gizmo snap steps while Ctrl is held: move m / rotate ° / scale" });
        _ttSnapMove = new SpinBox { MinValue = 0.01, MaxValue = 100, Step = 0.01, Value = _snapMove, Suffix = "m", CustomMinimumSize = new Vector2(84, 0), TooltipText = "Move snap (m)" };
        _ttSnapRot = new SpinBox { MinValue = 0.1, MaxValue = 180, Step = 0.1, Value = _snapRot, Suffix = "°", CustomMinimumSize = new Vector2(80, 0), TooltipText = "Rotate snap (degrees)" };
        _ttSnapScale = new SpinBox { MinValue = 0.01, MaxValue = 10, Step = 0.01, Value = _snapScale, Suffix = "×", CustomMinimumSize = new Vector2(80, 0), TooltipText = "Scale snap (factor step)" };
        _ttSnapMove.ValueChanged += v => { _snapMove = (float)v; SavePrefs(); };
        _ttSnapRot.ValueChanged += v => { _snapRot = (float)v; SavePrefs(); };
        _ttSnapScale.ValueChanged += v => { _snapScale = (float)v; SavePrefs(); };
        r4.AddChild(_ttSnapMove); r4.AddChild(_ttSnapRot); r4.AddChild(_ttSnapScale);
        _ttBox.AddChild(r4);
        RefreshTransformTools();
    }

    void ClampInspectorOnScreen()
    {
        if (_insp == null) return;
        var vs = GetViewport().GetVisibleRect().Size;
        var sz = _insp.GetCombinedMinimumSize();
        float y = Mathf.Clamp(_insp.Position.Y, 0f, Mathf.Max(0f, vs.Y - sz.Y - 8f));
        if (!Mathf.IsEqualApprox(y, _insp.Position.Y)) _insp.Position = new Vector2(_insp.Position.X, y);
    }

    void RefreshTransformTools()
    {
        if (_ttClipLabel != null)
            _ttClipLabel.Text = "clipboard: " +
                (_xfClipHasPos ? $"pos ({_xfClipPos.X:F1},{_xfClipPos.Y:F1},{-_xfClipPos.Z:F1}) " : "pos – ") +
                (_xfClipHasRot ? $"rot ({GameEuler(_xfClipRot).X:F0},{GameEuler(_xfClipRot).Y:F0},{GameEuler(_xfClipRot).Z:F0}) " : "rot – ") +
                (_xfClipHasScale ? $"scl ({_xfClipScale.X:F2},{_xfClipScale.Y:F2},{_xfClipScale.Z:F2})" : "scl –");
        if (_ttMtcBtn != null) _ttMtcBtn.Text = _mtcArmed ? "Click terrain… (Esc)" : "Move to cursor";
    }

    Inst PrimaryOf(List<Inst> targets) => _selected != null && targets.Contains(_selected) ? _selected : (targets.Count > 0 ? targets[0] : null);

    // Apply new global transforms as ONE undo step (TransformOp, or CompositeOp for several). Returns ops pushed.
    int ApplyTransformsUndoable(List<(Inst ins, GTransform after)> edits, string label)
    {
        var ops = new List<IUndoable>();
        bool trig = false;
        foreach (var (ins, after) in edits)
        {
            if (ins?.Node == null || !ins.Node.IsInsideTree()) continue;
            var before = ins.Node.GlobalTransform;
            if (before == after) continue;
            ins.Node.GlobalTransform = after;
            ins.Modified = true;
            ops.Add(new TransformOp(this, ins, before, after));
            if (IsTriggerVolume(PathOf(ins))) trig = true;
        }
        if (ops.Count == 0) return 0;
        Push(ops.Count == 1 && !label.StartsWith("AI: ") ? ops[0] : new CompositeOp(label, ops));   // AI edits keep their "AI: …" label in the undo history
        if (trig) { RebuildWaterCullVolumes(); BuildWaterMesh(); }
        if (_selected != null) SetPrimaryBox(_selected);
        _inspPopulatedFor = null;   // re-read the numeric fields next frame
        return ops.Count;
    }

    static Basis RotOnly(Basis b)
    {
        float sx = b.X.Length(), sy = b.Y.Length(), sz = b.Z.Length();
        if (sx < 1e-6f) sx = 1f; if (sy < 1e-6f) sy = 1f; if (sz < 1e-6f) sz = 1f;
        return new Basis(b.X / sx, b.Y / sy, b.Z / sz);
    }
    static Basis RotScale(Basis rot, Vector3 s) => new Basis(rot.X * s.X, rot.Y * s.Y, rot.Z * s.Z);

    // part: 0 position, 1 rotation, 2 scale — from the primary selection into the editor clipboard.
    bool CopyTransformPart(int part)
    {
        var targets = ActiveSelection();
        var p = PrimaryOf(targets);
        if (p == null) { GD.Print("[xfclip] nothing selected"); return false; }
        DecomposeTRS(p.Node.GlobalTransform, out var pos, out _, out var scl);
        if (part == 0) { _xfClipPos = pos; _xfClipHasPos = true; }
        else if (part == 1) { _xfClipRot = RotOnly(p.Node.GlobalTransform.Basis); _xfClipHasRot = true; }
        else { _xfClipScale = scl; _xfClipHasScale = true; }
        RefreshTransformTools();
        GD.Print($"[xfclip] copied {(part == 0 ? "position" : part == 1 ? "rotation" : "scale")} from #{p.MapIndex}");
        return true;
    }

    int PasteTransformPart(int part)
    {
        if ((part == 0 && !_xfClipHasPos) || (part == 1 && !_xfClipHasRot) || (part == 2 && !_xfClipHasScale)) { GD.Print("[xfclip] clipboard empty for that part"); return 0; }
        var targets = ActiveSelection();
        if (targets.Count == 0) { GD.Print("[xfclip] nothing selected"); return 0; }
        var edits = new List<(Inst, GTransform)>();
        if (part == 0)
        {
            var delta = _xfClipPos - PrimaryOf(targets).Node.GlobalPosition;   // group keeps its layout; primary lands on the copied point
            foreach (var t in targets) { var x = t.Node.GlobalTransform; x.Origin += delta; edits.Add((t, x)); }
        }
        else
        {
            foreach (var t in targets)
            {
                var x = t.Node.GlobalTransform;
                DecomposeTRS(x, out _, out _, out var scl);
                var rot = RotOnly(x.Basis);
                x.Basis = part == 1 ? RotScale(_xfClipRot, scl) : RotScale(rot, _xfClipScale);
                edits.Add((t, x));
            }
        }
        int n = ApplyTransformsUndoable(edits, part == 0 ? "paste position" : part == 1 ? "paste rotation" : "paste scale");
        GD.Print($"[xfclip] pasted {(part == 0 ? "position" : part == 1 ? "rotation" : "scale")} onto {n} prefab(s)");
        return n;
    }

    // Rust axes in Godot space: X = +X, Y = +Y, Z (north) = −Z. Multi-selection rotates rigidly about its centroid.
    int QuickRotate(int axis, float deg)
    {
        var targets = ActiveSelection();
        if (targets.Count == 0) { GD.Print("[qrot] nothing selected"); return 0; }
        var ax = axis == 0 ? Vector3.Right : axis == 1 ? Vector3.Up : Vector3.Forward;   // Vector3.Forward = (0,0,-1)
        var rot = new Basis(ax, Mathf.DegToRad(deg));
        var pivot = Vector3.Zero; foreach (var t in targets) pivot += t.Node.GlobalPosition; pivot /= targets.Count;
        bool cp = CpePivotOn; pivot = CpePivotOr(pivot);   // CpePivot.cs
        var edits = new List<(Inst, GTransform)>();
        foreach (var t in targets)
        {
            var x = t.Node.GlobalTransform;
            var o = targets.Count == 1 && !cp ? x.Origin : pivot + rot * (x.Origin - pivot);
            edits.Add((t, new GTransform(rot * x.Basis, o)));
        }
        int n = ApplyTransformsUndoable(edits, "rotate 90");
        GD.Print($"[qrot] {(deg > 0 ? "+" : "")}{deg:F0}° about {"XYZ"[axis]} on {n} prefab(s)");
        return n;
    }

    // Move the selection so the primary sits at `p` (group keeps its layout).
    int MoveSelectionToPoint(Vector3 p)
    {
        var targets = ActiveSelection();
        if (targets.Count == 0) { GD.Print("[mtc] nothing selected"); return 0; }
        var delta = p - PrimaryOf(targets).Node.GlobalPosition;
        var edits = new List<(Inst, GTransform)>();
        foreach (var t in targets) { var x = t.Node.GlobalTransform; x.Origin += delta; edits.Add((t, x)); }
        return ApplyTransformsUndoable(edits, "move to cursor");
    }

    void MoveSelectionToCursor(Vector2 mouse)
    {
        if (_cam == null) return;
        if (!RayTerrain(_cam.ProjectRayOrigin(mouse), _cam.ProjectRayNormal(mouse), out var hit)) { GD.Print("[mtc] no terrain under cursor"); return; }
        int n = MoveSelectionToPoint(hit);
        GD.Print($"[mtc] moved {n} prefab(s) to ({hit.X:F1},{hit.Y:F1},{hit.Z:F1})");
    }

    // ================= Prefab Brush spawn filter + palettes =================
    bool _bfEnabled;
    int _bfSplatMask, _bfBiomeMask, _bfTopoMask, _bfTopoMode;   // topo mode: 0 any, 1 all, 2 none
    CheckButton _bfToggle; MenuButton _bfSplatBtn, _bfBiomeBtn, _bfTopoBtn; OptionButton _bfTopoModeOpt;
    LineEdit _bpName; OptionButton _bpList; HSlider _brushSpacingSlider;
    static readonly string[] BrushTopoModeNames = { "any", "all", "none" };
    static string BrushPaletteDir => UserFile("brush_palettes");

    // Pure predicate: splat = dominant splat layer (-1 none), biome = dominant biome (-1 none), topo = bitmask.
    // A zero mask disables that criterion.
    static bool BrushFilterPass(int splat, int biome, int topo, int splatMask, int biomeMask, int topoMask, int topoMode)
    {
        if (splatMask != 0 && (splat < 0 || splat > 30 || (splatMask & (1 << splat)) == 0)) return false;
        if (biomeMask != 0 && (biome < 0 || biome > 30 || (biomeMask & (1 << biome)) == 0)) return false;
        if (topoMask != 0)
        {
            int hit = topo & topoMask;
            bool ok = topoMode == 1 ? hit == topoMask : topoMode == 2 ? hit == 0 : hit != 0;
            if (!ok) return false;
        }
        return true;
    }

    // Dominant (highest-weight) splat layer at a Godot world position; -1 without splat data.
    int DominantSplatAt(float wx, float wz)
    {
        if (_splat == null || _splatRes < 2) return -1;
        int sr = _splatRes, plane = sr * sr;
        float mps = _splatSize / (float)sr;
        int col = System.Math.Clamp((int)System.Math.Round((wx + _splatSize * 0.5f) / mps), 0, sr - 1);
        int row = System.Math.Clamp((int)System.Math.Round((wz + _splatSize * 0.5f) / mps), 0, sr - 1);
        int layers = System.Math.Min(8, _splat.Length / plane), best = -1, bestW = -1;
        for (int l = 0; l < layers; l++) { int w = _splat[l * plane + row * sr + col]; if (w > bestW) { bestW = w; best = l; } }
        return best;
    }

    // Hook in BrushStampOne: false = skip this stamp point.
    bool BrushSpawnAllowed(float wx, float wz)
    {
        if (!_bfEnabled || (_bfSplatMask == 0 && _bfBiomeMask == 0 && _bfTopoMask == 0)) return true;
        int splat = _bfSplatMask != 0 ? DominantSplatAt(wx, wz) : -1;
        int biome = _bfBiomeMask != 0 ? (_biomeMap?.data != null && _biomeRes >= 2 ? BiomeAt(wx, wz) : -1) : -1;
        int topo = _bfTopoMask != 0 && _topo != null && _topoRes >= 2 ? TopoAtWorld(wx, wz) : 0;
        return BrushFilterPass(splat, biome, topo, _bfSplatMask, _bfBiomeMask, _bfTopoMask, _bfTopoMode);
    }

    MenuButton BrushMaskMenu(string title, string[] names, System.Func<int> get, System.Action<int> set)
    {
        var mb = new MenuButton { Text = title, Flat = false, FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        var pm = mb.GetPopup();
        pm.HideOnCheckableItemSelection = false;
        for (int i = 0; i < names.Length; i++) { pm.AddCheckItem(names[i], i); pm.SetItemChecked(i, (get() & (1 << i)) != 0); }
        pm.IndexPressed += ix =>
        {
            int i = (int)ix;
            pm.ToggleItemChecked(i);
            int m = get();
            m = pm.IsItemChecked(i) ? m | (1 << i) : m & ~(1 << i);
            set(m);
            RefreshBrushFilterUi();
        };
        return mb;
    }

    static string MaskSummary(int mask, string[] names)
    {
        if (mask == 0) return "any";
        var on = new List<string>();
        for (int i = 0; i < names.Length; i++) if ((mask & (1 << i)) != 0) on.Add(names[i]);
        return on.Count > 2 ? $"{on.Count} sel" : string.Join("+", on);
    }

    void RefreshBrushFilterUi()
    {
        if (_bfToggle != null) _bfToggle.SetPressedNoSignal(_bfEnabled);
        void Sync(MenuButton b, string t, int mask, string[] names)
        {
            if (b == null) return;
            b.Text = $"{t}: {MaskSummary(mask, names)}";
            var pm = b.GetPopup();
            for (int i = 0; i < pm.ItemCount && i < names.Length; i++) pm.SetItemChecked(i, (mask & (1 << i)) != 0);
        }
        Sync(_bfSplatBtn, "Splat", _bfSplatMask, SplatLayerNames);
        Sync(_bfBiomeBtn, "Biome", _bfBiomeMask, BiomeLayerNames);
        Sync(_bfTopoBtn, "Topo", _bfTopoMask, TopologyLayerNames);
        if (_bfTopoModeOpt != null) _bfTopoModeOpt.Selected = Mathf.Clamp(_bfTopoMode, 0, 2);
    }

    // Appended to the Prefab Brush panel (spacing slider passed in so palette loads can update it).
    void BuildBrushPanelExtras(VBoxContainer box, HSlider spacing)
    {
        _brushSpacingSlider = spacing;
        box.AddChild(new HSeparator());
        _bfToggle = new CheckButton { Text = "Spawn filter (only stamp where…)", ButtonPressed = _bfEnabled, FocusMode = Control.FocusModeEnum.None };
        _bfToggle.Toggled += on => { _bfEnabled = on; GD.Print($"[brush] spawn filter={(on ? "on" : "off")} splat={_bfSplatMask:X} biome={_bfBiomeMask:X} topo={_bfTopoMask:X}/{BrushTopoModeNames[_bfTopoMode]}"); };
        box.AddChild(_bfToggle);
        var rowF = new HBoxContainer(); rowF.AddThemeConstantOverride("separation", 3);
        _bfSplatBtn = BrushMaskMenu("Splat", SplatLayerNames, () => _bfSplatMask, m => _bfSplatMask = m);
        _bfBiomeBtn = BrushMaskMenu("Biome", BiomeLayerNames, () => _bfBiomeMask, m => _bfBiomeMask = m);
        rowF.AddChild(_bfSplatBtn); rowF.AddChild(_bfBiomeBtn);
        box.AddChild(rowF);
        var rowT = new HBoxContainer(); rowT.AddThemeConstantOverride("separation", 3);
        _bfTopoBtn = BrushMaskMenu("Topo", TopologyLayerNames, () => _bfTopoMask, m => _bfTopoMask = m);
        _bfTopoModeOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Topology match: any / all / none of the chosen bits" };
        foreach (var n in BrushTopoModeNames) _bfTopoModeOpt.AddItem(n);
        _bfTopoModeOpt.ItemSelected += ix => _bfTopoMode = (int)ix;
        rowT.AddChild(_bfTopoBtn); rowT.AddChild(_bfTopoModeOpt);
        box.AddChild(rowT);
        box.AddChild(new HSeparator());
        var rowP = new HBoxContainer(); rowP.AddThemeConstantOverride("separation", 3);
        _bpName = new LineEdit { PlaceholderText = "brush preset name", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rowP.AddChild(_bpName);
        var bSave = new Button { Text = "Save preset", FocusMode = Control.FocusModeEnum.None, TooltipText = "Save the list and brush settings as a preset" };
        bSave.Pressed += () => { var f = SaveBrushPalette(_bpName.Text); if (f != null) RefreshPaletteList(System.IO.Path.GetFileNameWithoutExtension(f)); };
        rowP.AddChild(bSave);
        box.AddChild(rowP);
        var rowL = new HBoxContainer(); rowL.AddThemeConstantOverride("separation", 3);
        _bpList = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None };
        rowL.AddChild(_bpList);
        var bLoad = new Button { Text = "Load", FocusMode = Control.FocusModeEnum.None };
        bLoad.Pressed += () => { if (_bpList.Selected >= 0 && _bpList.ItemCount > 0) LoadBrushPalette(_bpList.GetItemText(_bpList.Selected)); };
        rowL.AddChild(bLoad);
        var bRef = new Button { Text = "↻", FocusMode = Control.FocusModeEnum.None, TooltipText = "Rescan the saved brush presets" };
        bRef.Pressed += () => RefreshPaletteList(null);
        rowL.AddChild(bRef);
        box.AddChild(rowL);
        RefreshBrushFilterUi();
        RefreshPaletteList(null);
    }

    void RefreshPaletteList(string select)
    {
        if (_bpList == null) return;
        _bpList.Clear();
        try
        {
            if (System.IO.Directory.Exists(BrushPaletteDir))
                foreach (var f in System.IO.Directory.GetFiles(BrushPaletteDir, "*.json").OrderBy(s => s))
                {
                    string n = System.IO.Path.GetFileNameWithoutExtension(f);
                    _bpList.AddItem(n);
                    if (n == select) _bpList.Selected = _bpList.ItemCount - 1;
                }
        }
        catch { }
    }

    sealed class BrushPaletteItemDto { public string path; public float minScale = 1f, maxScale = 1f; public bool rotX, rotY, rotZ; public float weight = 1f, yawMin, yawMax = 360f, tilt = 180f, offsetY, spacing; public bool align, enabled = true; }
    sealed class BrushPaletteDto
    {
        public int version = 2; public string name; public float spacing = 4f, radius, perStamp = 1f;
        public List<BrushPaletteItemDto> items = new();
        public bool filterOn; public int splatMask, biomeMask, topoMask, topoMode;
    }
    static readonly System.Text.Json.JsonSerializerOptions BrushPaletteJson = new() { IncludeFields = true, WriteIndented = true };

    static string SafePaletteName(string name)
    {
        name = (name ?? "").Trim();
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Length == 0 ? "palette" : name;
    }

    // Write the brush item list + spacing + spawn filter to user://brush_palettes/<name>.json. Returns the file path.
    string SaveBrushPalette(string name)
    {
        name = SafePaletteName(name);
        var dto = new BrushPaletteDto
        {
            name = name, spacing = _brushSpacing, radius = _brushRadius, perStamp = _brushPerStamp, filterOn = _bfEnabled,
            splatMask = _bfSplatMask, biomeMask = _bfBiomeMask, topoMask = _bfTopoMask, topoMode = _bfTopoMode,
            items = _brushItems.Select(i => new BrushPaletteItemDto { path = i.Path, minScale = i.MinScale, maxScale = i.MaxScale, rotX = i.RotX, rotY = i.RotY, rotZ = i.RotZ,
                weight = i.Weight, yawMin = i.YawMin, yawMax = i.YawMax, tilt = i.Tilt, offsetY = i.OffsetY, spacing = i.Spacing, align = i.Align, enabled = i.Enabled }).ToList(),
        };
        try
        {
            System.IO.Directory.CreateDirectory(BrushPaletteDir);
            string f = System.IO.Path.Combine(BrushPaletteDir, name + ".json");
            System.IO.File.WriteAllText(f, System.Text.Json.JsonSerializer.Serialize(dto, BrushPaletteJson));
            GD.Print($"[brush] palette saved '{name}' items={dto.items.Count} -> {f}");
            if (_status != null) _status.Text = $"brush preset saved: {name}";
            return f;
        }
        catch (System.Exception ex) { GD.Print($"[brush] palette save failed: {ex.Message}"); return null; }
    }

    bool LoadBrushPalette(string name)
    {
        string f = System.IO.Path.Combine(BrushPaletteDir, SafePaletteName(name) + ".json");
        BrushPaletteDto dto;
        try { dto = System.Text.Json.JsonSerializer.Deserialize<BrushPaletteDto>(System.IO.File.ReadAllText(f), BrushPaletteJson); }
        catch (System.Exception ex) { GD.Print($"[brush] palette load failed '{name}': {ex.Message}"); return false; }
        if (dto == null) return false;
        _brushItems.Clear();
        foreach (var i in dto.items ?? new())
            if (!string.IsNullOrEmpty(i.path))
                _brushItems.Add(new BrushItem { Path = i.path, MinScale = i.minScale, MaxScale = i.maxScale, RotX = i.rotX, RotY = i.rotY, RotZ = i.rotZ,
                    Weight = i.weight, YawMin = i.yawMin, YawMax = i.yawMax, Tilt = i.tilt, OffsetY = i.offsetY, Spacing = i.spacing, Align = i.align, Enabled = i.enabled });
        _brushSpacing = dto.spacing > 0f ? dto.spacing : _brushSpacing;
        if (dto.version >= 2) { _brushRadius = Mathf.Max(0f, dto.radius); _brushPerStamp = System.Math.Max(1, (int)dto.perStamp); }
        _brushSpacingSlider?.SetValueNoSignal(_brushSpacing);
        _bfEnabled = dto.filterOn; _bfSplatMask = dto.splatMask; _bfBiomeMask = dto.biomeMask; _bfTopoMask = dto.topoMask; _bfTopoMode = Mathf.Clamp(dto.topoMode, 0, 2);
        _brushEditIx = _brushItems.Count > 0 ? 0 : -1;
        RefreshBrushPanel();
        RefreshBrushFilterUi();
        if (_bpName != null) _bpName.Text = SafePaletteName(name);
        GD.Print($"[brush] palette loaded '{name}' items={_brushItems.Count} spacing={_brushSpacing} filter={_bfEnabled}");
        return true;
    }

}
