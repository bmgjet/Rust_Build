using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Island Link window (Tools ▸ Generation ▸ Island Link…) and its procedural step row ("Island link" in both modes of the
// generator window, run after the generator with the other Rust Build generators). Settings in island_link.cfg; the
// step's own values are x28.* generator settings (presets, saved values).
public partial class Main
{
    PanelContainer _nzWin;
    readonly NzSettings _nz = new();
    OptionButton _nzA, _nzB, _nzMode;
    SpinBox _nzWidth, _nzDepth, _nzSlope;
    CheckBox _nzGroupChk;
    Label _nzStatus;
    Button _nzBuildBtn, _nzFindBtn;
    MeshInstance3D _nzOverlay;
    bool _nzBusy, _nzSyncing;

    string NzCfgPath => UserFile("island_link.cfg");
    static readonly string[] NzModes = { "Rail tunnel", "Zip lines", "Rail tunnel + zip lines" };

    void NzLoadCfg()
    {
        var cf = new ConfigFile();
        if (cf.Load(NzCfgPath) != Error.Ok) return;
        _nz.Mode = System.Math.Clamp((int)(long)cf.GetValue("nz", "mode", 2L), 0, 2);
        _nz.Width = (float)(double)cf.GetValue("nz", "width", 16.0); _nz.Depth = (float)(double)cf.GetValue("nz", "depth", 30.0); _nz.Slope = (float)(double)cf.GetValue("nz", "slope", 25.0);
        _nz.Group = (long)cf.GetValue("nz", "group", 1L) != 0;
        _nzNeck = (float)(double)cf.GetValue("nz", "neck", 150.0);   // gen35
    }

    void NzSaveCfg()
    {
        var cf = new ConfigFile();
        cf.SetValue("nz", "mode", _nz.Mode); cf.SetValue("nz", "width", _nz.Width); cf.SetValue("nz", "depth", _nz.Depth); cf.SetValue("nz", "slope", _nz.Slope); cf.SetValue("nz", "group", _nz.Group ? 1 : 0); cf.SetValue("nz", "neck", (double)_nzNeck);
        try { cf.Save(NzCfgPath); } catch { }
    }

    public void ToggleIslandLinkWindow()
    {
        if (_nzWin == null) NzBuildWindow();
        _nzWin.Visible = !_nzWin.Visible;
        if (_nzWin.Visible) { _nzWin.MoveToFront(); NzFillIslands(); }
        else NzClearPreview();
    }

    void NzBuildWindow()
    {
        NzLoadCfg();
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _nzWin = new PanelContainer { Name = "IslandLink", Position = new Vector2(140, 140), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 5);
        var g = new GridContainer { Columns = 2 }; g.AddThemeConstantOverride("h_separation", 10); g.AddThemeConstantOverride("v_separation", 4);
        void Row(string label, Control c, string tip)
        {
            c.TooltipText = tip; c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            g.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass }); g.AddChild(c);
        }
        SpinBox Spin(double min, double max, double step, string suffix) => new SpinBox { MinValue = min, MaxValue = max, Step = step, Suffix = suffix, CustomMinimumSize = new Vector2(130, 0), SelectAllOnFocus = true };
        vb.AddChild(new Label { Text = "Joins two islands across the water between them: a rail in a covered trench under the strait (the cargo ship and boats still pass over it), and / or zip lines between two power line platforms.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0), Modulate = new Color(1, 1, 1, 0.75f) });
        _nzA = new OptionButton(); Row("First island", _nzA, "Auto: the two closest islands (with a rail on both when a rail is built)");
        _nzB = new OptionButton(); Row("Second island", _nzB, "Auto: the island closest to the first one");
        NzRows(Row);   // gen35: pick on map, split at necks
        _nzMode = new OptionButton(); foreach (var m in NzModes) _nzMode.AddItem(m);
        Row("Link", _nzMode, "Rail tunnel: a new rail from a rail on one island, down a ramp into the trench, under the strait and up onto the other island's rail (joined as junctions). Zip lines: a power line platform on each shore whose zip lines reach the other one.");
        _nzWidth = Spin(10, 60, 1, "m"); Row("Tunnel width", _nzWidth, "Inside width of the trench between its walls");
        _nzDepth = Spin(22, 80, 1, "m"); Row("Tunnel depth", _nzDepth, "Rail floor below the sea level under the ship lane. The roof always leaves at least 8 m of water (or the depth that was there), so the cargo ship and boats pass over it.");
        _nzSlope = Spin(5, 40, 1, "%"); Row("Ramp slope", _nzSlope, "Steepest climb of the rail on the ramps and on the land routes to the existing rails");
        vb.AddChild(g);
        _nzGroupChk = new CheckBox { Text = "Group the prefabs (a click selects the whole link)", FocusMode = Control.FocusModeEnum.None };
        vb.AddChild(_nzGroupChk);
        var hb = new HBoxContainer();
        _nzFindBtn = new Button { Text = "Find", FocusMode = Control.FocusModeEnum.None, TooltipText = "Search the best crossing and show it (nothing is placed yet)" };
        _nzFindBtn.Pressed += () => _ = NzFromUi(false);
        _nzBuildBtn = new Button { Text = "Build", FocusMode = Control.FocusModeEnum.None, TooltipText = "Search and build the link as one undo step" };
        _nzBuildBtn.Pressed += () => _ = NzFromUi(true);
        var clr = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None, TooltipText = "Hide the shown crossing" };
        clr.Pressed += NzClearPreview;
        hb.AddChild(_nzFindBtn); hb.AddChild(_nzBuildBtn); hb.AddChild(clr);
        vb.AddChild(hb);
        _nzStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0) };
        _nzStatus.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_nzStatus);
        _nzWin.AddChild(vb);
        _uiLayer.AddChild(_nzWin);
        MakeFloating(_nzWin, "Island Link", 480, 0);
        _nzWin.VisibilityChanged += () => { if (!_nzWin.Visible) { NzClearPreview(); NzLabelsClear(); _nzPick = 0; } };
        NzToUi();
        foreach (var sp in new[] { _nzWidth, _nzDepth, _nzSlope }) sp.ValueChanged += _ => NzFromUiValues();
        _nzMode.ItemSelected += _ => NzFromUiValues();
        _nzA.ItemSelected += _ => NzFromUiValues(); _nzB.ItemSelected += _ => NzFromUiValues();
        _nzGroupChk.Toggled += _ => NzFromUiValues();
    }

    void NzFillIslands()
    {
        if (_nzA == null || _heightRaw == null) return;
        _nzIslands = NzFindIslands();
        foreach (var ob in new[] { _nzA, _nzB })
        {
            int keep = ob.Selected;
            ob.Clear(); ob.AddItem("Auto (closest pair)", 0);
            foreach (var i in _nzIslands) ob.AddItem(NzIslandText(i), i.Index + 1);
            ob.Selected = keep >= 0 && keep < ob.ItemCount ? keep : 0;
        }
        NzFromUiValues();
        NzListIslands();
    }

    void NzToUi()
    {
        _nzSyncing = true;
        _nzMode.Selected = _nz.Mode; _nzWidth.Value = _nz.Width; _nzDepth.Value = _nz.Depth; _nzSlope.Value = _nz.Slope; _nzGroupChk.ButtonPressed = _nz.Group;
        _nzSyncing = false;
    }

    void NzFromUiValues()
    {
        if (_nzSyncing) return;
        _nz.Mode = _nzMode.Selected; _nz.Width = (float)_nzWidth.Value; _nz.Depth = (float)_nzDepth.Value; _nz.Slope = (float)_nzSlope.Value; _nz.Group = _nzGroupChk.ButtonPressed;
        _nz.IslandA = _nzA.Selected - 1; _nz.IslandB = _nzB.Selected - 1;
        NzSaveCfg();
    }

    async Task NzFromUi(bool build)
    {
        if (_nzBusy || world == null) return;
        _nzBusy = true; _nzFindBtn.Disabled = _nzBuildBtn.Disabled = true;
        NzFromUiValues();
        try
        {
            _nzStatus.Text = build ? "Building…" : "Searching…";
            string r = await NzRunWithFallback(_nz.Clone(), true, build);   // gen35
            _nzStatus.Text = r;
            if (build && !r.StartsWith("not") && !r.StartsWith("no ")) { if (_nzOverlay != null && GodotObject.IsInstanceValid(_nzOverlay)) _nzOverlay.QueueFree(); _nzOverlay = null; }
            else NzDraw();
            if (!build && _nzPreview?.Ok == true) NzFocusPreview();
        }
        catch (System.Exception ex) { GD.PrintErr("[islandlink] " + ex); _nzStatus.Text = "failed: " + ex.Message; }
        finally { _nzBusy = false; _nzFindBtn.Disabled = _nzBuildBtn.Disabled = false; }
    }

    void NzFocusPreview()
    {
        var pl = _nzPreview;
        var c = pl.Rail.Count > 0 ? pl.Rail[pl.Rail.Count / 2] : new Vector3(pl.M.X, 0, pl.M.Y);
        float span = pl.Rail.Count > 1 ? new Vector2(pl.Rail[0].X - pl.Rail[^1].X, pl.Rail[0].Z - pl.Rail[^1].Z).Length() : 400f;
        FocusEntity(new Vector3(c.X, 0, -c.Z), Mathf.Clamp(span * 0.6f, 150f, 1500f));
    }

    void NzClearPreview()
    {
        _nzPreview = null;
        if (_nzOverlay != null && GodotObject.IsInstanceValid(_nzOverlay)) _nzOverlay.QueueFree();
        _nzOverlay = null;
    }

    // preview: trench (green = covered, yellow = open cut), land rails (cyan), zip spots + cable (magenta)
    void NzDraw()
    {
        var pl = _nzPreview;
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
        if (pl != null && pl.Ok)
        {
            float lift = 1.5f;
            Vector3 Up(Vector3 p) => new(p.X, Mathf.Max(p.Y, NzG(p.X, p.Z)) + lift, p.Z);
            if (pl.Us != null && pl.U1 > pl.U0)
                for (float u = pl.U0; u < pl.U1; u += 4f)
                {
                    int i = NzIdx(pl, u);
                    var col = NzCovered(pl, i) ? new Color(0.3f, 1f, 0.4f, 0.85f) : new Color(1f, 0.9f, 0.2f, 0.85f);
                    var a = NzAxis3(pl, u); var b = NzAxis3(pl, Mathf.Min(u + 4f, pl.U1));
                    Ribbon(new Vector3(a.X, Mathf.Max(0, NzG(a.X, a.Z)) + lift, a.Z), new Vector3(b.X, Mathf.Max(0, NzG(b.X, b.Z)) + lift, b.Z), _nz.Width * 0.5f, col);
                }
            foreach (var cn in new[] { pl.ConnA, pl.ConnB })
                for (int k = 0; k + 1 < cn.Count; k++) Ribbon(Up(cn[k]), Up(cn[k + 1]), 2.5f, new Color(0.3f, 0.9f, 1f, 0.9f));
            if (pl.Zip != null && pl.Zip.Why == null)
            {
                var col = new Color(1f, 0.35f, 1f, 0.9f);
                foreach (var p in new[] { pl.Zip.PosA, pl.Zip.PosB }) { Ribbon(p + new Vector3(-6, 1, 0), p + new Vector3(6, 1, 0), 6f, col); }
                Ribbon(pl.Zip.PosA + new Vector3(0, 20, 0), pl.Zip.PosB + new Vector3(0, 20, 0), 0.8f, col);
            }
        }
        if (tris == 0) Ribbon(Vector3.Zero, Vector3.Zero, 0, new Color(0, 0, 0, 0));
        im.SurfaceEnd();
        if (_nzOverlay == null || !GodotObject.IsInstanceValid(_nzOverlay))
        {
            var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 10 };
            _nzOverlay = new MeshInstance3D { Name = "IslandLinkPreview", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = mat };
            AddChild(_nzOverlay);
        }
        _nzOverlay.Mesh = im;
    }

    // ---------------------------------------------------------------- procedural step (GeneratorSteps.cs hooks)
    bool IslandLinkOn() => GenS("x28.link") == "true";

    void IslandLinkStepRow(VBoxContainer list)
    {
        var row = new HBoxContainer();
        var cb = new CheckBox { Text = "Island link", ButtonPressed = IslandLinkOn(), Name = "P26_x28_link", TooltipText = "Island Link: joins the two closest islands across the strait with a rail in a covered trench under the water (joined to both islands' rails) and / or zip lines between two power line platforms. Runs after the generator, so the rails exist; the strait stays open for the cargo ship and boats." };
        cb.Toggled += on => GeneratorStepsSet("x28.link", on ? "true" : "false");
        row.AddChild(cb);
        row.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        var b = new Button { Text = "Island Link Settings…", TooltipText = "Island Link window: ramp slope and grouping (its settings are used)" };
        b.Pressed += () => { if (_nzWin == null || !_nzWin.Visible) ToggleIslandLinkWindow(); };
        row.AddChild(b);
        list.AddChild(row);
        var sub = new HBoxContainer();
        sub.AddChild(new Control { CustomMinimumSize = new Vector2(28, 0) });
        var mode = new OptionButton { TooltipText = "What to build across the strait" };
        foreach (var m in NzModes) mode.AddItem(m);
        mode.Selected = System.Math.Clamp(GeneratorStepsInt("x28.mode", 2), 0, 2);
        mode.ItemSelected += i => GeneratorStepsSet("x28.mode", ((int)i).ToString(GenInv));
        sub.AddChild(mode);
        void Spin(string key, int def, int min, int max, string label, string tip)
        {
            sub.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
            var s = new SpinBox { MinValue = min, MaxValue = max, Step = 1, Value = System.Math.Clamp(GeneratorStepsInt(key, def), min, max), TooltipText = tip, CustomMinimumSize = new Vector2(70, 0) };
            s.ValueChanged += v => GeneratorStepsSet(key, ((int)v).ToString(GenInv));
            sub.AddChild(s);
        }
        Spin("x28.width", 16, 10, 60, "width (m)", "Inside width of the trench");
        Spin("x28.depth", 30, 22, 80, "depth (m)", "Rail floor below the sea level under the ship lane");
        list.AddChild(sub);
    }

    public string IslandLinkLastLog = "";
    async Task<string> IslandLinkStepAsync()
    {
        if (world == null || bundles == null) return "island link: no map";
        if (_nzWin == null) NzLoadCfg();
        var s = _nz.Clone();
        s.Mode = System.Math.Clamp(GeneratorStepsInt("x28.mode", 2), 0, 2); s.Width = System.Math.Clamp(GeneratorStepsInt("x28.width", 16), 10, 60); s.Depth = System.Math.Clamp(GeneratorStepsInt("x28.depth", 30), 22, 80);
        s.IslandA = s.IslandB = -1;
        string r = await NzRun(s, true, true);
        if (r.StartsWith("not possible") && s.Mode == 2)   // the rail could not be placed: zip lines alone
        {
            var z = s.Clone(); z.Mode = 1;
            string r2 = await NzRun(z, true, true);
            r = r + " — zip lines alone: " + r2;
        }
        IslandLinkLastLog = r;
        return "island link: " + r;
    }

    // play mode: inside a water trigger (WaterVisibilityTrigger, e.g. a tunnel under the sea) there is no water to swim in
    bool PlayInWaterTrig(Vector3 p)
    {
        if (instances.Count != _envInstCount) { _envInstCount = instances.Count; EnvRegisterVolumePrefabs(); }   // volumes placed this frame
        foreach (var v in _envVols)
        {
            if (!v.G.Water || v.Dead || !GodotObject.IsInstanceValid(v.Host) || !v.Host.IsInsideTree() || !v.Host.IsVisibleInTree() || world == null || !world.IsAncestorOf(v.Host)) continue;
            var xf = v.Host.GlobalTransform * v.Local;
            if ((xf * v.G.C).DistanceTo(p) > (v.G.S * xf.Basis.Scale.Abs()).Length() * 0.5f + 1f) continue;
            v.Inv = xf.AffineInverse();
            if (EnvInside(v, p)) return true;
        }
        return false;
    }
}
