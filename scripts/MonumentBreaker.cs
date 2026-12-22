using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Start screen ▸ Monument Breaker: pick a game monument (searchable list, map icons as thumbnails), it is placed in the
// middle of a new blank 1000 m map with its terrain stamps (height, splat, biome, alpha, topology, water: Apply Prefab
// Terrain), its Prevent Building colliders become prevent_building_monument_cube / _sphere volumes, a monument marker is
// added, and it is broken into its parts (Break Prefab into Parts). A panel then points to Create Custom Prefab (draw a
// region: keeps the terrain) and Save Selection as Custom Prefab.
public partial class Main
{
    const string MonumentBreakerPbCube = "assets/bundled/prefabs/modding/volumes_and_triggers/prevent_building_monument_cube.prefab";
    const string MonumentBreakerPbSphere = "assets/bundled/prefabs/modding/volumes_and_triggers/prevent_building_monument_sphere.prefab";
    List<(string path, string name)> _monumentBreakerMons;
    ItemList _monumentBreakerMonList; LineEdit _monumentBreakerMonSearch; Label _monumentBreakerMonInfo;
    readonly Queue<int> _monumentBreakerMonIconQ = new();
    readonly HashSet<string> _monumentBreakerMonIconDone = new();
    CheckBox _monumentBreakerMonTerrain, _terrainSetupMonVol, _terrainSetupMonMarker; SpinBox _monumentBreakerMonGround;
    PanelContainer _monumentBreakerMonDone; bool _monumentBreakerMonTickOn;

    static string MonumentBreakerPretty(string path)
    {
        var n = System.IO.Path.GetFileNameWithoutExtension(path).Replace('_', ' ');
        return n.Length > 0 ? char.ToUpperInvariant(n[0]) + n[1..] : n;
    }

    List<(string path, string name)> MonumentBreakerMonuments()
    {
        if (_monumentBreakerMons != null) return _monumentBreakerMons;
        var paths = pool?.Paths?.Where(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) && p.Contains("/autospawn/monument/", StringComparison.OrdinalIgnoreCase)).Distinct().ToList() ?? new List<string>();
        _monumentBreakerMons = paths.Select(p => (p, MonumentBreakerPretty(p))).OrderBy(t => t.Item2, StringComparer.OrdinalIgnoreCase).ToList();
        return _monumentBreakerMons;
    }

    void MonumentBreakerMonStart()
    {
        var mons = MonumentBreakerMonuments();
        if (mons.Count == 0) { ShowStartMenu("No monuments found: set the Rust client folder first (Set Client Folder…)."); return; }
        var (win, body, btns) = TerrainSetupDialog("S35Mon", "Monument Breaker", 860);
        body.AddChild(new Label { Text = "Pick a monument. It is placed in the middle of a new blank 1000 m map with the ground it brings (height, textures, biome, topology, holes, water) and broken into its parts, ready to change and save as your own custom prefab or monument.", AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Modulate = new Color(1, 1, 1, 0.7f) });
        _monumentBreakerMonSearch = new LineEdit { PlaceholderText = "Search monuments (name or folder)…", ClearButtonEnabled = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 36) };
        body.AddChild(_monumentBreakerMonSearch);
        _monumentBreakerMonList = new ItemList { CustomMinimumSize = new Vector2(0, 260), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill, MaxColumns = 0, IconMode = ItemList.IconModeEnum.Top, FixedIconSize = new Vector2I(56, 56), FixedColumnWidth = 150, SameColumnWidth = true, MaxTextLines = 2, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        body.AddChild(_monumentBreakerMonList);
        _monumentBreakerMonInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Modulate = new Color(0.75f, 0.9f, 1f) };
        body.AddChild(_monumentBreakerMonInfo);
        var opts = new HFlowContainer(); opts.AddThemeConstantOverride("h_separation", 14);
        _monumentBreakerMonTerrain = new CheckBox { Text = "Its ground (terrain stamps)", ButtonPressed = true, TooltipText = "Height, textures, biome, topology, holes and water the monument brings in the game" };
        _terrainSetupMonVol = new CheckBox { Text = "No-building volumes", ButtonPressed = true, TooltipText = "The monument's Prevent Building colliders as prevent_building_monument volumes" };
        _terrainSetupMonMarker = new CheckBox { Text = "Map marker", ButtonPressed = true, TooltipText = "A monument marker with the monument's name (shown on the game map)" };
        opts.AddChild(_monumentBreakerMonTerrain); opts.AddChild(_terrainSetupMonVol); opts.AddChild(_terrainSetupMonMarker);
        var gr = new HBoxContainer(); gr.AddChild(new Label { Text = "Ground height" });
        _monumentBreakerMonGround = new SpinBox { MinValue = 0, MaxValue = 200, Value = 20, Suffix = "m", TooltipText = "Height of the blank map; coastal monuments sit at this height above the sea" };
        gr.AddChild(_monumentBreakerMonGround); opts.AddChild(gr);
        body.AddChild(opts);
        StartScreenBtn(btns, "Cancel", () => win.Visible = false);
        var go = StartScreenBtn(btns, "Break onto a New Map", () => MonumentBreakerMonGoSelected(win), true);
        _monumentBreakerMonList.ItemActivated += _ => MonumentBreakerMonGoSelected(win);
        _monumentBreakerMonList.ItemSelected += i => { var p = (string)_monumentBreakerMonList.GetItemMetadata((int)i); _monumentBreakerMonInfo.Text = p; };
        _monumentBreakerMonSearch.TextChanged += t => MonumentBreakerMonFill(t);
        _monumentBreakerMonSearch.TextSubmitted += _ => { if (_monumentBreakerMonList.ItemCount > 0) { if (!_monumentBreakerMonList.IsAnythingSelected()) _monumentBreakerMonList.Select(0); MonumentBreakerMonGoSelected(win); } };
        MonumentBreakerMonFill("");
        win.Visible = true;
        _monumentBreakerMonSearch.CallDeferred(Control.MethodName.GrabFocus);
        if (!_monumentBreakerMonTickOn) { _monumentBreakerMonTickOn = true; GetTree().ProcessFrame += MonumentBreakerMonIconTick; }
        StartOpenMsg($"monument list: {mons.Count}");
    }

    readonly Dictionary<string, Texture2D> _monumentBreakerMonIcons = new();
    void MonumentBreakerMonFill(string filter)
    {
        _monumentBreakerMonList.Clear(); _monumentBreakerMonIconQ.Clear();
        var words = (filter ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var (path, name) in MonumentBreakerMonuments())
        {
            string hay = (name + " " + path).ToLowerInvariant();
            if (!words.All(hay.Contains)) continue;
            int i = _monumentBreakerMonList.AddItem(name, _monumentBreakerMonIcons.TryGetValue(path, out var ic) ? ic : MonumentBreakerCatIcon(path));
            _monumentBreakerMonList.SetItemMetadata(i, path);
            _monumentBreakerMonList.SetItemTooltip(i, path);
            if (!_monumentBreakerMonIconDone.Contains(path)) _monumentBreakerMonIconQ.Enqueue(i);
        }
        if (_monumentBreakerMonList.ItemCount > 0) _monumentBreakerMonList.Select(0);
        if (_monumentBreakerMonInfo != null) _monumentBreakerMonInfo.Text = _monumentBreakerMonList.ItemCount == 0 ? "No monument matches." : $"{_monumentBreakerMonList.ItemCount} monuments";
    }

    // Map icons are read from the bundles, two per frame while the list is open.
    void MonumentBreakerMonIconTick()
    {
        if (_monumentBreakerMonList == null || !IsInstanceValid(_monumentBreakerMonList) || !_monumentBreakerMonList.IsVisibleInTree()) { GetTree().ProcessFrame -= MonumentBreakerMonIconTick; _monumentBreakerMonTickOn = false; return; }
        for (int k = 0; k < 2 && _monumentBreakerMonIconQ.Count > 0; k++)
        {
            int i = _monumentBreakerMonIconQ.Dequeue();
            if (i >= _monumentBreakerMonList.ItemCount) continue;
            var path = (string)_monumentBreakerMonList.GetItemMetadata(i);
            if (!_monumentBreakerMonIconDone.Add(path)) { if (_monumentBreakerMonIcons.TryGetValue(path, out var c)) _monumentBreakerMonList.SetItemIcon(i, c); continue; }
            var t = MonumentIcon(path);   // MonumentMap.cs: the game map icon
            string nice = null; try { nice = MonumentMapName(path); } catch { }
            if (t != null) { _monumentBreakerMonIcons[path] = t; _monumentBreakerMonList.SetItemIcon(i, t); }
            if (!string.IsNullOrEmpty(nice)) _monumentBreakerMonList.SetItemText(i, nice);
        }
    }

    // The game ships no map icons for most monuments: a drawn icon per monument folder instead (game icon when there is one).
    readonly Dictionary<string, Texture2D> _monumentBreakerCatIcons = new();
    Texture2D MonumentBreakerCatIcon(string path)
    {
        var parts = path.Split('/');
        string cat = parts.Length >= 2 ? parts[^2].ToLowerInvariant() : "";
        if (_monumentBreakerCatIcons.TryGetValue(cat, out var t)) return t;
        const int N = 56;
        var img = Image.CreateEmpty(N, N, false, Image.Format.Rgba8);
        int hash = 0; foreach (char ch in cat) hash = hash * 31 + ch;
        var bg = Color.FromHsv(((hash & 0xffff) * 0.618034f) % 1f, 0.45f, 0.42f);
        var fg = new Color(0.93f, 0.95f, 0.98f); var sea = new Color(0.25f, 0.5f, 0.8f); var dark = new Color(0.1f, 0.1f, 0.12f);
        for (int y = 0; y < N; y++) for (int x = 0; x < N; x++)
        {
            int dx = Math.Max(0, Math.Max(6 - x, x - (N - 7))), dy = Math.Max(0, Math.Max(6 - y, y - (N - 7)));
            if (dx * dx + dy * dy <= 36) img.SetPixel(x, y, bg);
        }
        void R(int x, int y, int w, int h, Color c) => img.FillRect(new Rect2I(x, y, w, h), c);
        void Tri(int cx, int top, int bottom, int half, Color c) { for (int y = top; y <= bottom; y++) { int hw = half * (y - top) / Math.Max(1, bottom - top); R(cx - hw, y, 2 * hw + 1, 1, c); } }
        void Disc(int cx, int cy, int r, Color c) { for (int y = -r; y <= r; y++) for (int x = -r; x <= r; x++) if (x * x + y * y <= r * r) img.SetPixel(cx + x, cy + y, c); }
        switch (cat)
        {
            case "harbor": case "fishing_village": case "ferry_terminal": R(6, 40, 44, 10, sea); R(12, 26, 18, 14, fg); R(36, 10, 3, 30, fg); R(26, 10, 22, 3, fg); break;
            case "offshore": R(6, 38, 44, 12, sea); R(14, 22, 28, 6, fg); R(16, 28, 3, 14, fg); R(37, 28, 3, 14, fg); R(30, 10, 3, 12, fg); break;
            case "lighthouse": R(6, 42, 44, 8, sea); R(24, 14, 8, 28, fg); R(22, 10, 12, 5, new Color(1f, 0.85f, 0.4f)); break;
            case "cave": Disc(28, 34, 16, dark); R(6, 34, 44, 16, bg); Disc(28, 34, 9, new Color(0.02f, 0.02f, 0.03f)); R(12, 34, 32, 10, bg); break;
            case "swamp": case "jungle": case "jungle_ruins": Disc(28, 22, 13, new Color(0.45f, 0.8f, 0.45f)); R(26, 30, 4, 16, fg); break;
            case "military_bases": case "arctic_bases": case "desert_military_base": Tri(28, 14, 40, 18, fg); R(24, 30, 8, 10, bg); break;
            case "large": R(8, 22, 40, 24, fg); R(14, 10, 6, 12, fg); R(32, 16, 6, 6, fg); break;
            case "medium": R(8, 26, 18, 20, fg); R(30, 18, 18, 28, fg); break;
            case "roadside": R(6, 42, 44, 6, dark); R(14, 22, 26, 18, fg); break;
            case "ice_lakes": Disc(28, 30, 15, new Color(0.75f, 0.9f, 1f)); break;
            default: R(16, 22, 24, 22, fg); Tri(28, 12, 22, 14, fg); break;
        }
        return _monumentBreakerCatIcons[cat] = ImageTexture.CreateFromImage(img);
    }

    void MonumentBreakerMonGoSelected(PanelContainer win)
    {
        var sel = _monumentBreakerMonList.GetSelectedItems();
        if (sel.Length == 0) { _monumentBreakerMonInfo.Text = "Pick a monument first."; return; }
        string path = (string)_monumentBreakerMonList.GetItemMetadata(sel[0]);
        win.Visible = false;
        _ = MonumentBreakerMonGo(path, _monumentBreakerMonTerrain.ButtonPressed, _terrainSetupMonVol.ButtonPressed, _terrainSetupMonMarker.ButtonPressed, (float)_monumentBreakerMonGround.Value);
    }

    public string MonumentBreakerMonResult = "";
    public async Task<string> MonumentBreakerMonGo(string path, bool terrain, bool volumes, bool marker, float ground)
    {
        MonumentBreakerMonResult = "running";
        string name = MonumentMapName(path) ?? MonumentBreakerPretty(path);
        if (!await AskUnsavedAsync("New map")) return MonumentBreakerMonResult = "cancelled";
        if (!await StartScreenBlank(1000, ground, $"Creating a 1000 m map for {name}…")) return MonumentBreakerMonResult = "FAIL no map";
        var go = ResolveDataGo(path);
        if (go == null) { Notify($"Monument Breaker: {path} can't be read from the game files.", LogError); return MonumentBreakerMonResult = "FAIL unresolved " + path; }
        var at = new Vector3(0, SampleTerrain(0, 0), 0);
        var node = PlacePrefab(go, path, at, 0f);
        if (node == null) return MonumentBreakerMonResult = "FAIL place";
        world.AddChild(node);
        var ins = new Inst { Node = node, Id = pool.TryGetId(path) ?? 0, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
        instances.Add(ins); _newPlacements.Add(path);
        var placeOp = new PlaceOp(this, ins, world);
        Push(placeOp);
        FocusEntity(at, 120f);
        short centre0 = _heightRaw[_heightRes / 2 * _heightRes + _heightRes / 2];
        // 1) terrain stamps (merged into the place undo step)
        if (terrain)
        {
            await ApplyPrefabTerrainAsync(new List<Inst> { ins }, placeOp, PftAll, false);   // PrefabTerrain.cs
            for (int k = 0; k < 600 && _pftBusy; k++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        bool stamped = _heightRaw[_heightRes / 2 * _heightRes + _heightRes / 2] != centre0;
        // 2) prevent-building colliders of the monument, in world space, before the break removes it
        var vols = new List<(bool sphere, Transform3D xf)>();
        if (volumes)
            foreach (var s in _volSpecs)
            {
                if (!s.Enabled || s.Layer != 29 || s.Host == null || !IsInstanceValid(s.Host) || (s.Kind != 0 && s.Kind != 1)) continue;
                if (!(s.Host == node || node.IsAncestorOf(s.Host))) continue;
                vols.Add((s.Kind == 1, s.Host.GlobalTransform * new Transform3D(Basis.Identity.Scaled(s.Size), s.Center)));
            }
        // 3) break into parts (progress window for big ones; may ask about unmatched meshes)
        Select(ins);
        int undoBefore = _undoTop;
        BreakSelectedPrefabUi(false);   // PrefabBreakUi.cs
        int idle = 0;
        for (int k = 0; k < 200000 && !ins.Deleted; k++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            bool waiting = BusyActive || (_breakDlg != null && IsInstanceValid(_breakDlg) && _breakDlg.Visible);
            idle = waiting ? 0 : idle + 1;
            if (idle > 120) break;
        }
        var parts = ins.Deleted ? instances.Where(i => InstAlive(i) && i.GroupId != 0 && i.GroupId == (_selected?.GroupId ?? -1)).ToList() : new List<Inst>();
        // 4) volumes + marker (one undo step), skipping volumes the break already placed
        var added = new List<Inst>();
        Inst Add(string p, Transform3D xf)
        {
            var g = ResolveDataGo(p);
            var n = g == null ? null : PlacePrefabXf(g, p, xf);
            if (n == null) return null;
            world.AddChild(n);
            var ni = new Inst { Node = n, Id = pool.TryGetId(p) ?? 0, MapIndex = -1, IsNew = true, NewPath = p, Modified = true };
            instances.Add(ni); _newPlacements.Add(p); added.Add(ni);
            return ni;
        }
        var unitBox = VolumePrefabShapes(MonumentBreakerPbCube).FirstOrDefault().xf.Basis.Scale; var unitSph = VolumePrefabShapes(MonumentBreakerPbSphere).FirstOrDefault().xf.Basis.Scale;
        int volN = 0;
        foreach (var (sphere, xf) in vols)
        {
            var c = xf.Origin;
            if (parts.Any(p => (PathOf(p) ?? "").Contains("prevent_building") && p.Node.GlobalPosition.DistanceTo(c) < 1f)) continue;
            var unit = sphere ? unitSph : unitBox;
            var sc = xf.Basis.Scale;
            var b = xf.Basis.Orthonormalized().ScaledLocal(new Vector3(sc.X / Mathf.Max(0.01f, unit.X), sc.Y / Mathf.Max(0.01f, unit.Y), sc.Z / Mathf.Max(0.01f, unit.Z)));
            if (Add(sphere ? MonumentBreakerPbSphere : MonumentBreakerPbCube, new Transform3D(b, c)) != null) volN++;
        }
        Inst mk = marker ? Add(MonumentMarkerPath, new Transform3D(Basis.Identity, at + new Vector3(0, 2f, 0))) : null;
        if (mk != null) WriteMarkerName(mk, name);   // MonumentMap.cs: the marker's name is its category
        if (added.Count > 0) Push(new ScatterOp(this, added, world));
        if (parts.Count > 0) { Select(parts[0]); }
        MonumentBreakerMonResult = (ins.Deleted && parts.Count > 1 ? "ok" : "FAIL") + $" {name}: parts={parts.Count} stamped={stamped} volumes={volN}/{vols.Count} marker={(mk != null)} undo={_undoTop - undoBefore} unitSphere={unitSph.X:F2} unitBox={unitBox.X:F2} volSizes=[{string.Join(",", vols.Select(v => v.xf.Basis.Scale.X.ToString("F1")))}]";
        StartOpenMsg("monument: " + MonumentBreakerMonResult);
        MonumentBreakerMonDonePanel(name, parts.Count, ins.Deleted, stamped, volN);
        return MonumentBreakerMonResult;
    }

    void MonumentBreakerMonDonePanel(string name, int parts, bool broken, bool stamped, int vols)
    {
        FreeFloating(_monumentBreakerMonDone);   // WindowNames.cs
        _monumentBreakerMonDone = new PanelContainer { Name = "MonumentBreakerDone" };
        var vb = new VBoxContainer { CustomMinimumSize = new Vector2(380, 0) }; vb.AddThemeConstantOverride("separation", 6);
        _monumentBreakerMonDone.AddChild(vb);
        vb.AddChild(new Label
        {
            Text = broken ? $"{name} is broken into {parts} parts (grouped and selected){(stamped ? ", with its ground" : "")}{(vols > 0 ? $" and {vols} no-building volumes" : "")}.\n\nChange anything, then save it as your own:"
                          : $"{name} could not be broken into parts (it has no separate prefabs inside). It is placed as one prefab.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0),
        });
        Button B(string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, CustomMinimumSize = new Vector2(0, 36) }; b.Pressed += a; vb.AddChild(b); return b; }
        B("Create Custom Prefab (keeps the ground)…", "Tools ▸ Prefabs ▸ Create Custom Prefab: draw a region round the monument, name it and tick the terrain layers to keep", () => { if (_customPrefabCreateCcPanel == null || !_customPrefabCreateCcPanel.Visible) ToggleCustomCreate(); });
        B("Edit in Custom Prefab Editor", "Anchor, region and every terrain layer, saved as one custom prefab you can open again", () => CpeFromCurrentMap(name, Vector2.Zero));   // CustomPrefabEditor.cs
        B("Save Selection as Custom Prefab…", "Tools ▸ Prefabs ▸ Save Selection as Custom Prefab (Insert): the parts only", SaveSelectionAsCustomPrefab);
        B("Save Map As…", "Keep this map as a .map file", () => OnMenuFile(8));
        var close = new Button { Text = "Close", CustomMinimumSize = new Vector2(0, 32) }; close.Pressed += () => _monumentBreakerMonDone.Visible = false; vb.AddChild(close);
        MakeFloating(_monumentBreakerMonDone, "Monument Breaker", 400, 0);
        var vs = GetViewport().GetVisibleRect().Size;
        _monumentBreakerMonDone.Position = new Vector2(Mathf.Max(8, vs.X - 430), 70);
        _monumentBreakerMonDone.Visible = true; _monumentBreakerMonDone.MoveToFront();
    }
}
