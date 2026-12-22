using Godot;
using AssetStudio;
using System.Linq;
using Ferrite.Content.Format;
using RustBuild.Core;
using RustBuild.MapIO;
using System.Xml.Linq;
using ASM = AssetStudio.Mesh;
using ASM2D = AssetStudio.Texture2D;
using ASMTEX = AssetStudio.Texture;
using ASMMat = AssetStudio.Material;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using GAABB = Godot.Aabb; // Godot's type is `Aabb`; AssetStudio.AABB (m_Center/m_Extent) is also in scope via `using AssetStudio;`
using GTransform = Godot.Transform3D; // `Transform` alone binds to AssetStudio.Transform (Unity component)

namespace RustBuild;

public partial class Main
{
    // ---- top quick toolbar ----
    // Top toolbar, grouped by category (separators): Prefabs (library window, prefab brush, Nearby)
    // | Terrain (Terrain Tool, Terrain Painter) | transform gizmo (Gizmo.cs). Sockets / Paths / Building Planner moved
    // to the View and Tools menus (Menus.cs). Highlight reflects current state; tooltips name the shortcut.
    void BuildToolbar()
    {
        if (_toolbar != null || _uiLayer == null) return;
        var vs = GetViewport().GetVisibleRect().Size;
        _toolbar = new HBoxContainer { Name = "Toolbar" };
        _toolbar.AddThemeConstantOverride("separation", 4);
        _uiLayer.AddChild(_toolbar);
        _tbPrefabs = TbButton("Prefabs", ToggleBrowserWindow, "Prefab library: search and place prefabs (Tab)");
        // Prefab Brush → Tools menu (so the top bar fits one row on 1080p), Sockets → View ▸ Show Sockets, Building Planner → Tools menu (Menus.cs)
        _toolbar.AddChild(new VSeparator());
        _tbTerrain = TbButton("Terrain Tool", ToggleSculptMode, "Raise, lower, flatten, smooth and stamp the terrain (T)");
        _tbPainter = TbButton("Terrain Painter", TogglePaintMode, "Paint splat, biome, alpha and topology layers (G)");   // Paths → View ▸ Show Paths / Tools ▸ Path Tools
        _toolbar.Position = new Vector2(Mathf.Max(8, vs.X * 0.5f - 345), 30);
        UpdateToolbar();
    }

    Button TbButton(string label, Action onClick, string tip = null)
    {
        var b = new Button { Text = label, TooltipText = tip ?? "", FocusMode = Control.FocusModeEnum.None };
        b.Pressed += onClick;
        _toolbar.AddChild(b);
        return b;
    }

    void UpdateToolbar()
    {
        if (_toolbar == null) return;
        TbHighlight(_tbSockets, _socketsVisible);
        TbHighlight(_tbPaths, _pathPanel != null && _pathPanel.Visible);
        TbHighlight(_tbPrefabs, _browser != null && _browser.Visible);
        TbHighlight(_tbPainter, _paintMode);
        TbHighlight(_tbTerrain, _sculptMode);
        TbHighlight(_tbBrush, _brushMode);   // was missing: Prefab Brush never lit up while active
        TbHighlight(_tbBuild, _bpMode);
        // Keep the toolbar centered on its actual width — the gizmo bar (Move/Rotate/Scale)
        // now lives inside it, so the old fixed -345 offset would drift off-center.
        if (_topBarBg != null) return;   // TopBar.cs lays the row out (menus | tools | gizmo centred)
        var vs = GetViewport().GetVisibleRect().Size;
        float mw = _toolbar.GetCombinedMinimumSize().X;
        var want = ToolbarPos(mw);
        if (_toolbar.Position != want) _toolbar.Position = want;
    }

    static void TbHighlight(Button b, bool on)
    {
        if (b == null) return;
        if (b.HasMeta("tbPill")) { TopBarActive(b, on); if (b.Modulate != Colors.White) b.Modulate = Colors.White; return; }   // TopBar.cs: the accent pill
        var c = on ? new Color(1f, 0.85f, 0.45f) : Colors.White;
        if (b.Modulate != c) b.Modulate = c;
    }

    // Escape = "back to select mode", always: leave every tool mode.
    // Panels stay where they are; only the active tool is dropped. Toggle* calls run
    // only when the mode is on, so their own exit paths (commit stroke, hide panel) fire.
    void SetSelectMode()
    {
        _sculptMode = false; _paintMode = false; _scatterMode = false; _fillMode = false;
        _fillPending = false;
        _sculpting = false; _painting = false; _brushing = false;
        if (_brushMode) ToggleBrushMode();
        if (_autoTexMode) ToggleAutoTexMode();
        if (_wireMode) ToggleWireMode();
        if (_tunnelMode) ToggleTunnelMode();
        if (_bpMode) ToggleBuildPlanner();
        _npcMode = false; _vehicleMode = false; _ioMode = false;
        if (_tsMode) TsSetMode(false);   // TerrainSampler.cs
        UpdateToolbar();
    }


    // ---- orientation gizmo ----
    // Draws the camera orientation as three coloured world-axis arrows (X=red, Y=green, Z=blue)
    // projected into screen space, and lets the user click an arrow tip to snap the fly camera to
    // look straight down that axis (front/top/right and their opposites) — the Unity scene-view
    // navigation gizmo. Positioned top-right, kept clear of the compass (above) and the prefab
    // browser panel (to the right) by shifting left when the browser is open.
    void BuildGizmo()
    {
        if (_gizmo != null || _uiLayer == null) return;
        _gizmo = new Control
        {
            Name = "AxisGizmo",
            CustomMinimumSize = new Vector2(GizmoSize, GizmoSize),
            Size = new Vector2(GizmoSize, GizmoSize),
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _gizmo.Draw += DrawGizmo;
        _gizmo.GuiInput += OnGizmoInput;
        _uiLayer.AddChild(_gizmo);
        UpdateGizmo();
    }

    // Signed world axes with their colours and the forward vector the camera takes when that
    // handle is clicked (clicking +A looks along -A, so the +A face turns toward the viewer).
    static readonly Vector3[] GizmoAxes =
    {
        Vector3.Right, -Vector3.Right, Vector3.Up, -Vector3.Up, Vector3.Back, -Vector3.Back,
    };
    static readonly Color[] GizmoAxisCol =
    {
        new Color(1f, 0.32f, 0.32f), new Color(0.55f, 0.32f, 0.32f),   // +X red / -X dim red
        new Color(0.36f, 0.9f, 0.36f), new Color(0.32f, 0.55f, 0.32f), // +Y green / -Y dim green
        new Color(0.36f, 0.56f, 1f), new Color(0.32f, 0.4f, 0.62f),    // +Z blue / -Z dim blue
    };

    // Project the 6 signed-axis handles into the gizmo's local 2D space + their depth (view Z).
    void GizmoHandles(out Vector2[] pts, out float[] depth)
    {
        pts = new Vector2[6]; depth = new float[6];
        if (_cam == null) return;
        var basis = Basis.FromEuler(new Vector3(_pitch, _yaw, 0f));
        var inv = basis.Transposed();               // world -> camera-local (orthonormal inverse)
        Vector2 c = new Vector2(GizmoSize, GizmoSize) * 0.5f;
        float r = GizmoSize * 0.40f;
        for (int i = 0; i < 6; i++)
        {
            Vector3 v = inv * GizmoAxes[i];         // axis in camera space (camera looks down -Z)
            // positive handles reach full radius; negative handles are shorter stubs
            float len = i % 2 == 0 ? r : r * 0.5f;
            pts[i] = c + new Vector2(v.X, -v.Y) * len;
            depth[i] = v.Z;                          // >0 = toward viewer (nearer)
        }
    }

    void DrawGizmo()
    {
        if (_cam == null) return;
        GizmoHandles(out var pts, out var depth);
        Vector2 c = new Vector2(GizmoSize, GizmoSize) * 0.5f;
        // faint backplate disc
        _gizmo.DrawCircle(c, GizmoSize * 0.46f, new Color(0f, 0f, 0f, 0.22f));
        // draw far handles first so near ones sit on top; iterate pairs (axis 0..2)
        var order = new[] { 0, 1, 2, 3, 4, 5 };
        System.Array.Sort(order, (a, b) => depth[a].CompareTo(depth[b])); // far first
        foreach (int i in order)
        {
            bool pos = i % 2 == 0;
            float near = Mathf.Clamp(depth[i] * 0.5f + 0.5f, 0f, 1f);   // 1 = pointing at viewer
            Color col = GizmoAxisCol[i];
            col.A = (pos ? 0.55f + 0.45f * near : 0.35f + 0.3f * near);
            _gizmo.DrawLine(c, pts[i], col, pos ? 3f : 1.5f);
            if (pos) _gizmo.DrawCircle(pts[i], 6f, col);
        }
        // axis letters on the positive tips
        var font = ThemeDB.FallbackFont;
        for (int i = 0; i < 6; i += 2)
        {
            string lbl = i == 0 ? "X" : i == 2 ? "Y" : "Z";
            _gizmo.DrawString(font, pts[i] + new Vector2(-4, 5), lbl, HorizontalAlignment.Center, -1, 12, GizmoAxisCol[i]);
        }
    }

    void OnGizmoInput(InputEvent e)
    {
        if (e is not InputEventMouseButton mb || !mb.Pressed || mb.ButtonIndex != MouseButton.Left) return;
        GizmoHandles(out var pts, out _);
        int best = -1; float bestD = 22f * 22f;
        for (int i = 0; i < 6; i++)
        {
            float d = pts[i].DistanceSquaredTo(mb.Position);
            if (d < bestD) { bestD = d; best = i; }
        }
        if (best < 0) return;
        // forward = -axis for positive handles, +axis for negative (so the clicked face turns to you)
        Vector3 fwd = -GizmoAxes[best];
        SnapView(fwd);
        string lbl = (best % 2 == 0 ? "+" : "-") + (best < 2 ? "X" : best < 4 ? "Y" : "Z");
        GD.Print($"[gizmo] snap {lbl} -> yaw={_yaw * Mathf.RadToDeg(1f):F0}° pitch={_pitch * Mathf.RadToDeg(1f):F0}°");
    }

    // Point the fly camera along world direction `fwd` (YXZ yaw/pitch). Pure top/bottom views keep
    // the current yaw to avoid a jarring spin (gimbal at ±90° pitch).
    void SnapView(Vector3 fwd)
    {
        fwd = fwd.Normalized();
        float pitch = Mathf.Asin(Mathf.Clamp(fwd.Y, -1f, 1f));
        if (Mathf.Abs(Mathf.Abs(fwd.Y) - 1f) < 1e-3f)
        {
            _pitch = Mathf.Sign(fwd.Y) * CamPitchMax;   // within the mouse-look clamp; keep yaw
        }
        else
        {
            _yaw = Mathf.Atan2(-fwd.X, -fwd.Z);
            _pitch = pitch;
        }
    }

    void UpdateGizmo()
    {
        if (_gizmo == null) return;
        var vs = GetViewport().GetVisibleRect().Size;
        // top-right; shift left of the browser panel when it is open so nothing overlaps
        float x = (_browser != null && _browser.Visible) ? vs.X - 340 - GizmoSize - 10 : vs.X - GizmoSize - 12;
        _gizmo.Position = new Vector2(Mathf.Max(8, x), 30);
        if (GizmoChanged()) _gizmo.QueueRedraw();   // Vram.cs: no per-frame GPU polygons
    }


    void ToggleTimeWeatherPanel()
    {
        if (_twPanel == null) BuildTimeWeatherPanel();
        _twPanel.Visible = !_twPanel.Visible;
        if (_twPanel.Visible) SyncTimeWeatherPanel();
        GD.Print($"[view] timeWeather panel={_twPanel.Visible}");
    }

    void SyncTimeWeatherPanel()
    {
        if (_twSlider != null && !_twSlider.HasFocus()) { _twSlider.Value = _timeOfDay; _twTimeLabel.Text = $"{_timeOfDay:F2} h"; }
        if (_twWeather != null) _twWeather.Selected = _weather;
    }

    void BuildTimeWeatherPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _twPanel = new PanelContainer { Name = "TimeWeather" };
        _twPanel.Position = new Vector2(560, 64);
        _twPanel.CustomMinimumSize = new Vector2(280, 0);
        _twPanel.Visible = false;
        var vb = new VBoxContainer();
        vb.AddChild(new Label { Text = "Time / Weather" });
        _twTimeLabel = new Label { Text = $"{_timeOfDay:F2} h" };
        vb.AddChild(_twTimeLabel);
        _twSlider = new HSlider { MinValue = 0, MaxValue = 24, Step = 0.25, Value = _timeOfDay, CustomMinimumSize = new Vector2(240, 0) };
        _twSlider.ValueChanged += (double val) => { _timeOfDay = (float)val; ApplyTimeOfDay(); _twTimeLabel.Text = $"{_timeOfDay:F2} h"; };
        vb.AddChild(_twSlider);
        // TOD_Time.ProgressTime toggle (Enter key when not creating a path)
        var prog = new CheckButton { Name = "ProgressTime", Text = "Progress time", ButtonPressed = _progressTime };
        prog.Toggled += (bool on) => { _progressTime = on; GD.Print($"[time] progress={on} rate=0.06 h/s"); };
        vb.AddChild(prog);
        // TOD_Sky.Cycle Day/Month/Year: the date sets the noon sun height (season, CaptureRegionAndDrop.cs SeasonElevOffset)
        var dmy = new HBoxContainer();
        void AddNum(string lbl, int val, int max, System.Action<int> set)
        {
            dmy.AddChild(new Label { Text = lbl });
            var le = new LineEdit { Text = val.ToString(), CustomMinimumSize = new Vector2(44, 0) };
            le.TextSubmitted += (string s) => { if (int.TryParse(s, out int v) && v >= 1) { v = System.Math.Min(v, max); set(v); le.Text = v.ToString(); ApplyTimeOfDay(); GD.Print($"[time] {lbl.Trim()}={v}"); } };
            dmy.AddChild(le);
        }
        AddNum("Day", _calDay, 31, v => _calDay = v);
        AddNum("Mo", _calMonth, 12, v => _calMonth = v);
        AddNum("Yr", _calYear, 9999, v => _calYear = v);
        vb.AddChild(dmy);
        vb.AddChild(new Label { Text = "Weather" });
        _twWeather = new OptionButton();
        foreach (var w in WeatherNames) _twWeather.AddItem(w);
        _twWeather.Selected = _weather;
        _twWeather.ItemSelected += (long ix) => { _weather = (int)ix; ApplyTimeOfDay(); GD.Print($"[weather] {WeatherNames[_weather]} time={_timeOfDay:F1}h"); };
        vb.AddChild(_twWeather);
        _twPanel.AddChild(vb);
        _uiLayer.AddChild(_twPanel);
    }


    void SetHudHidden(bool hidden)
    {
        _hudHidden = hidden;
        if (_hud != null) _hud.Visible = !hidden;
        SavePrefs();
        GD.Print($"[ui] info text {(hidden ? "hidden" : "shown")}");
    }

    void SetMinimapHidden(bool hidden)
    {
        _minimapHidden = hidden;
        if (_minimapPanel != null) _minimapPanel.Visible = !hidden;
        SavePrefs();
        GD.Print($"[ui] mini map {(hidden ? "hidden" : "shown")}");
    }

    void OnMenuTools(long id)
    {
        if (OnMenuToolsMg(id)) return;
        if (id == 1) { _sculptMode = false; _paintMode = false; if (_brushMode) ToggleBrushMode(); }
        else if (id == 2) { _sculptMode = true; _paintMode = false; if (_brushMode) ToggleBrushMode(); }
        else if (id == 3) { _paintMode = true; _sculptMode = false; if (_brushMode) ToggleBrushMode(); }
        else if (id == 4)
        {
            // Replace every instance of the selected prefab's type with the clipboard prefab (Ctrl+C first).
            if (_selected == null) { GD.Print("[replace] select a prefab first"); if (_status != null) _status.Text = "Replace all: select a prefab of the type to replace first."; return; }
            if (string.IsNullOrEmpty(_clipPath)) { GD.Print("[replace] copy a replacement prefab first (Ctrl+C)"); if (_status != null) _status.Text = "Replace all: copy the replacement prefab first (Ctrl+C)."; return; }
            string src = _selected.IsNew ? _selected.NewPath : pool.TryGet(_selected.Id);
            int n = ReplaceAllInstances(src, _clipPath);
            GD.Print($"[replace] replaced {n} instances of '{System.IO.Path.GetFileName(src)}' with '{System.IO.Path.GetFileName(_clipPath)}'");
        }
        else if (id == 5) { if (_mergePanel != null) _mergePanel.Visible = !_mergePanel.Visible; }
        else if (id == 6) { if (_dataIoPanel != null) _dataIoPanel.Visible = !_dataIoPanel.Visible; }
        else if (id == 7) { if (_resizePanel != null) { SyncResizeDefaults(); _resizePanel.Visible = !_resizePanel.Visible; } }
        else if (id == 8) OpenSettings(null);
        else if (id == 9) ToggleNoisePanel();
        else if (id == 10) ToggleCustomCreate();   // CustomPrefabCreateUi.cs (was Capture Region)
        else if (id == 11) TogglePathPanel();
        else if (id == 12) ToggleEntitiesPanel();
        else if (id == 13) ToggleBrushMode();
        else if (id == 14) ToggleDupPanel();
        else if (id == 15) ToggleWireMode();
        else if (id == 16) ToggleTextPanel();
        else if (id == 17) ToggleReplacePanel();
        else if (id == 18) ToggleStatsPanel();
        else if (id == 19) ToggleGoToPanel();
        else if (id == 25) TogglePlayMode();
        else if (id == 26) ToggleTunnelMode();
        else if (id == 29) { if (_selected != null) _ = FitTerrainOrStampAsync(_selected); else { GD.Print("[fit] select a prefab first"); if (_status != null) _status.Text = "Fit terrain: select a monument first."; } }
        else if (id == 30) ScanBuriedPrefabs();
        else if (id == 31) ConfirmPrefabGrid();
        else if (id == PftMenuApply) ApplyPrefabTerrainSelected();
        else if (id == PftMenuOnPlace) TogglePrefabTerrainOnPlace();
        else if (id == 20) ToggleBulkPanel();
        else if (id == 21) ToggleGroupPanel();
        else if (id == 22) ToggleCustomTopoPanel();
        else if (id == 23) ToggleAutoTexPanel();
        else if (id == 24) ToggleAutoTexMode();
    }

    PanelContainer _toolPanel;   // left "Tools" panel (advanced brush options)

    void BuildToolPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var panel = new PanelContainer { Name = "Tools", Position = new Vector2(12, 64), CustomMinimumSize = new Vector2(244, 0) };
        _uiLayer.AddChild(panel);
        float toolsVh = GetViewport().GetVisibleRect().Size.Y;
        var scr = new ScrollContainer { CustomMinimumSize = new Vector2(244, Mathf.Min(toolsVh - 80f, 560f)) };
        panel.AddChild(scr);
        var vb = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scr.AddChild(vb);
        vb.AddChild(new Label { Text = "TOOLS" });
        var bSel = new Button { Text = "Select / Move" }; bSel.Pressed += () => { _sculptMode = false; _paintMode = false; };
        var bSc = new Button { Text = "Sculpt (raise/lower)" }; bSc.Pressed += () => { _sculptMode = true; _paintMode = false; };
        var bPt = new Button { Text = "Paint (splat)" }; bPt.Pressed += () => { _paintMode = true; _sculptMode = false; };
        vb.AddChild(bSel); vb.AddChild(bSc); vb.AddChild(bPt);
        vb.AddChild(new Label { Text = "Brush size (m)" });
        var r = new HSlider { MinValue = 5, MaxValue = 5000, Step = 1, ExpEdit = true, Value = _sculptRadius, CustomMinimumSize = new Vector2(220, 0) };
        r.ValueChanged += (double v) => { _sculptRadius = (float)v; _paintRadius = (float)v; };
        vb.AddChild(r);
        vb.AddChild(new Label { Text = "Brush type" });
        var bgrid = new GridContainer { Columns = 4, CustomMinimumSize = new Vector2(220, 0) };
        bgrid.AddThemeConstantOverride("h_separation", 4); bgrid.AddThemeConstantOverride("v_separation", 4);
        _brushBtns = new List<Button>();
        for (int i = 0; i < BrushShapeNames.Length; i++)
        {
            int idx = i;
            var tb = new Button { CustomMinimumSize = new Vector2(52, 52), TooltipText = BrushShapeNames[i], Icon = MakeBrushThumb(i), ExpandIcon = true };
            tb.Pressed += () => SetBrushShape(idx);
            bgrid.AddChild(tb); _brushBtns.Add(tb);
        }
        vb.AddChild(bgrid);
        UpdateBrushHighlight();
        vb.AddChild(new Label { Text = "Brush rotation" });
        var brot = new HSlider { MinValue = 0, MaxValue = 359, Step = 1, Value = _brushRotation, CustomMinimumSize = new Vector2(220, 0) };
        brot.ValueChanged += (double v) => _brushRotation = (float)v;
        vb.AddChild(brot);
        vb.AddChild(new Label { Text = "Sculpt strength" });
        var s = new HSlider { MinValue = 1, MaxValue = 200, Step = 1, Value = _sculptStrength, CustomMinimumSize = new Vector2(220, 0) };
        s.ValueChanged += (double v) => _sculptStrength = (float)v;
        vb.AddChild(s);
        vb.AddChild(new Label { Text = "Sculpt mode" });
        var sm = new OptionButton();
        for (int i = 0; i < SculptOpNames.Length; i++) sm.AddItem(SculptOpNames[i], i);
        sm.Selected = _sculptOp;
        sm.ItemSelected += (long ix) => _sculptOp = (int)ix;
        vb.AddChild(sm);
        // MeshStamp (op15) controls: landform shape + additive/subtractive + stamp height.
        vb.AddChild(new Label { Text = "Stamp shape (MeshStamp)" });
        var ss = new OptionButton();
        for (int i = 0; i < StampShapeNames.Length; i++) ss.AddItem(StampShapeNames[i], i);
        ss.Selected = _stampShape;
        ss.ItemSelected += (long ix) => _stampShape = (int)ix;
        vb.AddChild(ss);
        var sSub = new CheckButton { Text = "Subtractive (carve)", ButtonPressed = _stampSubtract };
        sSub.Toggled += (bool on) => _stampSubtract = on;
        vb.AddChild(sSub);
        vb.AddChild(new Label { Text = "Stamp height (m)" });
        var sh = new HSlider { MinValue = 1, MaxValue = 200, Step = 1, Value = _stampHeight, CustomMinimumSize = new Vector2(220, 0) };
        sh.ValueChanged += (double v) => _stampHeight = (float)v;
        vb.AddChild(sh);
        var aa = new CheckButton { Text = "Auto-adjust prefab height", ButtonPressed = _autoAdjustPrefab };
        aa.Toggled += (bool on) => _autoAdjustPrefab = on;
        vb.AddChild(aa);
        var snapCb = new CheckButton { Text = "Socket snap (buildings)", ButtonPressed = _socketSnap };
        snapCb.Toggled += (bool on) => _socketSnap = on;
        vb.AddChild(snapCb);
        // Placement snap: rotation step + grid step + align-to-terrain-normal.
        vb.AddChild(new Label { Text = "Rotation snap" });
        var rotSnapVals = new[] { 0f, 5f, 15f, 30f, 45f, 90f };
        var rotSnapNames = new[] { "Free", "5°", "15°", "30°", "45°", "90°" };
        var rs = new OptionButton();
        for (int i = 0; i < rotSnapVals.Length; i++) rs.AddItem(rotSnapNames[i], i);
        int rsIx = System.Array.IndexOf(rotSnapVals, _rotSnapDeg); if (rsIx < 0) rsIx = 0;
        rs.Selected = rsIx;
        rs.ItemSelected += (long ix) => _rotSnapDeg = rotSnapVals[(int)ix];
        vb.AddChild(rs);
        vb.AddChild(new Label { Text = "Grid snap" });
        var gridSnapVals = new[] { 0f, 1f, 2f, 4f, 8f, 16f };
        var gridSnapNames = new[] { "Free", "1 m", "2 m", "4 m", "8 m", "16 m" };
        var gs = new OptionButton();
        for (int i = 0; i < gridSnapVals.Length; i++) gs.AddItem(gridSnapNames[i], i);
        int gsIx = System.Array.IndexOf(gridSnapVals, _gridSnapM); if (gsIx < 0) gsIx = 0;
        gs.Selected = gsIx;
        gs.ItemSelected += (long ix) => _gridSnapM = gridSnapVals[(int)ix];
        vb.AddChild(gs);
        var anCb = new CheckButton { Text = "Align to terrain normal", ButtonPressed = _alignNormal };
        anCb.Toggled += (bool on) => _alignNormal = on;
        vb.AddChild(anCb);
        vb.AddChild(new Label { Text = "Paint opacity" });
        var o = new HSlider { MinValue = 0.05, MaxValue = 1, Step = 0.05, Value = _paintOpacity, CustomMinimumSize = new Vector2(220, 0) };
        o.ValueChanged += (double v) => _paintOpacity = (float)v;
        vb.AddChild(o);
        vb.AddChild(new Label { Text = "Paint layer" });
        var plt = new OptionButton();
        for (int i = 0; i < PaintLayerTypeNames.Length; i++) plt.AddItem(PaintLayerTypeNames[i], i);
        plt.Selected = _paintLayerType;
        plt.ItemSelected += (long ix) => { _paintLayerType = (int)ix; _paintLayer = 0; _layerOpt.Clear(); foreach (var nm in PaintChannelNames(_paintLayerType)) _layerOpt.AddItem(nm); _layerOpt.Selected = 0; if (_replaceOpt != null) { _replaceOpt.Clear(); foreach (var nm in PaintChannelNames(_paintLayerType)) _replaceOpt.AddItem(nm); _replaceSource = 0; _replaceOpt.Selected = 0; } };
        vb.AddChild(plt);
        _layerOpt = new OptionButton();
        for (int i = 0; i < SplatLayerNames.Length; i++) _layerOpt.AddItem(SplatLayerNames[i], i);
        _layerOpt.Selected = _paintLayer;
        _layerOpt.ItemSelected += (long ix) => _paintLayer = (int)ix;
        vb.AddChild(_layerOpt);
        // Replace-layer paint: move the source layer's weight into the target under the brush.
        var repCb = new CheckButton { Text = "Replace mode (source→target)", ButtonPressed = _paintReplace };
        repCb.Toggled += (bool on) => { _paintReplace = on; if (_replaceOpt != null) _replaceOpt.Visible = on; };
        vb.AddChild(repCb);
        vb.AddChild(new Label { Text = "Replace source" });
        _replaceOpt = new OptionButton { Visible = _paintReplace };
        for (int i = 0; i < SplatLayerNames.Length; i++) _replaceOpt.AddItem(SplatLayerNames[i], i);
        _replaceOpt.Selected = _replaceSource;
        _replaceOpt.ItemSelected += (long ix) => _replaceSource = (int)ix;
        vb.AddChild(_replaceOpt);
        // Scatter brush: arm a prefab in the browser, then stamp discs of it.
        var bSca = new Button { Text = "Scatter (F9)" }; bSca.Pressed += () => { _scatterMode = !_scatterMode; if (_scatterMode) { _sculptMode = false; _paintMode = false; } };
        vb.AddChild(new Label { Text = "Scatter" });
        vb.AddChild(bSca);
        vb.AddChild(new Label { Text = "Scatter count" });
        var sc = new HSlider { MinValue = 1, MaxValue = 200, Step = 1, Value = _scatterCount, CustomMinimumSize = new Vector2(220, 0) };
        sc.ValueChanged += (double v) => _scatterCount = (int)v;
        vb.AddChild(sc);
        vb.AddChild(new Label { Text = "Scatter radius (m)" });
        var sr = new HSlider { MinValue = 2, MaxValue = 300, Step = 1, Value = _scatterRadius, CustomMinimumSize = new Vector2(220, 0) };
        sr.ValueChanged += (double v) => _scatterRadius = (float)v;
        _scatterRadiusSl = sr;   // TerrainBrushSize.cs: [ / ] move it
        vb.AddChild(sr);
        vb.AddChild(new Label { Text = "Procedural Fill" });
        var bFill = new Button { Text = "Fill region (Home)" }; bFill.Pressed += () => { _fillMode = !_fillMode; _fillPending = false; if (_fillMode) { _sculptMode = false; _paintMode = false; _scatterMode = false; } };
        vb.AddChild(bFill);
        vb.AddChild(new Label { Text = "Custom Prefab Library" });
        var bCust = new Button { Text = "Save sel -> .prefab (Insert)" };
        bCust.Pressed += () => InsertCustomPrefab();
        vb.AddChild(bCust);
        vb.AddChild(new Label { Text = "Fill spacing (m)" });
        var fs = new HSlider { MinValue = 2, MaxValue = 100, Step = 1, Value = _fillSpacing, CustomMinimumSize = new Vector2(220, 0) };
        fs.ValueChanged += (double v) => _fillSpacing = (float)v;
        vb.AddChild(fs);
        vb.AddChild(new Label { Text = "Fill dither (skip prob)" });
        var fd = new HSlider { MinValue = 0, MaxValue = 0.95, Step = 0.05, Value = _fillDither, CustomMinimumSize = new Vector2(220, 0) };
        fd.ValueChanged += (double v) => _fillDither = (float)v;
        vb.AddChild(fd);
        vb.AddChild(new Label { Text = "Fill max slope (deg)" });
        var fsl = new HSlider { MinValue = 5, MaxValue = 89, Step = 1, Value = _fillMaxSlope, CustomMinimumSize = new Vector2(220, 0) };
        fsl.ValueChanged += (double v) => _fillMaxSlope = (float)v;
        vb.AddChild(fsl);
        vb.AddChild(new Label { Text = "Fill algo" });
        var fal = new OptionButton { CustomMinimumSize = new Vector2(220, 0) };
        foreach (var n in FillAlgoNames) fal.AddItem(n);
        fal.Selected = _fillAlgo; fal.ItemSelected += (long ix) => _fillAlgo = (int)ix;
        vb.AddChild(fal);
        vb.AddChild(new Label { Text = "Noise density (objs / Mm²)" });
        var fde = new HSlider { MinValue = 10, MaxValue = 2000, Step = 10, Value = _fillDensity, CustomMinimumSize = new Vector2(220, 0) };
        fde.ValueChanged += (double v) => _fillDensity = (float)v;
        vb.AddChild(fde);
        vb.AddChild(new Label { Text = "Noise octaves" });
        var fo = new HSlider { MinValue = 1, MaxValue = 6, Step = 1, Value = _fillOctaves, CustomMinimumSize = new Vector2(220, 0) };
        fo.ValueChanged += (double v) => _fillOctaves = (int)v;
        vb.AddChild(fo);
        vb.AddChild(new Label { Text = "Noise frequency / amplitude / offset" });
        var ffq = new HSlider { MinValue = 0.05, MaxValue = 2, Step = 0.05, Value = _fillFreq, CustomMinimumSize = new Vector2(220, 0) };
        ffq.ValueChanged += (double v) => _fillFreq = (float)v;
        vb.AddChild(ffq);
        var fap = new HSlider { MinValue = 0, MaxValue = 2, Step = 0.05, Value = _fillAmp, CustomMinimumSize = new Vector2(220, 0) };
        fap.ValueChanged += (double v) => _fillAmp = (float)v;
        vb.AddChild(fap);
        var fof = new HSlider { MinValue = -1, MaxValue = 1, Step = 0.05, Value = _fillOffset, CustomMinimumSize = new Vector2(220, 0) };
        fof.ValueChanged += (double v) => _fillOffset = (float)v;
        vb.AddChild(fof);
        // taller canvases (big screens, UiFitScreen.cs) show more of the brush options before scrolling; 900 px canvases keep 560
        float toolsCap = Mathf.Min(toolsVh - 80f, Mathf.Max(560f, toolsVh * 0.75f - 115f));
        scr.CustomMinimumSize = new Vector2(244, Mathf.Min(toolsCap, Mathf.Max(scr.CustomMinimumSize.Y, vb.GetCombinedMinimumSize().Y + 4f)));
        MakeFloating(panel, "Brush Options (advanced)", 244, 0);
        _toolPanel = panel;
    }

    // Selection inspector: shows the selected prefab's path + Godot-space transform (pos/rot/scale),
    // updated live in _Process. Hidden when nothing is selected.
    void BuildInspector()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _insp = new PanelContainer { Name = "Inspector", Position = new Vector2(12, vs.Y - 232), Visible = false };
        _uiLayer.AddChild(_insp);
        var vb = new VBoxContainer();
        _insp.AddChild(vb);
        vb.AddChild(new Label { Text = "SELECTION" });
        // fixed-size scroll area so a long component tree never overflows the window
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(360, 108) };
        vb.AddChild(scroll);
        _inspLabel = new Label { Text = "", AutowrapMode = TextServer.AutowrapMode.Off };
        scroll.AddChild(_inspLabel);
        BuildInspCompMore(vb);
        // numeric transform editor: full Position/Rotation/Scale (3×3).
        // Type exact world X/Y/Z (m), rotation X/Y/Z (deg, Godot YXZ euler), scale X/Y/Z; Apply sets the
        // selection's global transform (undoable). Rotation/scale use the same column-length convention as
        // the read-only label above, so the fields round-trip exactly.
        var grid = new GridContainer { Columns = 4 };
        grid.AddThemeConstantOverride("h_separation", 6);
        grid.AddThemeConstantOverride("v_separation", 4);
        vb.AddChild(grid);
        _inspX = new LineEdit { CustomMinimumSize = new Vector2(64, 0) };
        _inspY = new LineEdit { CustomMinimumSize = new Vector2(64, 0) };
        _inspZ = new LineEdit { CustomMinimumSize = new Vector2(64, 0) };
        _inspRotX = new LineEdit { CustomMinimumSize = new Vector2(56, 0) };
        _inspRotY = new LineEdit { CustomMinimumSize = new Vector2(56, 0) };
        _inspRotZ = new LineEdit { CustomMinimumSize = new Vector2(56, 0) };
        _inspScaleX = new LineEdit { CustomMinimumSize = new Vector2(56, 0) };
        _inspScaleY = new LineEdit { CustomMinimumSize = new Vector2(56, 0) };
        _inspScaleZ = new LineEdit { CustomMinimumSize = new Vector2(56, 0) };
        grid.AddChild(new Label { Text = "" }); grid.AddChild(RotAxisButton(0)); grid.AddChild(RotAxisButton(1)); grid.AddChild(RotAxisButton(2));   // RotKeyAxis.cs: click = the axis the rotate key turns about
        grid.AddChild(new Label { Text = "Position" }); grid.AddChild(_inspX); grid.AddChild(_inspY); grid.AddChild(_inspZ);
        grid.AddChild(new Label { Text = "Rotation°" }); grid.AddChild(_inspRotX); grid.AddChild(_inspRotY); grid.AddChild(_inspRotZ);
        grid.AddChild(new Label { Text = "Scale" }); grid.AddChild(_inspScaleX); grid.AddChild(_inspScaleY); grid.AddChild(_inspScaleZ);
        var applyBtn = new Button { Text = "Apply Transform" };
        applyBtn.TooltipText = "Set the selection to the typed position/rotation/scale (Ctrl+Z to undo)";
        applyBtn.Pressed += ApplyInspectorTransform;
        foreach (var le in new[] { _inspX, _inspY, _inspZ, _inspRotX, _inspRotY, _inspRotZ, _inspScaleX, _inspScaleY, _inspScaleZ })
            le.TextSubmitted += (string _) => ApplyInspectorTransform();
        vb.AddChild(applyBtn);
        BuildBlockGradeRow(vb);   // Grade picker, shown for building blocks
        BuildInspectorReplaceRow(vb);
        BuildInspectorTools2(vb);
        BuildInspectorPrefabTerrain(vb);
        BuildInspectorMgTools(vb);
        BuildLayoutRow(vb);   // monument layout cycling (MonumentLayouts.cs)
        BuildMarkerRow(vb);   // monument_marker name (MonumentMap.cs)
        BuildCrateEventRow(vb);   // CrateEvent.cs: hackable crate CH47 event
        BuildTpDoorRow(vb);   // TeleportDoors.cs: teleport door links
        UndergroundRailRebuildRow(vb);   // UndergroundRailRebuild.cs: Rebuild underground rail network
        DungeonShapeCheckRow(vb);   // DungeonShapeCheck.cs: sewer pieces out of the ground
        MakeFloating(_insp, "Inspector", 360, 0);
        InspectorCompact(vb);   // InspectorWin.cs: fixed width, component tree in its own window
        InspectorModernize(vb);   // InspectorModern.cs: title switches, live transform boxes
    }

    // Populate the numeric fields from the current selection (called when selection changes or nothing is focused).
    void PopulateInspectorFields()
    {
        if (_inspX == null) return;
        if (_selected == null || _selected.Deleted || _selected.Node == null || !_selected.Node.IsInsideTree())
        { _inspPopulatedFor = null; return; }
        InspFill(_selected.Node.GlobalTransform, false);   // GameCoordinates.cs: game coordinates / Euler angles
        SyncBlockGradeRow();
        _inspPopulatedFor = _selected; _inspFieldsFor = _selected;   // InspectorSelectionSync.cs
    }

    static bool ParseF(string s, out float v) => float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);

    // Decompose a global transform into position + rotation (YXZ euler, radians) + per-axis scale.
    // Rotation is read from the SCALE-NORMALISED basis (Basis.GetEuler assumes an orthonormal matrix and
    // mis-extracts when the basis carries scale), so it round-trips exactly with ApplyInspectorTransform's
    // FromEuler()+column-scale reconstruction.
    static void DecomposeTRS(Transform3D xf, out Vector3 pos, out Vector3 rotRad, out Vector3 scale)
    {
        pos = xf.Origin;
        var b = xf.Basis;
        float sx = b.X.Length(), sy = b.Y.Length(), sz = b.Z.Length();
        if (sx < 1e-6f) sx = 1f; if (sy < 1e-6f) sy = 1f; if (sz < 1e-6f) sz = 1f;
        scale = new Vector3(sx, sy, sz);
        rotRad = new Basis(b.X / sx, b.Y / sy, b.Z / sz).GetEuler();
    }

    // Apply the typed Position/Rotation/Scale (3×3) to the selection: sets the full global transform.
    // Rotation is Godot YXZ euler (deg); scale is per-axis column length — the exact inverse of the
    // PopulateInspectorFields read, so the fields round-trip. Unparseable fields fall back to current value.
    void ApplyInspectorTransform()
    {
        if (_selected == null || _selected.Deleted || _selected.Node == null || !_selected.Node.IsInsideTree()) return;
        if (InspFieldsStale()) return;   // InspectorSelectionSync.cs: fields still show another prefab
        if (SelBlocked(_selected) || InstPinned(_selected)) { GD.Print("[insp] the primary prefab is locked or hidden"); return; }
        var targets = ActiveSelection();
        if (targets.RemoveAll(InstPinned) > 0) GD.Print("[insp] locked group members were not moved");
        if (targets.Count == 0) return;
        var beforePrimary = _selected.Node.GlobalTransform;
        var afterPrimary = InspRead(beforePrimary);   // GameCoordinates.cs: fields are game coordinates / Euler angles
        var delta = afterPrimary * beforePrimary.AffineInverse();
        var ops = new List<IUndoable>();
        foreach (var ins in targets)
        {
            var before = ins.Node.GlobalTransform;
            var after = targets.Count == 1 ? afterPrimary : delta * before;
            if (before.IsEqualApprox(after)) continue;
            ins.Node.GlobalTransform = after;
            ins.Modified = true;
            ops.Add(new TransformOp(this, ins, before, after));
        }
        if (ops.Count == 0) { PopulateInspectorFields(); return; }
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("set transform", ops));
        foreach (var ins in targets) RebuildWaterFor(ins);   // resizing/moving a trigger volume re-cuts the water inside it
        SetPrimaryBox(_selected);   // refresh the box and keep a multi-selection / group intact
        PopulateInspectorFields();
        GD.Print($"[insp] set {ops.Count} prefab(s) game pos=({_inspX.Text},{_inspY.Text},{_inspZ.Text}) rot=({_inspRotX.Text},{_inspRotY.Text},{_inspRotZ.Text}) scale=({_inspScaleX.Text},{_inspScaleY.Text},{_inspScaleZ.Text})");
    }


    void BuildHud()
    {
        var layer = new CanvasLayer { Name = "Hud" };
        AddChild(layer);
        _hud = new Label
        {
            Position = new Vector2(12, 10),
            AutowrapMode = TextServer.AutowrapMode.Word,
            Text = "RustBuild",
        };
        layer.AddChild(_hud);
        var vsC = GetViewport().GetVisibleRect().Size;
        _coordLabel = new Label
        {
            Name = "Coord",
            Position = new Vector2(vsC.X * 0.5f - 220f, 8),
            CustomMinimumSize = new Vector2(440, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Text = "",
        };
        layer.AddChild(_coordLabel);
    }

    void BuildBrowser()
    {
        // Full placeable library: every stringpool .prefab path whose basename matches a
        // GameObject in the client, or whose asset path resolves directly (modding cubes, whose root GameObject
        // is not named after the file). Mountains etc.
        // have no GameObject and are naturally excluded.
        if (FerriteReady)
        {
            // Ferrite: no bundle GameObject-name index — the pool's .prefab paths that exist as prefab
            // entries ARE the placeable library (ClientLayout/FerriteAssets.cs).
            var prefabSet = new System.Collections.Generic.HashSet<string>(_ferrite.ListPaths(CookedKind.Prefab), System.StringComparer.OrdinalIgnoreCase);
            _allPaths = pool.Paths
                .Where(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) && prefabSet.Contains(p))
                .OrderBy(s => s)
                .ToList();
        }
        else
            _allPaths = pool.Paths
                .Where(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)
                            && (bundles.HasGameObjectName(System.IO.Path.GetFileNameWithoutExtension(p)) || bundles.HasGameObjectName(p) || bundles.TryResolve(p, out _, out _)))
                .OrderBy(s => s)
                .ToList();
        if (_allPaths.Count == 0) _allPaths = _mapPaths.OrderBy(s => s).ToList();
        GD.Print($"[library] {(FerriteReady ? "ferrite" : "unity")} library: {_allPaths.Count} prefabs");
        CmHook();   // CustomModels.cs: imported 3D models resolve like prefabs
        FerriteHookVirtual();   // FerriteAssets.cs: ferrite prefab paths resolve to stand-ins below the custom-model hook
        // Reuse the layer the minimap builder already created (was: unconditional replace,
        // which spawned a second CanvasLayer and orphaned the minimap onto its own).
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }

        var vs = GetViewport().GetVisibleRect().Size;
        _browser = new PanelContainer { Name = "Browser" };
        _browser.Position = new Vector2(vs.X - 340, 40);
        _browser.Size = new Vector2(320, Mathf.Min(vs.Y - 80, Mathf.Max(760f, vs.Y * 0.6f)));   // the prefab list keeps room under the fixed rows + preview
        _uiLayer.AddChild(_browser);
        _browser.VisibilityChanged += () => { if (_browser == null || !GodotObject.IsInstanceValid(_browser)) return; if (_browser.Visible) { if (_libView == 2) LibIconVisibleRefresh(); } else LibIconTrimAll(); };   // icon textures only while the library is on screen

        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        _browser.AddChild(box);

        var title = new Label { Text = $"Prefab Library ({_allPaths.Count})" };
        box.AddChild(title);

        _search = new LineEdit { PlaceholderText = "Search prefabs..." };
        _search.TextChanged += t => RebuildPrefabTree(t);
        box.AddChild(_search);
        BuildLibraryTypeFilter(box);   // LibraryFilter.cs: filter by type check boxes

        // The PREFAB LIST is a folder TREE (Assets > bundled/content/... + Custom + Recent),
        // not a flat list. Build the hierarchy from the resolvable prefab paths; leaves place.
        _tree = new Tree { HideRoot = true, Columns = 1, SelectMode = Tree.SelectModeEnum.Row, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 220) };   // ≥ ~10 rows
        _tree.CellSelected += OnTreeCellSelected;
        box.AddChild(_tree);

        // Icon grid for "View as Icons" (LibraryView.cs / LibraryIcons.cs): every item has no text, only a rendered
        // picture; hover shows the name. Both lists share the search / filter / click / drag / context-menu paths.
        _libIcons = new ItemList
        {
            Name = "LibraryIcons", Visible = false, SelectMode = ItemList.SelectModeEnum.Single, IconMode = ItemList.IconModeEnum.Top,
            MaxColumns = 0, SameColumnWidth = true, FixedIconSize = new Vector2I(_libIconSize, _libIconSize), FixedColumnWidth = _libIconSize + 12,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 220), FocusMode = Control.FocusModeEnum.Click,
            AllowReselect = true,
        };
        box.AddChild(_libIcons);
        LibViewVisible();

        // Preview pane: isolated SubViewport with own
        // camera+light renders the selected prefab; TextureRect shows its texture.
        // OwnWorld3D: without it the preview shares the main World3D, so its gray WorldEnvironment and two
        // directional lights replaced the editor sky and over-lit the whole map.
        _previewVp = new SubViewport { Name = "PreviewVp", Size = new Vector2I(300, 200), TransparentBg = false, OwnWorld3D = true };
        _previewVp.Set("update_mode", 4);   // Viewport.UpdateMode.ALWAYS — C# name collides with nested type, use Set()
        _uiLayer.AddChild(_previewVp);                               // must be IN the scene tree to render
        var penv = new WorldEnvironment();
        var pe = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color(0.12f, 0.14f, 0.17f), AmbientLightSource = Godot.Environment.AmbientSource.Color, AmbientLightColor = new Color(0.7f, 0.72f, 0.75f), AmbientLightEnergy = 0.8f };
        penv.Environment = pe;
        _previewVp.AddChild(penv);
        _previewVp.AddChild(new DirectionalLight3D { Name = "Sun", RotationDegrees = new Vector3(-55f, 30f, 0f), LightEnergy = 1.0f });
        _previewVp.AddChild(new DirectionalLight3D { Name = "Fill", RotationDegrees = new Vector3(-20f, -140f, 0f), LightEnergy = 0.4f });
        _previewRoot = new Node3D { Name = "PreviewRoot" };
        _previewVp.AddChild(_previewRoot);
        _previewCam = new Camera3D { Name = "PreviewCam", Current = true, Near = 0.05f, Far = 20000f, Fov = 50f };
        _previewVp.AddChild(_previewCam);
        _previewRect = new TextureRect
        {
            CustomMinimumSize = new Vector2(300, 200),
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Texture = _previewVp.GetTexture(),
        };
        _previewRotBtn = new Button
        {
            Text = "↻ 90°", FocusMode = Control.FocusModeEnum.None, MouseFilter = Control.MouseFilterEnum.Stop,
            CustomMinimumSize = new Vector2(58, 28), TooltipText = "Select a prefab to rotate its preview.",
            Disabled = true,
        };
        _previewRotBtn.AddThemeFontSizeOverride("font_size", 12);
        _previewRotBtn.Pressed += LibRotatePreview;   // LibraryIcons.cs: 90° clockwise, remembered per prefab + used by its icon
        _previewRotBtn.SetAnchorsPreset(Control.LayoutPreset.TopRight);
        _previewRotBtn.OffsetLeft = -64; _previewRotBtn.OffsetTop = 6; _previewRotBtn.OffsetRight = -6; _previewRotBtn.OffsetBottom = 34;
        _previewRect.AddChild(_previewRotBtn);
        box.AddChild(_previewRect);
        LibPreviewRotSync();

        // PREFAB LIST bottom buttons: Create Custom Prefab / Quick Create From Selection.
        var hb = new HBoxContainer();
        var btnCreate = new Button { Text = "Create Custom Prefab…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        btnCreate.TooltipText = "Draw a region on the map and save its prefabs and terrain as a custom prefab (added under Custom)";
        btnCreate.Pressed += () => { if (_customPrefabCreateCcPanel?.Visible != true) ToggleCustomCreate(); };
        var btnQuick = new Button { Text = "From Selection…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        btnQuick.TooltipText = "Save the selected prefabs as a custom prefab (asks for a name)";
        btnQuick.Pressed += () => SaveSelectionAsCustom(false);
        hb.AddChild(btnCreate); hb.AddChild(btnQuick);
        box.AddChild(hb);
        var btnModel = new Button { Text = "Import 3D Model…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Import an OBJ, glTF / GLB, FBX, STL or PLY model (more through Blender) and place it on the map like a prefab; it is listed under 3D Models" };
        btnModel.Pressed += CmImportDialog;   // CustomModelsImport.cs
        box.AddChild(btnModel);
        OnlinePrefabsLibButton(box);   // OnlinePrefabsUi.cs: Online Prefabs…

        _status = new Label { Text = "", Visible = false };   // Console.cs: its text is shown as a notice
        _status.AddThemeColorOverride("font_color", new Color(0.6f, 1f, 0.7f));
        box.AddChild(_status);

        RebuildPrefabTree("");
        MakeFloating(_browser, "Prefab Library", 320, 0);
    }

    // Build the PREFAB LIST folder tree from _allPaths. Leaves carry
    // the full prefab path in metadata (or "custom:"+file for the Custom node). filter != "" keeps
    // only matching leaves and auto-expands every branch so hits are visible; empty filter collapses
    // sub-folders (top-level Assets/Custom/Recent expanded) like the reference.
    void RebuildPrefabTree(string filter)
    {
        if (_tree == null) return;
        if (_libView == 1) { RebuildPrefabList(filter); return; }   // LibraryView.cs: "View as List"
        if (_libView == 2) { RebuildPrefabIcons(filter); return; }  // LibraryIcons.cs: "View as Icons"
        _tree.Clear();
        var root = _tree.CreateItem();
        filter = (filter ?? "").Trim().ToLowerInvariant();
        bool filtering = filter.Length > 0 || LibTypesActive;   // LibraryFilter.cs
        var folders = new Dictionary<string, TreeItem>(StringComparer.OrdinalIgnoreCase) { [""] = root };

        TreeItem GetFolder(string prefix)
        {
            if (folders.TryGetValue(prefix, out var cached)) return cached;
            int slash = prefix.LastIndexOf('/');
            string parentPrefix = slash >= 0 ? prefix.Substring(0, slash) : "";
            string name = slash >= 0 ? prefix.Substring(slash + 1) : prefix;
            var parent = parentPrefix.Length == 0 ? root : GetFolder(parentPrefix);
            var it = parent.CreateChild();
            it.SetText(0, name);
            it.SetSelectable(0, false);
            it.Collapsed = !filtering;
            folders[prefix] = it;
            return it;
        }

        foreach (var p in _allPaths)
        {
            if (filtering && !LibMatch(p, filter)) continue;   // LibraryFilter.cs: words in any order + type boxes
            string[] seg = p.Split('/');
            string acc = "";
            TreeItem parent = root;
            for (int i = 0; i < seg.Length - 1; i++)
            {
                acc = acc.Length == 0 ? seg[i] : acc + "/" + seg[i];
                parent = GetFolder(acc);
            }
            var leaf = parent.CreateChild();
            leaf.SetText(0, seg[seg.Length - 1]);
            leaf.SetMetadata(0, p);
            leaf.SetTooltipText(0, p);
            leaf.SetSelectable(0, true);
        }

        AddCustomNode(root, filter);
        CmAddLibraryNode(root, filter);   // CustomModels.cs: imported 3D models + Import 3D Model…
        AddRecentNode(root, filter);

        if (!filtering)
            for (int i = 0; i < root.GetChildCount(); i++)
                root.GetChild(i)?.SetCollapsed(false);
    }

    void AddCustomNode(TreeItem root, string filter)
    {
        var node = root.CreateChild();
        node.SetText(0, "Custom");
        node.SetSelectable(0, false);
        node.Collapsed = false;
        try
        {
            string dir = CustomPrefabDir;
            if (System.IO.Directory.Exists(dir))
                foreach (var f in System.IO.Directory.GetFiles(dir, "*.prefab", System.IO.SearchOption.AllDirectories).OrderBy(s => s))
                {
                    string name = System.IO.Path.GetRelativePath(dir, f).Replace(System.IO.Path.DirectorySeparatorChar, '/');
                    if (!LibMatchCustom(name, filter)) continue;
                    var leaf = node.CreateChild();
                    leaf.SetText(0, name);
                    leaf.SetMetadata(0, "custom:" + f);
                    leaf.SetTooltipText(0, f);
                    leaf.SetSelectable(0, true);
                }
        }
        catch { }
    }

    void AddRecentNode(TreeItem root, string filter)
    {
        if (_recentPrefabs.Count == 0) return;
        var node = root.CreateChild();
        node.SetText(0, "Recent");
        node.SetSelectable(0, false);
        node.Collapsed = false;
        foreach (var p in _recentPrefabs)
        {
            if (!LibMatch(p, filter)) continue;
            var leaf = node.CreateChild();
            leaf.SetText(0, System.IO.Path.GetFileName(p));
            leaf.SetMetadata(0, p);
            leaf.SetTooltipText(0, p);
            leaf.SetSelectable(0, true);
        }
    }

    void OnTreeCellSelected()
    {
        var it = _tree.GetSelected();
        if (it == null) return;
        var md = it.GetMetadata(0);
        if (md.VariantType == Variant.Type.Nil) return;   // folder node
        LibPickPath(md.AsString());
    }

    // Shared by the Tree and the Icons grid: a prefab / custom group / 3D model path arms placement and updates the preview.
    void LibPickPath(string s)
    {
        if (string.IsNullOrEmpty(s)) return;
        _libSelPath = s;
        if (s == "cm:import") { CancelPlace(); LibDisarmCustom(); CmImportDialog(); return; }   // CustomModelsImport.cs
        if (s == "cm:objedit") { CancelPlace(); LibDisarmCustom(); ObjEditorOpen(null); return; }   // ObjEditor.cs
        if (s.StartsWith("custom:"))
        {
            LibDisarmCustom();
            CancelPlace();   // the custom group replaces the prefab ghost (never show both)
            if (LoadCustomGroup(s.Substring(7))) { _customMode = true; _status.Text = "Custom group armed: LMB places, Insert off, Esc cancels"; }
        }
        else { BeginPlace(s); RecordRecentPrefab(s); }   // BeginPlace also disarms a custom group
    }

    void RecordRecentPrefab(string p)
    {
        _recentPrefabs.RemoveAll(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase));
        _recentPrefabs.Insert(0, p);
        if (_recentPrefabs.Count > 12) _recentPrefabs.RemoveAt(_recentPrefabs.Count - 1);
    }

    // Scene Hierarchy: searchable list of every placed instance; selecting a row selects + focuses that instance.
    void BuildHierarchy()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _hier = new PanelContainer { Name = "Hierarchy", Position = new Vector2(270, 64), Size = new Vector2(280, Mathf.Min(vs.Y - 80, 600)) };
        _uiLayer.AddChild(_hier);
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        _hier.AddChild(box);
        box.AddChild(new Label { Text = "Scene Hierarchy   [F1 hide]" });
        _hierSearch = new LineEdit { PlaceholderText = "Filter prefab types..." };
        _hierSearch.TextChanged += t => RefreshHierarchy(t);
        box.AddChild(_hierSearch);
        BuildHierarchyExtras(box);
        _hierList = new ItemList { SelectMode = ItemList.SelectModeEnum.Single, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        // Grouped-by-type browser: one row per unique prefab path with a
        // live count. Clicking a type row selects EVERY instance of that type and frames the first one.
        _hierList.ItemSelected += i =>
        {
            int ix = (int)i;
            if (ix >= 0 && ix < _hierFiltered.Count) { SelectInstancesOfPath(_hierFiltered[ix]); FocusSelected(); }
        };
        box.AddChild(_hierList);
        _hierCount = new Label { Text = "" };
        _hierCount.AddThemeColorOverride("font_color", new Color(0.6f, 0.85f, 0.6f));
        box.AddChild(_hierCount);
        RefreshHierarchy("");
        MakeFloating(_hier, "Scene Hierarchy", 280, 0);
    }

    void RefreshHierarchy(string filter)
    {
        if (_hierList == null) return;
        if (RefreshHierarchyExt(filter)) return;
        _hierList.Clear();
        _hierFiltered.Clear();
        filter = (filter ?? "").Trim().ToLowerInvariant();
        // Count live instances per prefab path, then emit one sorted row per type.
        var counts = new Dictionary<string, int>();
        int total = 0;
        foreach (var ins in instances)
        {
            if (ins.Deleted) continue;
            string path = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            if (string.IsNullOrEmpty(path)) continue;
            counts[path] = counts.TryGetValue(path, out int c) ? c + 1 : 1;
            total++;
        }
        var keys = new List<string>(counts.Keys);
        keys.Sort(System.StringComparer.OrdinalIgnoreCase);
        int shown = 0;
        foreach (var path in keys)
        {
            string file = System.IO.Path.GetFileName(path);
            if (filter.Length > 0 && !SearchMatch(path, SearchTokens(filter))) continue;   // Console.cs: words in any order
            _hierFiltered.Add(path);
            _hierList.AddItem($"{file}  ×{counts[path]}", null, false);
            _hierList.SetItemTooltip(_hierList.ItemCount - 1, $"{path}\nclick: select all {counts[path]} of this type");
            shown++;
        }
        if (_hierCount != null) _hierCount.Text = $"{shown} types · {total} instances";
    }

    // Select every live instance of a given prefab path (used by the grouped hierarchy type rows).
    // _selection = all of the type (so move/delete act on the whole type); _selected = first (focus + inspector).
    void SelectInstancesOfPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        _selection.Clear();
        Inst first = null;
        foreach (var i in instances)
            if (!i.Deleted && i.Node != null && i.Node.IsInsideTree() && (i.IsNew ? i.NewPath : pool.TryGet(i.Id)) == path)
            {
                _selection.Add(i);
                first ??= i;
            }
        if (first == null) return;
        SetPrimaryBox(first);   // sets _selected=first, updates box/inspector, leaves _selection intact
        GD.Print($"[hier] selected {_selection.Count} of '{System.IO.Path.GetFileName(path)}'");
    }

    // ===== ENTITIES overview panel (unified npc/vehicle/io finder + click-to-focus + open editor) =====
    public void ToggleEntitiesPanel()
    {
        if (_entitiesPanel == null) BuildEntitiesPanel();
        _entitiesPanel.Visible = !_entitiesPanel.Visible;
        if (_entitiesPanel.Visible) RefreshEntities();
        GD.Print($"[entities] panel={_entitiesPanel.Visible} npc={_npc.Count} veh={_vehicle.Count} io={_io.Count}");
    }

    void BuildEntitiesPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _entitiesPanel = new PanelContainer { Name = "Entities", Position = new Vector2(600, 64), Size = new Vector2(320, Mathf.Min(vs.Y - 80, 600)), Visible = false };
        _uiLayer.AddChild(_entitiesPanel);
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        _entitiesPanel.AddChild(box);
        box.AddChild(new Label { Text = "ENTITIES   [Tools ▸ Entities ▸ Entities Overview]" });
        var row = new HBoxContainer();
        row.AddChild(new Label { Text = "Type" });
        _entitiesCat = new OptionButton();
        foreach (var n in EntityCatNames) _entitiesCat.AddItem(n);
        _entitiesCat.Selected = 0;
        _entitiesCat.ItemSelected += i => { _entitiesCatIx = (int)i; RefreshEntities(); };
        row.AddChild(_entitiesCat);
        box.AddChild(row);
        _entitiesSearch = new LineEdit { PlaceholderText = "Filter by name or coords..." };
        _entitiesSearch.TextChanged += _ => RefreshEntities();
        box.AddChild(_entitiesSearch);
        _entitiesList = new ItemList { SelectMode = ItemList.SelectModeEnum.Single, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _entitiesList.ItemSelected += i => { int ix = (int)i; if (ix >= 0 && ix < _entitiesFiltered.Count) { var (cat, sub) = _entitiesFiltered[ix]; OnEntityPicked(cat, sub); } };
        box.AddChild(_entitiesList);
        _entitiesCount = new Label { Text = "", Modulate = new Color(0.6f, 1f, 0.6f) };
        box.AddChild(_entitiesCount);
    }

    void RefreshEntities()
    {
        if (_entitiesList == null) return;
        _entitiesList.Clear();
        _entitiesFiltered.Clear();
        string f = (_entitiesSearch?.Text ?? "").Trim().ToLowerInvariant();
        int npc = 0, veh = 0, io = 0;
        bool showAll = _entitiesCatIx == 0 || _entitiesCatIx == 1;
        if (showAll)
            for (int i = 0; i < _npc.Count; i++)
            {
                var s = _npc[i];
                string name = NpcTypeNames[Mathf.Clamp(s.npcType, 0, NpcTypeNames.Length - 1)];
                if (!MatchEntity(f, name, s.ux, s.uz)) continue;
                _entitiesFiltered.Add((1, i));
                _entitiesList.AddItem($"[NPC] {name}  ({N0(s.ux)}, {N0(s.uy)}, {N0(s.uz)})", null, false);
                _entitiesList.SetItemTooltip(_entitiesList.ItemCount - 1, $"NPC spawner #{i}\ntype={name} respawn {s.respawnMin}-{s.respawnMax}s\ncategory={s.category}\nunity ({s.ux:F1}, {s.uy:F1}, {s.uz:F1})");
                npc++;
            }
        showAll = _entitiesCatIx == 0 || _entitiesCatIx == 2;
        if (showAll)
            for (int i = 0; i < _vehicle.Count; i++)
            {
                var v = _vehicle[i];
                int ti = Array.FindIndex(VehicleTypeIds, x => x == v.id);
                string name = ti >= 0 ? VehicleTypeNames[ti] : $"veh#{v.id}";
                if (!MatchEntity(f, name, v.ux, v.uz)) continue;
                _entitiesFiltered.Add((2, i));
                _entitiesList.AddItem($"[VEH] {name}  ({N0(v.ux)}, {N0(v.uy)}, {N0(v.uz)})", null, false);
                _entitiesList.SetItemTooltip(_entitiesList.ItemCount - 1, $"Vehicle #{i}\n{name} (id={v.id})\nyaw={v.rotY:F0}\nunity ({v.ux:F1}, {v.uy:F1}, {v.uz:F1})");
                veh++;
            }
        showAll = _entitiesCatIx == 0 || _entitiesCatIx == 3;
        if (showAll)
            for (int i = 0; i < _io.Count; i++)
            {
                var e = _io[i]; if (!RecLive(e)) continue;   // deleted / undone: the record stays until the save
                string name = IoNameOf(e);
                if (!MatchEntity(f, name, e.ux, e.uz)) continue;
                _entitiesFiltered.Add((3, i));
                _entitiesList.AddItem($"[IO] {name}  ({N0(e.ux)}, {N0(e.uy)}, {N0(e.uz)})", null, false);
                _entitiesList.SetItemTooltip(_entitiesList.ItemCount - 1, $"IO entity #{i}\n{name}\ninputs={e.inputs.Count} outputs={e.outputs.Count}\nrc={e.rcIdentifier}\nunity ({e.ux:F1}, {e.uy:F1}, {e.uz:F1})");
                io++;
            }
        _entitiesCount.Text = $"showing {_entitiesFiltered.Count}  (npc {npc} / veh {veh} / io {io})";
    }

    static string N0(float v) => (Mathf.Round(v) + 0f).ToString("F0", InvCulture);   // never "-0"

    static bool MatchEntity(string f, string name, float ux, float uz)
    {
        if (f.Length == 0) return true;
        if (name != null && name.ToLowerInvariant().Contains(f)) return true;
        // allow coarse coordinate search like "-1500" or "1200,-900"
        string coords = $"{ux:F0},{uz:F0}";
        return coords.Contains(f);
    }

    // Frame the fly-camera on a world-space point (entities are not prefabs, so FocusSelected's AABB path
    // does not apply). Mirrors FocusSelected's eye/fwd math with a fixed radius.
    public void FocusEntity(Vector3 center, float radius = 55f)
    {
        if (_cam == null) return;
        float dist = Mathf.Max(radius * 3f, 45f);
        var eye = center + new Vector3(dist * 0.55f, dist * 0.6f, dist * 0.55f);
        eye.Y = Mathf.Max(eye.Y, SampleTerrain(eye.X, eye.Z) + 10f);
        var fwd = (center - eye).Normalized();
        _yaw = Mathf.Atan2(-fwd.X, -fwd.Z);
        _pitch = Mathf.Asin(Mathf.Clamp(fwd.Y, -1f, 1f));
        _cam.GlobalPosition = eye;
        _moveSpeed = Mathf.Clamp(dist * 0.5f, 15f, 400f);
    }

}
