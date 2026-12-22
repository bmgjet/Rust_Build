using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// UI pass (batch 4): animated start splash, inspector title + category, recent maps select-then-open, FPS counter,
// Space / Ctrl camera up / down, map grid addresses on the terrain, "prefabs near the camera" finder.
public partial class Main
{
    // ---------------- splash ----------------
    SplashScreen _splash;
    string _splashInfo = "";

    // ReadyInner hook: the animated splash continues Godot's static boot splash, then fades to the loading screen.
    async Task PlayStartSplash()
    {
        try
        {
            var tcs = new TaskCompletionSource();
            _splash = new SplashScreen { Name = "Splash" };
            _splash.Done += () => tcs.TrySetResult();
            AddChild(_splash);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var t = tcs.Task;
            while (!t.IsCompleted && sw.Elapsed.TotalSeconds < 20) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            _splashInfo = $"frames={_splash.Frames} anim={_splash.Elapsed:F2}s wall={sw.Elapsed.TotalSeconds:F2}s skipped={_splash.Skipped} finished={_splash.Finished}";
            GD.Print("[splash] " + _splashInfo);
            if (!_splash.Finished && IsInstanceValid(_splash)) _splash.QueueFree();
            _splash = null;
        }
        catch (Exception e) { GD.PrintErr("[splash] " + e.Message); }
    }

    async Task PlayStartSplashDebug(float skipAt)
    {
        var s = new SplashScreen { Name = "SplashReplay" };
        AddChild(s);
        _splash = s;
        bool sent = false;
        while (!s.Finished)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (skipAt > 0 && !sent && s.Elapsed >= skipAt)
            {
                sent = true;
                Input.ParseInputEvent(new InputEventKey { Keycode = Key.Escape, PhysicalKeycode = Key.Escape, Pressed = true });
                Input.ParseInputEvent(new InputEventKey { Keycode = Key.Escape, PhysicalKeycode = Key.Escape, Pressed = false });
            }
        }
        _splashInfo = $"replay frames={s.Frames} anim={s.Elapsed:F2}s skipped={s.Skipped}";
        GD.Print("[splash] " + _splashInfo);
        _splash = null;
    }

    // ---------------- init / tick hooks ----------------
    UiInputHook _uiIn;
    Label _inspTitle, _inspCat, _fpsLabel;
    Button _tbNearby;
    bool _fpsOn;
    const float CtrlLowerDelay = 0.2f;   // bare Ctrl must be held this long before the camera sinks (Ctrl+key shortcuts)

    // Boot hook (after the panels are built).
    void UiStartAndCameraInit()
    {
        // Space is the camera-up key: it must not also press the focused button / tree item (ui_accept / ui_select)
        foreach (var action in new[] { "ui_accept", "ui_select" })
        {
            if (!InputMap.HasAction(action)) continue;
            foreach (var ev in InputMap.ActionGetEvents(action))
                if (ev is InputEventKey k && (k.Keycode == Key.Space || k.PhysicalKeycode == Key.Space || k.KeyLabel == Key.Space))
                    InputMap.ActionEraseEvent(action, ev);
        }
        _uiIn = new UiInputHook { Name = "UiPassInput" };
        AddChild(_uiIn);
        if (_insp != null)
        {
            _inspTitle = _insp.GetNodeOrNull("FloatRoot/TitleBar")?.GetChild(0)?.GetChild(0) as Label;
            if (_inspTitle != null) { _inspTitle.ClipText = true; _inspTitle.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis; _inspTitle.CustomMinimumSize = new Vector2(120, 0); }
            var vb = _insp.GetNodeOrNull("FloatRoot/Pad")?.GetChild(0) as VBoxContainer;
            if (vb != null) BuildCategoryRow(vb);   // InspectorWin.cs: click the category to edit it
            if (vb != null) BuildSnapRow(vb);   // SnapButtons.cs: snap to ground / water
            if (vb != null) BuildGroupRow(vb);   // CustomPrefabCopies.cs: group row (Edit one / Ungroup)
            if (vb != null) BuildLockRow(vb);   // DoorLocks.cs: key / code lock row
            if (vb != null) BuildBoomboxRow(vb);   // BoomboxStations.cs: boombox station section
            if (vb != null) BuildServerSetRow(vb);   // MonumentServerSettings.cs: safe zone / quarry / puzzle reset server settings
        }
        if (_toolbar != null)
        {
            _tbNearby = TbButton("Nearby", ToggleNearbyPanel, "Prefabs near the camera: list every prefab within a distance (find things you can't click)");
            if (_tbPrefabs != null) _toolbar.MoveChild(_tbNearby, _tbPrefabs.GetIndex() + 1);   // Prefab Brush moved to the Tools menu
        }
        var fl = new CanvasLayer { Name = "FpsLayer", Layer = 8 };
        AddChild(fl);
        _fpsLabel = new Label { Name = "Fps", Visible = _fpsOn, MouseFilter = Control.MouseFilterEnum.Ignore };
        _fpsLabel.AddThemeFontSizeOverride("font_size", 15);
        _fpsLabel.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.9f));
        _fpsLabel.AddThemeConstantOverride("outline_size", 4);
        fl.AddChild(_fpsLabel);
    }

    // _Process hook (runs before the play-mode early return).
    void UiStartAndCameraTick(float dt)
    {
        CameraInputTick(dt);   // CameraInput.cs: RMB takes the keyboard from text boxes, top bar auto-hide
        UiCameraKeys(dt);
        UiInspectorTick();
        InspWinTick();   // InspectorWin.cs: Components window
        UiFpsTick();
        UiGridLabelsTick();
        if (_nearbyLive && _nearbyPanel != null && _nearbyPanel.Visible && (_nearbyTimer += dt) > 0.5f) { _nearbyTimer = 0; RefreshNearby(); }
    }

    // ---------------- Space = camera up, Ctrl = camera down ----------------
    public float UiCamLastMove;
    void UiCameraKeys(float dt)
    {
        UiCamLastMove = 0f;
        if (_cam == null || _playMode || StartMenuVisible || _splash != null) return;
        if (!CamRmbHeld) return;   // CameraInput.cs: raise / lower only while the right mouse button is held
        var fo = GetViewport().GuiGetFocusOwner();
        if (fo is LineEdit || fo is TextEdit) return;   // typing (SpinBox fields are LineEdits)
        bool up = KBHeld("cam.up"), down = false;   // Keybinds.cs
        if (KBHeld("cam.down") && (KCode(KBKey("cam.down")) != Key.Ctrl || (_uiIn != null && !_uiIn.CtrlTainted && _uiIn.CtrlDownAt >= 0)))
        {
            bool mouseBusy = Input.IsMouseButtonPressed(MouseButton.Left) || Input.IsMouseButtonPressed(MouseButton.Middle);
            down = KCode(KBKey("cam.down")) != Key.Ctrl || (!mouseBusy && (_captured || Time.GetTicksMsec() / 1000.0 - _uiIn.CtrlDownAt >= CtrlLowerDelay));
        }
        if (up == down) return;
        if (_captured && (KBHeld("cam.flyup") || KBHeld("cam.flydown"))) return;   // flying: E / Q already move vertically
        float spd = _moveSpeed * (KBHeld("cam.fast") ? _camFastMult : 1f);
        UiCamLastMove = (up ? 1f : -1f) * spd * dt;
        _cam.GlobalPosition += new Vector3(0, UiCamLastMove, 0);
    }

    // ---------------- inspector title + category ----------------
    string InstName(Inst ins) => ins?.NewPath == NpcSpawnerPath ? "NPC Spawner" : System.IO.Path.GetFileNameWithoutExtension((ins.IsNew ? ins.NewPath : pool?.TryGet(ins.Id)) ?? ins.Id.ToString());   // standard display name
    string InstCategory(Inst ins)
    {
        string c = ins.MapIndex >= 0 && _world?.prefabs != null && ins.MapIndex < _world.prefabs.Count ? _world.prefabs[ins.MapIndex].category : ins.Orig?.category;
        return string.IsNullOrEmpty(c) ? "Decor" : c;
    }
    void UiInspectorTick()
    {
        if (_insp == null || !_insp.Visible) return;
        var s = _selected != null && !_selected.Deleted ? _selected : null;
        if (_inspTitle != null)
        {
            string t = s == null ? "Inspector" : $"Inspector — {InstName(s)}" + (_selection.Count > 1 ? $"  (+{_selection.Count - 1})" : "");
            if (_inspTitle.Text != t) { _inspTitle.Text = t; _inspTitle.TooltipText = s == null ? "" : ((s.IsNew ? s.NewPath : pool?.TryGet(s.Id)) ?? ""); }
        }
        CategoryRowTick(s);   // InspectorWin.cs
        SnapRowTick(s);   // SnapButtons.cs
        GroupRowTick(s);   // CustomPrefabCopies.cs
        LockRowTick(s);   // DoorLocks.cs
    }

    // ---------------- FPS counter (Preferences ▸ General) ----------------
    void SetFpsCounter(bool on)
    {
        _fpsOn = on;
        if (_fpsLabel != null) _fpsLabel.Visible = on;
    }
    void UiFpsTick()
    {
        if (_fpsLabel == null || !_fpsOn) return;
        double fps = Engine.GetFramesPerSecond();
        string t = $"FPS {fps:F0}  ({(fps > 0 ? 1000.0 / fps : 0):F1} ms)";
        if (_fpsLabel.Text != t)
        {
            _fpsLabel.Text = t;
            _fpsLabel.AddThemeColorOverride("font_color", fps >= 50 ? new Color(0.55f, 1f, 0.55f) : fps >= 25 ? new Color(1f, 0.9f, 0.4f) : new Color(1f, 0.45f, 0.4f));
        }
        var vs = GetViewport().GetVisibleRect().Size;
        _fpsLabel.Position = new Vector2(10, _toolbar != null && _toolbar.Position.Y > 20 ? 72 : 34);
    }

    // ---------------- map grid addresses ----------------
    // Rust's MapHelper: cells = floor(size / 146.28572 + 0.001), cell = size / cells (integer division), A0 = top-left
    // (north-west); columns A..Z, AA.. west→east, rows 0.. north→south.
    static int GameGridCells(int size) => Math.Max(1, (int)Math.Floor(size / 146.28572f + 0.001f));
    static float GameGridCellM(int size) => size / GameGridCells(size);
    float GridShaderCells => _heightSize > 0 ? _heightSize / GameGridCellM(_heightSize) : 1f;
    string UiGridName(float gx, float gz)
    {
        if (_heightSize <= 0) return "";
        float half = _heightSize * 0.5f, cell = GameGridCellM(_heightSize);
        float fx = gx + half, fy = gz + half;   // from the west / north edge (Godot +z = south)
        if (fx < 0f || fy < 0f || fx > _heightSize || fy > _heightSize) return "";
        return RmGridName((int)Mathf.Floor(fx / cell), (int)Mathf.Floor(fy / cell));
    }

    ShaderMaterial _gridLblMat; int _gridLblSize; ImageTexture _gridLblTex; bool _gridLblOn;
    public string GridLabelInfo = "";
    const float GridLabelW = 0.42f, GridLabelH = 0.175f;   // label patch in the top-left corner of a cell (fraction of a cell)

    void UiGridLabelsTick()
    {
        if (!_gridOn || _terrainSplatMat == null || _heightSize <= 0)
        {
            if (_gridLblOn && _terrainSplatMat != null) _terrainSplatMat.SetShaderParameter("grid_label_on", 0f);
            _gridLblOn = false;
            return;
        }
        if (_gridLblOn && _gridLblMat == _terrainSplatMat && _gridLblSize == _heightSize) return;
        if (_gridLblTex == null || _gridLblSize != _heightSize) _gridLblTex = BuildGridLabelTexture(_heightSize, out GridLabelInfo);
        _gridLblSize = _heightSize; _gridLblMat = _terrainSplatMat; _gridLblOn = true;
        int cells = GameGridCells(_heightSize);
        float cellM = GameGridCellM(_heightSize);
        int n = cells + (cells * cellM < _heightSize - 0.01f ? 1 : 0);
        _terrainSplatMat.SetShaderParameter("grid_cells", GridShaderCells);
        _terrainSplatMat.SetShaderParameter("grid_labels", _gridLblTex);
        _terrainSplatMat.SetShaderParameter("grid_label_n", (float)n);
        _terrainSplatMat.SetShaderParameter("grid_label_size", new Vector2(GridLabelW, GridLabelH));
        _terrainSplatMat.SetShaderParameter("grid_label_on", 1f);
    }

    // One label patch per cell in an n×n atlas (R = text coverage, G = outline), sampled by the terrain shader.
    ImageTexture BuildGridLabelTexture(int size, out string info)
    {
        int cells = GameGridCells(size);
        float cellM = GameGridCellM(size);
        int n = cells + (cells * cellM < size - 0.01f ? 1 : 0);
        int pw = Math.Min(192, 4096 / n), ph = (int)Math.Round(pw * GridLabelH / GridLabelW);
        int W = n * pw, H = n * ph;
        var buf = new byte[W * H * 2];
        int fs = Math.Max(8, (int)(ph * 0.72f));
        string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var font = RmBuildFont(fs, chars);
        int ow = Math.Max(1, fs / 9);
        int glyphs = 0;
        for (int gy = 0; gy < n; gy++)
            for (int gx = 0; gx < n; gx++)
            {
                string lbl = RmGridName(gx, gy);
                float pen = gx * pw + ow + 2, baseY = gy * ph + ow + 1 + font.Ascent;
                foreach (char ch in lbl)
                {
                    if (!font.G.TryGetValue(ch, out var g)) { pen += fs * 0.5f; continue; }
                    if (g.A != null)
                    {
                        int x0 = (int)Math.Round(pen + g.OffX), y0 = (int)Math.Round(baseY + g.OffY);
                        int cx0 = gx * pw, cy0 = gy * ph, cx1 = cx0 + pw, cy1 = cy0 + ph;   // clip to the patch
                        for (int yy = 0; yy < g.H; yy++)
                            for (int xx = 0; xx < g.W; xx++)
                            {
                                byte a = g.A[yy * g.W + xx];
                                if (a == 0) continue;
                                int px = x0 + xx, py = y0 + yy;
                                if (px >= cx0 && py >= cy0 && px < cx1 && py < cy1) { int o = (py * W + px) * 2; if (a > buf[o]) buf[o] = a; }
                                for (int dy = -ow; dy <= ow; dy++)
                                    for (int dx = -ow; dx <= ow; dx++)
                                    {
                                        if (dx * dx + dy * dy > ow * ow + 1) continue;
                                        int qx = px + dx, qy = py + dy;
                                        if (qx < cx0 || qy < cy0 || qx >= cx1 || qy >= cy1) continue;
                                        int o = (qy * W + qx) * 2 + 1; if (a > buf[o]) buf[o] = a;
                                    }
                            }
                        glyphs++;
                    }
                    pen += g.Adv;
                }
            }
        var img = Image.CreateFromData(W, H, false, Image.Format.Rg8, buf);
        img.GenerateMipmaps();
        info = $"labels {n}x{n} cells={cells} cell={cellM:F0}m atlas {W}x{H} font {fs}px glyphs={glyphs}";
        GD.Print("[grid] " + info);
        return ImageTexture.CreateFromImage(img);
    }

    // ---------------- recent maps: first click selects, second click opens ----------------
    Button _startRecentSel;
    void StartRecentClick(Button b, string path)
    {
        if (_startRecentSel == b && IsInstanceValid(b)) { _startRecentSel = null; AskUnsaved("Open another map", () => _ = ReloadMapAsync(path)); return; }
        _startRecentSel = b;
        if (_startRecent == null) return;
        foreach (var c in _startRecent.GetChildren())
        {
            if (c is not Button rb) continue;
            bool on = rb == b;
            string name = System.IO.Path.GetFileNameWithoutExtension(rb.TooltipText);
            rb.Text = on ? $"▶  {name}      (click again to open)" : name;
            rb.Flat = !on;
            if (on)
            {
                var sb = new StyleBoxFlat { BgColor = new Color(0.22f, 0.36f, 0.55f), BorderColor = new Color(0.5f, 0.72f, 1f), BorderWidthLeft = 3, ContentMarginLeft = 8, ContentMarginTop = 3, ContentMarginBottom = 3, CornerRadiusTopLeft = 3, CornerRadiusBottomLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomRight = 3 };
                foreach (var st in new[] { "normal", "hover", "pressed", "focus" }) rb.AddThemeStyleboxOverride(st, sb);
                rb.AddThemeColorOverride("font_color", Colors.White);
                rb.AddThemeColorOverride("font_hover_color", Colors.White);
            }
            else
            {
                foreach (var st in new[] { "normal", "hover", "pressed", "focus" }) rb.RemoveThemeStyleboxOverride(st);
                rb.RemoveThemeColorOverride("font_color"); rb.RemoveThemeColorOverride("font_hover_color");
            }
        }
    }

    // ---------------- prefabs near the camera ----------------
    PanelContainer _nearbyPanel;
    SpinBox _nearbyDist;
    LineEdit _nearbyFilter;
    ItemList _nearbyList;
    Label _nearbyStatus;
    bool _nearbyLive;
    float _nearbyTimer;
    readonly List<Inst> _nearbyRows = new();

    public void ToggleNearbyPanel()
    {
        if (_nearbyPanel == null) BuildNearbyPanel();
        _nearbyPanel.Visible = !_nearbyPanel.Visible;
        if (_nearbyPanel.Visible) { _nearbyPanel.MoveToFront(); RefreshNearby(); }
    }

    void BuildNearbyPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _nearbyPanel = new PanelContainer { Name = "NearbyPrefabs", Position = new Vector2(vs.X - 470, 120), Visible = false };
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 6);
        var row = new HBoxContainer();
        row.AddChild(new Label { Text = "Within" });
        _nearbyDist = new SpinBox { MinValue = 1, MaxValue = 10000, Step = 1, Value = 50, Suffix = "m", CustomMinimumSize = new Vector2(100, 0), TooltipText = "Distance from the camera" };
        _nearbyDist.ValueChanged += _ => RefreshNearby();
        row.AddChild(_nearbyDist);
        _nearbyFilter = new LineEdit { PlaceholderText = "name filter", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClearButtonEnabled = true };
        _nearbyFilter.TextChanged += _ => RefreshNearby();
        row.AddChild(_nearbyFilter);
        var refresh = new Button { Text = "Refresh", FocusMode = Control.FocusModeEnum.None, TooltipText = "Measure again from where the camera is now" };
        refresh.Pressed += () => RefreshNearby();
        row.AddChild(refresh);
        var live = new CheckBox { Text = "Live", FocusMode = Control.FocusModeEnum.None, TooltipText = "Update the list twice a second while the camera moves" };
        live.Toggled += on => { _nearbyLive = on; if (on) RefreshNearby(); };
        row.AddChild(live);
        vb.AddChild(row);
        _nearbyList = new ItemList { CustomMinimumSize = new Vector2(440, 320), SizeFlagsVertical = Control.SizeFlags.ExpandFill, SelectMode = ItemList.SelectModeEnum.Single, FocusMode = Control.FocusModeEnum.None };
        _nearbyList.ItemClicked += (long ix, Vector2 _, long btn) => { if (btn == (long)MouseButton.Left) NearbyPick((int)ix, true); };
        vb.AddChild(_nearbyList);
        _nearbyStatus = new Label { Text = "", Modulate = new Color(1, 1, 1, 0.7f) };
        _nearbyStatus.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_nearbyStatus);
        _nearbyPanel.AddChild(vb);
        _uiLayer.AddChild(_nearbyPanel);
        MakeFloating(_nearbyPanel, "Prefabs Near Camera", 460, 0);
    }

    public int RefreshNearby()
    {
        if (_nearbyList == null || _cam == null) return 0;
        float r = (float)_nearbyDist.Value, r2 = r * r;
        var cp = _cam.GlobalPosition;
        string f = _nearbyFilter.Text.Trim();
        var hits = new List<(Inst ins, float d)>();
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !IsInstanceValid(ins.Node) || !ins.Node.IsInsideTree()) continue;
            float d2 = ins.Node.GlobalPosition.DistanceSquaredTo(cp);
            if (d2 > r2) continue;
            if (f.Length > 0 && InstName(ins).IndexOf(f, StringComparison.OrdinalIgnoreCase) < 0) continue;
            hits.Add((ins, Mathf.Sqrt(d2)));
        }
        hits.Sort((a, b) => a.d.CompareTo(b.d));
        var keep = _selected;
        _nearbyList.Clear(); _nearbyRows.Clear();
        const int Max = 2000;
        foreach (var (ins, d) in hits.Take(Max))
        {
            bool hidden = !ins.Node.IsVisibleInTree();
            int ix = _nearbyList.AddItem($"{d,7:F1} m   {InstName(ins)}   [{InstCategory(ins)}]{(hidden ? "   (hidden)" : "")}");
            _nearbyList.SetItemTooltip(ix, ((ins.IsNew ? ins.NewPath : pool?.TryGet(ins.Id)) ?? ins.Id.ToString()) + $"\n#{ins.MapIndex}  id {ins.Id}");
            if (hidden) _nearbyList.SetItemCustomFgColor(ix, new Color(1, 1, 1, 0.5f));
            if (ins == keep) _nearbyList.Select(ix);
            _nearbyRows.Add(ins);
        }
        _nearbyStatus.Text = $"{hits.Count} prefab(s) within {r:F0} m of the camera{(hits.Count > Max ? $" (first {Max} shown)" : "")} — click selects and focuses";
        return hits.Count;
    }

    void NearbyPick(int ix, bool focus)
    {
        if (ix < 0 || ix >= _nearbyRows.Count) return;
        var ins = _nearbyRows[ix];
        if (ins.Deleted || ins.Node == null || !IsInstanceValid(ins.Node)) { RefreshNearby(); return; }
        SelectFromList(ins, focus);   // HiddenSelect.cs: its whole group; hidden ones stay hidden and show see-through
        GD.Print($"[nearby] picked {InstName(ins)} #{ins.MapIndex}");
    }

    // ---------------- verifier ----------------
    // DebugUiPass("run") checks every item that can be checked in one frame and starts the timed Space / Ctrl test;
    // DebugUiPass("result") (≥ 1.5 s later) adds the camera results.
    string _uiCamResult = "pending";

    async Task UiCamTest()
    {
        _uiCamResult = "running";
        var r = new List<string>(); bool ok = true;
        _captured = false; Input.MouseMode = Input.MouseModeEnum.Visible;
        GetViewport().GuiReleaseFocus();
        static InputEventKey K(Key k, bool down, bool ctrl = false) => new() { Keycode = k, PhysicalKeycode = k, Pressed = down, CtrlPressed = ctrl };
        async Task Frames(int n) { for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
        async Task Secs(double s) { var sw = System.Diagnostics.Stopwatch.StartNew(); while (sw.Elapsed.TotalSeconds < s) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
        CamTestRmb(true);   // CameraInput.cs: raise / lower need the right mouse button held
        float y0 = _cam.GlobalPosition.Y;
        Input.ParseInputEvent(K(Key.Space, true)); await Secs(0.4); Input.ParseInputEvent(K(Key.Space, false)); await Frames(2);
        float y1 = _cam.GlobalPosition.Y;
        if (y1 <= y0 + 0.5f) { ok = false; r.Add($"space did not raise ({y0:F1}→{y1:F1})"); } else r.Add($"space +{y1 - y0:F1}");
        var dk = KCode(KBKey("cam.down")); Input.ParseInputEvent(K(dk, true, dk == Key.Ctrl)); await Secs(0.6); Input.ParseInputEvent(K(dk, false)); await Frames(2);
        float y2 = _cam.GlobalPosition.Y;
        if (y2 >= y1 - 0.5f) { ok = false; r.Add($"ctrl did not lower ({y1:F1}→{y2:F1})"); } else r.Add($"ctrl {y2 - y1:F1}");
        // Ctrl+L (flashlight shortcut) right away: the shortcut must fire and the camera must not sink
        bool fl = _flashlightOn;
        Input.ParseInputEvent(K(Key.Ctrl, true, true)); await Frames(1);
        Input.ParseInputEvent(K(Key.L, true, true)); await Frames(1); Input.ParseInputEvent(K(Key.L, false, true));
        await Secs(0.5);
        float y3 = _cam.GlobalPosition.Y;
        Input.ParseInputEvent(K(Key.Ctrl, false)); await Frames(2);
        if (_flashlightOn == fl) { ok = false; r.Add("Ctrl+L shortcut did not toggle"); } else r.Add("Ctrl+L ok");
        if (Mathf.Abs(y3 - y2) > 0.3f) { ok = false; r.Add($"camera moved during Ctrl+L ({y2:F1}→{y3:F1})"); } else r.Add("no drift on Ctrl+L");
        SetFlashlight(fl);
        CamTestRmb(false);
        // a focused button must not be pressed by Space any more
        bool spaceAccept = InputMap.ActionGetEvents("ui_accept").Any(e => e is InputEventKey k && (k.Keycode == Key.Space || k.PhysicalKeycode == Key.Space || k.KeyLabel == Key.Space));
        if (spaceAccept) { ok = false; r.Add("Space still in ui_accept"); }
        _uiCamResult = (ok ? "ok " : "FAIL ") + string.Join(", ", r);
        GD.Print("[uipass] camera " + _uiCamResult);
    }

}
