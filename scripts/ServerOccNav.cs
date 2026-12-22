using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// View ▸ Server Data: the server's network occlusion grid (ServerOcclusionFile.cs) and AI nav mesh (ServerNavMeshFile.cs)
// drawn over the map. View only, never saved with the map.
//   Occlusion: blocked 2 m cells as voxels around the camera (coloured by height; cells above the terrain surface are
//   rocks), optionally cut at a height, or one horizontal layer seen through the terrain; a probe (click A, click B) runs the
//   server's own player-to-player line of sight test and shows the cells it walked.
//   Nav mesh: the polygons of the tiles around the camera on their detail surface, coloured by area, walk flags or tile.
// Visibility API for other features (demo playback): ServerOcclusionVisible(fromFeet, toFeet) in Godot space.
public partial class Main
{
    ServerOcclusionGrid _occ;
    ServerNavMesh _nav;
    ServerOceanPatrol _patrol;
    string _sdMapFile;
    Label _sdPatFile, _sdPatInfo; CheckBox _sdPatShowCb; FileDialog _sdPatDlg; MeshInstance3D _sdPatLine; ImmediateMesh _sdPatIm; bool _sdPatShow = true;
    PanelContainer _sdPanel; TabContainer _sdTabs;
    Label _sdOccFile, _sdOccInfo, _sdOccProbeLbl, _sdOccLegend, _sdNavFile, _sdNavInfo, _sdNavLegend, _sdOccHLbl, _sdOccRLbl, _sdNavRLbl;
    CheckBox _sdOccShowCb, _sdOccFollowCb, _sdOccCutCb, _sdOccFeetCb, _sdNavShowCb, _sdNavLinesCb;
    OptionButton _sdOccModeOb, _sdNavColOb;
    HSlider _sdOccRadius, _sdOccHeight, _sdNavRadius;
    Button _sdOccProbeBtn;
    FileDialog _sdOccDlg, _sdNavDlg;
    Node3D _sdRoot;
    MultiMeshInstance3D _sdOccMmi, _sdProbeCellsMmi;
    MeshInstance3D _sdProbeLine; ImmediateMesh _sdProbeIm; Label3D _sdProbeLabel;
    ShaderMaterial _sdVoxMat, _sdNavMat; StandardMaterial3D _sdXrayMat, _sdLineMat;
    bool _sdOccShow = true, _sdOccFollow = true, _sdOccCut, _sdOccFeet = true, _sdNavShow = true, _sdNavLines = true;
    int _sdOccMode, _sdNavColour;
    float _sdOccR = 100f, _sdOccH = 0f, _sdNavR = 300f;
    bool _sdOccDirty, _sdOccBusy;
    Vector3 _sdOccBuiltAt = new(float.NaN, 0, 0);
    Task<(float[] buf, int n, int blocked, int rocks)> _sdOccTask;
    // probe: 0 off, 1 waiting for A, 2 waiting for B, 3 shown
    int _sdProbeState; Vector3 _sdProbeA, _sdProbeB; string _sdProbeText = "";
    // nav mesh tiles drawn around the camera
    readonly Dictionary<(int, int, int), MeshInstance3D> _sdNavTiles = new();
    Vector3 _sdNavBuiltAt = new(float.NaN, 0, 0); bool _sdNavDirty;
    readonly Queue<(int, int, int)> _sdNavQueue = new();
    float _sdUiT;
    int _sdOccLastCount, _sdOccLastBlocked, _sdOccLastRocks;

    const string SdVoxShader = @"shader_type spatial;
render_mode unshaded, cull_back, depth_draw_opaque;
uniform float bias = 2.6;
void vertex() {
    vec4 vp = MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
    float d = length(vp.xyz);
    vp.xyz *= max(d - bias, 0.05) / max(d, 0.0001);
    POSITION = PROJECTION_MATRIX * vp;
}
void fragment() {
    vec3 l = normalize((VIEW_MATRIX * vec4(0.35, 0.85, 0.4, 0.0)).xyz);
    float s = 0.5 + 0.5 * clamp(dot(NORMAL, l), 0.0, 1.0);
    ALBEDO = COLOR.rgb * s;
}";
    const string SdNavShader = @"shader_type spatial;
render_mode unshaded, cull_disabled, blend_mix, depth_draw_never;
uniform float bias = 0.6;
uniform float alpha = 0.6;
void vertex() {
    vec4 vp = MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
    float d = length(vp.xyz);
    vp.xyz *= max(d - bias, 0.05) / max(d, 0.0001);
    POSITION = PROJECTION_MATRIX * vp;
}
void fragment() {
    ALBEDO = COLOR.rgb;
    ALPHA = alpha * COLOR.a;
}";

    static Vector3 SdU2G(float x, float y, float z) => new(x, y, -z);

    // Demo Player line of sight (DemoOverlay.cs IDemoVisibility): with an occlusion file for the open map loaded, the
    // visibility colours follow the server's grid instead of the ray cast (option in the Occlusion tab, on by default).
    sealed class SdDemoVisibility : IDemoVisibility
    {
        readonly Main _m;
        public SdDemoVisibility(Main m) { _m = m; }
        public string Name => "server occlusion grid" + (_m._occ != null ? " (" + System.IO.Path.GetFileName(_m._occ.Path) + ")" : "");
        public bool CanSee(Vector3 eye, Vector3 target) => _m.ServerOcclusionVisibleEyes(eye, target);
    }
    SdDemoVisibility _sdDemoVis; bool _sdDemoUse = true; CheckBox _sdDemoCb;
    void SdSyncDemoVisibility()
    {
        bool want = _occ != null && !_occ.SizeGuessed && _sdDemoUse;
        _sdDemoVis ??= new SdDemoVisibility(this);
        if (want && _demVisProvider == null) DemoSetVisibilityProvider(_sdDemoVis);
        else if (!want && _demVisProvider == _sdDemoVis) DemoSetVisibilityProvider(null);
    }
    static string SdBytes(long b) => b >= 1 << 20 ? $"{b / 1048576.0:0.#} MB" : $"{b / 1024.0:0.#} KB";

    // ------------------------------------------------------------------ public visibility API
    public bool ServerOcclusionLoaded => _occ != null;
    // Server semantics (BasePlayer.OcclusionLineOfSight): positions are the players' transform positions (feet, Godot space);
    // the server adds 1.5 m eye height. True when no occlusion file is loaded, when either player is outside the grid
    // (x/z off the map or eyes outside world y −101 … +99 m), when they are closer than 25 grid cells (Manhattan, 2 m cells)
    // or when the grid line between the eye cells is clear.
    public bool ServerOcclusionVisible(Vector3 fromFeet, Vector3 toFeet) =>
        ServerOcclusionVisibleEyes(fromFeet + Vector3.Up * ServerOcclusionGrid.EyeOffset, toFeet + Vector3.Up * ServerOcclusionGrid.EyeOffset);
    public bool ServerOcclusionVisibleEyes(Vector3 fromEye, Vector3 toEye) =>
        _occ == null || _occ.VisibleEyes(fromEye.X, fromEye.Y, -fromEye.Z, toEye.X, toEye.Y, -toEye.Z, out _);
    // "visible" | "blocked" | "outside grid" | "too close" | "no occlusion file" — the reason behind ServerOcclusionVisible.
    public string ServerOcclusionReason(Vector3 fromFeet, Vector3 toFeet)
    {
        if (_occ == null) return "no occlusion file";
        var a = fromFeet + Vector3.Up * ServerOcclusionGrid.EyeOffset; var b = toFeet + Vector3.Up * ServerOcclusionGrid.EyeOffset;
        _occ.VisibleEyes(a.X, a.Y, -a.Z, b.X, b.Y, -b.Z, out var why);
        return why switch { ServerOcclusionGrid.Why.Blocked => "blocked", ServerOcclusionGrid.Why.OutsideGrid => "outside grid", ServerOcclusionGrid.Why.TooClose => "too close", _ => "visible" };
    }

    // ------------------------------------------------------------------ menu actions
    public void ShowServerDataPanel(int tab)
    {
        if (_sdPanel == null || !IsInstanceValid(_sdPanel)) BuildServerDataPanel();
        _sdPanel.Visible = true;
        _sdPanel.MoveToFront();
        if (tab >= 0) _sdTabs.CurrentTab = tab;
        SdRefreshUi();
    }

    void SdOpenOccDialog()
    {
        ShowServerDataPanel(0);
        if (_sdOccDlg == null)
        {
            _sdOccDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Load server occlusion file (<map>_occlusion_3.dat)", OkButtonText = "Load" };
            _sdOccDlg.AddFilter("*.dat", "Server occlusion grid");
            _sdOccDlg.FileSelected += f => { _sdOccDlg.Hide(); SlowOp("Loading occlusion file", () => SdLoadOcc(f), System.IO.Path.GetFileName(f)); };
            AddChild(_sdOccDlg);
        }
        SdSuggest(_sdOccDlg, SdOccSuggestion());
        _sdOccDlg.PopupCenteredRatio(0.7f);
    }

    void SdOpenNavDialog()
    {
        ShowServerDataPanel(1);
        if (_sdNavDlg == null)
        {
            _sdNavDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Load server nav mesh file (<save name>.navmesh)", OkButtonText = "Load" };
            _sdNavDlg.AddFilter("*.navmesh", "Server nav mesh");
            _sdNavDlg.FileSelected += f => { _sdNavDlg.Hide(); SlowOp("Loading nav mesh file", () => SdLoadNav(f), System.IO.Path.GetFileName(f)); };
            AddChild(_sdNavDlg);
        }
        SdSuggest(_sdNavDlg, SdNavSuggestion());
        _sdNavDlg.PopupCenteredRatio(0.7f);
    }

    static void SdSuggest(FileDialog d, string file)
    {
        if (string.IsNullOrEmpty(file)) return;
        string dir = System.IO.Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir)) d.CurrentDir = dir;
        if (System.IO.File.Exists(file)) d.CurrentFile = System.IO.Path.GetFileName(file);
    }

    // The server writes "<map file name>_occlusion_3.dat" next to the map (ServerOcclusion.SubGridFilePath).
    string SdOccSuggestion() => string.IsNullOrEmpty(MapFile) ? null : ServerOcclusionGrid.FileNameFor(MapFile);

    // The nav mesh is saved next to the .sav: Path.ChangeExtension(save, ".navmesh"). Save names: procedural
    // "<name>.<size>.<seed>.<save version>.sav" (= the map name with .sav), custom maps from a URL "<name>.<save version>.sav"
    // where the map file is "<name>_<url hash>.map".
    string SdNavSuggestion()
    {
        if (string.IsNullOrEmpty(MapFile)) return null;
        string dir = System.IO.Path.GetDirectoryName(MapFile) ?? "";
        if (!System.IO.Directory.Exists(dir)) return null;
        string bas = System.IO.Path.GetFileNameWithoutExtension(MapFile);
        var exact = System.IO.Path.Combine(dir, bas + ".navmesh");
        if (System.IO.File.Exists(exact)) return exact;
        string stem = System.Text.RegularExpressions.Regex.Replace(bas, @"_\d+$", "");
        try
        {
            var all = System.IO.Directory.GetFiles(dir, "*.navmesh");
            var pick = all.Where(f => System.IO.Path.GetFileName(f).StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)).OrderByDescending(System.IO.File.GetLastWriteTimeUtc).FirstOrDefault()
                ?? all.OrderByDescending(System.IO.File.GetLastWriteTimeUtc).FirstOrDefault();
            return pick ?? System.IO.Path.Combine(dir, stem + ".navmesh");
        }
        catch { return null; }
    }

    float SdMapSize() => _heightSize > 0 ? _heightSize : 0f;

    public string SdLoadOcc(string path)
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _occ = ServerOcclusionGrid.Load(path, SdMapSize());
            _sdMapFile = MapFile;
            _sdOccDirty = true; SdProbeClear(); SdSyncDemoVisibility();
            string r = $"loaded {System.IO.Path.GetFileName(path)} in {sw.ElapsedMilliseconds} ms: {_occ.ChunkCountX}×{_occ.ChunkCountY}×{_occ.ChunkCountZ} chunks, {_occ.ChunksWithData} with cells, {_occ.BlockedCells:N0} blocked cells";
            GD.Print("[serverdata] occlusion " + r);
            ShowServerDataPanel(0);
            return "ok " + r;
        }
        catch (Exception ex)
        {
            _occ = null; SdOccClearViz(); SdSyncDemoVisibility();
            string m = $"Could not read the occlusion file {System.IO.Path.GetFileName(path)}: {ex.Message}";
            GD.Print("[serverdata] " + m);
            if (_status != null) _status.Text = m;
            ShowServerDataPanel(0);
            if (_sdOccInfo != null) _sdOccInfo.Text = m;
            return "FAIL " + m;
        }
    }

    public string SdLoadNav(string path)
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _nav = ServerNavMesh.Load(path);
            _sdMapFile = MapFile;
            SdNavClearTiles(); _sdNavDirty = true;
            string r = $"loaded {System.IO.Path.GetFileName(path)} in {sw.ElapsedMilliseconds} ms: {_nav.Tiles.Count} tiles, {_nav.Polys:N0} polygons";
            GD.Print("[serverdata] nav mesh " + r + (_nav.Warnings.Count > 0 ? " (" + string.Join("; ", _nav.Warnings) + ")" : ""));
            ShowServerDataPanel(1);
            return "ok " + r;
        }
        catch (Exception ex)
        {
            _nav = null; SdNavClearTiles();
            string m = $"Could not read the nav mesh file {System.IO.Path.GetFileName(path)}: {ex.Message}";
            GD.Print("[serverdata] " + m);
            if (_status != null) _status.Text = m;
            ShowServerDataPanel(1);
            if (_sdNavInfo != null) _sdNavInfo.Text = m;
            return "FAIL " + m;
        }
    }

    void SdUnloadAll() { SdUnloadOcc(); SdUnloadNav(); SdUnloadPatrol(); }
    void SdUnloadPatrol() { _patrol = null; SdPatrolDraw(); SdRefreshUi(); }
    void SdTogglePatrolShow() { _sdPatShow = !_sdPatShow; if (_patrol == null) SdOpenPatrolDialog(); SdPatrolDraw(); SdRefreshUi(); }

    // Newer servers cache the cargo ship's ocean loop next to the map: "<map file name>_oceanpatrol_1.dat".
    string SdPatrolSuggestion() => string.IsNullOrEmpty(MapFile) ? null : ServerOceanPatrol.FileNameFor(MapFile);
    void SdOpenPatrolDialog()
    {
        ShowServerDataPanel(2);
        if (_sdPatDlg == null)
        {
            _sdPatDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Load server ocean patrol file (<map>_oceanpatrol_1.dat)", OkButtonText = "Load" };
            _sdPatDlg.AddFilter("*.dat", "Server ocean patrol route");
            _sdPatDlg.FileSelected += f => { _sdPatDlg.Hide(); SdLoadPatrol(f); };
            AddChild(_sdPatDlg);
        }
        SdSuggest(_sdPatDlg, SdPatrolSuggestion());
        _sdPatDlg.PopupCenteredRatio(0.7f);
    }

    public string SdLoadPatrol(string path)
    {
        try
        {
            _patrol = ServerOceanPatrol.Load(path);
            _sdMapFile = MapFile; _sdPatShow = true;
            SdPatrolDraw();
            string r = $"loaded {System.IO.Path.GetFileName(path)}: {_patrol.Points.Count} points, {_patrol.Length / 1000f:0.0} km loop";
            GD.Print("[serverdata] ocean patrol " + r);
            ShowServerDataPanel(2);
            return "ok " + r;
        }
        catch (Exception ex)
        {
            _patrol = null; SdPatrolDraw();
            string m = $"Could not read the ocean patrol file {System.IO.Path.GetFileName(path)}: {ex.Message}";
            GD.Print("[serverdata] " + m);
            if (_status != null) _status.Text = m;
            ShowServerDataPanel(2);
            if (_sdPatInfo != null) _sdPatInfo.Text = m;
            return "FAIL " + m;
        }
    }

    void SdPatrolDraw()
    {
        if (_patrol == null || !_sdPatShow) { if (_sdPatLine != null && IsInstanceValid(_sdPatLine)) _sdPatLine.Visible = false; return; }
        SdEnsureRoot();
        if (_sdPatLine == null || !IsInstanceValid(_sdPatLine))
        {
            _sdPatIm = new ImmediateMesh();
            _sdPatLine = new MeshInstance3D { Name = "OceanPatrol", Mesh = _sdPatIm, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, ExtraCullMargin = 16384f };
            _sdRoot.AddChild(_sdPatLine);
        }
        _sdPatIm.ClearSurfaces();
        _sdPatIm.SurfaceBegin(Godot.Mesh.PrimitiveType.Lines, _sdLineMat);
        var pts = _patrol.Points; var line = new Color(0.2f, 0.95f, 1f); var node = new Color(1f, 1f, 1f, 0.9f);
        void L(Vector3 a, Vector3 b, Color c) { _sdPatIm.SurfaceSetColor(c); _sdPatIm.SurfaceAddVertex(a); _sdPatIm.SurfaceSetColor(c); _sdPatIm.SurfaceAddVertex(b); }
        for (int i = 0; i < pts.Count; i++)
        {
            var q = pts[(i + 1) % pts.Count];
            var a = SdU2G(pts[i].x, pts[i].y + 1f, pts[i].z); var b = SdU2G(q.x, q.y + 1f, q.z);
            for (int k = 0; k < 3; k++) { var o = Vector3.Up * (k * 0.8f); L(a + o, b + o, line); }
            L(a, a + Vector3.Up * 12f, node);
            // arrow head halfway, pointing to the next node
            var dir = (b - a).Normalized(); var side = new Vector3(-dir.Z, 0, dir.X); var mid = (a + b) * 0.5f + Vector3.Up * 0.8f;
            L(mid, mid - dir * 8f + side * 5f, line); L(mid, mid - dir * 8f - side * 5f, line);
        }
        _sdPatIm.SurfaceEnd();
        _sdPatLine.Visible = true;
    }
    void SdUnloadOcc() { _occ = null; SdOccClearViz(); SdProbeClear(); SdSyncDemoVisibility(); SdRefreshUi(); }
    void SdUnloadNav() { _nav = null; SdNavClearTiles(); SdRefreshUi(); }

    void SdToggleOccShow() { _sdOccShow = !_sdOccShow; _sdOccDirty = true; if (_occ == null) SdOpenOccDialog(); SdRefreshUi(); }
    void SdToggleNavShow() { _sdNavShow = !_sdNavShow; _sdNavDirty = true; if (_nav == null) SdOpenNavDialog(); SdRefreshUi(); }
    void SdStartProbe()
    {
        if (_occ == null) { SdOpenOccDialog(); return; }
        ShowServerDataPanel(0);
        _sdProbeState = 1; _sdProbeText = "Click point A (a player's feet) in the 3D view. Esc cancels.";
        SdRefreshUi();
    }

    // ------------------------------------------------------------------ panel
    void BuildServerDataPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _sdPanel = new PanelContainer { Name = "ServerDataPanel", Position = new Vector2(vs.X - 420, 90), Size = new Vector2(400, 560) };
        _sdTabs = new TabContainer { CustomMinimumSize = new Vector2(384, 0) };
        Label Wrap(string t, bool dim = false) { var l = new Label { Text = t, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(370, 0) }; if (dim) l.Modulate = new Color(0.78f, 0.84f, 0.95f); return l; }
        HBoxContainer Row(params Control[] c) { var h = new HBoxContainer(); foreach (var x in c) h.AddChild(x); return h; }
        HSlider Slider(double min, double max, double step, double v, string tip) => new() { MinValue = min, MaxValue = max, Step = step, Value = v, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = tip };

        // occlusion tab
        var ob = new VBoxContainer { Name = "Occlusion" };
        ob.AddThemeConstantOverride("separation", 5);
        ob.AddChild(Wrap("The server only sends you another player when this grid says you could see each other (terrain and big rocks block, buildings do not).", true));
        _sdOccFile = new Label { Text = "No file loaded", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        var oLoad = new Button { Text = "Load…", TooltipText = "The server writes <map name>_occlusion_3.dat next to the map in its server folder" };
        oLoad.Pressed += SdOpenOccDialog;
        var oUnload = new Button { Text = "Unload" };
        oUnload.Pressed += SdUnloadOcc;
        ob.AddChild(Row(_sdOccFile, oLoad, oUnload));
        _sdOccInfo = Wrap("", true);
        ob.AddChild(_sdOccInfo);
        _sdOccShowCb = new CheckBox { Text = "Show", ButtonPressed = _sdOccShow };
        _sdOccShowCb.Toggled += on => { _sdOccShow = on; _sdOccDirty = true; };
        _sdOccModeOb = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _sdOccModeOb.AddItem("Blocked cells (voxels)"); _sdOccModeOb.AddItem("Height slice (see-through)");
        _sdOccModeOb.Selected = _sdOccMode;
        _sdOccModeOb.ItemSelected += i => { _sdOccMode = (int)i; _sdOccDirty = true; SdRefreshUi(); };
        ob.AddChild(Row(_sdOccShowCb, _sdOccModeOb));
        _sdOccRadius = Slider(20, 400, 10, _sdOccR, "Cells are drawn within this distance of the camera (lower = faster)");
        _sdOccRLbl = new Label { CustomMinimumSize = new Vector2(64, 0) };
        _sdOccRadius.ValueChanged += v => { _sdOccR = (float)v; _sdOccRLbl.Text = $"{v:0} m"; _sdOccDirty = true; };
        ob.AddChild(Row(new Label { Text = "Radius" }, _sdOccRadius, _sdOccRLbl));
        _sdOccHeight = Slider(-100, 98, 2, _sdOccH, "Height of the slice / cut (world metres; the grid covers −100 … +99 m)");
        _sdOccHLbl = new Label { CustomMinimumSize = new Vector2(64, 0) };
        _sdOccHeight.ValueChanged += v => { _sdOccH = (float)v; _sdOccHLbl.Text = $"{v:0} m"; if (!_sdOccFollow) _sdOccDirty = true; };
        ob.AddChild(Row(new Label { Text = "Height" }, _sdOccHeight, _sdOccHLbl));
        _sdOccFollowCb = new CheckBox { Text = "Follow camera height", ButtonPressed = _sdOccFollow };
        _sdOccFollowCb.Toggled += on => { _sdOccFollow = on; _sdOccDirty = true; SdRefreshUi(); };
        _sdOccCutCb = new CheckBox { Text = "Cut voxels at height", ButtonPressed = _sdOccCut, TooltipText = "Hide blocked cells above the height to look inside (caves, tunnels)" };
        _sdOccCutCb.Toggled += on => { _sdOccCut = on; _sdOccDirty = true; };
        ob.AddChild(Row(_sdOccFollowCb, _sdOccCutCb));
        _sdOccLegend = Wrap("", true);
        ob.AddChild(_sdOccLegend);
        ob.AddChild(new HSeparator());
        ob.AddChild(new Label { Text = "Can A see B? (the server's test)" });
        _sdOccProbeBtn = new Button { Text = "Pick A and B", TooltipText = "Click two points in the 3D view; the line turns green (the server would send the players to each other) or red (hidden)" };
        _sdOccProbeBtn.Pressed += SdStartProbe;
        var pClear = new Button { Text = "Clear" };
        pClear.Pressed += () => { SdProbeClear(); SdRefreshUi(); };
        _sdOccFeetCb = new CheckBox { Text = "Points are feet (+1.5 m eyes)", ButtonPressed = _sdOccFeet, TooltipText = "On: like players standing there (the server adds 1.5 m). Off: the points themselves are the eyes." };
        _sdOccFeetCb.Toggled += on => { _sdOccFeet = on; if (_sdProbeState == 3) SdProbeRun(); SdRefreshUi(); };
        ob.AddChild(Row(_sdOccProbeBtn, pClear, _sdOccFeetCb));
        _sdOccProbeLbl = Wrap("");
        ob.AddChild(_sdOccProbeLbl);
        _sdDemoCb = new CheckBox { Text = "Demo Player: colour players by this grid", ButtonPressed = _sdDemoUse, TooltipText = "On: while this file is loaded the Demo Player shows a player as seen (green) or hidden (red) the way the server decides it. Off: the Demo Player ray-casts terrain and colliders." };
        _sdDemoCb.Toggled += on => { _sdDemoUse = on; SdSyncDemoVisibility(); };
        ob.AddChild(_sdDemoCb);
        _sdTabs.AddChild(ob);

        // nav mesh tab
        var nb = new VBoxContainer { Name = "Nav Mesh" };
        nb.AddThemeConstantOverride("separation", 5);
        nb.AddChild(Wrap("Where the server's AI (scientists, animals) can walk. The server saves it next to its save file as <save name>.navmesh.", true));
        _sdNavFile = new Label { Text = "No file loaded", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        var nLoad = new Button { Text = "Load…" };
        nLoad.Pressed += SdOpenNavDialog;
        var nUnload = new Button { Text = "Unload" };
        nUnload.Pressed += SdUnloadNav;
        nb.AddChild(Row(_sdNavFile, nLoad, nUnload));
        _sdNavShowCb = new CheckBox { Text = "Show", ButtonPressed = _sdNavShow };
        _sdNavShowCb.Toggled += on => { _sdNavShow = on; _sdNavDirty = true; };
        _sdNavColOb = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _sdNavColOb.AddItem("Colour by area"); _sdNavColOb.AddItem("Colour by walk flags"); _sdNavColOb.AddItem("Colour by tile");
        _sdNavColOb.Selected = _sdNavColour;
        _sdNavColOb.ItemSelected += i => { _sdNavColour = (int)i; SdNavClearTiles(); _sdNavDirty = true; SdRefreshUi(); };
        nb.AddChild(Row(_sdNavShowCb, _sdNavColOb));
        _sdNavRadius = Slider(50, 2000, 50, _sdNavR, "Tiles are drawn within this distance of the camera");
        _sdNavRLbl = new Label { CustomMinimumSize = new Vector2(64, 0) };
        _sdNavRadius.ValueChanged += v => { _sdNavR = (float)v; _sdNavRLbl.Text = $"{v:0} m"; _sdNavDirty = true; };
        nb.AddChild(Row(new Label { Text = "Radius" }, _sdNavRadius, _sdNavRLbl));
        _sdNavLinesCb = new CheckBox { Text = "Polygon outlines", ButtonPressed = _sdNavLines };
        _sdNavLinesCb.Toggled += on => { _sdNavLines = on; SdNavClearTiles(); _sdNavDirty = true; };
        nb.AddChild(_sdNavLinesCb);
        _sdNavLegend = Wrap("", true);
        nb.AddChild(_sdNavLegend);
        _sdNavInfo = Wrap("", true);
        nb.AddChild(_sdNavInfo);
        _sdTabs.AddChild(nb);

        // ocean patrol tab
        var pb = new VBoxContainer { Name = "Ocean Patrol" };
        pb.AddThemeConstantOverride("separation", 5);
        pb.AddChild(Wrap("The cargo ship's loop around the island. Newer servers save it next to the map as <map name>_oceanpatrol_1.dat.", true));
        _sdPatFile = new Label { Text = "No file loaded", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        var pLoad = new Button { Text = "Load…" };
        pLoad.Pressed += SdOpenPatrolDialog;
        var pUnload = new Button { Text = "Unload" };
        pUnload.Pressed += SdUnloadPatrol;
        pb.AddChild(Row(_sdPatFile, pLoad, pUnload));
        _sdPatShowCb = new CheckBox { Text = "Show", ButtonPressed = _sdPatShow };
        _sdPatShowCb.Toggled += on => { _sdPatShow = on; SdPatrolDraw(); };
        pb.AddChild(_sdPatShowCb);
        _sdPatInfo = Wrap("", true);
        pb.AddChild(_sdPatInfo);
        _sdTabs.AddChild(pb);

        _sdPanel.AddChild(_sdTabs);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_sdPanel);
        MakeFloating(_sdPanel, "Server Data", 400, 560);
        _sdOccRLbl.Text = $"{_sdOccR:0} m"; _sdOccHLbl.Text = $"{_sdOccH:0} m"; _sdNavRLbl.Text = $"{_sdNavR:0} m";
    }

    void SdRefreshUi()
    {
        if (_sdPanel == null || !IsInstanceValid(_sdPanel)) return;
        _sdOccShowCb.SetPressedNoSignal(_sdOccShow); _sdNavShowCb.SetPressedNoSignal(_sdNavShow);
        _sdOccModeOb.Selected = _sdOccMode; _sdNavColOb.Selected = _sdNavColour;
        _sdOccHeight.Editable = !_sdOccFollow;
        if (!_sdOccHeight.HasFocus()) _sdOccHeight.SetValueNoSignal(_sdOccH);
        _sdOccHLbl.Text = $"{_sdOccH:0} m";
        _sdOccCutCb.Disabled = _sdOccMode != 0;
        if (_occ == null) { _sdOccFile.Text = "No file loaded"; if (!_sdOccInfo.Text.StartsWith("Could not")) _sdOccInfo.Text = "Load the server's <map>_occlusion_3.dat (from the server folder, next to the map)."; }
        else
        {
            _sdOccFile.Text = System.IO.Path.GetFileName(_occ.Path); _sdOccFile.TooltipText = _occ.Path;
            long cells = (long)_occ.SubX * _occ.SubY * _occ.SubZ;
            _sdOccInfo.Text = $"Grid {_occ.SubX} × {_occ.SubY} × {_occ.SubZ} cells of 2 m ({_occ.ChunkCountX} × {_occ.ChunkCountY} × {_occ.ChunkCountZ} chunks of 16 m) for a {_occ.MapSize:0} m map"
                + (_occ.SizeGuessed ? " (size guessed — open the map it belongs to)" : "") + "; heights −100 … +99 m.\n"
                + $"{_occ.BlockedCells:N0} blocked cells ({100.0 * _occ.BlockedCells / Math.Max(1, cells):0.#} %), {_occ.ChunksWithData:N0} chunks checked, rocks {(_occ.IncludeRocks ? "included" : "not included")}, {SdBytes(_occ.FileBytes)}."
                + (_sdOccMmi != null && IsInstanceValid(_sdOccMmi) && _sdOccMmi.Visible ? $"\nDrawn: {_sdOccLastCount:N0} cells" + (_sdOccMode == 0 ? $" ({_sdOccLastRocks:N0} above the terrain)." : $", {_sdOccLastBlocked:N0} blocked at {_sdOccH:0} m.") : "");
        }
        _sdOccLegend.Text = _sdOccMode == 0
            ? "Voxels: blocked cells next to open air, coloured by height (blue low → yellow high); purple = blocked above the terrain surface (rocks)."
            : "Slice: red = blocked, faint green = open, drawn through the terrain at the slice height.";
        _sdOccProbeLbl.Text = _sdProbeText;
        _sdOccProbeBtn.Text = _sdProbeState is 1 or 2 ? "Picking…" : "Pick A and B";
        if (_nav == null) { _sdNavFile.Text = "No file loaded"; if (!_sdNavInfo.Text.StartsWith("Could not")) _sdNavInfo.Text = "Load the server's .navmesh (saved next to the .sav in the server folder)."; }
        else
        {
            _sdNavFile.Text = System.IO.Path.GetFileName(_nav.Path); _sdNavFile.TooltipText = _nav.Path;
            _sdNavInfo.Text = SdNavStats();
        }
        _sdPatShowCb.SetPressedNoSignal(_sdPatShow);
        if (_patrol == null) { _sdPatFile.Text = "No file loaded"; if (!_sdPatInfo.Text.StartsWith("Could not")) _sdPatInfo.Text = "Load the server's <map>_oceanpatrol_1.dat (next to the map in the server folder)."; }
        else
        {
            _sdPatFile.Text = System.IO.Path.GetFileName(_patrol.Path); _sdPatFile.TooltipText = _patrol.Path;
            float minX = _patrol.Points.Min(q => q.x), maxX = _patrol.Points.Max(q => q.x), minZ = _patrol.Points.Min(q => q.z), maxZ = _patrol.Points.Max(q => q.z);
            _sdPatInfo.Text = $"{_patrol.Points.Count} points, a {_patrol.Length / 1000f:0.0} km closed loop at sea level (cyan; the arrows show the order of the points).\nSpans x {minX:0} … {maxX:0} m, z {minZ:0} … {maxZ:0} m.";
        }
        _sdNavLegend.Text = _sdNavColour switch
        {
            0 => "Area: teal = walkable, orange = door, yellow = door leaf, other colours = other areas.",
            1 => "Walk flags: green = walkable, orange = door, purple = NPC door, red = not walkable (flag off).",
            _ => "Tile: each nav mesh tile in its own colour.",
        };
    }

    string _sdNavStatsCache; ServerNavMesh _sdNavStatsFor;
    string SdNavStats()
    {
        var n = _nav;
        if (_sdNavStatsFor == n && _sdNavStatsCache != null) return _sdNavStatsCache;
        var areas = new SortedDictionary<byte, long>(); long walk = 0, door = 0, npcDoor = 0, noWalk = 0;
        foreach (var t in n.Tiles.Values)
            for (int i = 0; i < t.PolyCount; i++)
            {
                if (t.PolyType[i] != 0) continue;
                areas[t.PolyArea[i]] = (areas.TryGetValue(t.PolyArea[i], out var c) ? c : 0) + 1;
                ushort f = t.PolyFlags[i];
                if ((f & ServerNavMesh.FlagWalk) != 0) walk++; else noWalk++;
                if ((f & ServerNavMesh.FlagDoor) != 0) door++;
                if ((f & ServerNavMesh.FlagNpcDoor) != 0) npcDoor++;
            }
        var sb = new System.Text.StringBuilder();
        sb.Append($"{n.Tiles.Count:N0} tiles of {n.TilesX} × {n.TilesY}, {n.Polys:N0} polygons, {n.DetailTris:N0} surface triangles");
        if (n.OffMeshCons > 0) sb.Append($", {n.OffMeshCons} off-mesh links");
        sb.Append($"\nAreas: {string.Join(", ", areas.Select(kv => $"{ServerNavMesh.AreaName(kv.Key)} {kv.Value:N0}"))}");
        sb.Append($"\nFlags: walkable {walk:N0}, not walkable {noWalk:N0}, door {door:N0}, NPC door {npcDoor:N0}");
        sb.Append($"\nBuild: {n.Params}");
        if (n.ParamsHiRes.CellSize > 0 && Math.Abs(n.ParamsHiRes.CellSize - n.Params.CellSize) > 1e-5f) sb.Append($"\nHi-res (monuments, bases, tunnels): cell {n.ParamsHiRes.CellSize:0.###} m, tile {n.ParamsHiRes.TileSize:0} cells");
        float bw = n.BoundsEX * 2f;
        sb.Append($"\nBounds {bw:0} × {n.BoundsEZ * 2f:0} m, y {n.BMinY:0} … {n.BMaxY:0} m; file v{n.Version}, {(n.Compressed ? "LZ4" : "uncompressed")}, {SdBytes(n.FileBytes)}");
        if (n.Segments > 0) sb.Append($", {n.Segments} delta save(s) applied");
        if (n.PendingTiles.Count > 0) sb.Append($"\n{n.PendingTiles.Count} tiles were waiting for a rebuild when the server saved.");
        if (n.TilesX * n.TilesY > n.Tiles.Count) sb.Append($"\n{n.TilesX * n.TilesY - n.Tiles.Count:N0} tiles have no nav mesh (open sea or nothing walkable).");
        if (SdMapSize() > 0 && bw > 0 && Math.Abs(bw - SdMapSize()) > 1f) sb.Append($"\nNote: made for a {bw:0} m map, the open map is {SdMapSize():0} m.");
        foreach (var w in n.Warnings) sb.Append("\n" + w);
        _sdNavStatsFor = n; _sdNavStatsCache = sb.ToString();
        return _sdNavStatsCache;
    }

    // ------------------------------------------------------------------ per-frame
    void ServerDataTick(float dt)
    {
        if (_occ == null && _nav == null && _patrol == null && _sdProbeState == 0) return;
        if (_cam == null || !IsInstanceValid(_cam)) return;
        if ((_occ != null || _nav != null || _patrol != null) && _sdMapFile != MapFile)
        {
            // another map was opened: the grid offsets / tiles belong to the old one
            GD.Print("[serverdata] map changed — server data unloaded");
            SdUnloadAll(); return;
        }
        SdEnsureRoot();
        var cp = _cam.GlobalPosition;
        if (_occ != null && _sdOccShow)
        {
            if (_sdOccFollow) { float h = Mathf.Clamp(Mathf.Round(cp.Y - 2f), -100f, 98f); if (h != _sdOccH) { _sdOccH = h; if (_sdOccMode == 1 || _sdOccCut) _sdOccDirty = true; } }
            bool moved = float.IsNaN(_sdOccBuiltAt.X) || new Vector2(cp.X - _sdOccBuiltAt.X, cp.Z - _sdOccBuiltAt.Z).Length() > Mathf.Max(8f, _sdOccR * 0.25f);
            if ((moved || _sdOccDirty) && !_sdOccBusy) SdOccStartBuild(cp);
            if (_sdOccBusy && _sdOccTask != null && _sdOccTask.IsCompleted) SdOccApply();
        }
        else if (_sdOccMmi != null && _sdOccMmi.Visible) { _sdOccMmi.Visible = false; _sdOccBuiltAt = new Vector3(float.NaN, 0, 0); }
        if (_nav != null && _sdNavShow)
        {
            bool moved = float.IsNaN(_sdNavBuiltAt.X) || new Vector2(cp.X - _sdNavBuiltAt.X, cp.Z - _sdNavBuiltAt.Z).Length() > Mathf.Max(16f, _sdNavR * 0.2f);
            if (moved || _sdNavDirty) SdNavUpdateSet(cp);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (_sdNavQueue.Count > 0 && sw.Elapsed.TotalMilliseconds < 6) SdNavBuildTile(_sdNavQueue.Dequeue());
        }
        else if (_sdNavTiles.Count > 0 && !float.IsNaN(_sdNavBuiltAt.X)) { foreach (var m in _sdNavTiles.Values) if (IsInstanceValid(m)) m.Visible = false; _sdNavBuiltAt = new Vector3(float.NaN, 0, 0); }
        if (_sdProbeState == 2 && _occ != null && SdPick(GetViewport().GetMousePosition(), out var hp) && hp.DistanceSquaredTo(_sdProbeB) > 0.01f) { _sdProbeB = hp; SdProbeRun(preview: true); }
        if ((_sdUiT += dt) > 0.5f && _sdPanel != null && _sdPanel.Visible) { _sdUiT = 0; SdRefreshUi(); }
    }

    void SdEnsureRoot()
    {
        if (_sdRoot != null && IsInstanceValid(_sdRoot)) return;
        _sdRoot = new Node3D { Name = "ServerDataViz" };
        AddChild(_sdRoot);
        _sdVoxMat = new ShaderMaterial { Shader = new Shader { Code = SdVoxShader } };
        _sdNavMat = new ShaderMaterial { Shader = new Shader { Code = SdNavShader } };
        _sdXrayMat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 6 };
        _sdLineMat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, RenderPriority = 8 };
        _sdOccMmi = new MultiMeshInstance3D { Name = "OcclusionCells", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, ExtraCullMargin = 16384f, Visible = false };
        _sdRoot.AddChild(_sdOccMmi);
        _sdProbeCellsMmi = new MultiMeshInstance3D { Name = "ProbeCells", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, ExtraCullMargin = 16384f, MaterialOverride = _sdXrayMat, Visible = false };
        _sdRoot.AddChild(_sdProbeCellsMmi);
        _sdProbeIm = new ImmediateMesh();
        _sdProbeLine = new MeshInstance3D { Name = "ProbeLine", Mesh = _sdProbeIm, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, ExtraCullMargin = 16384f, Visible = false };
        _sdRoot.AddChild(_sdProbeLine);
        _sdProbeLabel = new Label3D { Name = "ProbeLabel", Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = true, FontSize = 40, PixelSize = 0.0015f, OutlineSize = 10, FixedSize = true, Visible = false, RenderPriority = 10, OutlineRenderPriority = 9 };
        _sdRoot.AddChild(_sdProbeLabel);
    }

    // ------------------------------------------------------------------ occlusion drawing
    void SdOccClearViz()
    {
        if (_sdOccMmi != null && IsInstanceValid(_sdOccMmi)) { _sdOccMmi.Visible = false; _sdOccMmi.Multimesh = null; }
        _sdOccBuiltAt = new Vector3(float.NaN, 0, 0);
    }

    void SdOccStartBuild(Vector3 camG)
    {
        _sdOccDirty = false; _sdOccBusy = true; _sdOccBuiltAt = camG;
        var g = _occ; float r = _sdOccR, h = _sdOccH; int mode = _sdOccMode; bool cut = _sdOccCut;
        var terr = _terrH; int ts = _terrSamples; float tsc = _terrScale, thalf = _terrHalf;
        _sdOccTask = Task.Run(() => SdOccBuild(g, camG, r, mode, h, cut, terr, ts, tsc, thalf));
    }

    // Instance buffer (12 transform floats + 4 colour floats per instance) for the cells around the camera.
    static (float[] buf, int n, int blocked, int rocks) SdOccBuild(ServerOcclusionGrid g, Vector3 camG, float radius, int mode, float h, bool cut, float[] terr, int ts, float tsc, float thalf)
    {
        const int Max = 250000;
        var list = new List<float>(1 << 16);
        int n = 0, blocked = 0, rocks = 0;
        float ux = camG.X, uz = -camG.Z;
        int cx = Math.Clamp((int)Math.Round(ux / 2f + g.AxisX / 2f), 0, g.SubX - 1), cz = Math.Clamp((int)Math.Round(uz / 2f + g.AxisZ / 2f), 0, g.SubZ - 1);
        int rc = (int)Math.Ceiling(radius / ServerOcclusionGrid.CellSize);
        int hy = Math.Clamp((int)Math.Round(h / 2f + g.AxisY / 2f), 0, g.SubY - 1);
        float TerrainAt(float gx, float gz)
        {
            if (terr == null || ts <= 0) return float.MinValue;
            int gj = Math.Clamp((int)((gx + thalf) / tsc + 0.5f), 0, ts - 1), gi = Math.Clamp((int)((gz + thalf) / tsc + 0.5f), 0, ts - 1);
            return terr[gi * ts + gj];
        }
        void Add(float x, float y, float z, float sx, float sy, float sz, Color c)
        {
            list.Add(sx); list.Add(0); list.Add(0); list.Add(x);
            list.Add(0); list.Add(sy); list.Add(0); list.Add(y);
            list.Add(0); list.Add(0); list.Add(sz); list.Add(z);
            list.Add(c.R); list.Add(c.G); list.Add(c.B); list.Add(c.A);
            n++;
        }
        bool Open(int x, int y, int z) => !g.IsValidSub(x, y, z) || !g.IsBlocked(x, y, z);
        for (int z = cz - rc; z <= cz + rc && n < Max; z++)
            for (int x = cx - rc; x <= cx + rc && n < Max; x++)
            {
                if (x < 0 || z < 0 || x >= g.SubX || z >= g.SubZ) continue;
                if ((x - cx) * (x - cx) + (z - cz) * (z - cz) > rc * rc) continue;
                var c0 = g.CellCenter(x, 0, z);
                var gp = SdU2G(c0.x, 0, c0.z);
                if (mode == 1)
                {
                    float wy = g.CellCenter(x, hy, z).y;
                    if (g.IsBlocked(x, hy, z)) { blocked++; Add(gp.X, wy, gp.Z, 1.9f, 0.08f, 1.9f, new Color(1f, 0.15f, 0.1f, 0.7f)); }
                    else Add(gp.X, wy, gp.Z, 1.9f, 0.08f, 1.9f, new Color(0.2f, 1f, 0.35f, 0.16f));
                    continue;
                }
                float th = TerrainAt(gp.X, gp.Z);
                int top = cut ? hy : g.SubY - 1;
                for (int y = 0; y <= top; y++)
                {
                    if (!g.IsBlocked(x, y, z)) continue;
                    bool exposed = (cut && y == top) || Open(x + 1, y, z) || Open(x - 1, y, z) || Open(x, y + 1, z) || Open(x, y - 1, z) || Open(x, y, z + 1) || Open(x, y, z - 1);
                    if (!exposed) continue;
                    float wy = g.CellCenter(x, y, z).y;
                    blocked++;
                    Color col;
                    if (wy + 1f > th + 1.5f) { col = new Color(0.72f, 0.3f, 0.95f); rocks++; }
                    else
                    {
                        float t = Math.Clamp((wy + 40f) / 140f, 0f, 1f);
                        col = t < 0.5f ? new Color(0.15f, 0.35f, 0.9f).Lerp(new Color(0.25f, 0.85f, 0.35f), t * 2f) : new Color(0.25f, 0.85f, 0.35f).Lerp(new Color(1f, 0.9f, 0.25f), (t - 0.5f) * 2f);
                    }
                    Add(gp.X, wy, gp.Z, 1.96f, 1.96f, 1.96f, col);
                    if (n >= Max) break;
                }
            }
        return (list.ToArray(), n, blocked, rocks);
    }

    void SdOccApply()
    {
        _sdOccBusy = false;
        var task = _sdOccTask; _sdOccTask = null;
        if (task.IsFaulted) { GD.PrintErr("[serverdata] occlusion build failed: " + task.Exception?.GetBaseException().Message); return; }
        var (buf, n, blocked, rocks) = task.Result;
        if (_occ == null || !_sdOccShow) return;
        _sdOccMmi.MaterialOverride = _sdOccMode == 1 ? _sdXrayMat : _sdVoxMat;
        var mm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, UseColors = true, Mesh = new BoxMesh { Size = Vector3.One }, InstanceCount = n };
        if (n > 0) mm.Buffer = buf;
        _sdOccMmi.Multimesh = mm;
        _sdOccMmi.Visible = n > 0;
        _sdOccLastCount = n; _sdOccLastBlocked = blocked; _sdOccLastRocks = rocks;
    }

    // ------------------------------------------------------------------ probe
    bool ServerDataInput(InputEvent e)
    {
        if (_sdProbeState != 1 && _sdProbeState != 2) return false;
        if (e is InputEventKey k && k.Pressed && !k.Echo && k.Keycode == Key.Escape)
        {
            if (_sdProbeState == 2 && _sdProbeA != _sdProbeB) { _sdProbeState = 3; SdProbeRun(); } else SdProbeClear();
            SdRefreshUi();
            return true;
        }
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && !_captured)
        {
            if (!mb.Pressed) return true;
            if (!SdPick(mb.Position, out var p)) { _sdProbeText = "Nothing under the cursor — click the ground, a rock or a building."; SdRefreshUi(); return true; }
            if (_sdProbeState == 1) { _sdProbeA = p; _sdProbeB = p; _sdProbeState = 2; _sdProbeText = "Now click point B."; }
            else { _sdProbeB = p; _sdProbeState = 3; SdProbeRun(); }
            SdRefreshUi();
            return true;
        }
        return false;
    }

    bool SdPick(Vector2 screen, out Vector3 p)
    {
        p = default;
        if (_cam == null) return false;
        var o = _cam.ProjectRayOrigin(screen); var d = _cam.ProjectRayNormal(screen);
        if (BpRaySolid(o, d, 20000f, out _, out var hit, out _, out _, out _)) { p = hit; return true; }
        if (RayTerrain(o, d, out var th)) { p = th; return true; }
        return false;
    }

    void SdProbeClear()
    {
        _sdProbeState = 0; _sdProbeText = "";
        if (_sdProbeLine != null && IsInstanceValid(_sdProbeLine)) _sdProbeLine.Visible = false;
        if (_sdProbeCellsMmi != null && IsInstanceValid(_sdProbeCellsMmi)) _sdProbeCellsMmi.Visible = false;
        if (_sdProbeLabel != null && IsInstanceValid(_sdProbeLabel)) _sdProbeLabel.Visible = false;
    }

    // Probe between two points (Godot space) from code / the verifier: sets A and B and runs the test.
    public string SdProbeSet(Vector3 a, Vector3 b, bool feet)
    {
        _sdProbeA = a; _sdProbeB = b; _sdOccFeet = feet; _sdProbeState = 3;
        _sdOccFeetCb?.SetPressedNoSignal(feet);
        var r = SdProbeRun();
        SdRefreshUi();
        return r;
    }

    // Runs the server test A → B and draws it. Returns a short verdict.
    public string SdProbeRun(bool preview = false)
    {
        if (_occ == null) return "no occlusion file";
        SdEnsureRoot();
        float lift = _sdOccFeet ? ServerOcclusionGrid.EyeOffset : 0f;
        var ea = _sdProbeA + Vector3.Up * lift; var eb = _sdProbeB + Vector3.Up * lift;
        var cells = new List<(int x, int y, int z, byte state)>();
        bool vis = _occ.VisibleEyes(ea.X, ea.Y, -ea.Z, eb.X, eb.Y, -eb.Z, out var why, cells);
        // every cell on the line (not only up to the first blocking one) for the picture
        var all = new List<(int x, int y, int z, byte state)>();
        if (why == ServerOcclusionGrid.Why.Blocked || why == ServerOcclusionGrid.Why.Visible)
        {
            _occ.Trace(_occ.SubCellOf(ea.X, ea.Y, -ea.Z), _occ.SubCellOf(eb.X, eb.Y, -eb.Z), all, int.MaxValue);
        }
        int blockingAll = all.Count(c => c.state == 2), seenPast = all.Count(c => c.state == 1);
        float dist = ea.DistanceTo(eb);
        string verdict = why switch
        {
            ServerOcclusionGrid.Why.Blocked => "BLOCKED — the server hides these players from each other",
            ServerOcclusionGrid.Why.TooClose => "VISIBLE — closer than 25 cells (about 50 m): the server never hides players that close",
            ServerOcclusionGrid.Why.OutsideGrid => "VISIBLE — a point is outside the grid (off the map, or eyes above +99 m / below −101 m)",
            _ => "VISIBLE — clear line through the grid",
        };
        string where = "";
        if (why == ServerOcclusionGrid.Why.Blocked && cells.Count > 0)
        {
            var first = cells[^1];
            var c = _occ.CellCenter(first.x, first.y, first.z);
            where = $"\nFirst blocking cell {SdU2G(c.x, c.y, c.z).DistanceTo(ea):0} m from A at height {c.y:0} m; {blockingAll} blocking cells on the whole line.";
        }
        var sa = _occ.SubCellOf(ea.X, ea.Y, -ea.Z); var sb = _occ.SubCellOf(eb.X, eb.Y, -eb.Z);
        int man = Math.Abs(sa.x - sb.x) + Math.Abs(sa.y - sb.y) + Math.Abs(sa.z - sb.z);
        _sdProbeText = (preview ? "Preview: " : "") + verdict + where + $"\nA eyes ({ea.X:0}, {ea.Y:0.#}, {-ea.Z:0}) → B eyes ({eb.X:0}, {eb.Y:0.#}, {-eb.Z:0}): {dist:0} m, {man} cells apart, {all.Count} cells walked, {seenPast} blocked cells seen past (thin walls).";
        var col = vis ? new Color(0.25f, 1f, 0.35f) : new Color(1f, 0.2f, 0.15f);
        _sdProbeIm.ClearSurfaces();
        _sdProbeIm.SurfaceBegin(Godot.Mesh.PrimitiveType.Lines, _sdLineMat);
        void L(Vector3 a, Vector3 b, Color c) { _sdProbeIm.SurfaceSetColor(c); _sdProbeIm.SurfaceAddVertex(a); _sdProbeIm.SurfaceSetColor(c); _sdProbeIm.SurfaceAddVertex(b); }
        var up = Vector3.Up * 0.06f;
        L(ea, eb, col); L(ea + up, eb + up, col); L(ea - up, eb - up, col);
        if (lift > 0) { L(_sdProbeA, ea, new Color(0.4f, 0.8f, 1f)); L(_sdProbeB, eb, new Color(1f, 0.85f, 0.3f)); }
        for (int k = 0; k < 3; k++) { var ax = k == 0 ? Vector3.Right : k == 1 ? Vector3.Up : Vector3.Back; L(ea - ax * 0.6f, ea + ax * 0.6f, new Color(0.4f, 0.8f, 1f)); L(eb - ax * 0.6f, eb + ax * 0.6f, new Color(1f, 0.85f, 0.3f)); }
        _sdProbeIm.SurfaceEnd();
        _sdProbeLine.Visible = true;
        var shown = all.Where(c => c.state != 0).ToList();
        var mm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, UseColors = true, Mesh = new BoxMesh { Size = Vector3.One * 1.9f }, InstanceCount = shown.Count };
        bool firstShown = false;
        for (int i = 0; i < shown.Count; i++)
        {
            var c = shown[i]; var w = _occ.CellCenter(c.x, c.y, c.z);
            bool isFirst = !firstShown && c.state == 2 && why == ServerOcclusionGrid.Why.Blocked;
            if (isFirst) firstShown = true;
            mm.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(Vector3.One * (isFirst ? 1.15f : 1f)), SdU2G(w.x, w.y, w.z)));
            mm.SetInstanceColor(i, c.state == 1 ? new Color(1f, 0.9f, 0.2f, 0.35f) : isFirst ? new Color(1f, 0.1f, 0.05f, 0.85f) : new Color(1f, 0.25f, 0.2f, 0.35f));
        }
        _sdProbeCellsMmi.Multimesh = mm;
        _sdProbeCellsMmi.Visible = shown.Count > 0;
        _sdProbeLabel.Text = vis ? (why == ServerOcclusionGrid.Why.Visible ? "VISIBLE" : why == ServerOcclusionGrid.Why.TooClose ? "VISIBLE (close)" : "VISIBLE (off grid)") : "BLOCKED";
        _sdProbeLabel.Modulate = col;
        _sdProbeLabel.Position = (ea + eb) * 0.5f + Vector3.Up * 2f;
        _sdProbeLabel.Visible = true;
        if (!preview) GD.Print("[serverdata] probe: " + _sdProbeText.Replace('\n', ' '));
        return (vis ? "visible" : "blocked") + $" ({why}) {dist:0} m, {blockingAll} blocking cells";
    }

    // ------------------------------------------------------------------ nav mesh drawing
    void SdNavClearTiles()
    {
        foreach (var m in _sdNavTiles.Values) if (IsInstanceValid(m)) m.QueueFree();
        _sdNavTiles.Clear(); _sdNavQueue.Clear();
        _sdNavBuiltAt = new Vector3(float.NaN, 0, 0);
    }

    // Tiles are drawn in chunks of about 96 m (a real server nav mesh has tiles of ~10 m: 76k of them on a 6 km map).
    readonly Dictionary<(int, int, int), (List<ServerNavMesh.Tile> tiles, float x0, float z0, float x1, float z1)> _sdNavChunks = new();
    ServerNavMesh _sdNavChunksFor;
    void SdNavEnsureChunks()
    {
        if (_sdNavChunksFor == _nav) return;
        _sdNavChunks.Clear(); _sdNavChunksFor = _nav;
        if (_nav == null) return;
        float tw = _nav.Params.TileWorldSize > 0 ? _nav.Params.TileWorldSize : 32f;
        int per = Math.Max(1, (int)Math.Round(96f / tw));
        foreach (var t in _nav.Tiles.Values)
        {
            var k = (Math.DivRem(t.X, per, out _) - (t.X < 0 ? 1 : 0), Math.DivRem(t.Y, per, out _) - (t.Y < 0 ? 1 : 0), 0);
            if (!_sdNavChunks.TryGetValue(k, out var c)) c = (new List<ServerNavMesh.Tile>(), float.MaxValue, float.MaxValue, float.MinValue, float.MinValue);
            c.tiles.Add(t);
            _sdNavChunks[k] = (c.tiles, Math.Min(c.x0, t.BMinX), Math.Min(c.z0, t.BMinZ), Math.Max(c.x1, t.BMaxX), Math.Max(c.z1, t.BMaxZ));
        }
    }

    static float SdRectDist(float x0, float z0, float x1, float z1, float ux, float uz)
    {
        float dx = Math.Max(0f, Math.Max(x0 - ux, ux - x1)), dz = Math.Max(0f, Math.Max(z0 - uz, uz - z1));
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    void SdNavUpdateSet(Vector3 camG)
    {
        _sdNavDirty = false; _sdNavBuiltAt = camG;
        SdNavEnsureChunks();
        float ux = camG.X, uz = -camG.Z;
        var want = new List<(float d, (int, int, int) k)>();
        foreach (var (k, c) in _sdNavChunks) { float d = SdRectDist(c.x0, c.z0, c.x1, c.z1, ux, uz); if (d <= _sdNavR) want.Add((d, k)); }
        var keep = new HashSet<(int, int, int)>(want.Select(w => w.k));
        foreach (var k in _sdNavTiles.Keys.ToList())
        {
            var m = _sdNavTiles[k];
            if (keep.Contains(k)) { if (IsInstanceValid(m)) m.Visible = true; continue; }
            float d = _sdNavChunks.TryGetValue(k, out var c) ? SdRectDist(c.x0, c.z0, c.x1, c.z1, ux, uz) : float.MaxValue;
            if (d > _sdNavR * 1.5f) { if (IsInstanceValid(m)) m.QueueFree(); _sdNavTiles.Remove(k); }
            else if (IsInstanceValid(m)) m.Visible = false;
        }
        _sdNavQueue.Clear();
        foreach (var w in want.OrderBy(w => w.d)) if (!_sdNavTiles.ContainsKey(w.k)) _sdNavQueue.Enqueue(w.k);
    }

    static Color SdHue(int i) => Color.FromHsv((i * 0.6180339f) % 1f, 0.65f, 0.95f);
    static Color SdNavColourFor(ServerNavMesh.Tile t, int i, int mode)
    {
        if (mode == 2) return SdHue(t.X * 7 + t.Y * 13);
        if (mode == 1)
        {
            ushort f = t.PolyFlags[i];
            if ((f & ServerNavMesh.FlagWalk) == 0) return new Color(1f, 0.2f, 0.15f);
            if ((f & ServerNavMesh.FlagNpcDoor) != 0) return new Color(0.75f, 0.35f, 1f);
            if ((f & ServerNavMesh.FlagDoor) != 0) return new Color(1f, 0.6f, 0.15f);
            return new Color(0.3f, 0.95f, 0.4f);
        }
        return t.PolyArea[i] switch
        {
            ServerNavMesh.AreaOrdinary => new Color(0.2f, 0.8f, 0.85f),
            ServerNavMesh.AreaDoor => new Color(1f, 0.55f, 0.1f),
            ServerNavMesh.AreaDoorLeaf => new Color(1f, 0.9f, 0.2f),
            _ => SdHue(t.PolyArea[i] + 3),
        };
    }

    void SdNavBuildTile((int, int, int) key)
    {
        if (_nav == null || !_sdNavChunks.TryGetValue(key, out var c) || _sdNavTiles.ContainsKey(key)) return;
        var mi = new MeshInstance3D { Name = $"NavChunk_{key.Item1}_{key.Item2}", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = _sdNavMat };
        var am = SdNavTileMesh(c.tiles, _sdNavColour, _sdNavLines);
        if (am != null) mi.Mesh = am;
        _sdRoot.AddChild(mi);
        _sdNavTiles[key] = mi;
    }

    static ArrayMesh SdNavTileMesh(List<ServerNavMesh.Tile> tiles, int colourMode, bool lines)
    {
        var tv = new List<(float, float, float)>(256);
        var verts = new List<Vector3>(); var cols = new List<Color>();
        const float lift = 0.06f;
        foreach (var t in tiles)
        for (int i = 0; i < t.PolyCount; i++)
        {
            if (t.PolyType[i] != 0) continue;
            tv.Clear(); t.PolyTriangles(i, tv);
            var c = SdNavColourFor(t, i, colourMode);
            foreach (var (x, y, z) in tv) { verts.Add(SdU2G(x, y + lift, z)); cols.Add(c); }
        }
        var am = new ArrayMesh();
        if (verts.Count > 0)
        {
            var arr = new Godot.Collections.Array(); arr.Resize((int)Godot.Mesh.ArrayType.Max);
            arr[(int)Godot.Mesh.ArrayType.Vertex] = verts.ToArray(); arr[(int)Godot.Mesh.ArrayType.Color] = cols.ToArray();
            am.AddSurfaceFromArrays(Godot.Mesh.PrimitiveType.Triangles, arr);
        }
        if (lines)
        {
            var lv = new List<Vector3>(); var lc = new List<Color>();
            var border = new Color(0.02f, 0.05f, 0.08f, 1f); var inner = new Color(1f, 1f, 1f, 0.35f);
            foreach (var t in tiles)
            {
            for (int i = 0; i < t.PolyCount; i++)
            {
                if (t.PolyType[i] != 0) continue;
                int nv = t.PolyVertCount[i];
                for (int k = 0; k < nv; k++)
                {
                    int a = t.PolyVerts[i * 6 + k], b = t.PolyVerts[i * 6 + (k + 1) % nv];
                    ushort nei = t.PolyNeis[i * 6 + k];
                    bool isBorder = nei == 0;
                    if (!isBorder && (nei & 0x8000) == 0 && nei - 1 < i) continue;   // inner edge: draw once
                    lv.Add(SdU2G(t.Verts[a * 3], t.Verts[a * 3 + 1] + lift * 2, t.Verts[a * 3 + 2])); lv.Add(SdU2G(t.Verts[b * 3], t.Verts[b * 3 + 1] + lift * 2, t.Verts[b * 3 + 2]));
                    lc.Add(isBorder ? border : inner); lc.Add(isBorder ? border : inner);
                }
            }
            for (int i = 0; i < t.OffMeshConCount; i++)
            {
                lv.Add(SdU2G(t.OffMeshPos[i * 6], t.OffMeshPos[i * 6 + 1] + 0.3f, t.OffMeshPos[i * 6 + 2])); lv.Add(SdU2G(t.OffMeshPos[i * 6 + 3], t.OffMeshPos[i * 6 + 4] + 0.3f, t.OffMeshPos[i * 6 + 5]));
                lc.Add(new Color(0.3f, 0.9f, 1f)); lc.Add(new Color(0.3f, 0.9f, 1f));
            }
            }
            if (lv.Count > 0)
            {
                var arr = new Godot.Collections.Array(); arr.Resize((int)Godot.Mesh.ArrayType.Max);
                arr[(int)Godot.Mesh.ArrayType.Vertex] = lv.ToArray(); arr[(int)Godot.Mesh.ArrayType.Color] = lc.ToArray();
                am.AddSurfaceFromArrays(Godot.Mesh.PrimitiveType.Lines, arr);
            }
        }
        return am.GetSurfaceCount() > 0 ? am : null;
    }
}
