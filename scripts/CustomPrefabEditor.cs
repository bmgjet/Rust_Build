using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Custom Prefab Editor
//
//  - Start screen tile / File ▸ Custom Prefab Editor…: pick a custom prefab from the custom prefabs folder (or any .prefab
//    file), start a new empty one, or break a game monument (Monument Breaker, whose done panel then offers the editor).
//  - Opening one: a blank map just big enough for it, the prefab placed at its centre exactly as saved (every terrain layer
//    replaced texel for texel: grid-aligned, yaw 0, no edge blend) and ungrouped, so every prefab, path and terrain texel can
//    be changed with the normal tools (move / rotate / scale, sculpt, paint splat / biome / alpha / topology, paths…).
//  - The editor panel (floating): the anchor (the point the prefab is placed by: drag numbers, Pick on the map or centre
//    it on the prefabs), the region (the original outline, or a width × depth rectangle) drawn on the map with the anchor,
//    which layers are saved, how many prefabs are inside / outside the region. Save writes back to the same file (any
//    folder; other editors' sidecar textures too), Save As… to a new name in the custom prefabs folder.
public partial class Main
{
    sealed class CpeSession
    {
        public string File;            // the .prefab being edited (null = new, not saved yet)
        public string Name;            // name in the custom prefabs folder (sub/folder/name)
        public Vector2 Anchor;         // Godot world XZ
        public List<Vector2> Outline;  // region round the anchor, Godot XZ offsets (null = rectangle)
        public float W = 100, D = 100; // rectangle size (m)
        public bool Prefabs = true, Height = true, Splat = true, Biome = true, Alpha = true, Topo = true, Paths = true;
        public object World;           // the map it was opened on (another map ends the session)
        public int Pivot;              // what rotations turn about: 0 the selection's centre, 1 the anchor, 2 PivotPt (CpePivot.cs)
        public Vector2 PivotPt; public float PivotY = float.NaN; public bool PivotSet;   // Godot XZ; height (NaN = the selection's)
    }
    CpeSession _cpe;
    int _emptyHres, _emptySr;   // MakeEmptyWorld override for the next blank map (0 = its usual resolutions)
    bool _cpeTickOn;
    PanelContainer _cpePanel; Label _cpeTitle, _cpeInfo; LineEdit _cpeName; SpinBox _cpeAx, _cpeAz, _cpeW, _cpeD; CheckBox _cpeKeepOutline;
    readonly List<CheckBox> _cpeLayerBoxes = new();
    MeshInstance3D _cpeViz; ImmediateMesh _cpeVizMesh; string _cpeVizSig; bool _cpePicking, _cpeSync; ulong _cpeInfoMs;

    // ================================================================ chooser
    void CpeShowDialog()
    {
        var (win, body, btns) = TerrainSetupDialog("CpeOpen", "Custom Prefab Editor", 860);
        body.AddChild(new Label { Text = "Open a custom prefab or monument to change every part of it: its prefabs, paths, height, splat, biome, alpha and topology, and the anchor it is placed by. It opens on a blank map of its own; Save puts it back in the same file.", AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Modulate = new Color(1, 1, 1, 0.7f) });
        var search = new LineEdit { PlaceholderText = "Search custom prefabs…", ClearButtonEnabled = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 36) };
        body.AddChild(search);
        var list = new ItemList { CustomMinimumSize = new Vector2(0, 260), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill, MaxColumns = 0, IconMode = ItemList.IconModeEnum.Top, FixedIconSize = new Vector2I(48, 48), FixedColumnWidth = 170, SameColumnWidth = true, MaxTextLines = 2, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        body.AddChild(list);
        var info = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Modulate = new Color(0.75f, 0.9f, 1f) };
        body.AddChild(info);
        var gr = new HBoxContainer(); gr.AddChild(new Label { Text = "Ground height" });
        var ground = new SpinBox { MinValue = 0, MaxValue = 300, Value = 20, Suffix = "m", TooltipText = "Height of the blank map round the prefab (its own height layer is kept relative to its anchor)" };
        gr.AddChild(ground); body.AddChild(gr);
        var files = CpeFiles();
        var icon = MonumentBreakerCatIcon("custom/x");
        void Fill(string f)
        {
            list.Clear();
            var words = (f ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var (path, rel) in files)
            {
                if (!words.All(rel.ToLowerInvariant().Contains)) continue;
                int i = list.AddItem(rel, icon);
                list.SetItemMetadata(i, path); list.SetItemTooltip(i, path);
            }
            if (list.ItemCount > 0) list.Select(0);
            info.Text = files.Count == 0 ? $"No custom prefabs yet in {CustomPrefabDir}: start a new one, or break a monument." : list.ItemCount == 0 ? "Nothing matches." : $"{list.ItemCount} custom prefabs";
        }
        list.ItemSelected += i =>
        {
            var p = (string)list.GetItemMetadata((int)i);
            try
            {
                var b = LoadCustomFile(p);
                var kinds = string.Join(", ", b.terrLayers.Select(l => CustomPrefabCreateKindNames[l.kind]).Distinct());
                info.Text = $"{p}\n{b.prefabs.Count + b.serializedBlocks.list.Count} prefabs · {b.paths.Count} paths · terrain: {(kinds.Length > 0 ? kinds : b.HasTerrain ? "height, splat" : "none")}";
            }
            catch (Exception e) { info.Text = p + "\ncan't read: " + e.Message; }
        };
        void Go()
        {
            var sel = list.GetSelectedItems();
            if (sel.Length == 0) { info.Text = "Pick a custom prefab first."; return; }
            win.Visible = false;
            CpeRunGuarded(() => _ = CpeOpen((string)list.GetItemMetadata(sel[0]), (float)ground.Value));
        }
        list.ItemActivated += _ => Go();
        search.TextChanged += t => Fill(t);
        search.TextSubmitted += _ => Go();
        StartScreenBtn(btns, "Cancel", () => win.Visible = false);
        StartScreenBtn(btns, "Break a Monument…", () => { win.Visible = false; CpeRunGuarded(MonumentBreakerMonStart); }, false, "Monument Breaker: a game monument broken into its parts, then edited here");
        StartScreenBtn(btns, "Open File…", () => CpePickFile(p => { win.Visible = false; CpeRunGuarded(() => _ = CpeOpen(p, (float)ground.Value)); }), false, "A .prefab file from any folder");
        StartScreenBtn(btns, "New Empty", () => { win.Visible = false; CpeRunGuarded(() => _ = CpeNew((float)ground.Value)); }, false, "Start from nothing on a blank 1000 m map");
        StartScreenBtn(btns, "Open", Go, true);
        Fill("");
        win.Visible = true;
        search.CallDeferred(Control.MethodName.GrabFocus);
    }

    static List<(string path, string rel)> CpeFiles()
    {
        var res = new List<(string, string)>();
        try
        {
            if (!System.IO.Directory.Exists(CustomPrefabDir)) return res;
            foreach (var f in System.IO.Directory.GetFiles(CustomPrefabDir, "*.prefab", System.IO.SearchOption.AllDirectories))
                res.Add((f.Replace('\\', '/'), System.IO.Path.GetRelativePath(CustomPrefabDir, f).Replace('\\', '/')[..^7]));
        }
        catch { }
        return res.OrderBy(t => t.Item2, StringComparer.OrdinalIgnoreCase).ToList();
    }

    FileDialog _cpeFileDlg;
    void CpePickFile(Action<string> picked)
    {
        _cpeFileDlg?.QueueFree();
        _cpeFileDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Custom prefab to edit", OkButtonText = "Open", Filters = new[] { "*.prefab ; Custom prefab" } };
        try { if (System.IO.Directory.Exists(CustomPrefabDir)) _cpeFileDlg.CurrentDir = CustomPrefabDir; } catch { }
        _cpeFileDlg.FileSelected += p => { _cpeFileDlg.Hide(); picked(p); };
        AddChild(_cpeFileDlg);
        _cpeFileDlg.PopupCenteredRatio(0.7f);
    }

    // The editor opens its own blank map: ask first when the open map has edits that are not saved.
    void CpeRunGuarded(Action go)
    {
        bool dirty = _cpe == null && MapUnsaved();   // UnsavedChanges.cs
        if (!dirty) { HideStartMenu(); go(); return; }
        var d = new ConfirmationDialog { Title = "Custom Prefab Editor", DialogText = $"The editor opens on a new blank map. Changes to {System.IO.Path.GetFileName(MapFile ?? "the open map")} that are not saved will be lost.", OkButtonText = "Continue" };
        AddChild(d);
        d.Confirmed += () => { d.QueueFree(); HideStartMenu(); go(); };
        d.Canceled += d.QueueFree;
        d.PopupCentered();
    }

    // ================================================================ opening
    public string CpeResult = "";
    public async Task<string> CpeOpen(string path, float ground = 20f)
    {
        CpeResult = "running";
        PrefabBrushFile f;
        try { f = LoadCustomFile(path); }
        catch (Exception e) { Notify("Custom Prefab Editor: can't read " + path + ": " + e.Message, LogError); return CpeResult = "FAIL read"; }
        // its extent: members, paths, region and terrain layers round the anchor
        float r = 20f;
        foreach (var p in f.prefabs) if (p?.position != null) r = Mathf.Max(r, new Vector2(p.position.x, p.position.z).Length() + 10f);
        foreach (var pd in f.paths) if (pd?.nodes != null) foreach (var v in pd.nodes) if (v != null) r = Mathf.Max(r, new Vector2(v.x, v.z).Length() + 10f);
        for (int i = 0; i + 1 < f.region.Length; i += 2) r = Mathf.Max(r, new Vector2(f.region[i], f.region[i + 1]).Length());
        foreach (var L in f.terrLayers) r = Mathf.Max(r, Mathf.Max(Mathf.Max(Mathf.Abs(L.x0), Mathf.Abs(L.z0)), Mathf.Max(Mathf.Abs(L.x0 + L.w * L.spacing), Mathf.Abs(L.z0 + L.h * L.spacing))) * 1.42f);
        if (f.options != null && f.options.Radius > 0) r = Mathf.Max(r, f.options.Radius * 0.5f);
        int size = 1000; while (size < 2f * r + 400f && size < 6000) size += 1000;
        // the blank map at the custom prefab's own texel size (from the map it was made on), so opening and saving it
        // again keeps every terrain texel instead of resampling it to another resolution
        int hres = 0, sr = 0;
        var lh = f.terrLayers.FirstOrDefault(l => l.kind == 0 && l.spacing > 0f); var lo = f.terrLayers.FirstOrDefault(l => l.kind != 0 && l.spacing > 0f);
        float sh = lh?.spacing ?? lo?.spacing ?? 0f;
        if (sh > 0.2f)
        {
            foreach (int hr in new[] { 513, 1025, 2049, 4097 })
            {
                float sz = sh * (hr - 1);
                if (sz >= 2f * r + 400f || hr == 4097) { hres = hr; size = (int)Mathf.Round(sz); break; }
            }
            float so = lo?.spacing ?? sh;
            sr = Math.Clamp((int)Mathf.Round(size / so), 256, 8192);
            if (size < 300 || size > 8000) { hres = 0; sr = 0; size = 1000; while (size < 2f * r + 400f && size < 6000) size += 1000; }
        }
        string name = CpeNameFor(path);
        _emptyHres = hres; _emptySr = sr;
        bool up;
        try { up = await StartScreenBlank(size, ground, $"Opening {name} in the Custom Prefab Editor…"); }
        finally { _emptyHres = 0; _emptySr = 0; }
        if (!up) return CpeResult = "FAIL no map";
        // place it exactly as saved: every layer, replace, no edge blend, yaw 0, on the grid at the centre
        var keep = (_customPrefabCreatePrefabs, _customPrefabCreateHeight, _customPrefabCreateSplat, _customPrefabCreateBiome, _customPrefabCreateAlpha, _customPrefabCreateTopo, _customPrefabCreatePaths, _customPrefabCreateHeightMode, _customPrefabCreateTopoMode, _customYaw, _customPrefabCreateSnapOn);
        int before = instances.Count, undo0 = _undoTop;
        try
        {
            _customPrefabCreatePrefabs = _customPrefabCreateHeight = _customPrefabCreateSplat = _customPrefabCreateBiome = _customPrefabCreateAlpha = _customPrefabCreateTopo = _customPrefabCreatePaths = true;
            _customPrefabCreateHeightMode = 0; _customPrefabCreateTopoMode = 0; _customYaw = 0f; _customPrefabCreateSnapOn = true;
            if (!LoadCustomGroup(path)) { Notify("Custom Prefab Editor: nothing to place in " + path, LogError); return CpeResult = "FAIL empty"; }
            _customPrefabCreateFalloffFile = _customBrushFile; _customPrefabCreateFalloff = 0f;   // texel for texel, no blend into the blank map
            PlaceCustomGroup(0f, 0f);
        }
        finally
        {
            (_customPrefabCreatePrefabs, _customPrefabCreateHeight, _customPrefabCreateSplat, _customPrefabCreateBiome, _customPrefabCreateAlpha, _customPrefabCreateTopo, _customPrefabCreatePaths, _customPrefabCreateHeightMode, _customPrefabCreateTopoMode, _customYaw, _customPrefabCreateSnapOn) = keep;
            _customGroup = null; _customBrushFile = null; _customGroupFile = null; ClearGhost();
        }
        var placed = instances.Skip(before).Where(InstAlive).ToList();
        foreach (var ins in placed) ins.GroupId = 0;   // every part on its own
        // the session: anchor at the centre, the saved outline, the layers it had
        var s = new CpeSession { File = path, Name = name, Anchor = Vector2.Zero };
        float ax = 0f, az = 0f; CustomPrefabCreateSnapPoint(ref ax, ref az); s.Anchor = new Vector2(ax, az);
        if (f.region.Length >= 6) s.Outline = Enumerable.Range(0, f.region.Length / 2).Select(i => new Vector2(f.region[i * 2], -f.region[i * 2 + 1])).ToList();
        else CpeFitRect(s, placed, f.options != null && f.options.Radius > 0 ? f.options.Radius : 0f);
        bool had(int k) => f.terrLayers.Any(l => l.kind == k);
        bool legacy = f.terrLayers.Count == 0 && f.HasTerrain;
        s.Height = had(0) || legacy; s.Splat = had(1) || legacy; s.Biome = had(2); s.Alpha = had(3); s.Topo = had(4); s.Paths = true; s.Prefabs = true;
        CpeBegin(s);
        UnsavedSaved();   // UnsavedChanges.cs: as in its file
        FocusEntity(new Vector3(s.Anchor.X, SampleTerrain(s.Anchor.X, s.Anchor.Y), s.Anchor.Y), Mathf.Clamp(r * 1.6f, 60f, 600f));
        CpeResult = $"ok {name}: map {size} m (height {_heightRes}, splat {_splatRes}), placed {placed.Count} prefabs, layers [{string.Join(",", f.terrLayers.Select(l => CustomPrefabCreateKindNames[l.kind]))}], undo {_undoTop - undo0}";
        GD.Print("[cpe] " + CpeResult);
        return CpeResult;
    }

    public async Task<string> CpeNew(float ground = 20f)
    {
        if (!await StartScreenBlank(1000, ground, "New custom prefab…")) return CpeResult = "FAIL no map";
        CpeBegin(new CpeSession { Name = "my_prefab", W = 100, D = 100, Biome = false, Alpha = false, Topo = false });
        FocusEntity(new Vector3(0, SampleTerrain(0, 0), 0), 140f);
        return CpeResult = "ok new";
    }

    // Monument Breaker's done panel: edit the broken monument here (anchor = the monument's pivot, region round its parts).
    void CpeFromCurrentMap(string name, Vector2 anchor)
    {
        var s = new CpeSession { Name = CustomPrefabCreateSafeName(name).Replace(' ', '_').ToLowerInvariant(), Anchor = anchor };
        CpeFitRect(s, instances.Where(InstAlive).ToList(), 0f);
        CpeBegin(s);
    }

    static string CpeNameFor(string path)
    {
        try
        {
            string full = System.IO.Path.GetFullPath(path), dir = System.IO.Path.GetFullPath(CustomPrefabDir);
            if (full.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) return System.IO.Path.GetRelativePath(dir, full).Replace('\\', '/')[..^7];
        }
        catch { }
        return System.IO.Path.GetFileNameWithoutExtension(path);
    }

    // A rectangle round the prefabs (or `diameter`), 10 m margin, centred on the anchor.
    void CpeFitRect(CpeSession s, List<Inst> parts, float diameter)
    {
        s.Outline = null;
        float hx = diameter * 0.5f, hz = diameter * 0.5f;
        foreach (var i in parts)
        {
            var g = InstGeoOf(i);
            var b = g != null && g.Any ? g.All : new Aabb(i.Node.GlobalPosition, Vector3.Zero);
            hx = Mathf.Max(hx, Mathf.Max(Mathf.Abs(b.Position.X - s.Anchor.X), Mathf.Abs(b.End.X - s.Anchor.X)));
            hz = Mathf.Max(hz, Mathf.Max(Mathf.Abs(b.Position.Z - s.Anchor.Y), Mathf.Abs(b.End.Z - s.Anchor.Y)));
        }
        s.W = Mathf.Clamp(Mathf.Ceil(hx * 2f + 20f), 20f, 2000f); s.D = Mathf.Clamp(Mathf.Ceil(hz * 2f + 20f), 20f, 2000f);
    }

    List<Vector2> CpeRegionOffsets(CpeSession s) => s.Outline ?? new List<Vector2> { new(-s.W / 2, -s.D / 2), new(s.W / 2, -s.D / 2), new(s.W / 2, s.D / 2), new(-s.W / 2, s.D / 2) };
    List<Vector2> CpeRegionWorld(CpeSession s) => CpeRegionOffsets(s).Select(o => s.Anchor + o).ToList();

    // ================================================================ the editor panel
    void CpeBegin(CpeSession s)
    {
        _cpe = s; _cpePicking = false; _cpeVizSig = null; s.World = _world;
        FreeFloating(_cpePanel);
        _cpePanel = new PanelContainer { Name = "CustomPrefabEditor" };
        var vb = new VBoxContainer { CustomMinimumSize = new Vector2(360, 0) }; vb.AddThemeConstantOverride("separation", 6);
        _cpePanel.AddChild(vb);
        _cpeTitle = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(340, 0) };
        _cpeTitle.AddThemeFontSizeOverride("font_size", 15);
        vb.AddChild(_cpeTitle);
        vb.AddChild(new Label { Text = "Change anything with the normal tools: prefabs, paths, sculpt, splat, biome, alpha, topology. The cyan outline is what is saved; the orange pin is the anchor it is placed by.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(340, 0), Modulate = new Color(1, 1, 1, 0.65f) });
        HBoxContainer Row(string label) { var h = new HBoxContainer(); h.AddThemeConstantOverride("separation", 6); h.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(70, 0) }); vb.AddChild(h); return h; }
        SpinBox Spin(HBoxContainer h, double min, double max, double step, string suffix, string tip) { var sb = new SpinBox { MinValue = min, MaxValue = max, Step = step, Suffix = suffix, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = tip, AllowGreater = true, AllowLesser = true }; h.AddChild(sb); return sb; }
        var nr = Row("Name");
        _cpeName = new LineEdit { Text = s.Name, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Name in the custom prefabs folder (a/b/name makes folders). Save As uses it." };
        _cpeName.TextChanged += t => _cpe.Name = t;
        nr.AddChild(_cpeName);
        vb.AddChild(new HSeparator());
        var ar = Row("Anchor");
        _cpeAx = Spin(ar, -4000, 4000, 0.5, "", "Anchor x (game coordinates)");
        _cpeAz = Spin(ar, -4000, 4000, 0.5, "", "Anchor z (game coordinates)");
        _cpeAx.ValueChanged += v => { if (!_cpeSync) { _cpe.Anchor.X = (float)v; CpeRefresh(); } };
        _cpeAz.ValueChanged += v => { if (!_cpeSync) { _cpe.Anchor.Y = -(float)v; CpeRefresh(); } };
        var ab = new HBoxContainer(); ab.AddThemeConstantOverride("separation", 6); vb.AddChild(ab);
        Button B(Container row, string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, CustomMinimumSize = new Vector2(0, 32), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; b.Pressed += a; row.AddChild(b); return b; }
        B(ab, "Pick on Map", "Click the ground where the anchor goes (Esc cancels). The region moves with it.", () => { _cpePicking = true; _cpePickPivot = false; CpeRefresh(); });
        B(ab, "Centre on Prefabs", "The anchor in the middle of the prefabs inside the region", CpeCentreAnchor);
        var rr = Row("Region");
        _cpeW = Spin(rr, 2, 4000, 1, "m", "Width (x) of the saved rectangle");
        _cpeD = Spin(rr, 2, 4000, 1, "m", "Depth (z) of the saved rectangle");
        _cpeW.ValueChanged += v => { if (!_cpeSync) { _cpe.W = (float)v; _cpe.Outline = null; CpeRefresh(); } };
        _cpeD.ValueChanged += v => { if (!_cpeSync) { _cpe.D = (float)v; _cpe.Outline = null; CpeRefresh(); } };
        _cpeKeepOutline = new CheckBox { Text = "Keep its own outline", TooltipText = "The region shape it was saved with; changing the width or depth makes it a rectangle" };
        _cpeKeepOutline.Toggled += on => { if (_cpeSync) return; if (!on) { CpeFitFromOutline(); _cpe.Outline = null; } CpeRefresh(); };
        vb.AddChild(_cpeKeepOutline);
        B(vb, "Fit Region to Prefabs", "A rectangle round every prefab, 10 m margin, centred on the anchor", () => { CpeFitRect(_cpe, instances.Where(InstAlive).ToList(), 0f); CpeRefresh(); });
        vb.AddChild(new HSeparator());
        CpePivotUi(vb);   // CpePivot.cs: what rotations turn about
        vb.AddChild(new HSeparator());
        vb.AddChild(new Label { Text = "Save", Modulate = new Color(1, 1, 1, 0.7f) });
        var lf = new HFlowContainer(); lf.AddThemeConstantOverride("h_separation", 10); vb.AddChild(lf);
        _cpeLayerBoxes.Clear();
        (string n, Func<bool> g, Action<bool> set)[] L =
        {
            ("Prefabs", () => _cpe.Prefabs, v => _cpe.Prefabs = v), ("Paths", () => _cpe.Paths, v => _cpe.Paths = v), ("Height", () => _cpe.Height, v => _cpe.Height = v),
            ("Splat", () => _cpe.Splat, v => _cpe.Splat = v), ("Biome", () => _cpe.Biome, v => _cpe.Biome = v), ("Alpha", () => _cpe.Alpha, v => _cpe.Alpha = v), ("Topology", () => _cpe.Topo, v => _cpe.Topo = v),
        };
        foreach (var (n, g, set) in L) { var cb = new CheckBox { Text = n, ButtonPressed = g() }; cb.Toggled += v => set(v); lf.AddChild(cb); _cpeLayerBoxes.Add(cb); }
        _cpeInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(340, 0), Modulate = new Color(0.75f, 0.9f, 1f) };
        vb.AddChild(_cpeInfo);
        var sb2 = new HBoxContainer(); sb2.AddThemeConstantOverride("separation", 6); vb.AddChild(sb2);
        var save = B(sb2, "Save", "Write it back to its file (Save As for a new one)", () => CpeSaveUi(false));
        StartScreenBigButtonStyle(save, StartScreenAccent);
        B(sb2, "Save As…", "Save under a new name in the custom prefabs folder", () => CpeSaveUi(true));
        var cr = new HBoxContainer(); cr.AddThemeConstantOverride("separation", 6); vb.AddChild(cr);
        B(cr, "Open Another…", "Custom Prefab Editor: open a different one", CpeShowDialog);
        B(cr, "Close Editor", "Stop editing (the map stays open)", CpeEnd);
        MakeFloating(_cpePanel, "Custom Prefab Editor", 380, 0);
        var vs = GetViewport().GetVisibleRect().Size;
        _cpePanel.Position = new Vector2(Mathf.Max(8, vs.X - 410), 70);
        _cpePanel.Visible = true; _cpePanel.MoveToFront();
        if (_monumentBreakerMonDone != null && IsInstanceValid(_monumentBreakerMonDone)) _monumentBreakerMonDone.Visible = false;
        if (!_cpeTickOn) { _cpeTickOn = true; GetTree().ProcessFrame += CpeTick; }
        CpeRefresh();
    }

    void CpeEnd()
    {
        _cpe = null; _cpePicking = false; _cpePickPivot = false;
        if (_cpePanel != null && IsInstanceValid(_cpePanel)) _cpePanel.Visible = false;
        if (_cpeViz != null && IsInstanceValid(_cpeViz)) _cpeViz.Visible = false;
        if (_cpeTickOn) { _cpeTickOn = false; GetTree().ProcessFrame -= CpeTick; }
    }

    void CpeFitFromOutline()
    {
        var o = _cpe.Outline; if (o == null || o.Count == 0) return;
        _cpe.W = Mathf.Ceil(o.Max(p => Mathf.Abs(p.X)) * 2f); _cpe.D = Mathf.Ceil(o.Max(p => Mathf.Abs(p.Y)) * 2f);
    }

    void CpeCentreAnchor()
    {
        var poly = CpeRegionWorld(_cpe);
        var inside = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && CustomPrefabCreateInside(poly, i.Node.GlobalPosition.X, i.Node.GlobalPosition.Z)).ToList();
        if (inside.Count == 0) { _cpeInfo.Text = "No prefabs inside the region to centre on."; return; }
        float x = (inside.Min(i => i.Node.GlobalPosition.X) + inside.Max(i => i.Node.GlobalPosition.X)) * 0.5f, z = (inside.Min(i => i.Node.GlobalPosition.Z) + inside.Max(i => i.Node.GlobalPosition.Z)) * 0.5f;
        CustomPrefabCreateSnapPoint(ref x, ref z);
        _cpe.Anchor = new Vector2(x, z);
        CpeRefresh();
    }

    void CpeRefresh()
    {
        if (_cpe == null || _cpePanel == null || !IsInstanceValid(_cpePanel)) return;
        { float x = _cpe.Anchor.X, z = _cpe.Anchor.Y; CustomPrefabCreateSnapPoint(ref x, ref z); _cpe.Anchor = new Vector2(x, z); }   // on the terrain grid, as it is saved
        _cpeSync = true;
        _cpeTitle.Text = _cpe.File != null ? $"Editing {System.IO.Path.GetFileName(_cpe.File)}" : "New custom prefab (not saved yet)";
        _cpeAx.SetValueNoSignal(Math.Round(_cpe.Anchor.X, 2)); _cpeAz.SetValueNoSignal(Math.Round(-_cpe.Anchor.Y, 2));
        if (_cpe.Outline != null) CpeFitFromOutline();
        _cpeW.SetValueNoSignal(_cpe.W); _cpeD.SetValueNoSignal(_cpe.D);
        _cpeKeepOutline.ButtonPressed = _cpe.Outline != null; _cpeKeepOutline.Disabled = _cpe.Outline == null;
        CpePivotSync();
        _cpeSync = false;
        _cpeInfoMs = 0; _cpeVizSig = null;
    }

    // per frame while the editor is open: the overlay and the inside / outside count
    void CpeTick()
    {
        if (_cpe == null) return;
        if (_cpePanel == null || !IsInstanceValid(_cpePanel) || !_world_ok() || !ReferenceEquals(_world, _cpe.World)) { CpeEnd(); return; }
        ulong now = Time.GetTicksMsec();
        if (now >= _cpeInfoMs)
        {
            _cpeInfoMs = now + 500;
            var poly = CpeRegionWorld(_cpe);
            int inside = 0, outside = 0;
            foreach (var i in instances)
            {
                if (!InstAlive(i) || !i.Node.IsInsideTree()) continue;
                if (CustomPrefabCreateInside(poly, i.Node.GlobalPosition.X, i.Node.GlobalPosition.Z)) inside++; else outside++;
            }
            _cpeInfo.Text = _cpePicking ? "Click the ground where the anchor goes (Esc cancels)."
                : _cpePickPivot ? "Click the ground where the rotation pivot goes (Esc cancels)."
                : $"{inside} prefabs inside the region{(outside > 0 ? $", {outside} outside (not saved)" : "")}. Region {_cpe.W:0} × {_cpe.D:0} m{(_cpe.Outline != null ? " (its own outline)" : "")}.{(_cpe.Pivot == 1 ? " Rotations turn about the anchor." : _cpe.Pivot == 2 ? " Rotations turn about the pink pivot." : "")}";
        }
        CpeDrawViz();
    }
    bool _world_ok() => _world != null && _heightRaw != null;

    void CpeDrawViz()
    {
        if (_cpeViz == null || !IsInstanceValid(_cpeViz))
        {
            _cpeVizMesh = new ImmediateMesh();
            _cpeViz = new MeshInstance3D { Name = "CustomPrefabEditorViz", Mesh = _cpeVizMesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha } };
            AddChild(_cpeViz);
        }
        _cpeViz.Visible = true;
        string sig = $"{_cpe.Anchor}|{_cpe.W}|{_cpe.D}|{_cpe.Outline?.Count}|{_undoTop}|{_cpePicking}|{_cpe.Pivot}|{_cpe.PivotPt}|{_cpe.PivotY}|{_cpePickPivot}";
        if (sig == _cpeVizSig) return;
        _cpeVizSig = sig;
        var m = _cpeVizMesh; m.ClearSurfaces();
        var pts = CpeRegionWorld(_cpe);
        m.SurfaceBegin(Mesh.PrimitiveType.LineStrip);
        m.SurfaceSetColor(new Color(0.35f, 0.9f, 1f, 0.95f));
        for (int i = 0; i <= pts.Count; i++)
        {
            var a = pts[i % pts.Count]; var b = pts[(i + 1) % pts.Count];
            if (i == pts.Count) { m.SurfaceAddVertex(new Vector3(a.X, SampleTerrain(a.X, a.Y) + 0.5f, a.Y)); break; }
            int n = Math.Clamp((int)(a.DistanceTo(b) / 2f), 1, 600);
            for (int k = 0; k < n; k++) { var p = a.Lerp(b, k / (float)n); m.SurfaceAddVertex(new Vector3(p.X, SampleTerrain(p.X, p.Y) + 0.5f, p.Y)); }
        }
        m.SurfaceEnd();
        // the anchor: a pin and a cross on the ground
        var c = _cpe.Anchor; float gy = SampleTerrain(c.X, c.Y);
        float s = Mathf.Clamp(Mathf.Max(_cpe.W, _cpe.D) * 0.04f, 2f, 20f);
        var col = _cpePicking ? new Color(1f, 0.95f, 0.3f) : new Color(1f, 0.6f, 0.2f);
        m.SurfaceBegin(Mesh.PrimitiveType.Lines);
        m.SurfaceSetColor(col);
        m.SurfaceAddVertex(new Vector3(c.X, gy, c.Y)); m.SurfaceAddVertex(new Vector3(c.X, gy + s * 3f, c.Y));
        m.SurfaceAddVertex(new Vector3(c.X - s, gy + 0.3f, c.Y)); m.SurfaceAddVertex(new Vector3(c.X + s, gy + 0.3f, c.Y));
        m.SurfaceAddVertex(new Vector3(c.X, gy + 0.3f, c.Y - s)); m.SurfaceAddVertex(new Vector3(c.X, gy + 0.3f, c.Y + s));
        // north tick (game +z) so the orientation is clear
        m.SurfaceAddVertex(new Vector3(c.X, gy + 0.3f, c.Y - s)); m.SurfaceAddVertex(new Vector3(c.X - s * 0.3f, gy + 0.3f, c.Y - s * 0.7f));
        m.SurfaceAddVertex(new Vector3(c.X, gy + 0.3f, c.Y - s)); m.SurfaceAddVertex(new Vector3(c.X + s * 0.3f, gy + 0.3f, c.Y - s * 0.7f));
        m.SurfaceEnd();
        CpePivotDraw(m, s);
    }

    // Main._UnhandledInput hook: picking the anchor on the map.
    bool CpeInput(InputEvent e)
    {
        if ((!_cpePicking && !_cpePickPivot) || _cpe == null) return false;
        if (e is InputEventKey k && k.Pressed && !k.Echo && k.Keycode == Key.Escape) { _cpePicking = false; _cpePickPivot = false; CpeRefresh(); return true; }
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && mb.Pressed && !_captured && _cam != null)
        {
            if (RayTerrain(_cam.ProjectRayOrigin(mb.Position), _cam.ProjectRayNormal(mb.Position), out var hit))
            {
                if (_cpePickPivot) { CpePivotSet(2, new Vector2(hit.X, hit.Z), float.NaN); _cpePickPivot = false; return true; }
                float x = hit.X, z = hit.Z; CustomPrefabCreateSnapPoint(ref x, ref z);
                _cpe.Anchor = new Vector2(x, z); _cpePicking = false; CpeRefresh();
            }
            return true;
        }
        return false;
    }

    // ================================================================ saving
    void CpeSaveUi(bool asNew)
    {
        if (_cpe == null) return;
        if (asNew || _cpe.File == null)
        {
            AskName("Save custom prefab as", _cpe.Name ?? "my_prefab", n =>
            {
                string safe = CustomPrefabCreateSafeName(n);
                string target = CustomPrefabCreatePathFor(safe);
                void Do() { _cpe.Name = safe; _cpeName.Text = safe; CpeSaveTo(target); }
                if (System.IO.File.Exists(target)) CustomPrefabCreateConfirm($"{safe} already exists. Replace it?", Do); else Do();
            });
            return;
        }
        CpeSaveTo(_cpe.File);
    }

    public string CpeSaveTo(string target)
    {
        var s = _cpe;
        if (s == null) return "FAIL no session";
        var o = new CustomPrefabCopyOptions { Prefabs = s.Prefabs, Height = s.Height, Splat = s.Splat, Biome = s.Biome, Alpha = s.Alpha, Topo = s.Topo, Paths = s.Paths };
        // saved under a temporary name in the custom prefabs folder, then moved to the target (any folder) with its sidecars
        string tmpName = "_editor_tmp_" + System.Diagnostics.Process.GetCurrentProcess().Id;
        string tmp = CustomPrefabCreateSave(tmpName, CpeRegionWorld(s), null, o, out var msg, s.Anchor);
        if (tmp == null) { Notify("Custom Prefab Editor: " + msg, LogError); _cpeInfo.Text = msg; return "FAIL " + msg; }
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target));
            foreach (var ext in CustomPrefabCreateSideExt) { try { if (System.IO.File.Exists(target + ext)) System.IO.File.Delete(target + ext); } catch { } }
            System.IO.File.Copy(tmp, target, true);
            foreach (var ext in CustomPrefabCreateSideExt) if (System.IO.File.Exists(tmp + ext)) System.IO.File.Copy(tmp + ext, target + ext, true);
        }
        catch (Exception e) { Notify("Custom Prefab Editor: save failed: " + e.Message, LogError); return "FAIL " + e.Message; }
        finally
        {
            try { System.IO.File.Delete(tmp); } catch { }
            foreach (var ext in CustomPrefabCreateSideExt) { try { if (System.IO.File.Exists(tmp + ext)) System.IO.File.Delete(tmp + ext); } catch { } }
        }
        s.File = target.Replace('\\', '/');
        UnsavedSaved();   // UnsavedChanges.cs
        CpeRefresh();
        RebuildPrefabTree(_search?.Text ?? "");   // library ▸ Custom
        Notify($"Saved {System.IO.Path.GetFileName(target)}", LogNotice, null, true);
        GD.Print($"[cpe] saved {target} anchor=({s.Anchor.X:F2},{-s.Anchor.Y:F2}) region={s.W:0}x{s.D:0}{(s.Outline != null ? " outline" : "")}");
        return "ok " + target;
    }
}
