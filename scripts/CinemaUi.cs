using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Cinematic mode, part 4: the window (View ▸ Cinematic Mode…). Path selector + name, then four pages: Path (target list,
// node list and node actions, camera settings), Look (presets and grading), Show (what the video shows) and Video (MP4
// settings, Recordings). Preview / Record at the bottom.
public partial class Main
{
    PanelContainer _cinWin;
    bool _cinSync, _cinPreviewLook = true;
    readonly List<Action> _cinRefresh = new();
    OptionButton _cinPathOpt, _cinPreset, _cinWeather, _cinLookOpt, _cinResOpt, _cinFpsOpt, _cinCodecOpt, _cinRateOpt, _cinFmtOpt;
    LineEdit _cinName, _cinTargetFilter;
    ItemList _cinTargetList, _cinNodeList, _cinRecList;
    Label _cinTargetLbl, _cinDurLbl, _cinEncLbl, _cinRecStatus, _cinNodeHdr;
    List<CinTarget> _cinTargetCache = new();
    List<RecSession> _cinRecCache = new();
    double _cinUiNext;
    Button _cinPickBtn;
    TabContainer _cinTabs;

    public void ToggleCinemaWindow()
    {
        if (_cinWin == null) BuildCinemaWindow();
        _cinWin.Visible = !_cinWin.Visible;
        if (_cinWin.Visible) { _cinWin.MoveToFront(); CinUiRefresh(); CinRefreshTargets(); CinRefreshRecordings(); }
    }

    void CinOnWindowShown(bool shown)
    {
        if (_cinPlaying) return;
        if (shown)
        {
            if (_cinPaths.Count == 0) { _cinPaths.Add(new CinPath { Name = "Path 1" }); _cinCur = 0; }
            if (_cinPreviewLook && CinCurPath != null) CinApplyLook(CinCurPath.Look);
        }
        else { CinRestoreLook(); _cinPickLook = false; }
        _cinVizDirty = true;
    }

    void BuildCinemaWindow()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _cinWin = new PanelContainer { Name = "CinemaWindow", Position = new Vector2(Mathf.Max(8, vs.X - 520), 64), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 5);
        _cinWin.AddChild(vb);
        MakeFloating(_cinWin, "Cinematic Mode", 470, 0);
        _cinWin.VisibilityChanged += () => CinOnWindowShown(_cinWin.Visible);

        // path selector
        var ph = new HBoxContainer();
        ph.AddChild(new Label { Text = "Camera path" });
        _cinPathOpt = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FitToLongestItem = false };
        _cinPathOpt.ItemSelected += ix => { if (_cinSync) return; _cinCur = (int)ix; _cinSelNode = -1; _cinVizDirty = true; CinPathChanged(); };
        ph.AddChild(_cinPathOpt);
        ph.AddChild(CBtn("New", () => CinEdit("new path", () => { _cinPaths.Add(new CinPath { Name = $"Path {_cinPaths.Count + 1}", Look = CinCurPath?.Look.Clone() ?? new CinLook() }); _cinCur = _cinPaths.Count - 1; _cinSelNode = -1; }), "A new, empty camera path."));
        ph.AddChild(CBtn("Duplicate", () => { var p = CinCurPath; if (p != null) CinEdit("duplicate path", () => { var c = p.Clone(); c.Name = p.Name + " copy"; _cinPaths.Add(c); _cinCur = _cinPaths.Count - 1; }); }, null));
        ph.AddChild(CBtn("Delete", () => { if (CinCurPath != null) CinEdit("delete path", () => { _cinPaths.RemoveAt(_cinCur); _cinCur = Math.Min(_cinCur, _cinPaths.Count - 1); _cinSelNode = -1; }); }, "Deletes this camera path (Ctrl+Z brings it back)."));
        vb.AddChild(ph);
        var nh = new HBoxContainer();
        nh.AddChild(new Label { Text = "Name", CustomMinimumSize = new Vector2(84, 0) });
        _cinName = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, PlaceholderText = "path name" };
        void Rename() { var p = CinCurPath; string n = _cinName.Text.Trim(); if (p != null && n.Length > 0 && n != p.Name) CinEdit("rename", () => p.Name = n); }
        _cinName.TextSubmitted += _ => Rename();
        _cinName.FocusExited += Rename;
        nh.AddChild(_cinName);
        vb.AddChild(nh);

        _cinTabs = new TabContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(450, 470) };
        vb.AddChild(_cinTabs);
        BuildCinPathPage(CinPage("Path"));
        BuildCinLookPage(CinPage("Look"));
        BuildCinShowPage(CinPage("Show"));
        BuildCinVideoPage(CinPage("Video"));

        // bottom bar
        _cinDurLbl = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0) };
        _cinDurLbl.AddThemeColorOverride("font_color", new Color(0.75f, 0.82f, 0.92f));
        vb.AddChild(_cinDurLbl);
        var bb = new HBoxContainer(); bb.AddThemeConstantOverride("separation", 8);
        var prev = new Button { Text = "▶  Preview", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 34), FocusMode = Control.FocusModeEnum.None, TooltipText = "Plays the path in the editor view with the look and visibility settings (no recording). Esc stops, Space pauses." };
        prev.Pressed += () => CinPlay(false);
        var rec = new Button { Text = "●  Record Video…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 34), FocusMode = Control.FocusModeEnum.None, TooltipText = "Renders every frame at the video size and frame rate (smooth even on a slow PC), then asks where to save the MP4. Esc cancels." };
        rec.AddThemeColorOverride("font_color", new Color(1f, 0.55f, 0.5f));
        rec.Pressed += () => CinRecord(null);
        bb.AddChild(prev); bb.AddChild(rec);
        vb.AddChild(bb);
        CinUiRefresh();
    }

    VBoxContainer CinPage(string name)
    {
        var sc = new ScrollContainer { Name = name, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, CustomMinimumSize = new Vector2(440, 440) };
        var v = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        v.AddThemeConstantOverride("separation", 4);
        sc.AddChild(v);
        _cinTabs.AddChild(sc);
        return v;
    }
    static Button CBtn(string text, Action a, string tip) { var b = new Button { Text = text, FocusMode = Control.FocusModeEnum.None, TooltipText = tip ?? "" }; b.Pressed += a; return b; }
    static void CHead(VBoxContainer v, string t)
    {
        if (v.GetChildCount() > 0) v.AddChild(new HSeparator());
        var l = new Label { Text = t }; l.AddThemeColorOverride("font_color", new Color(0.56f, 0.82f, 1f)); v.AddChild(l);
    }
    void CSlider(VBoxContainer v, string label, double min, double max, double step, Func<double> get, Action<double> set, Func<double, string> fmt, string tip = null)
    {
        var hb = new HBoxContainer();
        hb.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(120, 0), TooltipText = tip ?? "", MouseFilter = Control.MouseFilterEnum.Pass });
        var s = new HSlider { MinValue = min, MaxValue = max, Step = step, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter, TooltipText = tip ?? "" };
        var val = new Label { CustomMinimumSize = new Vector2(64, 0) };
        s.ValueChanged += x => { val.Text = fmt(x); if (_cinSync) return; set(x); };
        _cinRefresh.Add(() => { s.Value = get(); val.Text = fmt(get()); });
        hb.AddChild(s); hb.AddChild(val);
        v.AddChild(hb);
    }
    void CCheck(Control parent, string label, Func<bool> get, Action<bool> set, string tip = null)
    {
        var c = new CheckBox { Text = label, FocusMode = Control.FocusModeEnum.None, TooltipText = tip ?? "" };
        c.Toggled += on => { if (_cinSync) return; set(on); };
        _cinRefresh.Add(() => c.ButtonPressed = get());
        parent.AddChild(c);
    }
    OptionButton COpt(VBoxContainer v, string label, string[] items, Func<int> get, Action<int> set, string tip = null)
    {
        var hb = new HBoxContainer();
        hb.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(120, 0), TooltipText = tip ?? "", MouseFilter = Control.MouseFilterEnum.Pass });
        var o = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = tip ?? "" };
        foreach (var it in items) o.AddItem(it);
        o.ItemSelected += ix => { if (_cinSync) return; set((int)ix); };
        _cinRefresh.Add(() => o.Selected = Math.Clamp(get(), -1, o.ItemCount - 1));
        hb.AddChild(o);
        v.AddChild(hb);
        return o;
    }

    // ------------------------------------------------------------------ Path page
    void BuildCinPathPage(VBoxContainer v)
    {
        CHead(v, "Target (the camera looks at its centre)");
        _cinTargetLbl = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        v.AddChild(_cinTargetLbl);
        _cinTargetFilter = new LineEdit { PlaceholderText = "filter monuments and custom prefabs", ClearButtonEnabled = true };
        _cinTargetFilter.TextChanged += _ => CinFillTargets();
        v.AddChild(_cinTargetFilter);
        _cinTargetList = new ItemList { CustomMinimumSize = new Vector2(420, 110), SelectMode = ItemList.SelectModeEnum.Single };
        _cinTargetList.ItemSelected += ix => CinSetTarget((int)ix);
        v.AddChild(_cinTargetList);
        var th = new HBoxContainer();
        th.AddChild(CBtn("Refresh", CinRefreshTargets, "Re-scan the map's monuments and custom prefabs."));
        th.AddChild(CBtn("Use Selected Prefab", CinTargetFromSelection, "The selected prefab(s) become the target."));
        th.AddChild(CBtn("Fly There", () => { var p = CinCurPath; if (p != null && p.HasTarget) FocusEntity(p.Target, 40f); }, "Move the editor camera to the target."));
        th.AddChild(CBtn("Clear", () => { var p = CinCurPath; if (p != null) CinEdit("clear target", () => { p.HasTarget = false; p.TargetName = ""; }); }, "No target: nodes set to \"Look at target\" look along the path."));
        v.AddChild(th);

        CHead(v, "Nodes (created at the camera, floating in the air)");
        _cinNodeHdr = new Label();
        _cinNodeHdr.AddThemeFontSizeOverride("font_size", 12);
        v.AddChild(_cinNodeHdr);
        _cinNodeList = new ItemList { CustomMinimumSize = new Vector2(420, 120), SelectMode = ItemList.SelectModeEnum.Single };
        _cinNodeList.ItemSelected += ix => { _cinSelNode = (int)ix; _cinVizDirty = true; CinUiRefresh(); };
        _cinNodeList.ItemActivated += ix => CinGoToNode((int)ix);
        v.AddChild(_cinNodeList);
        var g1 = new HFlowContainer();
        g1.AddChild(CBtn("Add Node at Camera", () => CinAddNode(false), "Adds a node where the editor camera is (after the selected node, else at the end)."));
        g1.AddChild(CBtn("Move Node to Camera", CinMoveNodeToCamera, "The selected node jumps to the camera position (and keeps the camera direction)."));
        g1.AddChild(CBtn("Delete Node", () => { var p = CinCurPath; int k = _cinSelNode; if (p != null && k >= 0 && k < p.Nodes.Count) CinEdit("delete node", () => { p.Nodes.RemoveAt(k); _cinSelNode = Math.Min(k, p.Nodes.Count - 1); }); }, null));
        g1.AddChild(CBtn("▲", () => CinMoveNode(-1), "Move the node earlier in the path."));
        g1.AddChild(CBtn("▼", () => CinMoveNode(1), "Move the node later in the path."));
        g1.AddChild(CBtn("Go to Node", () => CinGoToNode(_cinSelNode), "Put the editor camera on the node (double-click a node does the same)."));
        g1.AddChild(CBtn("Orbit Shot", CinMakeOrbit, "Replaces the nodes with a closed ring of 8 nodes around the target, at the camera's distance and height."));
        v.AddChild(g1);
        var note = new Label { Text = "Click a node in the view to select it; drag a node or its arrows to move it (Ctrl+Z undoes).", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(1, 1, 1, 0.7f) };
        note.AddThemeFontSizeOverride("font_size", 12);
        v.AddChild(note);

        CHead(v, "Selected node");
        var sn = new HBoxContainer();
        sn.AddChild(new Label { Text = "Pause", CustomMinimumSize = new Vector2(120, 0) });
        var pause = new SpinBox { MinValue = 0, MaxValue = 600, Step = 0.1, Suffix = "s", CustomMinimumSize = new Vector2(100, 0), TooltipText = "The camera stops here for this long (eases in and out)." };
        pause.ValueChanged += x => { if (_cinSync) return; CinNodeEdit("pause", n => n.Pause = (float)x); };
        _cinRefresh.Add(() => pause.Value = CinSelNodeObj()?.Pause ?? 0);
        sn.AddChild(pause);
        sn.AddChild(new Label { Text = "  FOV" });
        var nfov = new SpinBox { MinValue = 0, MaxValue = 120, Step = 1, Suffix = "°", CustomMinimumSize = new Vector2(90, 0), TooltipText = "0 = the path's FOV. Different values zoom smoothly between nodes." };
        nfov.ValueChanged += x => { if (_cinSync) return; CinNodeEdit("fov", n => n.Fov = (float)x); };
        _cinRefresh.Add(() => nfov.Value = CinSelNodeObj()?.Fov ?? 0);
        sn.AddChild(nfov);
        v.AddChild(sn);
        _cinLookOpt = COpt(v, "Action / look", CinLookNames, () => CinSelNodeObj()?.Look ?? 0, ix => CinNodeEdit("look", n => n.Look = ix),
            "What the camera looks at when it reaches this node. Between nodes it turns smoothly.");
        var lh = new HBoxContainer();
        _cinPickBtn = CBtn("Pick Look Point…", () => { if (CinSelNodeObj() == null) { Notify("Select a node first.", LogWarn); return; } _cinPickLook = !_cinPickLook; CinUiRefresh(); }, "Then click in the view: the node looks at that point.");
        lh.AddChild(_cinPickBtn);
        CCheck(lh, "Turn during the pause", () => CinSelNodeObj()?.Turn ?? true, on => CinNodeEdit("turn", n => n.Turn = on), "With a pause: arrive with the previous look, then turn to this node's look while paused.");
        v.AddChild(lh);

        CHead(v, "Camera");
        CSlider(v, "Speed", 1, 200, 0.5, () => CinCurPath?.Speed ?? 12, x => CinPathEdit(p => p.Speed = (float)x), x => $"{x:0.#} m/s", "Constant speed along the path.");
        CSlider(v, "Field of view", 10, 120, 1, () => CinCurPath?.Fov ?? 60, x => CinPathEdit(p => p.Fov = (float)x), x => $"{x:0}°");
        CSlider(v, "Roll", -45, 45, 0.5, () => CinCurPath?.Roll ?? 0, x => CinPathEdit(p => p.Roll = (float)x), x => $"{x:0.#}°", "Constant camera tilt.");
        CSlider(v, "Bank into turns", 0, 1, 0.05, () => CinCurPath?.Bank ?? 0, x => CinPathEdit(p => p.Bank = (float)x), x => $"{x * 100:0} %", "Tilts the camera into curves like an aircraft.");
        CSlider(v, "Orbit", -30, 30, 0.5, () => CinCurPath?.Orbit ?? 0, x => CinPathEdit(p => p.Orbit = (float)x), x => $"{x:0.#}°/s", "Turns the whole shot around the target while it plays (a single node + orbit = a turntable shot).");
        CSlider(v, "Ease in / out", 0, 6, 0.1, () => CinCurPath?.Ease ?? 1.5, x => CinPathEdit(p => p.Ease = (float)x), x => x <= 0 ? "off" : $"{x:0.0} s", "Acceleration time at the start, at the end and at pauses.");
        var lp = new HBoxContainer();
        CCheck(lp, "Closed loop (ends where it starts)", () => CinCurPath?.Loop ?? false, on => CinPathEdit(p => p.Loop = on));
        v.AddChild(lp);
    }

    CinNode CinSelNodeObj() { var p = CinCurPath; return p != null && _cinSelNode >= 0 && _cinSelNode < p.Nodes.Count ? p.Nodes[_cinSelNode] : null; }
    void CinNodeEdit(string what, Action<CinNode> a) { var n = CinSelNodeObj(); if (n == null) return; CinEdit("node " + what, () => a(n)); }
    void CinPathEdit(Action<CinPath> a) { var p = CinCurPath; if (p == null) return; a(p); _cinVizDirty = true; CinUpdateDuration(); }

    void CinAddNode(bool atEnd)
    {
        var p = CinCurPath;
        if (p == null) { CinEdit("new path", () => { _cinPaths.Add(new CinPath { Name = "Path 1" }); _cinCur = 0; }); p = CinCurPath; }
        var n = new CinNode { Pos = _cam.GlobalPosition, Dir = -_cam.GlobalTransform.Basis.Z, Look = p.HasTarget ? 0 : 3 };
        n.LookPt = n.Pos + n.Dir * 30f;
        int at = atEnd || _cinSelNode < 0 || _cinSelNode >= p.Nodes.Count ? p.Nodes.Count : _cinSelNode + 1;
        CinEdit("add node", () => { p.Nodes.Insert(at, n); _cinSelNode = at; });
        GD.Print($"[cinema] node {at + 1} at {n.Pos} ({p.Nodes.Count} nodes)");
    }
    void CinMoveNodeToCamera()
    {
        var n = CinSelNodeObj();
        if (n == null) { Notify("Select a node first.", LogWarn); return; }
        CinEdit("move node", () => { n.Pos = _cam.GlobalPosition; n.Dir = -_cam.GlobalTransform.Basis.Z; });
    }
    void CinMoveNode(int d)
    {
        var p = CinCurPath; int k = _cinSelNode, j = k + d;
        if (p == null || k < 0 || j < 0 || j >= p.Nodes.Count) return;
        CinEdit("reorder nodes", () => { (p.Nodes[k], p.Nodes[j]) = (p.Nodes[j], p.Nodes[k]); _cinSelNode = j; });
    }
    void CinGoToNode(int k)
    {
        var p = CinCurPath;
        if (p == null || k < 0 || k >= p.Nodes.Count) return;
        var n = p.Nodes[k];
        var look = n.Look switch { 1 => n.LookPt, 3 => n.Pos + n.Dir, _ => p.HasTarget ? p.Target : n.Pos + n.Dir };
        var f = (look - n.Pos); if (f.LengthSquared() < 1e-6f) f = Vector3.Forward; f = f.Normalized();
        _cam.GlobalPosition = n.Pos; _yaw = Mathf.Atan2(-f.X, -f.Z); _pitch = Mathf.Asin(Mathf.Clamp(f.Y, -1f, 1f));
        _cinSelNode = k; _cinVizDirty = true; CinUiRefresh();
    }
    void CinMakeOrbit()
    {
        var p = CinCurPath;
        if (p == null || !p.HasTarget) { Notify("Choose a target first (monument or custom prefab).", LogWarn); return; }
        var c = p.Target; var d = _cam.GlobalPosition - c;
        float r = Mathf.Max(20f, new Vector2(d.X, d.Z).Length()), hgt = Mathf.Max(10f, d.Y), a0 = Mathf.Atan2(d.Z, d.X);
        CinEdit("orbit shot", () =>
        {
            p.Nodes.Clear();
            for (int i = 0; i < 8; i++)
            {
                float a = a0 + i * Mathf.Tau / 8f;
                var pos = c + new Vector3(Mathf.Cos(a) * r, hgt, Mathf.Sin(a) * r);
                pos.Y = Mathf.Max(pos.Y, SampleTerrain(pos.X, pos.Z) + 5f);
                p.Nodes.Add(new CinNode { Pos = pos, Look = 0, Dir = (c - pos).Normalized() });
            }
            p.Loop = true; _cinSelNode = 0;
        });
    }

    void CinRefreshTargets() { _cinTargetCache = CinTargets(); CinFillTargets(); }
    void CinFillTargets()
    {
        if (_cinTargetList == null) return;
        _cinTargetList.Clear();
        var words = (_cinTargetFilter?.Text ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var t in _cinTargetCache)
        {
            string s = $"{t.Name}  ·  {t.Kind}";
            if (words.Any(w => !s.ToLowerInvariant().Contains(w))) continue;
            int ix = _cinTargetList.AddItem(s);
            _cinTargetList.SetItemMetadata(ix, _cinTargetCache.IndexOf(t));
        }
        if (_cinTargetCache.Count == 0) _cinTargetList.AddItem("(no monuments or custom prefabs on this map)", null, false);
    }
    void CinSetTarget(int listIx)
    {
        var p = CinCurPath;
        if (p == null || listIx < 0 || listIx >= _cinTargetList.ItemCount) return;
        var meta = _cinTargetList.GetItemMetadata(listIx);
        if (meta.VariantType != Variant.Type.Int) return;
        var t = _cinTargetCache[(int)meta];
        CinEdit("target", () => { p.HasTarget = true; p.TargetName = t.Name; p.Target = t.Centre; });
        GD.Print($"[cinema] target {t.Name} ({t.Kind}) at {t.Centre}");
    }
    void CinTargetFromSelection()
    {
        var p = CinCurPath; var sel = ActiveSelection().Where(InstAlive).ToList();
        if (p == null || sel.Count == 0) { Notify("Select a prefab first.", LogWarn); return; }
        Aabb box = default; bool any = false;
        foreach (var s in sel) { var b = InstanceAabb(s, out var ib) ? ib : new Aabb(s.Node.GlobalPosition, Vector3.Zero); box = any ? box.Merge(b) : b; any = true; }
        string name = sel.Count == 1 ? (MonumentMapName(InstPath(sel[0])) ?? PrettyPrefabName(InstPath(sel[0]) ?? "prefab")) : $"{sel.Count} prefabs";
        CinEdit("target", () => { p.HasTarget = true; p.TargetName = name; p.Target = box.GetCenter(); });
    }

    // ------------------------------------------------------------------ Look page
    void BuildCinLookPage(VBoxContainer v)
    {
        CHead(v, "Preset");
        _cinPreset = COpt(v, "Look", CinPresets.Select(p => p.Preset).Append("(custom)").ToArray(),
            () => { var l = CinCurPath?.Look; int i = l == null ? -1 : Array.FindIndex(CinPresets, p => p.Preset == l.Preset); return i < 0 ? CinPresets.Length : i; },
            ix => { if (ix >= CinPresets.Length) return; CinLookEdit(l => { var n = CinPresets[ix].Clone(); CinCurPath.Look = n; }); },
            "Time of day, sun, sky, fog, rain / snow, lightning and colour grading in one click; adjust below.");
        var ph = new HBoxContainer();
        CCheck(ph, "Show the look in the editor while this window is open", () => _cinPreviewLook, on => { _cinPreviewLook = on; SavePrefs(); if (on && CinCurPath != null) CinApplyLook(CinCurPath.Look); else if (!on) CinRestoreLook(); });
        v.AddChild(ph);
        CHead(v, "Sun and sky");
        CSlider(v, "Time of day", 0, 24, 0.05, () => CinCurPath?.Look.Time ?? 13, x => CinLookEdit(l => l.Time = (float)x), x => $"{(int)x:00}:{(int)((x - (int)x) * 60):00}");
        _cinWeather = COpt(v, "Weather (sky)", WeatherNames, () => CinCurPath?.Look.Weather ?? 0, ix => CinLookEdit(l => l.Weather = ix));
        CSlider(v, "Clouds", -0.05, 1, 0.05, () => CinCurPath?.Look.Clouds ?? -1, x => CinLookEdit(l => l.Clouds = x < 0 ? -1f : (float)x), x => x < 0 ? "weather" : $"{x * 100:0} %");
        CSlider(v, "Fog", 0, 8, 0.1, () => CinCurPath?.Look.Fog ?? 1, x => CinLookEdit(l => l.Fog = (float)x), x => $"× {x:0.0}", "Multiplies the weather's fog density.");
        CHead(v, "Precipitation");
        CSlider(v, "Rain / snow", 0, 1, 0.05, () => CinCurPath?.Look.Rain ?? 0, x => CinLookEdit(l => l.Rain = (float)x), x => x <= 0 ? "off" : $"{x * 100:0} %");
        var sh = new HBoxContainer();
        CCheck(sh, "Snow instead of rain", () => CinCurPath?.Look.Snow ?? false, on => CinLookEdit(l => l.Snow = on));
        v.AddChild(sh);
        CSlider(v, "Lightning", 0, 30, 0.5, () => CinCurPath?.Look.Lightning ?? 0, x => CinLookEdit(l => l.Lightning = (float)x), x => x <= 0 ? "off" : $"{x:0.#} / min", "Lightning flashes with bolts in front of the camera.");
        CHead(v, "Grading");
        CSlider(v, "Exposure", 0.3, 4, 0.05, () => CinCurPath?.Look.Exposure ?? 1.2, x => CinLookEdit(l => l.Exposure = (float)x), x => $"{x:0.00}");
        CSlider(v, "Saturation", 0, 2, 0.02, () => CinCurPath?.Look.Saturation ?? 1, x => CinLookEdit(l => l.Saturation = (float)x), x => $"{x:0.00}");
        CSlider(v, "Contrast", 0.5, 1.6, 0.02, () => CinCurPath?.Look.Contrast ?? 1, x => CinLookEdit(l => l.Contrast = (float)x), x => $"{x:0.00}");
        CSlider(v, "Glow", 0, 2, 0.05, () => CinCurPath?.Look.Glow ?? 0.3, x => CinLookEdit(l => l.Glow = (float)x), x => x <= 0.01 ? "off" : $"{x:0.00}", "Bloom around bright lights and the sun.");
        var note = new Label { Text = "Wind on foliage is not available (the editor draws vegetation static).", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(1, 1, 1, 0.6f) };
        note.AddThemeFontSizeOverride("font_size", 12);
        v.AddChild(note);
    }
    void CinLookEdit(Action<CinLook> a)
    {
        var p = CinCurPath; if (p == null) return;
        a(p.Look);
        if (_cinPreviewLook && !_cinPlaying) CinApplyLook(p.Look);
        CinUiRefresh();
    }

    // ------------------------------------------------------------------ Show page
    void BuildCinShowPage(VBoxContainer v)
    {
        CHead(v, "Shown while playing and in the video");
        CinVisEnsure();
        var g = new GridContainer { Columns = 2 };
        foreach (var vis in _cinVis)
        {
            var x = vis;
            CCheck(g, x.Label, () => x.On, on => { x.On = on; SavePrefs(); }, x.Tip);
        }
        v.AddChild(g);
        var row = new HBoxContainer();
        row.AddChild(CBtn("Defaults", () => { foreach (var x in _cinVis) x.On = x.Def; SavePrefs(); CinUiRefresh(); }, null));
        v.AddChild(row);
        var note = new Label { Text = "Windows, the info text, the minimap and other editor overlays are never in the video. Everything goes back to how it was when playback ends.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(1, 1, 1, 0.7f) };
        note.AddThemeFontSizeOverride("font_size", 12);
        v.AddChild(note);
    }

    // ------------------------------------------------------------------ Video page
    static readonly (string name, int w, int h)[] CinResolutions = { ("1280 × 720 (720p)", 1280, 720), ("1920 × 1080 (1080p)", 1920, 1080), ("2560 × 1440 (1440p)", 2560, 1440), ("3840 × 2160 (4K)", 3840, 2160), ("1080 × 1920 (vertical)", 1080, 1920), ("1080 × 1080 (square)", 1080, 1080) };
    static readonly int[] CinFpsList = { 10, 12, 15, 20, 24, 25, 30, 50, 60 };   // the low ones for GIF / WebP
    void BuildCinVideoPage(VBoxContainer v)
    {
        BuildCinOutputRow(v);   // CinemaAnim.cs: MP4 / GIF / WebP
        CHead(v, "MP4");
        _cinResOpt = COpt(v, "Resolution", CinResolutions.Select(r => r.name).Append("Custom").ToArray(),
            () => { int i = Array.FindIndex(CinResolutions, r => r.w == _vidW && r.h == _vidH); return i < 0 ? CinResolutions.Length : i; },
            ix => { if (ix < CinResolutions.Length) { _vidW = CinResolutions[ix].w; _vidH = CinResolutions[ix].h; } SavePrefs(); CinUiRefresh(); });
        var wh = new HBoxContainer();
        wh.AddChild(new Label { Text = "Custom size", CustomMinimumSize = new Vector2(120, 0) });
        var sw = new SpinBox { MinValue = 64, MaxValue = 7680, Step = 2, Suffix = "px" }; var shh = new SpinBox { MinValue = 64, MaxValue = 4320, Step = 2, Suffix = "px" };
        sw.ValueChanged += x => { if (_cinSync) return; _vidW = (int)x & ~1; SavePrefs(); CinUiRefresh(); };
        shh.ValueChanged += x => { if (_cinSync) return; _vidH = (int)x & ~1; SavePrefs(); CinUiRefresh(); };
        _cinRefresh.Add(() => { sw.Value = _vidW; shh.Value = _vidH; });
        wh.AddChild(sw); wh.AddChild(new Label { Text = "×" }); wh.AddChild(shh);
        v.AddChild(wh);
        _cinFpsOpt = COpt(v, "Frame rate", CinFpsList.Select(f => $"{f} fps").ToArray(), () => Array.IndexOf(CinFpsList, _vidFps), ix => { _vidFps = CinFpsList[ix]; SavePrefs(); CinUpdateDuration(); });
        _cinCodecOpt = COpt(v, "Codec", new[] { "H.264 (plays everywhere)", "H.265 / HEVC (smaller files)" }, () => _vidCodec, ix => { _vidCodec = ix; SavePrefs(); },
            "H.265 needs ffmpeg with libx265, or the HEVC extension for the Windows encoder.");
        _cinRateOpt = COpt(v, "Rate control", new[] { "Constant quality", "Target bitrate" }, () => _vidRate, ix => { _vidRate = ix; SavePrefs(); CinUiRefresh(); },
            "Constant quality is exact with ffmpeg (CRF); the Windows encoder converts it to a bitrate.");
        CSlider(v, "Quality (CRF)", 10, 35, 1, () => _vidCrf, x => { _vidCrf = (int)x; SavePrefs(); }, x => $"{x:0}{(x <= 16 ? " (very high)" : x <= 21 ? " (high)" : x <= 26 ? " (medium)" : " (low)")}", "Lower = better quality, bigger file. 18 is visually lossless.");
        CSlider(v, "Bitrate", 1, 120, 0.5, () => _vidMbps, x => { _vidMbps = (float)x; SavePrefs(); }, x => $"{x:0.#} Mbit/s", "Used with \"Target bitrate\".");
        _cinFmtOpt = COpt(v, "Frames on disk", new[] { "PNG (lossless)", "JPEG (smaller, 94 %)" }, () => _vidFrameFmt, ix => { _vidFrameFmt = ix; SavePrefs(); CinUpdateDuration(); },
            "Frames are kept until the video is saved, so a failed encode can be retried.");
        var mg = new HBoxContainer();
        CCheck(mg, "Maximum graphics while playing (like High-Quality Screenshot)", () => _cinMaxGfx, on => { _cinMaxGfx = on; SavePrefs(); });
        v.AddChild(mg);
        var eh = new HBoxContainer();
        _cinEncLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
        eh.AddChild(_cinEncLbl);
        eh.AddChild(CBtn("Encoder…", () => OpenSettings("Recording"), "Preferences ▸ Recording: Windows built-in or ffmpeg, Test."));
        v.AddChild(eh);
        BuildCinAnimSection(v);   // CinemaAnim.cs

        CHead(v, "Recordings (frames waiting for a video)");
        _cinRecList = new ItemList { CustomMinimumSize = new Vector2(420, 96), SelectMode = ItemList.SelectModeEnum.Single };
        v.AddChild(_cinRecList);
        var rb = new HFlowContainer();
        rb.AddChild(CBtn("Encode / Retry…", () => { var s = CinSelRec(); if (s != null) RecAskSave(s); }, "Encode the selected recording again (uses the current encoder and MP4 settings), then asks where to save."));
        rb.AddChild(CBtn("Export Frames…", () => { var s = CinSelRec(); if (s != null) RecAskExport(s); }, "Copy the frame images to a folder (for another video program)."));
        rb.AddChild(CBtn("Open Folder", () => { var s = CinSelRec(); OpenFolder(s?.Dir ?? RecRoot); }, null));
        rb.AddChild(CBtn("Delete", CinDeleteRec, "Delete the selected recording's frames."));
        rb.AddChild(CBtn("Refresh", CinRefreshRecordings, null));
        v.AddChild(rb);
        _cinRecStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        v.AddChild(_cinRecStatus);
    }

    RecSession CinSelRec()
    {
        var s = _cinRecList?.GetSelectedItems();
        if (s == null || s.Length == 0 || s[0] >= _cinRecCache.Count) { Notify("Select a recording in the list first.", LogWarn); return null; }
        return _cinRecCache[s[0]];
    }
    ConfirmationDialog _cinDelDlg; RecSession _cinDelPending;
    void CinDeleteRec()
    {
        var s = CinSelRec(); if (s == null) return;
        if (_encBusy && _encSession?.Dir == s.Dir) { Notify("That recording is being encoded.", LogWarn); return; }
        _cinDelPending = s;
        if (_cinDelDlg == null)
        {
            _cinDelDlg = new ConfirmationDialog { Title = "Delete recording", OkButtonText = "Delete" };
            _cinDelDlg.Confirmed += () =>
            {
                var x = _cinDelPending; _cinDelPending = null;
                if (x == null) return;
                try { System.IO.Directory.Delete(x.Dir, true); Notify("Recording deleted."); } catch (Exception e) { Notify("Could not delete: " + e.Message, LogError); }
                CinRefreshRecordings();
            };
            AddChild(_cinDelDlg);
        }
        _cinDelDlg.DialogText = $"Delete the {s.Frames} frames of \"{s.PathName}\" ({s.Created:g})? This cannot be undone.";
        _cinDelDlg.PopupCentered();
    }

    string _cinRecSig;
    void CinRefreshRecordings()
    {
        if (_cinRecList == null) return;
        var list = RecList();
        string sig = string.Join("|", list.Select(s => $"{s.Id}:{s.State}:{s.Frames}:{s.Error}"));
        if (sig == _cinRecSig && _cinRecList.ItemCount > 0) return;
        _cinRecSig = sig;
        var selItems = _cinRecList.GetSelectedItems();
        string selId = selItems.Length > 0 && selItems[0] < _cinRecCache.Count ? _cinRecCache[selItems[0]].Id : null;
        _cinRecCache = list;
        _cinRecList.Clear();
        foreach (var s in _cinRecCache)
        {
            string st = s.State switch { "recorded" => "not saved yet", "failed" => "encode failed", "cancelled" => "cancelled", "interrupted" => "interrupted", "encoding" => "encoding…", "recording" => "recording…", _ => s.State };
            int ix = _cinRecList.AddItem($"{s.Created:dd MMM HH:mm}  {s.PathName} — {s.Frames} frames {s.W}×{s.H} @ {s.Fps}  [{st}]");
            if (!string.IsNullOrEmpty(s.Error)) _cinRecList.SetItemTooltip(ix, s.Error);
            if (s.State is "failed" or "interrupted") _cinRecList.SetItemCustomFgColor(ix, new Color(1f, 0.6f, 0.5f));
        }
        if (_cinRecCache.Count == 0) _cinRecList.AddItem("(none — saved recordings are removed automatically)", null, false);
        int keep = selId == null ? -1 : _cinRecCache.FindIndex(s => s.Id == selId);
        if (keep >= 0) _cinRecList.Select(keep);
    }

    // ------------------------------------------------------------------ refresh
    void CinPathChanged()
    {
        if (_cinPreviewLook && _cinWin != null && _cinWin.Visible && CinCurPath != null && !_cinPlaying) CinApplyLook(CinCurPath.Look);
        CinUiRefresh();
    }

    void CinUiRefresh()
    {
        if (_cinWin == null) return;
        _cinSync = true;
        try
        {
            _cinPathOpt.Clear();
            foreach (var p in _cinPaths) _cinPathOpt.AddItem(p.Name);
            if (_cinPaths.Count == 0) _cinPathOpt.AddItem("(no paths)");
            _cinPathOpt.Selected = Math.Max(0, _cinCur);
            var cp = CinCurPath;
            if (!_cinName.HasFocus()) _cinName.Text = cp?.Name ?? "";
            _cinTargetLbl.Text = cp == null ? "" : cp.HasTarget ? $"Target: {cp.TargetName}" : "No target — pick a monument or custom prefab below.";
            _cinNodeList.Clear();
            if (cp != null)
                for (int i = 0; i < cp.Nodes.Count; i++)
                {
                    var n = cp.Nodes[i];
                    string look = n.Look switch { 1 => "look at point", 2 => "along path", 3 => "node direction", _ => cp.HasTarget ? "target" : "along path" };
                    _cinNodeList.AddItem($"{i + 1}.  ({n.Pos.X:0}, {n.Pos.Y:0}, {-n.Pos.Z:0})   {(n.Pause > 0 ? $"pause {n.Pause:0.#} s · " : "")}{look}{(n.Fov > 0 ? $" · {n.Fov:0}°" : "")}");
                }
            if (_cinSelNode >= 0 && _cinSelNode < _cinNodeList.ItemCount) { _cinNodeList.Select(_cinSelNode); _cinNodeList.EnsureCurrentIsVisible(); }
            _cinNodeHdr.Text = cp == null ? "" : $"{cp.Nodes.Count} node(s){(cp.Nodes.Count < 2 ? " — add at least two (or one with a pause / orbit)" : "")}";
            _cinPickBtn.Text = _cinPickLook ? "Click in the view… (Esc cancels)" : "Pick Look Point…";
            foreach (var r in _cinRefresh) { try { r(); } catch (Exception e) { GD.PrintErr("[cinema] ui: " + e.Message); } }
            _cinEncLbl.Text = $"Encoder: {(_encKind == 1 ? "ffmpeg " + (string.IsNullOrWhiteSpace(_ffmpegPath) ? "(from PATH)" : _ffmpegPath) : "Windows built-in (H.264)")}";
        }
        finally { _cinSync = false; }
        CinUpdateDuration();
        _cinVizDirty = true;
    }

    void CinUpdateDuration()
    {
        if (_cinDurLbl == null) return;
        var p = CinCurPath;
        if (p == null || p.Nodes.Count == 0) { _cinDurLbl.Text = "No camera nodes yet: fly the camera to a spot and press Add Node at Camera."; return; }
        var tl = CinTl(p);
        int frames = (int)Math.Ceiling(tl.Total * _vidFps) + 1;
        double mb = frames * (_vidFrameFmt == 1 ? 0.25 : 1.6) * (_vidW * (double)_vidH / (1920 * 1080));
        _cinDurLbl.Text = $"Length {tl.Length:0} m · duration {tl.Total:0.0} s · {frames} frames at {_vidW}×{_vidH} @ {_vidFps} fps (≈ {(mb >= 1024 ? $"{mb / 1024:0.0} GB" : $"{mb:0} MB")} of frames while recording)";
    }

    void CinUiTick()
    {
        if (_cinWin == null || !_cinWin.Visible) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (now < _cinUiNext) return;
        _cinUiNext = now + 0.25;
        if (_cinRecStatus != null)
            _cinRecStatus.Text = _encBusy ? $"Encoding {_encSession?.PathName}: {_encProgress * 100:0} %" : _encStatus;
        if (_cinTabs != null && _cinTabs.CurrentTab == 3 && now > _cinRecNext) { _cinRecNext = now + 1.5; CinRefreshRecordings(); }
    }
    double _cinRecNext;
}
