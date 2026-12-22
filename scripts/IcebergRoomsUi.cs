using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Tools ▸ Generation ▸ Iceberg Build Rooms…: room size / parts, all icebergs or the selected ones, list of the icebergs
// found (largest room that fits, Fly), preview boxes (green = room, red = skipped), Build (one undo step).
// Procedural step "Build rooms under icebergs" (x28.ice) uses the same settings. Settings in ice_rooms.cfg.
public partial class Main
{
    PanelContainer _iceWin;
    readonly IceSettings _ice = new();
    SpinBox _iceW, _iceL, _iceH, _iceWall, _iceHole;
    CheckBox _iceCeil, _iceFloor, _iceEntr, _iceGroup, _iceSel, _icePrev;
    Label _iceStats, _iceStatus;
    VBoxContainer _iceList;
    MeshInstance3D _iceOverlay;
    bool _iceSyncing, _iceBusy;
    public List<string> IceLastRows = new();

    string IceCfgPath => UserFile("ice_rooms.cfg");

    void IceLoadCfg()
    {
        var cf = new ConfigFile();
        if (cf.Load(IceCfgPath) != Error.Ok) return;
        float F(string k, float d) => (float)(double)cf.GetValue("ice", k, (double)d);
        bool B(string k, bool d) => (long)cf.GetValue("ice", k, d ? 1L : 0L) != 0;
        _ice.W = F("w", 12); _ice.L = F("l", 16); _ice.H = F("h", 5); _ice.Wall = F("wall", 1); _ice.Hole = F("hole", 3);
        _ice.Ceiling = B("ceiling", true); _ice.Floor = B("floor", true); _ice.Entrance = B("entrance", true); _ice.Group = B("group", true); _ice.SelectedOnly = B("selected", false);
    }

    void IceSaveCfg()
    {
        var cf = new ConfigFile();
        void S(string k, Variant v) => cf.SetValue("ice", k, v);
        S("w", _ice.W); S("l", _ice.L); S("h", _ice.H); S("wall", _ice.Wall); S("hole", _ice.Hole);
        S("ceiling", _ice.Ceiling ? 1 : 0); S("floor", _ice.Floor ? 1 : 0); S("entrance", _ice.Entrance ? 1 : 0); S("group", _ice.Group ? 1 : 0); S("selected", _ice.SelectedOnly ? 1 : 0);
        try { cf.Save(IceCfgPath); } catch { }
    }

    public void ToggleIceWindow()
    {
        if (_iceWin == null) IceBuildWindow();
        _iceWin.Visible = !_iceWin.Visible;
        if (_iceWin.Visible) { _iceWin.MoveToFront(); IceRefresh(); }
        else IceClearPreview();
    }

    void IceBuildWindow()
    {
        IceLoadCfg();
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _iceWin = new PanelContainer { Name = "IcebergRooms", Position = new Vector2(120, 140), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 5);
        var grid = new GridContainer { Columns = 2 }; grid.AddThemeConstantOverride("h_separation", 10); grid.AddThemeConstantOverride("v_separation", 4);
        void Row(string label, Control c, string tip)
        {
            var l = new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass };
            c.TooltipText = tip; c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            grid.AddChild(l); grid.AddChild(c);
        }
        SpinBox Spin(double min, double max, double step) => new SpinBox { MinValue = min, MaxValue = max, Step = step, Suffix = "m", CustomMinimumSize = new Vector2(90, 0), SelectAllOnFocus = true };
        var size = new HBoxContainer();
        _iceW = Spin(3, 80, 0.5); _iceL = Spin(3, 80, 0.5);
        size.AddChild(_iceW); size.AddChild(new Label { Text = "×" }); size.AddChild(_iceL);
        Row("Room size", size, "Inside width × length of each room. A room is never larger than the flat underside of its iceberg: under a small iceberg it is made smaller to fit.");
        _iceH = Spin(2.5, 30, 0.5); Row("Room height", _iceH, "Inside height from the floor up to the ceiling. Lowered when the sea floor is too close under the iceberg.");
        _iceWall = Spin(0.3, 4, 0.1); Row("Wall thickness", _iceWall, "Thickness of the ice walls, floor and ceiling.");
        vb.AddChild(grid);
        _iceCeil = new CheckBox { Text = "Ice ceiling under the iceberg", FocusMode = Control.FocusModeEnum.None, TooltipText = "An ice slab just under the iceberg closes the room at the top (it reaches a little into the iceberg). Off: the iceberg itself is the ceiling." };
        _iceFloor = new CheckBox { Text = "Ice floor", FocusMode = Control.FocusModeEnum.None, TooltipText = "An ice floor slab. An invisible ground collider always lies on the floor so players can place foundations." };
        var ent = new HBoxContainer();
        _iceEntr = new CheckBox { Text = "Entrance hole in the floor", FocusMode = Control.FocusModeEnum.None, TooltipText = "A square hole in the floor near one wall: players swim up through it into the dry room. Off: a closed room." };
        _iceHole = Spin(1.5, 10, 0.5); _iceHole.TooltipText = "Size of the entrance hole";
        ent.AddChild(_iceEntr); ent.AddChild(_iceHole);
        _iceGroup = new CheckBox { Text = "Group each room (a click selects the whole room)", FocusMode = Control.FocusModeEnum.None };
        _iceSel = new CheckBox { Text = "Only the selected icebergs", FocusMode = Control.FocusModeEnum.None, TooltipText = "Off: every iceberg on the map." };
        _icePrev = new CheckBox { Text = "Show preview boxes", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "Draw each planned room through the water (green), icebergs that get no room in red" };
        foreach (Control c in new Control[] { _iceCeil, _iceFloor, ent, _iceGroup, _iceSel, _icePrev }) vb.AddChild(c);
        var find = new Button { Text = "Find Icebergs", FocusMode = Control.FocusModeEnum.None, TooltipText = "Look for icebergs again (after placing or deleting some)" };
        find.Pressed += () => IceRefresh();
        vb.AddChild(find);
        _iceStats = new Label { Modulate = new Color(1, 1, 1, 0.8f), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        vb.AddChild(_iceStats);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(420, 150), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _iceList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(_iceList); vb.AddChild(scroll);
        var build = new Button { Text = "Build Rooms", FocusMode = Control.FocusModeEnum.None, TooltipText = "Place the rooms on the map as one undo step" };
        build.Pressed += () => _ = IceBuildFromUi();
        vb.AddChild(build);
        _iceStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        _iceStatus.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_iceStatus);
        _iceWin.AddChild(vb);
        _uiLayer.AddChild(_iceWin);
        MakeFloating(_iceWin, "Iceberg Build Rooms", 460, 0);
        _iceWin.VisibilityChanged += () => { if (!_iceWin.Visible) IceClearPreview(); };
        IceToUi();
        foreach (var sp in new[] { _iceW, _iceL, _iceH, _iceWall, _iceHole }) sp.ValueChanged += _ => IceFromUi();
        foreach (var cb in new[] { _iceCeil, _iceFloor, _iceEntr, _iceGroup, _iceSel, _icePrev }) cb.Toggled += _ => IceFromUi();
    }

    void IceToUi()
    {
        if (_iceWin == null) return;
        _iceSyncing = true;
        _iceW.Value = _ice.W; _iceL.Value = _ice.L; _iceH.Value = _ice.H; _iceWall.Value = _ice.Wall; _iceHole.Value = _ice.Hole;
        _iceCeil.ButtonPressed = _ice.Ceiling; _iceFloor.ButtonPressed = _ice.Floor; _iceEntr.ButtonPressed = _ice.Entrance; _iceGroup.ButtonPressed = _ice.Group; _iceSel.ButtonPressed = _ice.SelectedOnly;
        _iceSyncing = false;
    }

    void IceFromUi()
    {
        if (_iceSyncing) return;
        _ice.W = (float)_iceW.Value; _ice.L = (float)_iceL.Value; _ice.H = (float)_iceH.Value; _ice.Wall = (float)_iceWall.Value; _ice.Hole = (float)_iceHole.Value;
        _ice.Ceiling = _iceCeil.ButtonPressed; _ice.Floor = _iceFloor.ButtonPressed; _ice.Entrance = _iceEntr.ButtonPressed; _ice.Group = _iceGroup.ButtonPressed; _ice.SelectedOnly = _iceSel.ButtonPressed;
        _iceHole.Editable = _ice.Entrance;
        IceSaveCfg();
        IceRefresh();
    }

    /// <summary>Plans the rooms (nothing placed): list rows, stats, preview boxes.</summary>
    public string IceRefresh()
    {
        if (_iceWin == null) return "no window";
        foreach (var c in _iceList.GetChildren()) c.QueueFree();
        IceLastRows.Clear();
        if (world == null) { _iceStats.Text = "Open a map first."; return _iceStats.Text; }
        var rooms = IcePlan(_ice.Clone());
        int ok = rooms.Count(r => r.Skip == null);
        _iceStats.Text = rooms.Count == 0 ? (_ice.SelectedOnly ? "No iceberg selected." : "No icebergs on this map (the generator places them in arctic water; the game's iceberg_a … iceberg_f can also be placed from the Prefab Library).")
            : $"{rooms.Count} iceberg(s): {ok} room(s) to build, {rooms.Count - ok} skipped.";
        foreach (var r in rooms.Take(60))
        {
            var row = new HBoxContainer();
            string txt = r.Skip == null ? $"{r.Name}: {r.W:0.#} × {r.L:0.#} × {r.H:0.#} m (fits up to {r.MaxW:0.#} × {r.MaxL:0.#}){(r.Note != null ? " — " + r.Note : "")}" : $"{r.Name}: {r.Skip}";
            IceLastRows.Add(txt);
            var l = new Label { Text = txt, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = r.Skip == null ? new Color(0.7f, 1f, 0.7f) : new Color(1f, 0.6f, 0.5f) };
            l.AddThemeFontSizeOverride("font_size", 12);
            row.AddChild(l);
            var fly = new Button { Text = "Fly", FocusMode = Control.FocusModeEnum.None, TooltipText = "Fly the camera to this iceberg" };
            var at = r.Skip == null ? r.C : r.Mi.GlobalPosition;
            fly.Pressed += () => FocusEntity(at, 45f);
            row.AddChild(fly);
            _iceList.AddChild(row);
        }
        IceDrawPreview(rooms);
        return _iceStats.Text;
    }

    void IceClearPreview()
    {
        if (_iceOverlay != null && GodotObject.IsInstanceValid(_iceOverlay)) _iceOverlay.QueueFree();
        _iceOverlay = null;
    }

    void IceDrawPreview(List<IceRoom> rooms)
    {
        if (_icePrev == null || !_icePrev.ButtonPressed || rooms.Count == 0) { IceClearPreview(); return; }
        var im = new ImmediateMesh();
        im.SurfaceBegin(Mesh.PrimitiveType.Lines);
        void Ln(Vector3 a, Vector3 b, Color c) { im.SurfaceSetColor(c); im.SurfaceAddVertex(a); im.SurfaceSetColor(c); im.SurfaceAddVertex(b); }
        foreach (var r in rooms)
        {
            if (r.Skip != null) { var p = r.Mi.GlobalPosition; var red = new Color(1f, 0.3f, 0.2f); Ln(p + new Vector3(-4, 0, -4), p + new Vector3(4, 0, 4), red); Ln(p + new Vector3(-4, 0, 4), p + new Vector3(4, 0, -4), red); Ln(p, p + Vector3.Down * 20f, red); continue; }
            float hw = r.W * 0.5f, hl = r.L * 0.5f, top = r.CeilTop - r.FloorTop;
            Vector3 P(int i) => r.Corner((i & 1) != 0 ? hw : -hw, (i & 2) != 0 ? top : 0f, (i & 4) != 0 ? hl : -hl);
            var col = new Color(0.4f, 1f, 0.6f);
            for (int i = 0; i < 8; i++) for (int bit = 1; bit < 8; bit <<= 1) if ((i & bit) == 0) Ln(P(i), P(i | bit), col);
        }
        im.SurfaceEnd();
        if (_iceOverlay == null || !GodotObject.IsInstanceValid(_iceOverlay))
        {
            var mat = new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 112,
            };
            _iceOverlay = new MeshInstance3D { Name = "IceRoomPreview", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = mat };
            AddChild(_iceOverlay);
        }
        _iceOverlay.Mesh = im;
    }

    async Task IceBuildFromUi()
    {
        if (_iceBusy) return;
        _iceBusy = true;
        try
        {
            _iceStatus.Text = "Building…";
            var r = await IceBuild(_ice.Clone(), true);
            _iceStatus.Text = char.ToUpper(r[0]) + r.Substring(1) + (r.StartsWith("placed") ? ". Edit ▸ Undo removes them in one step." : "");
            IceRefresh();
        }
        finally { _iceBusy = false; }
    }

    // ---------------------------------------------------------------- procedural step (rows in both generator modes)
    bool IcebergRoomsStep() => GenS("x28.ice") == "true";

    void IcebergRoomsStepRows(VBoxContainer list)   // Hook (GeneratorStepsStepRows)
    {
        var row = new HBoxContainer();
        var cb = new CheckBox { Text = "Build rooms under icebergs", ButtonPressed = IcebergRoomsStep(), Name = "P28_ice", TooltipText = "After the generator: an underwater build room under the flat underside of each iceberg (ice walls and ceiling, dry inside, a floor players can build on). Room size and parts come from the Iceberg Build Rooms window." };
        cb.Toggled += on => GeneratorStepsSet("x28.ice", on ? "true" : "false");
        row.AddChild(cb);
        row.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        var b = new Button { Text = "Iceberg Settings…", TooltipText = "Iceberg Build Rooms window: room size, height, walls, entrance (its settings are used)" };
        b.Pressed += () => { if (_iceWin == null || !_iceWin.Visible) ToggleIceWindow(); };
        row.AddChild(b);
        list.AddChild(row);
        var sub = new HBoxContainer();
        sub.AddChild(new Control { CustomMinimumSize = new Vector2(28, 0) });
        const string tip = "At most this many rooms, the largest first (0 = one under every iceberg that has room)";
        sub.AddChild(new Label { Text = "at most", TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
        var s = new SpinBox { MinValue = 0, MaxValue = 200, Step = 1, Value = System.Math.Clamp(GeneratorStepsInt("x28.ice.max", 0), 0, 200), TooltipText = tip, CustomMinimumSize = new Vector2(70, 0) };
        s.ValueChanged += v => GeneratorStepsSet("x28.ice.max", ((int)v).ToString(GenInv));
        sub.AddChild(s);
        sub.AddChild(new Label { Text = "rooms (0 = all),", TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
        const string tip2 = "Rooms at least this far apart (icebergs come in clusters: without it the rooms stood side by side). The largest rooms are kept; 0 = no limit";
        sub.AddChild(new Label { Text = "at least", TooltipText = tip2, MouseFilter = Control.MouseFilterEnum.Pass });
        var sp = new SpinBox { MinValue = 0, MaxValue = 5000, Step = 50, Value = System.Math.Clamp(GeneratorStepsInt("x28.ice.spacing", 400), 0, 5000), TooltipText = tip2, CustomMinimumSize = new Vector2(80, 0) };
        sp.ValueChanged += v => GeneratorStepsSet("x28.ice.spacing", ((int)v).ToString(GenInv));
        sub.AddChild(sp);
        sub.AddChild(new Label { Text = "m apart", TooltipText = tip2, MouseFilter = Control.MouseFilterEnum.Pass });
        list.AddChild(sub);
    }

    async Task<string> IcebergRoomsStepAsync(bool ui = true)   // Hook (GeneratorStepsRunGenerators)
    {
        if (_iceWin == null) IceLoadCfg();
        var s = _ice.Clone(); s.SelectedOnly = false;
        string r = await IceBuild(s, ui, null, System.Math.Clamp(GeneratorStepsInt("x28.ice.max", 0), 0, 200), System.Math.Clamp(GeneratorStepsInt("x28.ice.spacing", 400), 0, 5000));
        return "iceberg rooms: " + r;
    }
}
