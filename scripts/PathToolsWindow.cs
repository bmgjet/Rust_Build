using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Path Tools window (Tools ▸ Path Tools / toolbar "Paths"): a fixed header (type, create / draw / delete,
// status) over tabs — Nodes, Properties, Terrain (apply + place along path), APC (interest nodes = Bradley spawn and
// investigate points), Cargo (cargo ship path + generator). Every tab scrolls inside a fixed height, so the window fits
// 768 px tall screens. Buttons never take keyboard focus (Enter / Delete / Ctrl+A keep reaching the path editor).
// The old single-column window grew to ~1400 px and its scroll wrapper swallowed every click on its buttons.
public partial class Main
{
    TabContainer _ppTabs; Label _ppHint, _apcInfo, _cargoInfo; Button _ppDraw, _apcDup, _apcSnap, _cargoMake, _cargoSea;
    OptionButton _cargoMode; SpinBox _cargoShore, _cargoIter; string _ppSig;
    readonly Dictionary<string, Control> _ppCtl = new();
    static readonly string[] PathTypeLabels = { "Road", "River", "Rail", "Powerline", "Cargo ship (ocean)", "APC (Bradley)", "Trail (dirt, no mesh)", "CH47 (Chinook)", "NPC Patrol (scientists)" };
    const float ApcInterestMaxDist = 10f;

    T PP<T>(string name, T c) where T : Control
    {
        c.Name = name; _ppCtl[name] = c;
        if (c is BaseButton b) b.FocusMode = Control.FocusModeEnum.None;
        if (c is OptionButton) c.FocusMode = Control.FocusModeEnum.None;
        if (c is SpinBox sb) { var le = sb.GetLineEdit(); le.TextSubmitted += _ => le.ReleaseFocus(); }
        return c;
    }
    Button PPBtn(Container row, string name, string text, string tip, System.Action a)
    {
        var b = PP(name, new Button { Text = text, TooltipText = tip, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        b.AddThemeFontSizeOverride("font_size", 13);
        b.Pressed += a; row.AddChild(b); return b;
    }
    static Label PPLabel(string text, float size = 12f, Color? col = null)
    {
        var l = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(330, 0) };
        l.AddThemeFontSizeOverride("font_size", (int)size);
        if (col.HasValue) l.Modulate = col.Value;
        return l;
    }
    static Label PPSmall(string t) { var l = new Label { Text = t }; l.AddThemeFontSizeOverride("font_size", 12); return l; }
    static HBoxContainer PPRow(VBoxContainer parent) { var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 4); parent.AddChild(r); return r; }

    void BuildPathPanel2()
    {
        _pathPanel = new PanelContainer { Name = "PathPanel", Position = new Vector2(600, 64), CustomMinimumSize = new Vector2(372, 0), Visible = false };
        var root = new VBoxContainer(); root.AddThemeConstantOverride("separation", 4);
        _pathPanel.AddChild(root);
        _pathWin = MakeFloating(_pathPanel, "Path Tools", 372, 520);
        _pedBox = root;
        // ---- header
        var tr = PPRow(root);
        tr.AddChild(new Label { Text = "Type" });
        _pathTypeOpt = PP("PathType", new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Path type for Create at View / Draw New (follows the selected path)" });
        foreach (var tl in PathTypeLabels) _pathTypeOpt.AddItem(tl);
        _pathTypeOpt.Selected = _newPathTypeIx;
        _pathTypeOpt.ItemSelected += i => { SetPathType((int)i); PPShowTypeTab(); };
        tr.AddChild(_pathTypeOpt);
        var br = PPRow(root);
        PPBtn(br, "CreateAtView", "New at View", "Create New Path at the screen centre: 3 nodes 25 m apart (APC: 10 m square + interest node; cargo: square loop 50 m inside the map edge)", () => PathEdCreateAtView());
        _ppDraw = PPBtn(br, "DrawNew", "Draw New", "Click the terrain to place nodes, then Enter (or this button) to finish, Esc to cancel", () => { if (_newPathMode) FinishNewPath(); else StartNewPath(); });
        PPBtn(br, "DeletePath", "Delete", "Delete the selected path (undoable)", () => DeleteSelectedPath());
        _pathStatus = PPLabel("no path selected", 13f);
        root.AddChild(_pathStatus);
        _ppHint = PPLabel("", 11f, new Color(0.75f, 0.8f, 0.88f));
        root.AddChild(_ppHint);
        _pedMsg = _pathTerrainEditMsg = PPLabel("", 11f, new Color(0.7f, 0.85f, 1f));
        root.AddChild(_pedMsg);
        // ---- tabs
        _ppTabs = PP("PathTabs", new TabContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill });
        _ppTabs.FocusMode = Control.FocusModeEnum.None;
        _ppTabs.AddThemeFontSizeOverride("font_size", 13);
        root.AddChild(_ppTabs);
        float vh = GetViewport().GetVisibleRect().Size.Y;
        float tabH = Mathf.Clamp(vh - 330f, 200f, 360f);
        VBoxContainer Tab(string title)
        {
            var sc = new ScrollContainer { Name = title, CustomMinimumSize = new Vector2(0, tabH), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
            var v = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            v.AddThemeConstantOverride("separation", 4);
            sc.AddChild(v); _ppTabs.AddChild(sc);
            return v;
        }
        BuildPPNodes(Tab("Nodes"));
        BuildPPProps(Tab("Settings"));
        BuildPPTerrain(Tab("Terrain"));
        BuildPPApc(Tab("APC"));
        BuildPPCargo(Tab("Cargo"));
        BuildPPRiver(Tab("River"));   // PathRiver.cs
        BuildPPCh(Tab("CH47"));   // Ch47Route.cs
        BuildPPNpc(Tab("NPC"));   // NpcPatrols.cs
        var t = new Godot.Timer { WaitTime = 0.1, Autostart = true, OneShot = false };
        t.Timeout += PathTerrainEditPoll;
        root.AddChild(t);
        RefreshPathTools2();
        PedRefreshPanel(true);
        PathPanel2Refresh(true);
        UpdatePathStatus();
    }

    void BuildPPNodes(VBoxContainer v)
    {
        _pathTerrainEditBox = v;
        _pedInfo = PPLabel("", 12f);
        v.AddChild(_pedInfo);
        var r1 = PPRow(v);
        PPBtn(r1, "SelectAll", "Select All", "Select every node (Ctrl+A)", () => PathEdSelectAll());
        _pathTerrainEditNeedPath.Add(PPBtn(r1, "InsertAfter", "Insert After", "Insert a node after the selected one (midpoint to the next node)", () => PathInsertNode()));
        _pathTerrainEditNeedPath.Add(PPBtn(r1, "DeleteNode", "Delete Nodes", "Delete the selected node(s) (Delete key); a path keeps at least 2", () => PathEdDelete()));
        var r2 = PPRow(v);
        r2.AddChild(new Label { Text = "Node" });
        _pathTerrainEditNodeSpin = PP("NodeSpin", new SpinBox { MinValue = -1, MaxValue = -1, Step = 1, Value = -1, CustomMinimumSize = new Vector2(80, 0), TooltipText = "Selected node (or click a yellow handle). -1 = none." });
        _pathTerrainEditNodeSpin.ValueChanged += (double val) => { if (_pathTerrainEditSync || _selPath == null) return; _selNode = System.Math.Clamp((int)val, -1, _selPath.Data.nodes.Length - 1); _pathTerrainEditLastSel = _selNode; UpdatePt2NodeMark(); };
        r2.AddChild(_pathTerrainEditNodeSpin);
        _pathTerrainEditNeedNormal.Add(PPBtn(r2, "Split", "Split Here", "Split the path into two at the selected (interior) node", () => PathSplitAtNode()));
        _pathTerrainEditNeedPath.Add(PPBtn(r2, "Reverse", "Reverse", "Reverse the node order (start/end flags swap)", () => PathReverse()));
        var r3 = PPRow(v);
        _pathTerrainEditNeedPath.Add(PPBtn(r3, "SnapTerrain", "Snap to Terrain", "Set the selected nodes' height (all nodes when ≤ 1 is selected) to the terrain", () => PathEdSnapToTerrain()));
        _pathTerrainEditNeedPath.Add(PPBtn(r3, "Resample", "Resample 7.5 m", "Standard node spacing: split every segment into ≤ 7.5 m steps", () => PathEdResample()));
        _pathTerrainEditNeedPath.Add(PPBtn(r3, "Smooth", "Smooth", "Average the selected nodes (or all interior nodes) with their neighbours", () => PathEdSmooth()));
        var r4 = PPRow(v);
        var num = PP("NodeNumbers", new CheckBox { Text = "Node numbers", ButtonPressed = _pedShowNumbers }); num.Toggled += on => _pedShowNumbers = on; r4.AddChild(num);
        var pick = PP("PrecisePick", new CheckBox { Text = "Precise pick", ButtonPressed = _pedPrecisePick, TooltipText = "Pick paths by their drawn line (off: by bounding box)" }); pick.Toggled += on => _pedPrecisePick = on; r4.AddChild(pick);
        BuildPPRailSnap(v);   // PathRailSnap.cs
        v.AddChild(PPLabel("Click a node: select + drag · Shift+click: add/remove · Ctrl+A: all · arrows: move along X/Y/Z · Ctrl+click terrain: add a node at the nearer end · Ctrl+click a node: insert before it · Delete: remove nodes · Esc: deselect", 11f, new Color(0.7f, 0.75f, 0.82f)));
    }

    void BuildPPProps(VBoxContainer v)
    {
        var r1 = PPRow(v);
        _pedSpline = PP("Spline", new CheckBox { Text = "Spline", TooltipText = "Cubic hermite curve through the nodes (off = straight segments)" });
        _pedSpline.Toggled += on => PedEdit("path spline", p => p.spline = on);
        _pedStart = PP("StartFlag", new CheckBox { Text = "Start", TooltipText = "Start connects (rails: the start is not snapped to the terrain)" });
        _pedStart.Toggled += on => PedEdit("path start flag", p => p.start = on);
        _pedEnd = PP("EndFlag", new CheckBox { Text = "End", TooltipText = "End connects (rails: the end is not snapped to the terrain)" });
        _pedEnd.Toggled += on => PedEdit("path end flag", p => p.end = on);
        _pedSiding = PP("Siding", new CheckBox { Text = "Siding", TooltipText = "Rail siding (hierarchy 2)" });
        _pedSiding.Toggled += on => PedEdit("rail siding", p => p.hierarchy = on ? 2 : 1);
        r1.AddChild(_pedSpline); r1.AddChild(_pedStart); r1.AddChild(_pedEnd); r1.AddChild(_pedSiding);
        var g = new GridContainer { Columns = 4 };
        g.AddThemeConstantOverride("h_separation", 4);
        v.AddChild(g);
        SpinBox Spin(string name, double min, double max, double step)
        {
            var l = new Label { Text = name }; l.AddThemeFontSizeOverride("font_size", 12); g.AddChild(l);
            var sb = PP("Prop" + name.Replace(" ", ""), new SpinBox { MinValue = min, MaxValue = max, Step = step, CustomMinimumSize = new Vector2(88, 0) });
            g.AddChild(sb); return sb;
        }
        _pathTerrainEditProps = new SpinBox[PathPropNames.Length];
        for (int f = 0; f < PathPropNames.Length; f++)
        {
            int ff = f;
            var sb = Spin(PathPropNames[f], PathPropMin[f], PathPropMax[f], PathPropStep[f]);
            sb.ValueChanged += (double val) => { if (!_pathTerrainEditSync) SetPathProp(_selPath, ff, (float)val); };
            _pathTerrainEditProps[f] = sb;
        }
        _pedRand = Spin("Random Scale", 0, 2, 0.05); _pedRand.ValueChanged += val => PedEdit("path random scale", p => p.randomScale = (float)val);
        _pedMeshOff = Spin("Mesh Offset", -10, 10, 0.05); _pedMeshOff.ValueChanged += val => PedEdit("path mesh offset", p => p.meshOffset = (float)val);
        _pedHier = Spin("Hierarchy", 0, 2, 1); _pedHier.ValueChanged += val => PedEdit("path hierarchy", p => p.hierarchy = (int)val);
        var sl = new Label { Text = "Splat" }; sl.AddThemeFontSizeOverride("font_size", 12); g.AddChild(sl);
        _pedSplatOpt = PP("Splat", new OptionButton());
        _pedSplatOpt.AddItem("default"); foreach (var s in SplatLayerNames) _pedSplatOpt.AddItem(s);
        _pedSplatOpt.ItemSelected += i => PedEdit("path splat", p => p.splat = i <= 0 ? 0 : 1 << (int)(i - 1));
        g.AddChild(_pedSplatOpt);
        var r2 = PPRow(v);
        r2.AddChild(new Label { Text = "Topology" });
        _pedTopoOpt = PP("Topology", new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        foreach (var (nm, _) in PedTopoPresets) _pedTopoOpt.AddItem(nm);
        _pedTopoOpt.ItemSelected += i => PedEdit("path topology", p => p.topology = PedTopoPresets[i].bits < 0 ? 0 : PedTopoPresets[i].bits);
        r2.AddChild(_pedTopoOpt);
        var wires = PP("PowerWires", new CheckBox { Text = "Powerline wires", ButtonPressed = _wiresOn, TooltipText = "Draw the wires between powerline poles like the game" });
        wires.Toggled += on => SetPowerWires(on);
        v.AddChild(wires);
        _pathTerrainEditInfo = PPLabel("", 11f, new Color(0.75f, 0.8f, 0.88f));
        v.AddChild(_pathTerrainEditInfo);
        PathSettingsBuild(v);   // PathSettings.cs: heading, tier, game defaults, header summary
    }

    void BuildPPTerrain(VBoxContainer v)
    {
        var r1 = PPRow(v);
        _pathTerrainEditH = PP("ApplyHeight", new CheckBox { Text = "Height", ButtonPressed = true, TooltipText = "Level the terrain bed (width + padding, fade, terrain offset)" });
        _pathTerrainEditS = PP("ApplySplat", new CheckBox { Text = "Splat", ButtonPressed = true, TooltipText = "Paint the path's splat (default Gravel for roads/rivers/rail)" });
        _pathTerrainEditT = PP("ApplyTopology", new CheckBox { Text = "Topology", ButtonPressed = true, TooltipText = "OR the path's topology bits (default Road/River/Rail)" });
        r1.AddChild(_pathTerrainEditH); r1.AddChild(_pathTerrainEditS); r1.AddChild(_pathTerrainEditT);
        var r2 = PPRow(v);
        _pathTerrainEditNodeY = PP("UseNodeY", new CheckBox { Text = "Use node heights", ButtonPressed = true, TooltipText = "On: bed follows the nodes' stored Y (Rust behaviour). Off: bed follows the terrain height under each node." });
        r2.AddChild(_pathTerrainEditNodeY);
        _pathTerrainEditNeedNormal.Add(PPBtn(r2, "ApplyTerrain", "Apply to Terrain", "Flatten + paint + topology along the selected path (one undo step)", () =>
        {
            string r = ApplyPathToTerrain(_selPath, _pathTerrainEditH.ButtonPressed, _pathTerrainEditS.ButtonPressed, _pathTerrainEditT.ButtonPressed, _pathTerrainEditNodeY.ButtonPressed);
            if (_pathTerrainEditMsg != null) _pathTerrainEditMsg.Text = r;
        }));
        v.AddChild(new HSeparator());
        v.AddChild(PPLabel("Place the armed prefab (pick one in the prefab list first) along the selected path:", 12f));
        var g = new GridContainer { Columns = 4 };
        v.AddChild(g);
        SpinBox Spin(string name, double min, double max, double step, double val)
        {
            var l = new Label { Text = name }; l.AddThemeFontSizeOverride("font_size", 12); g.AddChild(l);
            var sb = PP("Place" + name.Replace(" ", "").Replace("±", ""), new SpinBox { MinValue = min, MaxValue = max, Step = step, Value = val, CustomMinimumSize = new Vector2(88, 0) });
            g.AddChild(sb); return sb;
        }
        _pathPlaceSpacing = Spin("Spacing", 0.5, 200, 0.5, 8);
        _pathPlaceOffset = Spin("Offset", -50, 50, 0.5, 0);
        _pathPlaceScaleMin = Spin("Scale min", 0.05, 20, 0.05, 1);
        _pathPlaceScaleMax = Spin("Scale max", 0.05, 20, 0.05, 1);
        _pathPlaceJitter = Spin("Yaw ±", 0, 180, 1, 0);
        var r3 = PPRow(v);
        _pathPlaceFace = PP("PlaceFace", new CheckButton { Text = "Face along path", ButtonPressed = true });
        r3.AddChild(_pathPlaceFace);
        PPBtn(r3, "PlaceAlong", "Place Along Path", "Stamp the armed prefab every Spacing metres (one undo step)", () => { int n = PlaceAlongPath(); PedMsg(n > 0 ? $"placed {n} prefab(s) along '{_selPath?.Data?.name}'" : _selPath == null ? "select a path first" : _placeGo == null ? "arm a prefab in the prefab list first" : "nothing placed"); });
    }

    void BuildPPApc(VBoxContainer v)
    {
        v.AddChild(PPLabel("APC (Bradley) routes: the APC spawns at a random interest node, drives the route and stops to investigate interest nodes. Every route needs at least one interest node, within 10 m of the route. Select a route (click it), then add / drag interest nodes (purple spheres; red = too far from the route).", 11f, new Color(0.75f, 0.8f, 0.88f)));
        _apcInfo = PPLabel("", 12f);
        v.AddChild(_apcInfo);
        var r1 = PPRow(v);
        PPBtn(r1, "ApcNew", "New Route", "Create: a 10 m square route + one interest node at the screen centre", () => PathEdCreateAtView("APC"));
        _pedIntAdd = PPBtn(r1, "ApcAddInterest", "Add Interest", "Add an interest node at the screen centre (on the terrain)", () => PathEdAddInterest());
        var r2 = PPRow(v);
        _apcDup = PPBtn(r2, "ApcDupInterest", "Duplicate", "Copy the selected interest node (3 m beside it)", () => PathEdDupInterest());
        _apcSnap = PPBtn(r2, "ApcSnapInterest", "To Route", "Move the selected interest node onto the nearest point of the route", () => PathEdSnapInterest());
        _pedIntDel = PPBtn(r2, "ApcDelInterest", "Delete", "Delete the selected interest node", () => PedDeleteInterest());
        v.AddChild(PPLabel("Route nodes edit like any path (Ctrl+click terrain adds, drag moves, Delete removes). Click an interest node to select it, drag it over the terrain.", 11f, new Color(0.7f, 0.75f, 0.82f)));
    }

    void BuildPPCargo(VBoxContainer v)
    {
        v.AddChild(PPLabel("Cargo ship path: one closed loop the ship sails (it returns from the last node to node 0). Nodes sit at sea level (y = 0) and only move horizontally. Ctrl+click adds a node at the nearer end.", 11f, new Color(0.75f, 0.8f, 0.88f)));
        _cargoInfo = PPLabel("", 12f);
        v.AddChild(_cargoInfo);
        var r1 = PPRow(v);
        _cargoMake = PPBtn(r1, "CargoMake", "Create Path", "A square loop 50 m inside the map edge (selects the existing path when there is one)", () => { if (_oceanViz != null) { SelectPath(_oceanViz); PedMsg("selected the cargo ship path"); } else PathEdCreateAtView("Ocean"); });
        _cargoSea = PPBtn(r1, "CargoSeaLevel", "Sea Level", "Set every node of the cargo path to y = 0", () => PathEdCargoSeaLevel());
        v.AddChild(new HSeparator());
        v.AddChild(PPLabel("Generate new cargo ship path", 13f));
        var g = new GridContainer { Columns = 2 };
        v.AddChild(g);
        g.AddChild(PPSmall("Method"));
        _cargoMode = PP("CargoMode", new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, CustomMinimumSize = new Vector2(170, 0) });
        _cargoMode.AddItem("Game (server)"); _cargoMode.AddItem("Fast (corners)");
        _cargoMode.TooltipText = "Game: the server's own generator — a circle shrunk towards the island until 16 sphere casts hit land within the shore distance, then simplified. Fast: mapgenny height.cargofast, 4 corners just outside the map.";
        g.AddChild(_cargoMode);
        g.AddChild(PPSmall("Shore distance (m)"));
        _cargoShore = PP("CargoShore", new SpinBox { MinValue = 1, MaxValue = 2000, Step = 1, Value = 200, CustomMinimumSize = new Vector2(100, 0), TooltipText = "mapgenny height.cargoshore = minDistanceFromShore (the game uses 200): how far the sphere casts look for land" });
        g.AddChild(_cargoShore);
        g.AddChild(PPSmall("Max passes"));
        _cargoIter = PP("CargoIter", new SpinBox { MinValue = 100, MaxValue = 1000000, Step = 100, Value = 100000, CustomMinimumSize = new Vector2(100, 0), TooltipText = "ai.ocean_patrol_path_iterations (game default 100000): gives up when nodes still move after this many passes" });
        g.AddChild(_cargoIter);
        _cargoGen = PPBtn(PPRow(v), "CargoGenerate", "Generate new cargo ship path", "Replace the cargo ship path with a generated one (one undo step)", async () =>
        {
            PedMsg("generating the cargo ship path…");
            string r = await GenerateCargoPathAsync((float)_cargoShore.Value, _cargoMode.Selected == 1, (int)_cargoIter.Value);   // perf2: progress window
            if (!r.StartsWith("ok")) PedMsg(r.Replace("fail: ", ""));
        });
        BuildPPCargoAdv(v);   // CargoAdvanced.cs
    }
    Button _cargoGen;

    void PPShowTypeTab()
    {
        if (_ppTabs == null || !IsInstanceValid(_ppTabs)) return;
        if (_newPathType == "APC") _ppTabs.CurrentTab = 3;
        else if (_newPathType == "Ocean") _ppTabs.CurrentTab = 4;
        else if (_newPathType == "River") _ppTabs.CurrentTab = 5;
        else if (_newPathType == "CH47") _ppTabs.CurrentTab = Ch47TabIx;
        else if (_newPathType == "NPC") _ppTabs.CurrentTab = NpTabIx;   // NpcPatrols.cs
        else if (_ppTabs.CurrentTab >= 3) _ppTabs.CurrentTab = 0;
    }

    // Per-tick refresh of the header / APC / cargo parts (signature-guarded).
    void PathPanel2Refresh(bool force)
    {
        if (_ppTabs == null || !IsInstanceValid(_ppTabs) || (!force && !_pathPanel.IsVisibleInTree())) return;
        var pv = _selPath; bool apc = pv != null && pv.BlobKind == 2;
        var il = apc ? PedInterest(pv) : null;
        var dist = apc ? ApcInterestDistances(pv) : null;
        string sig = $"{_newPathType}|{_newPathMode}|{pv?.GetHashCode()}|{pv?.Data?.nodes?.Length}|{_pedInterest}|{(dist == null ? "" : string.Join(",", dist.Select(d => d.ToString("0.0"))))}|{_apcVizes.Count}|{_oceanViz?.Data?.nodes?.Length}|{_oceanViz?.Data?.nodes?.Count(n => n.y != 0f)}";
        if (!force && sig == _ppSig) return;
        _ppSig = sig;
        if (apc) PedRefreshInterest(true);   // colours follow the 10 m rule
        _ppDraw.Text = _newPathMode ? "Finish (Enter)" : "Draw New";
        string t = _newPathType;
        _ppHint.Text = _newPathMode ? $"Drawing a new {PathTypeLabels[_newPathTypeIx]}: click the terrain to add nodes · Enter / Finish: done · Esc: cancel"
            : t == "APC" ? "Click an APC route to select it, or New Route / Create at View. See the APC tab."
            : t == "CH47" ? "Click the CH47 route to select it, or New Route / Create at View. See the CH47 tab."
            : t == "NPC" ? "Click an NPC patrol to select it, or New at View / Draw New. See the NPC tab."
            : t == "Ocean" ? "The cargo ship path (one per map) — Create Path, draw it, or generate it in the Cargo tab."
            : $"Click a {t.ToLowerInvariant()} to select it, or create one: Create at View (3 nodes at the screen centre) or Draw New (click nodes, Enter).";
        // APC
        int bad = dist?.Count(d => d > ApcInterestMaxDist) ?? 0;
        if (!apc) _apcInfo.Text = $"{_apcVizes.Count} APC route(s) on this map — click one to edit it.";
        else
        {
            string selTxt = _pedInterest >= 0 && _pedInterest < dist.Count ? $" · interest node {_pedInterest} selected ({dist[_pedInterest]:0.0} m from the route)" : "";
            string state = il.Count == 0 ? "NEEDS an interest node (the game cannot spawn the APC without one)" : bad > 0 ? $"{bad} interest node(s) more than 10 m from the route" : "OK";
            _apcInfo.Text = $"'{pv.Data.name}': {pv.Data.nodes.Length} route nodes, {il.Count} interest node(s) — {state}{selTxt}";
        }
        _apcInfo.Modulate = apc && (il.Count == 0 || bad > 0) ? new Color(1f, 0.55f, 0.45f) : new Color(0.85f, 1f, 0.85f);
        _pedIntAdd.Disabled = !apc;
        _apcDup.Disabled = _apcSnap.Disabled = _pedIntDel.Disabled = !apc || _pedInterest < 0;
        // cargo
        var o = _oceanViz;
        if (o == null) _cargoInfo.Text = "This map has no cargo ship path (the game then generates one itself).";
        else
        {
            int up = o.Data.nodes.Count(n => n.y != 0f);
            float len = 0f; var nn = o.Data.nodes; for (int i = 0; i < nn.Length; i++) { var a = nn[i]; var b = nn[(i + 1) % nn.Length]; len += new Vector2(b.x - a.x, b.z - a.z).Length(); }
            _cargoInfo.Text = $"Cargo ship path: {nn.Length} nodes, loop {len / 1000f:0.0} km{(up > 0 ? $" — {up} node(s) not at sea level" : "")}";
        }
        _cargoMake.Text = o != null ? "Select Path" : "Create Path";
        _cargoSea.Disabled = o == null;
    }

    // ---- APC helpers ---------------------------------------------------------------------------------
    // Distance (m, 3D) from each interest node to the route's straight segments (standard near-path check: 10 m sphere vs the
    // node / connection colliders).
    List<float> ApcInterestDistances(PathViz pv)
    {
        var res = new List<float>();
        var n = pv.Data.nodes; var il = PedInterest(pv);
        foreach (var ip in il)
        {
            var p = new Vector3(ip.x, ip.y, ip.z); float best = float.MaxValue;
            for (int i = 0; i < n.Length; i++)
            {
                var a = new Vector3(n[i].x, n[i].y, n[i].z);
                if (n.Length == 1) { best = Mathf.Min(best, a.DistanceTo(p)); break; }
                if (i == n.Length - 1) break;
                var b = new Vector3(n[i + 1].x, n[i + 1].y, n[i + 1].z);
                var ab = b - a; float l2 = ab.LengthSquared();
                float t = l2 > 1e-6f ? Mathf.Clamp((p - a).Dot(ab) / l2, 0f, 1f) : 0f;
                best = Mathf.Min(best, (a + ab * t).DistanceTo(p));
            }
            res.Add(best);
        }
        return res;
    }

    public string PathEdDupInterest()
    {
        var pv = _selPath; if (pv == null || pv.BlobKind != 2) return PedFail("select an APC route first");
        var l = PedInterest(pv); if (_pedInterest < 0 || _pedInterest >= l.Count) return PedFail("select an interest node first");
        var before = l.Select(q => new VD(q.x, q.y, q.z)).ToList();
        var src = l[_pedInterest]; float gx = src.x + 3f, gz = -src.z;
        var after = before.Select(q => new VD(q.x, q.y, q.z)).ToList(); after.Add(new VD(gx, HeightAt(gx, gz), src.z));
        var op = new InterestOp(this, pv, before, after); op.DoRedo(); Push(op);
        _pedInterest = after.Count - 1; PedRefreshInterest(true);
        PedMsg($"duplicated interest node → {after.Count - 1}");
        return "ok";
    }

    public string PathEdSnapInterest()
    {
        var pv = _selPath; if (pv == null || pv.BlobKind != 2) return PedFail("select an APC route first");
        var l = PedInterest(pv); if (_pedInterest < 0 || _pedInterest >= l.Count) return PedFail("select an interest node first");
        var n = pv.Data.nodes; var p = new Vector3(l[_pedInterest].x, l[_pedInterest].y, l[_pedInterest].z);
        Vector3 best = new Vector3(n[0].x, n[0].y, n[0].z); float bd = float.MaxValue;
        for (int i = 0; i + 1 < n.Length; i++)
        {
            var a = new Vector3(n[i].x, n[i].y, n[i].z); var ab = new Vector3(n[i + 1].x, n[i + 1].y, n[i + 1].z) - a;
            float l2 = ab.LengthSquared(), t = l2 > 1e-6f ? Mathf.Clamp((p - a).Dot(ab) / l2, 0f, 1f) : 0f;
            var q = a + ab * t; float d = q.DistanceTo(p);
            if (d < bd) { bd = d; best = q; }
        }
        var before = l.Select(q => new VD(q.x, q.y, q.z)).ToList();
        var after = before.Select(q => new VD(q.x, q.y, q.z)).ToList();
        after[_pedInterest] = new VD(best.X, HeightAt(best.X, -best.Z), best.Z);
        int keep = _pedInterest;
        var op = new InterestOp(this, pv, before, after); op.DoRedo(); Push(op);
        _pedInterest = keep; PedRefreshInterest(true);
        PedMsg($"moved interest node {keep} onto the route ({bd:0.0} m)");
        return "ok";
    }

    public string PathEdCargoSeaLevel()
    {
        var pv = _oceanViz; if (pv == null) return PedFail("no cargo ship path");
        var arr = CloneNodes(pv.Data.nodes); foreach (var q in arr) q.y = 0f;
        PushPathNodes(pv, "cargo path to sea level", arr, pv.Data.start, pv.Data.end, _selPath == pv ? _selNode : -1);
        PedMsg($"set {arr.Length} cargo path nodes to y = 0");
        return "ok";
    }

}

public partial class Main
{
    Vector2 VpToWindow(Vector2 p) { var ws = DisplayServer.WindowGetSize(); var vs = GetViewport().GetVisibleRect().Size; return p * new Vector2(ws.X / vs.X, ws.Y / vs.Y); }
}

public partial class Main
{
}
