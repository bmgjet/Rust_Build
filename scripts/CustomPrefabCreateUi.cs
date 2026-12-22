using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Windows of the custom prefab tools (CustomPrefabCreate.cs): Create Custom Prefab (draw a region, name, what to copy), the name
// prompt for Save Selection as Custom Prefab, and Place Custom Prefab (shown while a custom prefab is armed: rotation, which
// parts to apply, height / topology blend modes, edge falloff, grid snap).
public partial class Main
{
    static readonly string[] CustomPrefabCreateShapeNames = { "Box", "Polygon", "Lasso" };
    static readonly string[] CustomPrefabCreateChkNames = { "Prefabs", "Height", "Splat (textures)", "Biome", "Alpha (holes)", "Topology", "Roads / paths" };
    PanelContainer _customPrefabCreateCcPanel; OptionButton _customPrefabCreateShape; Button _customPrefabCreateDrawBtn; Label _customPrefabCreateCcInfo; LineEdit _customPrefabCreateName;
    readonly CheckBox[] _customPrefabCreateCcChk = new CheckBox[7];
    readonly List<Vector2> _customPrefabCreatePoly = new();   // Godot world XZ, closed
    bool _customPrefabCreateDrawing, _customPrefabCreateDragging; Vector2 _customPrefabCreateDragA; Vector3 _customPrefabCreateHover; bool _customPrefabCreateHoverOk, _customPrefabCreateVizDirty = true;
    MeshInstance3D _customPrefabCreateViz; ImmediateMesh _customPrefabCreateVizMesh;

    void CustomPrefabCreateSay(string msg) { if (_status != null) _status.Text = msg; GD.Print("[prefabcreate] " + msg); }

    public void ToggleCustomCreate()
    {
        if (_customPrefabCreateCcPanel == null) BuildCustomCreate();
        _customPrefabCreateCcPanel.Visible = !_customPrefabCreateCcPanel.Visible;
        if (!_customPrefabCreateCcPanel.Visible) CustomPrefabCreateStopDrawing();
        else _customPrefabCreateCcPanel.MoveToFront();
        _customPrefabCreateVizDirty = true;
    }

    void BuildCustomCreate()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _customPrefabCreateCcPanel = new PanelContainer { Name = "CustomCreatePanel", Position = new Vector2(600, 70), Size = new Vector2(370, 420), Visible = false };
        _uiLayer.AddChild(_customPrefabCreateCcPanel);
        var box = new VBoxContainer(); box.AddThemeConstantOverride("separation", 5); _customPrefabCreateCcPanel.AddChild(box);
        box.AddChild(new Label { Text = "Draw a region around what you want to copy, name it and choose what to keep. Custom prefabs appear in the library under Custom.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(340, 0) });
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 4);
        _customPrefabCreateShape = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Box: drag a rectangle. Polygon: click corners, click the first point (or double-click / Enter) to close. Lasso: hold LMB to draw freehand (clicks add straight corners), double-click / Enter to close — the camera can move meanwhile." };
        foreach (var n in CustomPrefabCreateShapeNames) _customPrefabCreateShape.AddItem(n);
        _customPrefabCreateShape.ItemSelected += _ => { if (_customPrefabCreateDrawing) CustomPrefabCreateStartDrawing(); };
        row.AddChild(_customPrefabCreateShape);
        _customPrefabCreateDrawBtn = new Button { Text = "Draw region", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None };
        _customPrefabCreateDrawBtn.Pressed += () => { if (_customPrefabCreateDrawing) CustomPrefabCreateStopDrawing(); else CustomPrefabCreateStartDrawing(); };
        row.AddChild(_customPrefabCreateDrawBtn);
        var clr = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None }; clr.Pressed += () => { _customPrefabCreatePoly.Clear(); CustomPrefabCreateStopDrawing(); CustomPrefabCreateChanged(); };
        row.AddChild(clr);
        box.AddChild(row);
        _customPrefabCreateCcInfo = new Label { Text = "No region yet.", Modulate = new Color(0.6f, 1f, 0.7f), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(340, 0) };
        box.AddChild(_customPrefabCreateCcInfo);
        box.AddChild(new HSeparator());
        var nr = new HBoxContainer(); nr.AddChild(new Label { Text = "Name" });
        _customPrefabCreateName = new LineEdit { PlaceholderText = "e.g. my_base or roads/junction", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "File name in the custom prefabs folder (folder/name makes a sub-folder)" };
        nr.AddChild(_customPrefabCreateName); box.AddChild(nr);
        box.AddChild(new Label { Text = "Copy:" });
        var g = new GridContainer { Columns = 2 };
        for (int i = 0; i < _customPrefabCreateCcChk.Length; i++) { _customPrefabCreateCcChk[i] = new CheckBox { Text = CustomPrefabCreateChkNames[i], ButtonPressed = true, FocusMode = Control.FocusModeEnum.None }; g.AddChild(_customPrefabCreateCcChk[i]); }
        _customPrefabCreateCcChk[0].TooltipText = "Prefabs whose position is inside the region (with their IO wiring and building grades)";
        box.AddChild(g);
        var br = new HBoxContainer();
        var save = new Button { Text = "Save", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; save.Pressed += () => CustomPrefabCreateDoSave(false);
        var savePlace = new Button { Text = "Save & place", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Save, then arm it for placing (LMB places, Esc cancels)" };
        savePlace.Pressed += () => CustomPrefabCreateDoSave(true);
        br.AddChild(save); br.AddChild(savePlace); box.AddChild(br);
        box.AddChild(new HSeparator());
        var sel = new Button { Text = "Save selected prefabs as custom prefab…", TooltipText = "Only the selected prefabs, no terrain — asks for a name" };
        sel.Pressed += () => SaveSelectionAsCustom(false);
        box.AddChild(sel);
        MakeFloating(_customPrefabCreateCcPanel, "Create Custom Prefab", 370, 0);
    }

    CustomPrefabCopyOptions CustomPrefabCreateOptions() => new CustomPrefabCopyOptions
    {
        Prefabs = _customPrefabCreateCcChk[0]?.ButtonPressed ?? true, Height = _customPrefabCreateCcChk[1]?.ButtonPressed ?? true, Splat = _customPrefabCreateCcChk[2]?.ButtonPressed ?? true,
        Biome = _customPrefabCreateCcChk[3]?.ButtonPressed ?? true, Alpha = _customPrefabCreateCcChk[4]?.ButtonPressed ?? true, Topo = _customPrefabCreateCcChk[5]?.ButtonPressed ?? true, Paths = _customPrefabCreateCcChk[6]?.ButtonPressed ?? true,
    };

    int CustomPrefabCreateShapeIx => _customPrefabCreateShape?.Selected ?? 0;

    void CustomPrefabCreateStartDrawing()
    {
        _customPrefabCreateDrawing = true; _customPrefabCreateDragging = false; _customPrefabCreatePoly.Clear();
        if (_customPrefabCreateDrawBtn != null) _customPrefabCreateDrawBtn.Text = "Stop drawing (Esc)";
        CustomPrefabCreateSay(CustomPrefabCreateShapeIx switch
        {
            0 => "Drag a box on the map around what you want to copy.",
            1 => "Click the corners on the map; click the first point, double-click or press Enter to close. Backspace removes a point.",
            _ => "Hold LMB and draw around what you want to copy (clicks add straight corners). Double-click or press Enter to finish, Esc cancels. RMB / WASD / wheel move the camera meanwhile.",
        });
        CustomPrefabCreateChanged();
    }

    void CustomPrefabCreateStopDrawing()
    {
        _customPrefabCreateDrawing = false; _customPrefabCreateDragging = false;
        if (_customPrefabCreateDrawBtn != null) _customPrefabCreateDrawBtn.Text = "Draw region";
        if (_customPrefabCreatePoly.Count < 3) _customPrefabCreatePoly.Clear();
        CustomPrefabCreateChanged();
    }

    void CustomPrefabCreateFinish()
    {
        // lasso: drop points closer than 1 m and keep at most 400
        if (CustomPrefabCreateShapeIx == 2 && _customPrefabCreatePoly.Count > 3)
        {
            var keep = new List<Vector2> { _customPrefabCreatePoly[0] };
            foreach (var p in _customPrefabCreatePoly.Skip(1)) if (p.DistanceTo(keep[^1]) >= 1f) keep.Add(p);
            int stride = (keep.Count + 399) / 400;
            _customPrefabCreatePoly.Clear(); for (int i = 0; i < keep.Count; i += Math.Max(1, stride)) _customPrefabCreatePoly.Add(keep[i]);
        }
        float area = 0f;
        for (int i = 0, j = _customPrefabCreatePoly.Count - 1; i < _customPrefabCreatePoly.Count; j = i++) area += (_customPrefabCreatePoly[j].X + _customPrefabCreatePoly[i].X) * (_customPrefabCreatePoly[j].Y - _customPrefabCreatePoly[i].Y);
        if (_customPrefabCreatePoly.Count < 3 || Mathf.Abs(area) * 0.5f < 1f) { _customPrefabCreatePoly.Clear(); CustomPrefabCreateSay("The region is too small — draw it again."); }
        _customPrefabCreateDrawing = false; _customPrefabCreateDragging = false;
        if (_customPrefabCreateDrawBtn != null) _customPrefabCreateDrawBtn.Text = "Draw region";
        CustomPrefabCreateChanged();
    }

    void CustomPrefabCreateChanged()
    {
        _customPrefabCreateVizDirty = true;
        if (_customPrefabCreateCcInfo == null) return;
        if (_customPrefabCreatePoly.Count < 3) { _customPrefabCreateCcInfo.Text = _customPrefabCreateDrawing ? "Drawing…" + CustomPrefabLassoFinishHint() : "No region yet."; return; }
        float w = _customPrefabCreatePoly.Max(p => p.X) - _customPrefabCreatePoly.Min(p => p.X), h = _customPrefabCreatePoly.Max(p => p.Y) - _customPrefabCreatePoly.Min(p => p.Y);
        int n = instances.Count(i => InstAlive(i) && i.Node.IsInsideTree() && CustomPrefabCreateInside(_customPrefabCreatePoly, i.Node.GlobalPosition.X, i.Node.GlobalPosition.Z));
        int paths = _world?.paths?.Count(pd => pd?.nodes != null && pd.nodes.Any(v => v != null && CustomPrefabCreateInside(_customPrefabCreatePoly, v.x, -v.z))) ?? 0;
        _customPrefabCreateCcInfo.Text = $"Region: {_customPrefabCreatePoly.Count} points, {w:0} × {h:0} m — {n} prefab(s), {paths} path(s) inside{(_customPrefabCreateDrawing ? " (drawing…)" + CustomPrefabLassoFinishHint() : "")}";
    }

    bool CustomPrefabCreateRay(Vector2 screen, out Vector3 hit) { hit = default; return _cam != null && RayTerrain(_cam.ProjectRayOrigin(screen), _cam.ProjectRayNormal(screen), out hit); }

    static List<Vector2> CustomPrefabCreateRect(Vector2 a, Vector2 b) => new() { new(a.X, a.Y), new(b.X, a.Y), new(b.X, b.Y), new(a.X, b.Y) };

    // _UnhandledInput hook: region drawing owns LMB / Esc / Enter / Backspace while active.
    bool CustomPrefabCreateInput(InputEvent e)
    {
        if (!_customPrefabCreateDrawing || _cam == null) return false;
        if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (k.Keycode == Key.Escape) { _customPrefabCreatePoly.Clear(); CustomPrefabCreateStopDrawing(); CustomPrefabCreateSay("Region drawing cancelled."); return true; }
            if (CustomPrefabCreateShapeIx != 0 && (k.Keycode == Key.Enter || k.Keycode == Key.KpEnter)) { CustomPrefabCreateFinish(); return true; }
            if (CustomPrefabCreateShapeIx != 0 && k.Keycode == Key.Backspace) { if (_customPrefabCreatePoly.Count > 0) _customPrefabCreatePoly.RemoveAt(_customPrefabCreatePoly.Count - 1); CustomPrefabCreateChanged(); return true; }
            return false;
        }
        if (CustomPrefabLassoGizmoPass(e)) return false;   // CustomPrefabLasso.cs: the transform gizmo still moves the selection while drawing
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (!CustomPrefabCreateRay(mb.Position, out var hit)) return true;
            var p = new Vector2(hit.X, hit.Z);
            switch (CustomPrefabCreateShapeIx)
            {
                case 0:
                    if (mb.Pressed) { _customPrefabCreateDragA = p; _customPrefabCreateDragging = true; _customPrefabCreatePoly.Clear(); _customPrefabCreatePoly.AddRange(CustomPrefabCreateRect(p, p)); }
                    else if (_customPrefabCreateDragging) { _customPrefabCreatePoly.Clear(); _customPrefabCreatePoly.AddRange(CustomPrefabCreateRect(_customPrefabCreateDragA, p)); CustomPrefabCreateFinish(); }
                    break;
                case 2:   // CustomPrefabLasso.cs: strokes / clicks add to the outline, double-click (or Enter) closes it
                    CustomPrefabLassoLassoButton(mb, p);
                    break;
                default:
                    if (!mb.Pressed) break;
                    bool nearFirst = false;
                    if (_customPrefabCreatePoly.Count >= 3)
                    {
                        var f = _customPrefabCreatePoly[0];
                        var sp = _cam.UnprojectPosition(new Vector3(f.X, SampleTerrain(f.X, f.Y), f.Y));
                        nearFirst = sp.DistanceTo(mb.Position) < 14f;
                    }
                    if (_customPrefabCreatePoly.Count >= 3 && (nearFirst || mb.DoubleClick)) CustomPrefabCreateFinish();
                    else _customPrefabCreatePoly.Add(p);
                    break;
            }
            CustomPrefabCreateChanged();
            return true;
        }
        if (e is InputEventMouseMotion mm && !_captured)
        {
            if (CustomPrefabCreateRay(mm.Position, out var hit)) { _customPrefabCreateHover = hit; _customPrefabCreateHoverOk = true; _customPrefabCreateVizDirty = true; }
            if (_customPrefabCreateDragging && _customPrefabCreateHoverOk)
            {
                var p = new Vector2(hit.X, hit.Z);
                if (CustomPrefabCreateShapeIx == 0) { _customPrefabCreatePoly.Clear(); _customPrefabCreatePoly.AddRange(CustomPrefabCreateRect(_customPrefabCreateDragA, p)); }
                else if (CustomPrefabCreateShapeIx == 2 && (_customPrefabCreatePoly.Count == 0 || _customPrefabCreatePoly[^1].DistanceTo(p) >= 1.5f)) _customPrefabCreatePoly.Add(p);
                CustomPrefabCreateChanged();
                return true;
            }
        }
        return false;
    }

    void CustomPrefabCreateVizTick()
    {
        bool show = _customPrefabCreateCcPanel?.Visible == true && (_customPrefabCreatePoly.Count > 0 || _customPrefabCreateDrawing);
        if (_customPrefabCreateCcPanel != null && !_customPrefabCreateCcPanel.Visible && _customPrefabCreateDrawing) CustomPrefabCreateStopDrawing();
        if (!show) { if (_customPrefabCreateViz != null) _customPrefabCreateViz.Visible = false; return; }
        if (_customPrefabCreateViz == null)
        {
            _customPrefabCreateVizMesh = new ImmediateMesh();
            _customPrefabCreateViz = new MeshInstance3D { Name = "CustomRegionViz", Mesh = _customPrefabCreateVizMesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha } };
            AddChild(_customPrefabCreateViz);
        }
        _customPrefabCreateViz.Visible = true;
        if (!_customPrefabCreateVizDirty) return;
        _customPrefabCreateVizDirty = false;
        _customPrefabCreateVizMesh.ClearSurfaces();
        var pts = new List<Vector2>(_customPrefabCreatePoly);
        bool open = _customPrefabCreateDrawing && CustomPrefabCreateShapeIx != 0;
        if (open && _customPrefabCreateHoverOk) pts.Add(new Vector2(_customPrefabCreateHover.X, _customPrefabCreateHover.Z));
        if (pts.Count < 2) return;
        _customPrefabCreateVizMesh.SurfaceBegin(Mesh.PrimitiveType.LineStrip);
        _customPrefabCreateVizMesh.SurfaceSetColor(_customPrefabCreateDrawing ? new Color(1f, 0.85f, 0.2f, 0.95f) : new Color(0.35f, 0.9f, 1f, 0.95f));
        int edges = open ? pts.Count - 1 : pts.Count;
        for (int i = 0; i < edges; i++)
        {
            var a = pts[i]; var b = pts[(i + 1) % pts.Count];
            int n = Math.Clamp((int)(a.DistanceTo(b) / 2f), 1, 400);
            for (int s = 0; s < n; s++) { var p = a.Lerp(b, s / (float)n); _customPrefabCreateVizMesh.SurfaceAddVertex(new Vector3(p.X, SampleTerrain(p.X, p.Y) + 0.5f, p.Y)); }
        }
        var last = open ? pts[^1] : pts[0];
        _customPrefabCreateVizMesh.SurfaceAddVertex(new Vector3(last.X, SampleTerrain(last.X, last.Y) + 0.5f, last.Y));
        _customPrefabCreateVizMesh.SurfaceEnd();
    }

    void CustomPrefabCreateConfirm(string text, Action ok)
    {
        var d = new ConfirmationDialog { Title = "Custom prefab", DialogText = text, OkButtonText = "Replace" };
        AddChild(d);
        d.Confirmed += () => { d.QueueFree(); ok(); };
        d.Canceled += d.QueueFree;
        d.PopupCentered();
    }

    void AskName(string title, string def, Action<string> ok)
    {
        var d = new ConfirmationDialog { Title = title, OkButtonText = "Save" };
        var v = new VBoxContainer();
        v.AddChild(new Label { Text = "Name (folder/name saves into a sub-folder):" });
        var le = new LineEdit { Text = def, CustomMinimumSize = new Vector2(320, 0) };
        v.AddChild(le); d.AddChild(v);
        d.RegisterTextEnter(le);
        AddChild(d);
        d.Confirmed += () => { string n = le.Text; d.QueueFree(); ok(n); };
        d.Canceled += d.QueueFree;
        d.PopupCentered();
        le.GrabFocus(); le.SelectAll();
    }

    // Save (+ confirm overwrite) → library refresh → optionally arm.
    void CustomPrefabCreateSaveFlow(string name, List<Vector2> poly, List<Inst> sel, CustomPrefabCopyOptions o, bool arm, Action<string> saved = null)
    {
        string safe = CustomPrefabCreateSafeName(name);
        if (safe.Length == 0) { CustomPrefabCreateSay("Enter a name for the custom prefab."); return; }
        void Go()
        {
            string p = CustomPrefabCreateSave(safe, poly, sel, o, out string msg);
            if (p == null) { CustomPrefabCreateSay(msg); return; }
            RebuildPrefabTree(_search?.Text ?? "");
            CustomPrefabCreateSay($"Saved custom prefab '{safe}' (library ▸ Custom).");
            saved?.Invoke(safe);   // CustomPrefabCopies.cs: "Group them together"
            if (arm && LoadCustomGroup(p)) { _customMode = true; CustomPrefabCreateSay($"'{safe}' armed: LMB places, R rotates, Esc cancels."); }
        }
        if (System.IO.File.Exists(CustomPrefabCreatePathFor(safe))) CustomPrefabCreateConfirm($"A custom prefab named '{safe}' already exists. Replace it?", Go);
        else Go();
    }

    void CustomPrefabCreateDoSave(bool place)
    {
        if (_customPrefabCreatePoly.Count < 3) { CustomPrefabCreateSay("Draw a region on the map first."); return; }
        CustomPrefabCreateSaveFlow(_customPrefabCreateName?.Text, new List<Vector2>(_customPrefabCreatePoly), null, CustomPrefabCreateOptions(), place);
    }

    string CustomPrefabCreateDefaultName(string stem)
    {
        for (int i = 1; i < 1000; i++) { string n = $"{stem}_{i}"; if (!System.IO.File.Exists(CustomPrefabCreatePathFor(n))) return n; }
        return stem;
    }

    // Save Selection as Custom Prefab (menu / Insert / library): selected prefabs only, asks for the name.
    void SaveSelectionAsCustom(bool arm)
    {
        var sel = ActiveSelection().ToList();
        if (sel.Count == 0) { CustomPrefabCreateSay("Select the prefabs to save as a custom prefab first."); return; }
        AskNameGroup("Save Selection as Custom Prefab", CustomPrefabCreateDefaultName("selection"), (n, g) => CustomPrefabCopiesSaveSelection(n, sel, g, arm));   // CustomPrefabCopies.cs
    }

    // ======================= Place Custom Prefab window =======================
    PanelContainer _customPrefabCreateCpPanel; Label _customPrefabCreateCpInfo; SpinBox _customPrefabCreateYawSpin, _customPrefabCreateFalloffSpin; OptionButton _customPrefabCreateHMode, _customPrefabCreateTMode; CheckBox _customPrefabCreateSnapChk;
    readonly CheckBox[] _customPrefabCreateCpChk = new CheckBox[7];
    string _customPrefabCreateShownFor;

    void BuildCustomPlace()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _customPrefabCreateCpPanel = new PanelContainer { Name = "CustomPlacePanel", Position = new Vector2(980, 380), Size = new Vector2(330, 360), Visible = false };
        _uiLayer.AddChild(_customPrefabCreateCpPanel);
        var box = new VBoxContainer(); box.AddThemeConstantOverride("separation", 4); _customPrefabCreateCpPanel.AddChild(box);
        _customPrefabCreateCpInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0), Modulate = new Color(0.6f, 1f, 0.7f) };
        box.AddChild(_customPrefabCreateCpInfo);
        var yr = new HBoxContainer(); yr.AddChild(new Label { Text = "Rotation °" });
        _customPrefabCreateYawSpin = new SpinBox { MinValue = -360, MaxValue = 360, Step = 1, TooltipText = "Turn the custom prefab (R / Shift+R: 15° steps)" };
        _customPrefabCreateYawSpin.ValueChanged += v => { _customYaw = Mathf.DegToRad((float)v); };
        yr.AddChild(_customPrefabCreateYawSpin); box.AddChild(yr);
        box.AddChild(new Label { Text = "Apply:" });
        var g = new GridContainer { Columns = 2 };
        Action<bool>[] set = { v => _customPrefabCreatePrefabs = v, v => _customPrefabCreateHeight = v, v => _customPrefabCreateSplat = v, v => _customPrefabCreateBiome = v, v => _customPrefabCreateAlpha = v, v => _customPrefabCreateTopo = v, v => _customPrefabCreatePaths = v };
        for (int i = 0; i < _customPrefabCreateCpChk.Length; i++)
        {
            int ix = i;
            _customPrefabCreateCpChk[i] = new CheckBox { Text = CustomPrefabCreateChkNames[i], ButtonPressed = true, FocusMode = Control.FocusModeEnum.None };
            _customPrefabCreateCpChk[i].Toggled += v => set[ix](v);
            g.AddChild(_customPrefabCreateCpChk[i]);
        }
        box.AddChild(g);
        var gm = new GridContainer { Columns = 2 }; gm.AddThemeConstantOverride("h_separation", 8);
        gm.AddChild(new Label { Text = "Height" });
        _customPrefabCreateHMode = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Replace: copy the heights. Raise only / Lower only: only where the copy is higher / lower than the ground" };
        foreach (var n in new[] { "Replace", "Raise only", "Lower only" }) _customPrefabCreateHMode.AddItem(n);
        _customPrefabCreateHMode.ItemSelected += i => _customPrefabCreateHeightMode = (int)i; gm.AddChild(_customPrefabCreateHMode);
        gm.AddChild(new Label { Text = "Topology" });
        _customPrefabCreateTMode = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Replace: copy the topology. Add: keep the ground's topology and add the copied bits" };
        foreach (var n in new[] { "Replace", "Add" }) _customPrefabCreateTMode.AddItem(n);
        _customPrefabCreateTMode.ItemSelected += i => _customPrefabCreateTopoMode = (int)i; gm.AddChild(_customPrefabCreateTMode);
        gm.AddChild(new Label { Text = "Edge falloff (m)" });
        _customPrefabCreateFalloffSpin = new SpinBox { MinValue = 0, MaxValue = 500, Step = 0.5, TooltipText = "Blend width inside the region's edge (0 = hard edge, exact copy)" };
        _customPrefabCreateFalloffSpin.ValueChanged += v => _customPrefabCreateFalloff = (float)v; gm.AddChild(_customPrefabCreateFalloffSpin);
        box.AddChild(gm);
        _customPrefabCreateSnapChk = new CheckBox { Text = "Snap to terrain grid (exact copy)", ButtonPressed = _customPrefabCreateSnapOn, FocusMode = Control.FocusModeEnum.None, TooltipText = "Places on the map's terrain grid so every height / texture / topology cell lands exactly" };
        _customPrefabCreateSnapChk.Toggled += v => _customPrefabCreateSnapOn = v;
        box.AddChild(_customPrefabCreateSnapChk);
        EditGroupTransformsBuildOffsetRow(box);   // EditGroupTransforms.cs: height offset
        box.AddChild(new Label { Text = "LMB places · R / Shift+R rotate · Esc cancels", Modulate = new Color(1f, 1f, 1f, 0.6f) });
        MakeFloating(_customPrefabCreateCpPanel, "Place Custom Prefab", 330, 0);
    }

    void CustomPrefabCreateRefresh()
    {
        var b = _customBrushFile;
        if (_customPrefabCreateCpPanel == null || b == null) return;
        var kinds = b.terrLayers.Select(l => l.kind).ToHashSet();
        if (!b.HasLayers && b.terrSide >= 3) { kinds.Add(0); if (b.terrSplat?.Length > 0) kinds.Add(1); if (b.HasBiome) kinds.Add(2); if (b.HasAlpha) kinds.Add(3); if (b.HasTopo) kinds.Add(4); }
        int members = _customGroup?.Count ?? 0, paths = b.paths?.Count ?? 0;
        bool[] has = { members > 0, kinds.Contains(0), kinds.Contains(1), kinds.Contains(2), kinds.Contains(3), kinds.Contains(4), paths > 0 };
        for (int i = 0; i < _customPrefabCreateCpChk.Length; i++) { _customPrefabCreateCpChk[i].Disabled = !has[i]; _customPrefabCreateCpChk[i].TooltipText = has[i] ? "" : "Not in this custom prefab"; }
        _customPrefabCreateFalloffSpin.SetValueNoSignal(b.HasTerrain ? CustomPrefabCreateFadeFor(b) : _customPrefabCreateFalloff);
        _customPrefabCreateFalloffSpin.Editable = b.HasTerrain;
        _customPrefabCreateHMode.Disabled = !has[1]; _customPrefabCreateTMode.Disabled = !has[5];
        EditGroupTransformsSyncOffset();   // EditGroupTransforms.cs
        bool snap = CustomPrefabCreateSnappable(b);
        _customPrefabCreateSnapChk.Disabled = !snap;
        _customPrefabCreateSnapChk.TooltipText = snap ? "Places on the map's terrain grid so every height / texture / topology cell lands exactly" : "This custom prefab's terrain wasn't captured on this map's grid (it is blended instead)";
        string layers = string.Join(", ", Enumerable.Range(0, 5).Where(kinds.Contains).Select(k => CustomPrefabCreateKindNames[k]));
        _customPrefabCreateCpInfo.Text = $"{System.IO.Path.GetFileNameWithoutExtension(_customGroupFile)}: {members} prefab(s){(paths > 0 ? $", {paths} path(s)" : "")}{(layers.Length > 0 ? $", terrain: {layers}" : "")}";
    }

    void CustomPrefabCreatePanelTick()
    {
        if (!_customMode || _customBrushFile == null)
        {
            if (_customPrefabCreateShownFor != null) { _customPrefabCreateShownFor = null; if (_customPrefabCreateCpPanel != null) _customPrefabCreateCpPanel.Visible = false; }
            return;
        }
        if (_customPrefabCreateShownFor != _customGroupFile)
        {
            _customPrefabCreateShownFor = _customGroupFile;
            if (_customPrefabCreateCpPanel == null) BuildCustomPlace();
            CustomPrefabCreateRefresh();
            _customPrefabCreateCpPanel.Visible = true;
        }
        if (_customPrefabCreateCpPanel.Visible && _customPrefabCreateYawSpin != null && !_customPrefabCreateYawSpin.GetLineEdit().HasFocus())
            _customPrefabCreateYawSpin.SetValueNoSignal(Mathf.Round(Mathf.RadToDeg(_customYaw) * 10f) / 10f);
    }

    // _Process hook (one line in Main._Process)
    void CustomPrefabCreateTick(float dt)
    {
        BrushRingTick();
        CustomPrefabCreateVizTick();
        CustomPrefabCreatePanelTick();
    }
}
