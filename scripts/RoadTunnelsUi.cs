using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GQuat = Godot.Quaternion;

namespace RustBuild;

// Road Tunnel Generator window + the two-point tool. Auto: join the largest islands. Tool: click the entrance (ghost
// portal on the ground, R / Shift+R turn it), then the mouse only snaps to exits reachable with whole pieces at a valid
// depth (green markers; R switches between an exit facing on and one facing sideways), click to fix it, Generate.
// Settings remembered in road_tunnel.cfg.
public partial class Main
{
    PanelContainer _rtlWin;
    readonly RtlSettings _rtl = new();
    SpinBox _rtlIslands, _rtlPerPair, _rtlCover, _rtlRaise, _rtlSeed, _rtlRockDens;
    OptionButton _rtlRockStyle;
    CheckBox _rtlTerrainChk, _rtlRocksChk, _rtlTopoChk, _rtlGroupChk, _rtlRoadsChk;
    Label _rtlStatus, _rtlToolInfo;
    Button _rtlGenBtn, _rtlPickBtn, _rtlFindBtn;
    MeshInstance3D _rtlOverlay;
    Node3D _rtlGhostA, _rtlGhostB;
    bool _rtlSyncing, _rtlBusy;
    List<RtlPlan> _rtlPreview = new();

    // two-point tool: 0 off, 1 entrance, 2 exit, 3 fixed
    int _rtlTool;
    Vector3 _rtlA; float _rtlPsi, _rtlTurn; bool _rtlFaceOn = true, _rtlHaveA;
    RtlPlan _rtlSnap;
    readonly Dictionary<(int, int, bool), RtlPlan> _rtlCand = new();
    Vector3 _rtlMouse;

    string RtlCfgPath => UserFile("road_tunnel.cfg");

    void RtlLoadCfg()
    {
        var cf = new ConfigFile();
        if (cf.Load(RtlCfgPath) != Error.Ok) return;
        int I(string k, int d) => (int)(long)cf.GetValue("rt", k, (long)d);
        float F(string k, float d) => (float)(double)cf.GetValue("rt", k, (double)d);
        _rtl.Islands = I("islands", 2); _rtl.PerPair = I("perpair", 1); _rtl.Seed = I("seed", 1);
        _rtl.Cover = F("cover", 4f); _rtl.MaxRaise = F("raise", 12f);
        _rtl.RockDensity = Mathf.Clamp(F("rockdens", 1f), 0f, 2f); _rtl.RockStyle = System.Math.Clamp(I("rockstyle", 0), 0, RtlRockStyles.Length - 1);
        _rtl.Terrain = I("terrain", 1) != 0; _rtl.Rocks = I("rocks", 1) != 0; _rtl.Topology = I("topo", 1) != 0; _rtl.Group = I("group", 1) != 0; _rtl.Roads = I("roads", 1) != 0;
    }

    void RtlSaveCfg()
    {
        var cf = new ConfigFile();
        void S(string k, Variant v) => cf.SetValue("rt", k, v);
        S("islands", _rtl.Islands); S("perpair", _rtl.PerPair); S("seed", _rtl.Seed); S("cover", _rtl.Cover); S("raise", _rtl.MaxRaise); S("rockdens", _rtl.RockDensity); S("rockstyle", _rtl.RockStyle);
        S("terrain", _rtl.Terrain ? 1 : 0); S("rocks", _rtl.Rocks ? 1 : 0); S("topo", _rtl.Topology ? 1 : 0); S("group", _rtl.Group ? 1 : 0); S("roads", _rtl.Roads ? 1 : 0);
        try { cf.Save(RtlCfgPath); } catch { }
    }

    public void ToggleRoadTunnelWindow()
    {
        if (_rtlWin == null) RtlBuildWindow();
        _rtlWin.Visible = !_rtlWin.Visible;
        if (_rtlWin.Visible) _rtlWin.MoveToFront();
        else RtlClearAll();
    }

    void RtlBuildWindow()
    {
        RtlLoadCfg();
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _rtlWin = new PanelContainer { Name = "RoadTunnelGenerator", Position = new Vector2(120, 130), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 5);
        SpinBox Spin(double min, double max, double step, string suffix = "") => new SpinBox { MinValue = min, MaxValue = max, Step = step, Suffix = suffix, CustomMinimumSize = new Vector2(120, 0), SelectAllOnFocus = true };
        GridContainer Grid() { var g = new GridContainer { Columns = 2 }; g.AddThemeConstantOverride("h_separation", 10); g.AddThemeConstantOverride("v_separation", 4); return g; }
        void Row(GridContainer g, string label, Control c, string tip)
        {
            var l = new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass };
            c.TooltipText = tip; c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            g.AddChild(l); g.AddChild(c);
        }
        Label Head(string t) { var l = new Label { Text = t }; l.AddThemeFontSizeOverride("font_size", 15); return l; }
        var note = new Label { Text = "Builds an underground road from the game's road tunnel pieces, with a portal at each end.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(1, 1, 1, 0.75f) };
        vb.AddChild(note);

        vb.AddChild(Head("Join islands"));
        var g1 = Grid();
        _rtlIslands = Spin(2, 20, 1); Row(g1, "Join the largest islands", _rtlIslands, "How many of the biggest islands (land above the sea) to join. They are joined along the shortest stretches of water, so N islands get N − 1 links.");
        _rtlPerPair = Spin(1, 6, 1); Row(g1, "Tunnels per joined island", _rtlPerPair, "Tunnels between each pair of joined islands (spread apart).");
        vb.AddChild(g1);
        _rtlFindBtn = new Button { Text = "Find Tunnels", FocusMode = Control.FocusModeEnum.None, TooltipText = "Search straight tunnels across the water between the islands and show them (nothing is placed yet)" };
        _rtlFindBtn.Pressed += () => _ = RtlFindFromUi();
        vb.AddChild(_rtlFindBtn);

        vb.AddChild(Head("Join two points"));
        _rtlPickBtn = new Button { Text = "Pick Entrance and Exit…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Click the entrance on the map, then click one of the exits that whole pieces can reach" };
        _rtlPickBtn.Pressed += RtlArmTool;
        vb.AddChild(_rtlPickBtn);
        _rtlToolInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(0.8f, 0.95f, 1f) };
        _rtlToolInfo.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_rtlToolInfo);

        vb.AddChild(Head("Settings"));
        var g2 = Grid();
        _rtlCover = Spin(1, 40, 0.5, "m"); Row(g2, "Minimum cover", _rtlCover, "Ground (or seabed) needed above every tunnel roof. The tunnel uses slope pieces to get deep enough; the roofs are see-through from above, so a piece near the surface would be a hole players can fall into.");
        _rtlRaise = Spin(0, 30, 0.5, "m"); Row(g2, "Max ground raise at portals", _rtlRaise, "Next to the portals the ground may be raised over the tunnel by up to this much to cover it (elsewhere the tunnel must be deep enough on its own).");
        _rtlSeed = Spin(0, 999999, 1); Row(g2, "Seed", _rtlSeed, "Picks the rocks at the portals.");
        _rtlRockDens = Spin(0, 2, 0.25, "×"); Row(g2, "Rock density", _rtlRockDens, "How many rocks dress each portal: big rocks over the headwall, flat rocks over the cover, rocks over its ends, along the sides of the cutting and small ones at the foot of the wing walls. 0 = only the cover cubes and the two side cliffs.");
        _rtlRockStyle = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        foreach (var st in RtlRockStyles) _rtlRockStyle.AddItem(st);
        Row(g2, "Rock style", _rtlRockStyle, "Rock formations: grey stone. Grassy cliffs: hill cliffs with grass on top that blend into the slope. Mixed: both.");
        vb.AddChild(g2);
        _rtlTerrainChk = new CheckBox { Text = "Fit the ground at the portals", FocusMode = Control.FocusModeEnum.None, TooltipText = "Each portal is buried only at the back: its front half stands in the open with a road apron at floor height, so players are inside the portal before any ground could reach them. A concrete ramp leads the road up into each portal. Terrain holes only where the portal, the cubes or the ramp hide them." };
        _rtlRocksChk = new CheckBox { Text = "Cubes and rocks over the portals", FocusMode = Control.FocusModeEnum.None, TooltipText = "A slab of terrain blend cubes covers each portal's hump from the headwall back and meets the hill beside it; rocks and cliffs from the game cover the slab and its ends, hang over the headwall, line the sides of the cutting and lie at the foot of the wing walls (see Rock density and Rock style)" };
        _rtlRoadsChk = new CheckBox { Text = "Connect to the nearest road", FocusMode = Control.FocusModeEnum.None, TooltipText = "Adds a road from each portal to the nearest road on the map, around steep ground, water and monuments, joining it at a road node" };
        _rtlTopoChk = new CheckBox { Text = "Paint Road / Roadside topology at the portals", FocusMode = Control.FocusModeEnum.None };
        _rtlGroupChk = new CheckBox { Text = "Group the pieces (a click selects the whole tunnel)", FocusMode = Control.FocusModeEnum.None };
        foreach (var c in new[] { _rtlTerrainChk, _rtlRocksChk, _rtlRoadsChk, _rtlTopoChk, _rtlGroupChk }) vb.AddChild(c);
        var hb = new HBoxContainer();
        _rtlGenBtn = new Button { Text = "Generate", FocusMode = Control.FocusModeEnum.None, Disabled = true, TooltipText = "Place the shown tunnels as one undo step" };
        _rtlGenBtn.Pressed += () => _ = RtlGenerateFromUi();
        var clr = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None, TooltipText = "Forget the shown tunnels" };
        clr.Pressed += RtlClearAll;
        hb.AddChild(_rtlGenBtn); hb.AddChild(clr);
        vb.AddChild(hb);
        var trg = new Button { Text = "Add Triggers to Tunnels on the Map", FocusMode = Control.FocusModeEnum.None,
            TooltipText = "For road tunnels built with an older version of the editor or placed by hand: covers every road tunnel piece on the map with terrain_trigger_noenv and water_trigger_noenv volumes, slightly bigger than the tunnel, so players are not kicked for being inside the terrain. Pieces that already have them are skipped. One undo step." };
        trg.Pressed += async () =>
        {
            if (_rtlBusy) return;
            _rtlBusy = true;
            try { var r = await RttAddToMap(); _rtlStatus.Text = char.ToUpper(r[0]) + r.Substring(1) + (r.StartsWith("added") ? ". Edit ▸ Undo removes them in one step." : "."); }   // RoadTunnelTriggers.cs
            finally { _rtlBusy = false; }
        };
        vb.AddChild(trg);
        _rtlStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        _rtlStatus.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_rtlStatus);
        _rtlWin.AddChild(vb);
        _uiLayer.AddChild(_rtlWin);
        MakeFloating(_rtlWin, "Road Tunnel Generator", 460, 0);
        _rtlWin.VisibilityChanged += () => { if (!_rtlWin.Visible) RtlClearAll(); };
        RtlToUi();
        foreach (var sp in new[] { _rtlIslands, _rtlPerPair, _rtlCover, _rtlRaise, _rtlSeed, _rtlRockDens }) sp.ValueChanged += _ => RtlFromUi();
        _rtlRockStyle.ItemSelected += _ => RtlFromUi();
        foreach (var c in new[] { _rtlTerrainChk, _rtlRocksChk, _rtlRoadsChk, _rtlTopoChk, _rtlGroupChk }) c.Toggled += _ => RtlFromUi();
    }

    void RtlToUi()
    {
        _rtlSyncing = true;
        _rtlIslands.Value = _rtl.Islands; _rtlPerPair.Value = _rtl.PerPair; _rtlCover.Value = _rtl.Cover; _rtlRaise.Value = _rtl.MaxRaise; _rtlSeed.Value = _rtl.Seed; _rtlRockDens.Value = _rtl.RockDensity; _rtlRockStyle.Selected = _rtl.RockStyle;
        _rtlTerrainChk.ButtonPressed = _rtl.Terrain; _rtlRocksChk.ButtonPressed = _rtl.Rocks; _rtlTopoChk.ButtonPressed = _rtl.Topology; _rtlGroupChk.ButtonPressed = _rtl.Group; _rtlRoadsChk.ButtonPressed = _rtl.Roads;
        _rtlSyncing = false;
    }

    void RtlFromUi()
    {
        if (_rtlSyncing) return;
        bool solveChanged = _rtl.Cover != (float)_rtlCover.Value || _rtl.MaxRaise != (float)_rtlRaise.Value;
        _rtl.Islands = (int)_rtlIslands.Value; _rtl.PerPair = (int)_rtlPerPair.Value; _rtl.Cover = (float)_rtlCover.Value; _rtl.MaxRaise = (float)_rtlRaise.Value; _rtl.Seed = (int)_rtlSeed.Value; _rtl.RockDensity = (float)_rtlRockDens.Value; _rtl.RockStyle = System.Math.Max(0, _rtlRockStyle.Selected);
        _rtl.Terrain = _rtlTerrainChk.ButtonPressed; _rtl.Rocks = _rtlRocksChk.ButtonPressed; _rtl.Topology = _rtlTopoChk.ButtonPressed; _rtl.Group = _rtlGroupChk.ButtonPressed; _rtl.Roads = _rtlRoadsChk.ButtonPressed;
        RtlSaveCfg();
        if (solveChanged) { _rtlCand.Clear(); if (_rtlTool == 3) { _rtlTool = 2; _rtlPreview.Clear(); } RtlRefreshTool(); }
    }

    void RtlClearAll()
    {
        _rtlTool = 0; _rtlHaveA = false; _rtlSnap = null; _rtlCand.Clear(); _rtlPreview.Clear();
        RtlFreeGhosts();
        if (_rtlOverlay != null && GodotObject.IsInstanceValid(_rtlOverlay)) _rtlOverlay.QueueFree();
        _rtlOverlay = null;
        if (_rtlGenBtn != null) _rtlGenBtn.Disabled = true;
        if (_rtlToolInfo != null) _rtlToolInfo.Text = "";
    }

    void RtlFreeGhosts()
    {
        foreach (var g in new[] { _rtlGhostA, _rtlGhostB }) if (g != null && GodotObject.IsInstanceValid(g)) g.QueueFree();
        _rtlGhostA = _rtlGhostB = null;
    }

    async System.Threading.Tasks.Task RtlFindFromUi()
    {
        if (_rtlBusy || world == null) return;
        _rtlBusy = true;
        RtlClearAll();
        var s = _rtl.Clone();
        try
        {
            foreach (var k in new[] { "str", "slope_a", "slope_b", "bend", "exit" }) if (RtlGet(k) == null) { _rtlStatus.Text = "The road tunnel pieces were not found in the game files."; return; }
            RtlPrepObstacles();
            var b = BusyBegin("Searching road tunnels", true);
            List<RtlPlan> plans;
            try { plans = await System.Threading.Tasks.Task.Run(() => RtlAutoPlans(s, () => b.Cancelled, (f, t) => BusyReport(b, f, t))); }
            finally { BusyEnd(b); }
            _rtlPreview = plans;
            _rtlStatus.Text = plans.Count == 0 ? "No tunnel found. " + _rtlAutoLog : $"{plans.Count} tunnel{(plans.Count == 1 ? "" : "s")} found ({plans.Sum(p => p.Items.Count)} pieces). {_rtlAutoLog} Press Generate to place {(plans.Count == 1 ? "it" : "them")}.";
            _rtlGenBtn.Disabled = plans.Count == 0;
            RtlDraw();
            if (plans.Count > 0)
            {
                var c = plans[0].Items.Aggregate(Vector3.Zero, (a, it) => a + it.Pos) / plans[0].Items.Count;
                FocusEntity(new Vector3(c.X, c.Y, -c.Z), Mathf.Clamp(plans[0].A.DistanceTo(plans[0].B) * 0.6f, 80f, 1500f));
            }
        }
        finally { _rtlBusy = false; }
    }

    async System.Threading.Tasks.Task RtlGenerateFromUi()
    {
        if (_rtlBusy || _rtlPreview.Count == 0) return;
        _rtlBusy = true;
        try
        {
            _rtlStatus.Text = "Building…";
            var r = await RtlBuild(_rtlPreview, _rtl.Clone(), true);
            _rtlStatus.Text = char.ToUpper(r[0]) + r.Substring(1) + (r.StartsWith("placed") ? ". Edit ▸ Undo removes it in one step." : "");
            RtlClearAll();
        }
        finally { _rtlBusy = false; }
    }

    // ---------------- two-point tool ----------------
    void RtlArmTool()
    {
        if (world == null) return;
        foreach (var k in new[] { "str", "slope_a", "slope_b", "bend", "exit" }) if (RtlGet(k) == null) { _rtlStatus.Text = "The road tunnel pieces were not found in the game files."; return; }
        RtlClearAll();
        RtlPrepObstacles();
        _rtlTool = 1; _rtlTurn = 0;
        RtlRefreshTool();
    }

    void RtlRefreshTool()
    {
        if (_rtlToolInfo == null) return;
        _rtlToolInfo.Text = _rtlTool switch
        {
            1 => "Click the entrance on the ground. The portal faces down the slope; R / Shift+R turn it 15°. Esc cancels.",
            2 => "Move the mouse along the tunnel: it snaps to exits whole pieces can reach at a safe depth (green). R: exit facing on / sideways. Click to choose. Esc: back.",
            3 => "Exit chosen" + (_rtlSnap != null ? $": {_rtlSnap.Items.Count} pieces, {_rtlSnap.Slopes} slopes, least cover {_rtlSnap.MinCover:0.#} m" : "") + ". Press Generate, or Esc to pick another exit.",
            _ => "",
        };
        if (_rtlGenBtn != null) _rtlGenBtn.Disabled = _rtlTool != 3 && !(_rtlTool == 0 && _rtlPreview.Count > 0);
    }

    bool RtlMouseGround(Vector2 screen, out Vector3 u)
    {
        u = default;
        if (_cam == null) return false;
        if (!RayTerrain(_cam.ProjectRayOrigin(screen), _cam.ProjectRayNormal(screen), out var hit)) return false;
        u = new Vector3(hit.X, RtlGround(hit.X, -hit.Z), -hit.Z);
        return true;
    }

    // portal faces down the slope: the tunnel heads uphill
    float RtlUphill(Vector3 a, float fallback)
    {
        float gx = RtlGround(a.X + 10, a.Z) - RtlGround(a.X - 10, a.Z), gz = RtlGround(a.X, a.Z + 10) - RtlGround(a.X, a.Z - 10);
        if (Mathf.Abs(gx) + Mathf.Abs(gz) < 0.3f) return fallback;
        return Mathf.RadToDeg(Mathf.Atan2(gx, gz));
    }

    bool RtlInput(InputEvent e)
    {
        if (_rtlTool == 0 || _rtlBusy) return false;
        if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (k.Keycode == Key.Escape)
            {
                if (_rtlTool == 3) { _rtlTool = 2; _rtlPreview.Clear(); }
                else if (_rtlTool == 2) { _rtlTool = 1; _rtlCand.Clear(); _rtlSnap = null; }
                else RtlClearAll();
                RtlRefreshTool(); RtlUpdateHover(); return true;
            }
            if (k.Keycode == Key.R && !k.CtrlPressed)
            {
                if (_rtlTool == 1) _rtlTurn += k.ShiftPressed ? -15f : 15f;
                else if (_rtlTool == 2) _rtlFaceOn = !_rtlFaceOn;
                RtlUpdateHover(); return true;
            }
            return false;
        }
        if (_captured) return false;
        if (e is InputEventMouseMotion mm)
        {
            if (RtlMouseGround(mm.Position, out var u)) { _rtlMouse = u; RtlUpdateHover(); }
            return _rtlTool != 3;
        }
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (!mb.Pressed) return true;
            if (RtlMouseGround(mb.Position, out var u)) { _rtlMouse = u; RtlUpdateHover(); }
            RtlClick();
            return true;
        }
        return false;
    }

    string RtlToolState() => $"stage={_rtlTool} A={(_rtlHaveA ? _rtlA.ToString("0.0") : "-")} psi={_rtlPsi:0} snap={(_rtlSnap != null ? _rtlSnap.B.ToString("0.0") + " ok" : "none")} cands={_rtlCand.Count(kv => kv.Value != null && kv.Value.Ok)}";

    void RtlClick()
    {
        if (_rtlTool == 1)
        {
            if (_rtlMouse.Y < 1f) { _rtlToolInfo.Text = "The entrance must be on land above the sea."; return; }
            _rtlA = _rtlMouse; _rtlHaveA = true; _rtlTool = 2; _rtlCand.Clear(); _rtlSnap = null;
        }
        else if (_rtlTool == 2)
        {
            if (_rtlSnap == null)
            {
                var why = _rtlCand.Values.Where(p => p != null && !p.Ok).GroupBy(p => p.Why).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
                _rtlToolInfo.Text = "No exit reachable here — move along the green markers (further away, or another direction)." + (why != null ? $" Most routes here fail because {why}." : "");
                return;
            }
            _rtlTool = 3; _rtlPreview = new List<RtlPlan> { _rtlSnap };
        }
        RtlRefreshTool(); RtlUpdateHover();
    }

    void RtlUpdateHover()
    {
        if (_rtlTool == 1)
        {
            _rtlPsi = RtlUphill(_rtlMouse, _rtlPsi) + _rtlTurn;
            _rtlA = _rtlMouse;
        }
        else if (_rtlTool == 2) RtlSnapTo(_rtlMouse);
        RtlDraw();
    }

    // lattice candidates around the mouse (solved once per entrance, cached), snap to the nearest valid exit
    void RtlSnapTo(Vector3 m)
    {
        var f = RtlDir(_rtlPsi); var r = new Vector3(f.Z, 0, -f.X);
        var d = m - _rtlA; d.Y = 0;
        int ci = Mathf.RoundToInt(d.Dot(f) / RtlCell), cj = Mathf.RoundToInt(d.Dot(r) / RtlCell);
        int budget = 40;
        RtlPlan best = null; float bd = float.MaxValue;
        for (int ring = 0; ring <= 3; ring++)
            for (int di = -ring; di <= ring; di++)
                for (int dj = -ring; dj <= ring; dj++)
                {
                    if (System.Math.Max(System.Math.Abs(di), System.Math.Abs(dj)) != ring) continue;
                    int i = ci + di, j = cj + dj;
                    if (i < 2 || (i + 2) * RtlCell > _rtl.MaxLen) continue;
                    foreach (bool on in j == 0 ? new[] { true } : new[] { true, false })
                    {
                        var key = (i, j, on);
                        if (!_rtlCand.TryGetValue(key, out var pl))
                        {
                            if (budget-- <= 0) continue;
                            pl = RtlSolveLattice(_rtlA, _rtlPsi, i, j, on, _rtl);
                            _rtlCand[key] = pl;
                        }
                        if (pl == null || !pl.Ok) continue;
                        float dist = new Vector2(pl.B.X - m.X, pl.B.Z - m.Z).Length() + (j != 0 && on != _rtlFaceOn ? 25f : 0f);
                        if (dist < bd) { bd = dist; best = pl; }
                    }
                }
        _rtlSnap = best;
        if (budget <= 0) CallDeferred(nameof(RtlUpdateHoverDeferred));   // more candidates to solve next frame
    }
    void RtlUpdateHoverDeferred() { if (_rtlTool == 2) RtlUpdateHover(); }

    Node3D RtlGhost(Node3D have, RtlPlaced it)
    {
        if (have == null || !GodotObject.IsInstanceValid(have))
        {
            var go = ResolveDataGo(it.P.Path);
            if (go == null) return null;
            have = PlacePrefabXf(go, it.P.Path, Transform3D.Identity);
            if (have == null) return null;
            AddChild(have);
        }
        float h = Mathf.DegToRad(it.Yaw) * 0.5f;
        have.GlobalTransform = UnityToGodotXf(it.Pos, new GQuat(0, Mathf.Sin(h), 0, Mathf.Cos(h)));
        have.Visible = true;
        return have;
    }

    // ribbons along every piece (straights orange, slopes yellow, bends cyan, portals green, red = lacks cover),
    // the entrance arrow and the reachable exits of the tool
    void RtlDraw()
    {
        var im = new ImmediateMesh();
        im.SurfaceBegin(Mesh.PrimitiveType.Triangles);
        int tris = 0;
        Vector3 G(Vector3 u) => new(u.X, u.Y, -u.Z);
        void Ribbon(Vector3 a, Vector3 b, float w, Color col)
        {
            var dir = b - a; dir.Y = 0;
            var side = dir.LengthSquared() < 1e-4f ? new Vector3(w, 0, 0) : new Vector3(dir.Z, 0, -dir.X).Normalized() * w;
            im.SurfaceSetColor(col);
            im.SurfaceAddVertex(G(a - side)); im.SurfaceAddVertex(G(b - side)); im.SurfaceAddVertex(G(b + side));
            im.SurfaceAddVertex(G(a - side)); im.SurfaceAddVertex(G(b + side)); im.SurfaceAddVertex(G(a + side));
            tris += 2;
        }
        void Arrow(Vector3 p, Vector3 f, float len, Color col)
        {
            var e = p + f * len; var r = new Vector3(f.Z, 0, -f.X);
            Ribbon(p, e, 0.8f, col); Ribbon(e, e - f * 6 + r * 4, 0.8f, col); Ribbon(e, e - f * 6 - r * 4, 0.8f, col);
        }
        var plans = new List<RtlPlan>(_rtlPreview);
        if (_rtlTool == 2 && _rtlSnap != null) plans.Add(_rtlSnap);
        foreach (var pl in plans.Distinct())
            foreach (var it in pl.Items)
            {
                var a = it.Pos + RtlRot(it.P.A.P, it.Yaw); var b = it.Pos + RtlRot(it.P.B.P, it.Yaw);
                float cl = RtlClear(it);
                bool lacks = it.Kind == "exit" ? false : cl < _rtl.Cover - 0.05f;
                var col = lacks ? new Color(1f, 0.25f, 0.2f, 0.9f) : it.Kind switch
                {
                    "slope" => new Color(1f, 0.9f, 0.2f, 0.85f), "bend" => new Color(0.3f, 0.9f, 1f, 0.85f), "exit" => new Color(0.3f, 1f, 0.35f, 0.9f), _ => new Color(1f, 0.6f, 0.15f, 0.8f),
                };
                var up = new Vector3(0, 1.5f, 0);
                if (it.Kind == "bend")
                {
                    var c = it.Pos + RtlRot(new Vector3(-36, 0, 0), it.Yaw);
                    Vector3 prev = a;
                    for (int k = 1; k <= 8; k++)
                    {
                        float t = k / 8f * Mathf.Pi * 0.5f;
                        var q = c + RtlRot(new Vector3(36 * Mathf.Cos(t), 0, -36 * Mathf.Sin(t)), it.Yaw); q.Y = a.Y;
                        Ribbon(prev + up, q + up, 3f, col); prev = q;
                    }
                }
                else Ribbon(a + up, b + up, it.Kind == "exit" ? 4f : 3f, col);
            }
        if (_rtlTool == 1 || _rtlTool == 2 || _rtlTool == 3)
        {
            var entry = RtlAttach(RtlGet("exit"), false, new Vector3(_rtlA.X, _rtlA.Y, _rtlA.Z), RtlDir(_rtlPsi), out _, out _, "exit");
            entry.Pos.Y = _rtlA.Y;
            _rtlGhostA = RtlGhost(_rtlGhostA, entry);
            Arrow(_rtlA + new Vector3(0, 2, 0) - RtlDir(_rtlPsi) * 12f, RtlDir(_rtlPsi), 30f, new Color(0.3f, 1f, 0.35f, 0.95f));
        }
        if (_rtlTool == 2)
            foreach (var pl in _rtlCand.Values)
            {
                if (pl == null || !pl.Ok) continue;
                var g = RtlDir(pl.ExitPsi); var p = pl.B + new Vector3(0, 2, 0);
                bool sel = pl == _rtlSnap;
                var col = sel ? new Color(1f, 1f, 1f, 1f) : new Color(0.35f, 1f, 0.4f, 0.8f);
                Ribbon(p - g * 3, p + g * 3, sel ? 3f : 1.6f, col);
                Arrow(p, g, sel ? 14f : 8f, col);
            }
        var exitIt = _rtlTool == 2 && _rtlSnap != null ? _rtlSnap.Items[^1] : _rtlTool == 3 && _rtlPreview.Count > 0 ? _rtlPreview[0].Items[^1] : null;
        if (exitIt != null) _rtlGhostB = RtlGhost(_rtlGhostB, exitIt);
        else if (_rtlGhostB != null && GodotObject.IsInstanceValid(_rtlGhostB)) _rtlGhostB.Visible = false;
        if (_rtlTool == 0 && _rtlGhostA != null) RtlFreeGhosts();
        if (tris == 0) { Ribbon(Vector3.Zero, Vector3.Zero, 0, new Color(0, 0, 0, 0)); }
        im.SurfaceEnd();
        if (_rtlOverlay == null || !GodotObject.IsInstanceValid(_rtlOverlay))
        {
            var mat = new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 10,
            };
            _rtlOverlay = new MeshInstance3D { Name = "RoadTunnelPreview", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = mat };
            AddChild(_rtlOverlay);
        }
        _rtlOverlay.Mesh = im;
    }
}
