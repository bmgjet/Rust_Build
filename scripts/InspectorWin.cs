using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Inspector redesign: the inspector is a fixed-width side window; the prefab's component / node tree moved to its own
// Components window (button in the inspector). The old scroll area held one unwrapped label with the whole tree, so
// UiFix widened the window to the longest tree line (1060–1350 px). Category: click it to edit (undoable, saved, co-op).
public partial class Main
{
    const float InspW = 380f;
    Label _inspSummary; Button _inspCompBtn;
    PanelContainer _compPanel; Label _compText, _compHead; string _compShownFor, _compShownText;

    // Hook (end of BuildInspector, after MakeFloating).
    void InspectorCompact(VBoxContainer vb)
    {
        int at = 1;
        foreach (var c in vb.GetChildren())
        {
            if (c is ScrollContainer sc && _inspLabel != null && sc.IsAncestorOf(_inspLabel)) { sc.Visible = false; sc.CustomMinimumSize = Vector2.Zero; at = sc.GetIndex(); }
            else if (c is Label l && l.Text == "SELECTION") l.Visible = false;   // the title bar names the selection
        }
        _inspSummary = new Label { Name = "InspSummary", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(InspW - 24, 0), MouseFilter = Control.MouseFilterEnum.Pass };
        _inspSummary.AddThemeFontSizeOverride("font_size", 13);
        vb.AddChild(_inspSummary);
        vb.MoveChild(_inspSummary, at);
        _inspCompBtn = new Button { Text = "Components…", FocusMode = Control.FocusModeEnum.None, Alignment = HorizontalAlignment.Left, TooltipText = "Show the prefab's node / component tree in its own window" };
        _inspCompBtn.Pressed += ToggleComponentsWindow;
        vb.AddChild(_inspCompBtn);
        vb.MoveChild(_inspCompBtn, at + 1);
        BuildComponentsWindow();
        ComponentsWindowCopyNameInit();   // ComponentsWindow.cs
        _insp.CustomMinimumSize = new Vector2(InspW, 0);
    }

    // Main._Process hook (replaces the old long label text).
    void InspSetSummary(string path)
    {
        if (_inspSummary == null || _selected == null) return;
        string t = $"{System.IO.Path.GetFileName(path ?? "?")}  (#{_selected.MapIndex})" + (_selection.Count > 1 ? $"  · {_selection.Count} selected" : "") +
                   $"\n{KBText("edit.nudge.n")} {KBText("edit.nudge.s")} {KBText("edit.nudge.w")} {KBText("edit.nudge.e")} / {KBText("edit.nudge.up")} {KBText("edit.nudge.down")} nudge (Shift ×10) · {KBText("edit.rotate")} rotate {"XYZ"[_rotKeyAxis]}";
        if (_inspSummary.Text != t) { _inspSummary.Text = t; _inspSummary.TooltipText = path ?? ""; }
        int n = string.IsNullOrEmpty(_inspComponents) ? 0 : _inspComponents.Count(ch => ch == '\n') + 1;
        string bt = n == 0 ? "Components (none)" : $"Components ({n} lines)…";
        if (_inspCompBtn.Text != bt) _inspCompBtn.Text = bt;
        _inspCompBtn.Disabled = n == 0;
    }

    // ---------------- Components window ----------------
    void BuildComponentsWindow()
    {
        if (_compPanel != null) return;
        var vs = GetViewport().GetVisibleRect().Size;
        _compPanel = new PanelContainer { Name = "ComponentsPanel", Visible = false, Position = new Vector2(Mathf.Max(8, InspW + 30), 80) };
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 6);
        _compHead = new Label { AutowrapMode = TextServer.AutowrapMode.Arbitrary, CustomMinimumSize = new Vector2(460, 0) };
        _compHead.AddThemeColorOverride("font_color", new Color(0.75f, 0.9f, 0.7f));
        vb.AddChild(_compHead);
        var sc = new ScrollContainer { Name = "CompScroll", CustomMinimumSize = new Vector2(460, Mathf.Round(Mathf.Min(520f, vs.Y * 0.55f))), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _compText = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(440, 0) };
        _compText.AddThemeFontSizeOverride("font_size", 13);
        sc.AddChild(_compText);
        vb.AddChild(sc);
        ComponentsWindowCompInit(vb, sc);   // ComponentsWindow.cs: selectable tree
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        var copy = new Button { Text = "Copy", FocusMode = Control.FocusModeEnum.None, TooltipText = "Copy the path and the tree to the clipboard" };
        copy.Pressed += () => DisplayServer.ClipboardSet((_compHead.Text ?? "") + "\n" + (_compText.Text ?? ""));
        row.AddChild(copy);
        if (_compMoreBtn != null) { _compMoreBtn.GetParent()?.RemoveChild(_compMoreBtn); row.AddChild(_compMoreBtn); }   // "… N more nodes" paging (UiFloatingPanels.cs)
        ComponentsWindowCompButtons(row);
        vb.AddChild(row);
        _compPanel.AddChild(vb);
        _uiLayer.AddChild(_compPanel);
        MakeFloating(_compPanel, "Components", 480, 0);
    }

    public void ToggleComponentsWindow()
    {
        BuildComponentsWindow();
        _compPanel.Visible = !_compPanel.Visible;
        if (_compPanel.Visible) { _compShownFor = null; InspWinTick(); _compPanel.MoveToFront(); }
    }

    // UiPassTick hook: the Components window follows the selection.
    void InspWinTick()
    {
        ComponentsWindowCompTick();   // ComponentsWindow.cs
        if (_compPanel == null || !_compPanel.Visible) return;
        var s = InstAlive(_selected) ? _selected : null;
        string path = s == null ? null : InstPath(s);
        string key = s == null ? "" : $"{s.GetHashCode()}|{path}";
        string txt = s == null ? "Select a prefab to see its components." : string.IsNullOrEmpty(_inspComponents) ? "(no components)" : _inspComponents;
        if (key == _compShownFor && txt == _compShownText) return;
        _compShownFor = key; _compShownText = txt;
        _compHead.Text = s == null ? "" : $"{InstName(s)}  (#{s.MapIndex})\n{path}";
        _compHead.Visible = s != null;
        _compText.Text = txt;
        var title = _compPanel.GetNodeOrNull("FloatRoot/TitleBar")?.GetChild(0)?.GetChild(0) as Label;
        if (title != null) title.Text = s == null ? "Components" : $"Components — {InstName(s)}";
        ComponentsWindowCompRebuild(s);
    }

    // ---------------- Category: click to edit ----------------
    HBoxContainer _catRow; LineEdit _catEdit; Button _catPen; Inst _catFor; bool _catEditing;

    // UiPassInit hook (replaces the read-only category label).
    void BuildCategoryRow(VBoxContainer vb)
    {
        _catRow = new HBoxContainer { Name = "InspCategoryRow", Visible = false };
        _catRow.AddThemeConstantOverride("separation", 4);
        _inspCat = new Label
        {
            Name = "InspCategory", MouseFilter = Control.MouseFilterEnum.Stop, MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            AutowrapMode = TextServer.AutowrapMode.Arbitrary, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(InspW - 70, 0),
            TooltipText = "PrefabData.category — saved with this prefab in the map (\"Decor\" for newly placed prefabs). Click to edit; Ctrl+Z undoes.",
        };
        _inspCat.AddThemeColorOverride("font_color", new Color(0.75f, 0.9f, 0.7f));
        _inspCat.GuiInput += ev => { if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left) { BeginCategoryEdit(); _inspCat.AcceptEvent(); } };
        _catEdit = new LineEdit { Visible = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, PlaceholderText = "category", TooltipText = "Enter saves, Esc cancels" };
        _catEdit.TextSubmitted += t => CommitCategoryEdit(t);
        _catEdit.FocusExited += () => { if (_catEditing) CommitCategoryEdit(_catEdit.Text); };
        _catEdit.GuiInput += ev => { if (ev is InputEventKey k && k.Pressed && k.Keycode == Key.Escape) { CancelCategoryEdit(); _catEdit.AcceptEvent(); } };
        _catPen = new Button { Text = "✎", Flat = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "Edit the category" };
        _catPen.Pressed += () => { if (_catEditing) CommitCategoryEdit(_catEdit.Text); else BeginCategoryEdit(); };
        _catRow.AddChild(_inspCat); _catRow.AddChild(_catEdit); _catRow.AddChild(_catPen);
        vb.AddChild(_catRow);
        vb.MoveChild(_catRow, Math.Min(1, vb.GetChildCount() - 1));
    }

    bool CategoryEditable(Inst ins) => InstAlive(ins) && !IsBlockInst(ins) && !BoatSkipSave(ins) && !EntProxySet.Contains(ins);
    string RawCategory(Inst ins) => (ins.MapIndex >= 0 && _world?.prefabs != null && ins.MapIndex < _world.prefabs.Count ? _world.prefabs[ins.MapIndex].category : ins.Orig?.category) ?? "";

    // UiInspectorTick hook.
    void CategoryRowTick(Inst s)
    {
        if (_catRow == null) return;
        if (_catEditing && s != _catFor) CancelCategoryEdit();
        _catRow.Visible = s != null;
        string c = s == null ? "" : $"Category: {InstCategory(s)}";
        if (_inspCat.Text != c) _inspCat.Text = c;
        _inspCat.Visible = s != null && !_catEditing;
        bool ed = s != null && CategoryEditable(s) && !CoopViewOnly;
        _catPen.Visible = ed;
        _inspCat.MouseDefaultCursorShape = ed ? Control.CursorShape.PointingHand : Control.CursorShape.Arrow;
    }

    public void BeginCategoryEdit()
    {
        var s = InstAlive(_selected) ? _selected : null;
        if (s == null || _catEdit == null || _catEditing) return;
        if (CoopViewOnly) { CoopViewOnlyFlash("Editing is off: you are view-only."); return; }
        if (!CategoryEditable(s)) { if (_status != null) _status.Text = "Building blocks and NPC / vehicle markers have no category to edit."; return; }
        _catEditing = true; _catFor = s;
        _catEdit.Text = InstCategory(s);
        _inspCat.Visible = false; _catEdit.Visible = true;
        _catEdit.GrabFocus(); _catEdit.SelectAll();
    }

    void CancelCategoryEdit()
    {
        if (!_catEditing) return;
        _catEditing = false;
        _catEdit.Visible = false; _inspCat.Visible = true;
        if (_catEdit.HasFocus()) _catEdit.ReleaseFocus();
    }

    void CommitCategoryEdit(string text)
    {
        if (!_catEditing) return;
        var who = _catFor;
        CancelCategoryEdit();
        if (!InstAlive(who)) return;
        var targets = _selection.Contains(who) ? _selection.ToList() : new List<Inst> { who };
        SetCategory(targets, text);
    }

    // One undo step for every selected prefab (building blocks / entity markers skipped); writes through LootVending's
    // SetInstCategory / CategoryOp. Co-op picks the new category up through the prefab record diff (CoopSync.cs CoopCatOf).
    int SetCategory(List<Inst> targets, string cat)
    {
        cat = (cat ?? "").Trim();
        if (cat.Length == 0) return 0;
        var ch = new List<(Inst, string, string)>();
        foreach (var ins in targets)
        {
            if (!CategoryEditable(ins)) continue;
            string old = RawCategory(ins);
            if ((old.Length == 0 ? "Decor" : old) == cat) continue;   // empty shows (and saves) as "Decor": unchanged Enter is no edit
            ch.Add((ins, string.IsNullOrEmpty(old) ? "Decor" : old, cat));
            SetInstCategory(ins, cat);
        }
        if (ch.Count == 0) return 0;
        _mmOverlay?.QueueRedraw();   // monument_marker names
        Push(new CategoryOp(this, ch.Count == 1 ? "edit category" : $"edit category ({ch.Count})", ch));
        GD.Print($"[category] {ch.Count} prefab(s) -> '{cat}'");
        return ch.Count;
    }

    // ---------------- verifier ----------------
    // Inspector width / summary / Components window / every row still built, category edit through a real click +
    // typing (Input.ParseInputEvent), undo, save round trip. Call twice: "started" then the result.
    string _inspResult; bool _inspRunning;

    async System.Threading.Tasks.Task InspTest()
    {
        var fails = new List<string>(); var notes = new List<string>();
        try
        {
            async System.Threading.Tasks.Task F(int n) { for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
            var ins = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && !IsBlockInst(i) && !EntProxySet.Contains(i))
                               .OrderByDescending(i => (CompSummaryCached(InstPath(i)) ?? "").Length).FirstOrDefault();
            if (ins == null) { fails.Add("no prefab"); return; }
            Select(ins);
            await F(8);
            var r = _insp.GetGlobalRect();
            var vs = GetViewport().GetVisibleRect().Size;
            notes.Add($"inspector {r.Size.X:F0}x{r.Size.Y:F0} for {InstName(ins)} (components {(_inspComponents ?? "").Length} chars)");
            if (r.Size.X > InspW + 40) fails.Add($"inspectorWide {r.Size.X:F0}");
            if (r.Size.X > vs.X * 0.3f) fails.Add($"inspectorOver30% {r.Size.X:F0}/{vs.X:F0}");
            if (_inspSummary == null || !_inspSummary.Text.Contains(System.IO.Path.GetFileName(InstPath(ins)))) fails.Add("summary");
            foreach (var (what, c) in new (string, Control)[] { ("posX", _inspX), ("rotY", _inspRotY), ("scaleZ", _inspScaleZ), ("category", _inspCat), ("components", _inspCompBtn), ("transformTools", _ttToggle), ("markerRow", _markerRow), ("layoutRow", _layoutRow) })
                if (c == null || !_insp.IsAncestorOf(c)) fails.Add("row:" + what);
            bool hasPft = _insp.FindChildren("*", "Button", true, false).OfType<Button>().Any(b => b.Text == "Topology");
            bool hasBreak = _insp.FindChildren("*", "Button", true, false).OfType<Button>().Any(b => b.Text == "Break prefab");
            if (!hasPft) fails.Add("row:prefabTerrain"); if (!hasBreak) fails.Add("row:break");
            // components window
            if (_compPanel.Visible) ToggleComponentsWindow();
            _inspCompBtn.EmitSignal(BaseButton.SignalName.Pressed);
            await F(6);
            var cr = _compPanel.GetGlobalRect();
            if (!_compPanel.Visible) fails.Add("componentsNotShown");
            else if (string.IsNullOrEmpty(_inspComponents) ? false : !_compText.Text.StartsWith(_inspComponents.Split('\n')[0])) fails.Add("componentsText");
            if (cr.Size.X > Mathf.Max(vs.X * 0.45f, 700f) || cr.Size.Y > vs.Y * 0.85f) fails.Add($"componentsTooBig {cr.Size}");
            notes.Add($"components window {cr.Size.X:F0}x{cr.Size.Y:F0}");
            ToggleComponentsWindow();
            // category: click the label, type, Enter
            string cat0 = RawCategory(ins), want0 = cat0.Length == 0 ? "Decor" : cat0;
            int undo0 = _undoTop;
            await F(2);
            _insp.MoveToFront();   // another window on top would take the click
            await F(2);
            var lr = _inspCat.GetGlobalRect();
            var at = GetViewport().GetScreenTransform() * lr.GetCenter();
            Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = at, GlobalPosition = at });   // window coordinates
            Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = at, GlobalPosition = at });
            await F(3);
            if (!_catEditing || !_catEdit.HasFocus()) fails.Add("clickDidNotEdit");
            else
            {
                _catEdit.SelectAll();
                foreach (char ch in "TestCat")
                {
                    var key = (Key)char.ToUpper(ch);
                    Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Unicode = ch, ShiftPressed = char.IsUpper(ch), Pressed = true });
                    Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Unicode = ch, ShiftPressed = char.IsUpper(ch), Pressed = false });
                }
                Input.ParseInputEvent(new InputEventKey { Keycode = Key.Enter, PhysicalKeycode = Key.Enter, Pressed = true });
                Input.ParseInputEvent(new InputEventKey { Keycode = Key.Enter, PhysicalKeycode = Key.Enter, Pressed = false });
                await F(4);
                if (RawCategory(ins) != "TestCat") fails.Add($"categoryNotSet '{RawCategory(ins)}'");
                if (_undoTop != undo0 + 1) fails.Add("noUndoStep");
                if (CoopCatOf(ins) != "TestCat") fails.Add("coopCat");
                if (_inspCat.Text != "Category: TestCat") fails.Add($"label '{_inspCat.Text}'");
                // save round trip
                string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rustbuild_uiwin_cat.map");
                var p0 = ins.Node.GlobalPosition;
                try
                {
                    SaveTo(tmp);
                    var w = RustBuild.MapIO.WorldFile.Load(tmp, out _, out _);
                    bool found = w.prefabs.Any(pd => pd.category == "TestCat" && Mathf.Abs(pd.position.x - p0.X) < 0.05f && Mathf.Abs(pd.position.z + p0.Z) < 0.05f);
                    if (!found) fails.Add("notSaved");
                    notes.Add($"saved TestCat={found}");
                }
                catch (Exception ex) { fails.Add("save " + ex.Message); }
                Undo();
                if (RawCategory(ins) != want0) fails.Add($"undo '{RawCategory(ins)}' want '{cat0}'");
                Redo();
                if (RawCategory(ins) != "TestCat") fails.Add("redo");
                Undo();
                // Esc cancels
                int ut = _undoTop, uc = _undoStack.Count;
                BeginCategoryEdit(); _catEdit.Text = "Nope";
                Input.ParseInputEvent(new InputEventKey { Keycode = Key.Escape, PhysicalKeycode = Key.Escape, Pressed = true });
                Input.ParseInputEvent(new InputEventKey { Keycode = Key.Escape, PhysicalKeycode = Key.Escape, Pressed = false });
                await F(3);
                if (_catEditing || RawCategory(ins) != want0) fails.Add("escDidNotCancel");
                if (_undoTop != ut || _undoStack.Count != uc) fails.Add($"escPushedUndo {ut}/{uc}->{_undoTop}/{_undoStack.Count}");
                // Enter without a change (also when the raw category is empty and shows as "Decor") is no undo step
                Select(ins); await F(2);
                string keepCat = RawCategory(ins);
                void RawCat(string c) { if (ins.MapIndex >= 0 && _world?.prefabs != null && ins.MapIndex < _world.prefabs.Count) _world.prefabs[ins.MapIndex].category = c; if (ins.Orig != null) ins.Orig.category = c; }
                RawCat("");
                BeginCategoryEdit();
                Input.ParseInputEvent(new InputEventKey { Keycode = Key.Escape, PhysicalKeycode = Key.Escape, Pressed = true });
                Input.ParseInputEvent(new InputEventKey { Keycode = Key.Escape, PhysicalKeycode = Key.Escape, Pressed = false });
                await F(3);
                if (_catEditing || RawCategory(ins) != "" || _undoTop != ut || _undoStack.Count != uc) fails.Add($"escOnEmptyCategory raw='{RawCategory(ins)}' {_undoTop}/{_undoStack.Count}");
                Select(ins); await F(2);
                BeginCategoryEdit();
                Input.ParseInputEvent(new InputEventKey { Keycode = Key.Enter, PhysicalKeycode = Key.Enter, Pressed = true });
                Input.ParseInputEvent(new InputEventKey { Keycode = Key.Enter, PhysicalKeycode = Key.Enter, Pressed = false });
                await F(3);
                if (_catEditing) fails.Add("enterDidNotClose");
                if (_undoTop != ut || _undoStack.Count != uc) fails.Add($"unchangedEnterPushedUndo {ut}/{uc}->{_undoTop}/{_undoStack.Count}");
                RawCat(keepCat);
                if (_selected != ins) fails.Add("escDeselected");
            }
            notes.Add($"category '{cat0}'→TestCat→undo");
        }
        catch (Exception ex) { fails.Add("EXC " + ex.Message); }
        finally
        {
            _inspResult = (fails.Count == 0 ? "ok " : "FAIL " + string.Join(" ", fails) + " | ") + string.Join("; ", notes);
            GD.Print("[inspector] " + _inspResult);
            _inspRunning = false;
        }
    }
}
