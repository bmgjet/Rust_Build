using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// File ▸ Export ▸ Web View (3D HTML)…: the whole map as one .html file for a website, on the same page as Web View of
// Selection (WebPrefabPage.cs: the same controls — orbit, fly, first person, touch — and the same rendering):
//   • heights on a grid of 512 / 1024 / 2048 cells, quantised (≥ 5 cm), planar-predicted (left + up − up-left), zig-zag
//     residuals split in low / high byte planes, gzip (the browser inflates them with DecompressionStream);
//   • lake / river water heights the same way (almost all zeros: a few KB);
//   • the ground colour from the Render Map renderer (game colours, roads / rails / rivers, no labels or grid, no baked sun:
//     the page lights the mesh) as one WebP;
//   • the monuments and placed prefabs with the editor's textures, and the road / rail meshes (WebPrefabExport.cs WpCollect),
//     at the detail that fits the size limit;
//   • monument names (click one to turn round it), the game position and grid cell under the mouse, links to a spot (#x,z).
public partial class Main
{
    PanelContainer _wvPanel; OptionButton _wvGrid, _wvTex, _wvModelDetail; CheckBox _wvLabels, _wvPaths, _wvModels, _wvEvents, _wvSpawns; HSlider _wvQual, _wvSize; Label _wvStatus, _wvQualLbl, _wvSizeLbl;
    FileDialog _wvDlg; string _wvLast;
    static readonly int[] WvGrids = { 512, 1024, 2048 }, WvTexs = { 1024, 2048, 4096 };

    // The map part of a whole-map page (WpExport map mode).
    sealed class WvMapData
    {
        public byte[] H, W, Tex; public Dictionary<string, object> Meta; public Aabb Box; public Rect2 Area; public string Sub; public int Labels;
        public WpExtra Extra; public List<Inst> ExtraTargets; public List<object[]> Sim; public bool Spawns;   // moving models on their paths (name, seconds for one pass); the Server Spawns layer
        public Func<float, float, float> GroundY;   // the page's own ground (its height grid, bilinear) at Godot x / z: roads are laid on it
        public long Bytes => H.Length + (W?.Length ?? 0) + Tex.Length;
    }

    void OpenWebViewExport()
    {
        if (_world == null || _heightRaw == null) { Notify("Open a map first", LogWarn); return; }
        if (_wvPanel == null) WvBuildPanel();
        _wvPanel.Visible = true; _wvPanel.MoveToFront();
    }

    void WvBuildPanel()
    {
        _wvPanel = new PanelContainer { Name = "WebViewExport", Visible = false };
        var vs = GetViewport().GetVisibleRect().Size;
        _wvPanel.Position = new Vector2(Mathf.Max(0, vs.X * 0.5f - 210), 120);
        var v = new VBoxContainer(); v.AddThemeConstantOverride("separation", 6);
        Label L(string t, float a = 1f) { var l = new Label { Text = t, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) }; if (a < 1f) l.Modulate = new Color(1, 1, 1, a); return l; }
        v.AddChild(L("The whole map in 3D in one .html file for a website, with the same controls as the other web views: it turns round the map until you take control, then fly, or walk in first person; phones and tablets get touch controls. Put it on a website with an iframe (Copy embed code). three.js is loaded from a CDN, so the page needs internet the first time it opens.", 0.8f));
        HBoxContainer Row(string t, Control c, string tip) { var r = new HBoxContainer(); var l = new Label { Text = t, CustomMinimumSize = new Vector2(150, 0), TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass }; r.AddChild(l); c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; c.TooltipText = tip; r.AddChild(c); return r; }
        _wvGrid = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _wvGrid.AddItem("Low (512)"); _wvGrid.AddItem("Medium (1024)"); _wvGrid.AddItem("High (2048, big file)"); _wvGrid.Selected = 1;
        _wvGrid.ItemSelected += _ => WvEstimate();
        v.AddChild(Row("Terrain detail", _wvGrid, "Height points across the map. Medium is a good balance of detail, file size and speed on phones."));
        _wvTex = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _wvTex.AddItem("1024 px"); _wvTex.AddItem("2048 px"); _wvTex.AddItem("4096 px (big file)"); _wvTex.Selected = 1;
        _wvTex.ItemSelected += _ => WvEstimate();
        v.AddChild(Row("Ground texture", _wvTex, "Size of the ground colour image (WebP)."));
        var qr = new HBoxContainer();
        _wvQual = new HSlider { MinValue = 40, MaxValue = 95, Step = 5, Value = 75, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(150, 0) };
        _wvQualLbl = new Label { Text = "75", CustomMinimumSize = new Vector2(30, 0) };
        _wvQual.ValueChanged += x => { _wvQualLbl.Text = ((int)x).ToString(); WvEstimate(); };
        qr.AddChild(_wvQual); qr.AddChild(_wvQualLbl);
        v.AddChild(Row("Texture quality", qr, "WebP quality: lower is smaller, 70–80 looks the same from above."));
        _wvPaths = new CheckBox { Text = "Roads, rails and rivers (on the ground and as 3D roads)", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None };
        _wvPaths.Toggled += _ => WvEstimate();
        v.AddChild(_wvPaths);
        _wvLabels = new CheckBox { Text = "Monument names", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None };
        v.AddChild(_wvLabels);
        _wvModels = new CheckBox { Text = "Monuments and placed prefabs (textured 3D models)", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "The monuments' buildings and the prefabs you placed, with the editor's textures, like Web View of Selection" };
        _wvModels.Toggled += on => { _wvModelDetail.Disabled = !on; _wvSize.Editable = on; WvEstimate(); };
        v.AddChild(_wvModels);
        _wvEvents = new CheckBox { Text = "Cargo ship, CH47 and Bradley moving on their paths", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "The cargo ship sails its ocean path (the one the server would make when the map has none), the CH47 flies its route and a Bradley drives each APC path, when the map has them. The page can hide them (Events)." };
        v.AddChild(_wvEvents);
        _wvSpawns = new CheckBox { Text = "Server spawns: trees, resources and loot (switched on in the page)", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "What View ▸ Overlays ▸ Server Spawns shows, when it has been generated for this map: the page gets Trees, Resources and Loot switches (off until the viewer turns them on). Generate the layer first; without it nothing is added." };
        v.AddChild(_wvSpawns);
        _wvModelDetail = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _wvModelDetail.AddItem("Medium"); _wvModelDetail.AddItem("Low"); _wvModelDetail.AddItem("Lowest (the game's far-away models)"); _wvModelDetail.Selected = 1;
        v.AddChild(Row("Model detail", _wvModelDetail, "The most detail to try: the textures are made smaller (and, if that is not enough, the models less detailed) until the page fits the size limit."));
        var sr = new HBoxContainer();
        _wvSize = new HSlider { MinValue = 5, MaxValue = 80, Step = 5, Value = 30, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(150, 0) };
        _wvSizeLbl = new Label { Text = "30 MB", CustomMinimumSize = new Vector2(50, 0) };
        _wvSize.ValueChanged += x => { _wvSizeLbl.Text = $"{x:0} MB"; WvEstimate(); };
        sr.AddChild(_wvSize); sr.AddChild(_wvSizeLbl);
        v.AddChild(Row("Size limit", sr, "The whole page is made to fit this. Phones on mobile data prefer 30 MB or less."));
        _wvStatus = L("", 0.75f); v.AddChild(_wvStatus);
        var bx = new HBoxContainer(); bx.AddThemeConstantOverride("separation", 6);
        var b = new Button { Text = "Export…", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        b.Pressed += WvExportDialog;
        bx.AddChild(b); bx.AddChild(WebEmbedButton(() => _wvLast));
        v.AddChild(bx);
        _wvPanel.AddChild(v);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_wvPanel);
        MakeFloating(_wvPanel, "Export Web View (3D HTML)", 420, 0);
        WvEstimate();
    }

    void WvEstimate()
    {
        if (_wvStatus == null) return;
        int g = WvGrids[Mathf.Clamp(_wvGrid.Selected, 0, 2)], t = WvTexs[Mathf.Clamp(_wvTex.Selected, 0, 2)];
        double mb = (g * (double)g * 0.42 / 1e6 + t * (double)t * (0.06 + (_wvQual.Value - 40) / 55.0 * 0.16) / 1e6) * 1.34;
        _wvStatus.Text = _wvModels.ButtonPressed ? $"Ground about {mb:0.0} MB; the models fill the rest, up to {_wvSize.Value:0} MB in all." : $"About {mb:0.0} MB (a guess; the real size is shown after the export).";
    }

    void WvExportDialog()
    {
        if (_wvDlg == null)
        {
            _wvDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Export web view (HTML)", OkButtonText = "Export", Filters = new[] { "*.html ; Web page" } };
            _wvDlg.FileSelected += f => WvExportUi(f.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? f : f + ".html");
            AddChild(_wvDlg);
        }
        _wvDlg.CurrentFile = (string.IsNullOrEmpty(MapFile) ? "map" : System.IO.Path.GetFileNameWithoutExtension(MapFile)) + "_3d.html";
        _wvDlg.PopupCenteredRatio(0.7f);
    }

    async void WvExportUi(string path)
    {
        if (_world == null || BusyActive) return;
        var b = BusyBegin("Exporting web view", cancellable: true);
        string r;
        try
        {
            BusyReport(b, -1f, "terrain, water, monuments…"); await BusyFrames(2);
            int g = WvGrids[Mathf.Clamp(_wvGrid.Selected, 0, 2)], t = WvTexs[Mathf.Clamp(_wvTex.Selected, 0, 2)];
            r = await WvExport(path, g, t, (float)_wvQual.Value / 100f, _wvLabels.ButtonPressed, _wvPaths.ButtonPressed, _wvModels.ButtonPressed, 2 + Mathf.Clamp(_wvModelDetail.Selected, 0, 2), (float)_wvSize.Value, b.Token, s => BusyReport(b, -1f, s), _wvEvents.ButtonPressed, _wvSpawns.ButtonPressed);
        }
        catch (OperationCanceledException) { r = "export cancelled"; }
        catch (Exception e) { r = "export failed: " + e.Message; GD.PrintErr(e); }
        finally { BusyEnd(b); }
        if (r.StartsWith("saved")) _wvLast = path;
        if (_wvStatus != null) _wvStatus.Text = r;
        Notify(r, r.StartsWith("saved") ? LogNotice : LogWarn);
        GD.Print("[webview] " + r);
    }

    // a prefab placed on the map by hand or from a custom prefab (not the generator's decor, not volumes / spawners / decals / effects)
    static bool WvPlacedPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string p = path.ToLowerInvariant();
        if (!p.StartsWith("assets/")) return false;
        foreach (var bad in new[] { "/autospawn/", "volumes_and_triggers", "/mesh decals/", "decal", "/fx/", "/effects/", "spawner", "spawn_point", "/npc", "invisible", "/sound", "/audio", "/rust.ai/", "/prefabs/missions/", "monument_marker", "/modding/admin" })
            if (p.Contains(bad)) return false;
        return true;
    }

    /// <summary>Writes the web view of the whole map. Returns "saved …" with the sizes, or why not.</summary>
    public async Task<string> WvExport(string path, int grid, int tex, float quality, bool labels, bool paths, bool models, int detail, float limitMb, System.Threading.CancellationToken ct = default, Action<string> report = null, bool events = false, bool spawns = false)
    {
        if (_world == null || _heightRaw == null) return "no map";
        report = WpStageTimer(report, "whole map");
        float size = _heightSize, half = size * 0.5f; int n = grid + 1; float cell = size / grid;
        // heights and water, row 0 = north (Godot z = −half): WvSampleGrid, on every core
        report?.Invoke("heights"); await ToSignal(GetTree(), "process_frame");
        var (h, w) = WvSampleGrid(-half, -half, cell, n);
        float lo = float.MaxValue, hi = float.MinValue, wlo = float.MaxValue, whi = float.MinValue; int wet = 0;
        for (int k = 0; k < h.Length; k++)
        {
            float y = h[k]; if (y < lo) lo = y; if (y > hi) hi = y;
            if (float.IsNaN(w[k])) continue;
            wet++; if (w[k] < wlo) wlo = w[k]; if (w[k] > whi) whi = w[k];
        }
        ct.ThrowIfCancellationRequested();
        if (wet == 0) { wlo = 0f; whi = 1f; }
        // dry points: below the lowest ground, so the page never takes them for water (0 used to mean "no water", but a dry
        // canyon below sea level is lower than 0)
        float dry = Mathf.Min(lo, wlo) - 5f;
        for (int k = 0; k < w.Length; k++) if (float.IsNaN(w[k])) w[k] = dry;
        wlo = Mathf.Min(wlo, dry);
        // ground colour: the Render Map renderer, game colours, no baked sun (the page lights it), no labels / grid / markers
        report?.Invoke($"ground texture {tex} px");
        var o = new RmOpts { Res = tex, Shade = false, Names = false, Grid = false, GridLabels = false, Border = false, Monuments = false, Prefabs = false, Margin = false, Tunnels = false, Roads = paths, Rails = paths, Rivers = paths, Power = false, Ct = ct };
        var snap = RmSnapshot(o, tex);
        // the models: monuments and placed prefabs; names over the monuments
        var targets = new List<Inst>(); var mons = new List<object[]>(); var seen = new HashSet<string>();
        List<Vector2> pf2MarkerXz = null;   // WvMarkerRadius: the prefabs' positions, read once at the first marker
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !ins.Node.IsVisibleInTree()) continue;
            string p = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            // monument_marker: a blue pin on the page named by its category field (custom monuments get clickable names too)
            if (IsMonumentMarker(p))
            {
                if (!labels) continue;
                string mn = RtStrip(MarkerName(ins)).Trim();   // RichTextNames.cs: plain text
                if (mn.Length == 0) continue;
                var mp = ins.Node.GlobalPosition;
                if (!seen.Add("marker:" + mn + "@" + Mathf.RoundToInt(mp.X) + "," + Mathf.RoundToInt(mp.Z))) continue;
                mons.Add(new object[] { mn, MathF.Round(mp.X, 1), MathF.Round(Mathf.Max(mp.Y, HeightAt(mp.X, mp.Z)), 1), MathF.Round(mp.Z, 1), WvMarkerRadius(mp, pf2MarkerXz ??= Pf2WvInstXz()), 1 });
                continue;
            }
            string name = MonumentMapName(p);
            if (models && (name != null || WvPlacedPath(p))) targets.Add(ins);
            if (!labels || name == null) continue;
            var gp = ins.Node.GlobalPosition;
            if (!seen.Add(name + "@" + Mathf.RoundToInt(gp.X / 50f) + "," + Mathf.RoundToInt(gp.Z / 50f))) continue;
            float rad = 60f;
            foreach (var mi in ins.Node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Take(4000))
                if (mi.Mesh != null && mi.IsVisibleInTree())
                {
                    var ab = mi.GlobalTransform * mi.GetAabb();
                    rad = Mathf.Max(rad, Mathf.Max(Mathf.Max(Mathf.Abs(ab.Position.X - gp.X), Mathf.Abs(ab.End.X - gp.X)), Mathf.Max(Mathf.Abs(ab.Position.Z - gp.Z), Mathf.Abs(ab.End.Z - gp.Z))));
                }
            mons.Add(new object[] { name, MathF.Round(gp.X, 1), MathF.Round(HeightAt(gp.X, gp.Z), 1), MathF.Round(gp.Z, 1), MathF.Round(Mathf.Min(rad, 400f)) });
        }
        var (hb, hstep, hbase) = WvPack(h, n, lo, hi);
        var (wb, wstep, wbase) = WvPack(w, n, wlo, Mathf.Max(whi, wlo + 1f));
        byte[] webp = await Task.Run(() =>
        {
            var img = RmRender(snap, o);
            ct.ThrowIfCancellationRequested();
            if (img.GetFormat() != Image.Format.Rgb8) img.Convert(Image.Format.Rgb8);
            return img.SaveWebpToBuffer(true, quality);
        });
        ct.ThrowIfCancellationRequested();
        int cells = Math.Max(1, (int)Math.Floor(size / RmGridCell + 0.001f));
        string mapName = string.IsNullOrEmpty(MapFile) ? "Map" : System.IO.Path.GetFileNameWithoutExtension(MapFile);
        float bl = Mathf.Min(lo, 0f);
        var md = new WvMapData
        {
            H = hb, W = wet > 0 ? wb : null, Tex = webp, Labels = mons.Count,
            Box = new Aabb(new Vector3(-half, bl, -half), new Vector3(size, Mathf.Max(1f, hi - bl), size)),
            Area = new Rect2(-half, -half, size, size),
            GroundY = (x, z) =>
            {
                float fj = Mathf.Clamp((x + half) / cell, 0f, n - 1.001f), fi = Mathf.Clamp((z + half) / cell, 0f, n - 1.001f);
                int j = (int)fj, i = (int)fi; float u = fj - j, v = fi - i; int k = i * n + j;
                return (h[k] * (1 - u) + h[k + 1] * u) * (1 - v) + (h[k + n] * (1 - u) + h[k + n + 1] * u) * v;
            },
            Sub = $"{Math.Round(size)} m map" + (mons.Count > 0 ? $" · {mons.Count} monuments" : ""),
            Meta = new Dictionary<string, object>
            {
                ["size"] = size, ["n"] = n, ["h"] = new[] { hbase, hstep }, ["top"] = hi, ["w"] = new[] { wbase, wstep }, ["wet"] = wet > 0,
                ["grid"] = cells, ["mon"] = mons.ToArray(),
            },
        };
        md.Spawns = spawns;
        var movers = new List<Node3D>();
        try
        {
            if (events) { report?.Invoke("paths"); await WvAddMovers(md, movers); }
            return await WpExport(path, targets, limitMb, Math.Clamp(detail, 0, 4), false, paths, ct, report, mapName, map: md);
        }
        finally { foreach (var mv in movers) SimFree(mv); }
    }


    // The cargo ship, the CH47 and a Bradley as models that move along the map's own paths in the page: each is built once
    // (Sim.cs SimModel, freed after the export), and its place along the path is sampled as the page's moving part
    // (WpExtra.Parts; the page plays the samples in a loop). Not the server's event logic (docking, drops): the route only.
    async Task WvAddMovers(WvMapData md, List<Node3D> made)
    {
        md.Extra = new WpExtra(); md.ExtraTargets = new List<Inst>(); md.Sim = new List<object[]>();
        void Add(string name, string prefab, List<Vector3> pts, bool closed, float speed, float step)
        {
            if (pts == null || pts.Count < 2) return;
            var p = new List<Vector3>(pts);
            if (closed) p.Add(p[0]);
            var cum = new float[p.Count]; for (int i = 1; i < p.Count; i++) cum[i] = cum[i - 1] + p[i].DistanceTo(p[i - 1]);
            float len = cum[^1]; if (len < 5f) return;
            Vector3 At(float d)
            {
                d = closed ? ((d % len) + len) % len : Mathf.Clamp(d, 0f, len);
                int i = Array.BinarySearch(cum, d); if (i < 0) i = ~i; i = Math.Clamp(i, 1, p.Count - 1);
                float seg = cum[i] - cum[i - 1];
                return seg > 1e-4f ? p[i - 1].Lerp(p[i], (d - cum[i - 1]) / seg) : p[i];
            }
            int k = Math.Clamp((int)MathF.Ceiling(len / step), 8, 700); float look = Math.Max(step, 4f);
            var samples = new List<Transform3D>(k + 1);
            for (int i = 0; i <= k; i++)
            {
                float d = len * i / k; var at = At(d); var dir = At(d + look) - At(d - look);
                float yaw = dir.LengthSquared() > 1e-6f ? MathF.Atan2(dir.X, -dir.Z) : 0f;   // Unity yaw: forward is +z there, −z here
                samples.Add(new Transform3D(new Basis(Vector3.Up, -yaw), at));
            }
            var node = SimModel(prefab, samples[0]);
            if (node == null) return;
            made.Add(node);
            md.Extra.Parts.Add((node, samples)); md.ExtraTargets.Add(new Inst { Node = node });
            md.Sim.Add(new object[] { name, MathF.Round(len / speed, 1) });
        }
        // cargo ship: the map's ocean path, or the one the server generates for a map without it
        List<Vector3> ocean = null;
        if (_oceanViz?.Data?.nodes != null && _oceanViz.Data.nodes.Length >= 3) ocean = _oceanViz.Data.nodes.Select(n => new Vector3(n.x, -CargoWaterLine, -n.z)).ToList();
        else if (!_cargoGenerating)
        {
            try { var gen = await CargoTempPath(); if (gen != null && gen.Count >= 3) ocean = gen.Select(u => new Vector3(u.X, -CargoWaterLine, -u.Z)).ToList(); }
            catch (Exception e) { GD.Print("[webview] cargo path: " + e.Message); }
        }
        Add("Cargo Ship", CargoShipPath, ocean, true, 8f, 20f);
        // CH47: its route, start to end
        var ch = _pathVizes.FirstOrDefault(pv => pv.BlobKind == 3 && pv.Data?.nodes != null && pv.Data.nodes.Length >= 2);
        if (ch != null) Add("CH47", Ch47Prefab, ch.Data.nodes.Select(n => new Vector3(n.x, n.y, -n.z)).ToList(), false, 22f, 20f);
        // Bradley: each APC path, there and back when it is not a loop, on the page's own ground
        int bi = 0;
        foreach (var pv in _apcVizes)
        {
            if (pv?.Data?.nodes == null || pv.Data.nodes.Length < 2 || ++bi > 4) continue;
            var g = pv.Data.nodes.Select(n => new Vector3(n.x, md.GroundY(n.x, -n.z), -n.z)).ToList();
            // more points between the nodes, so it follows the ground
            var fine = new List<Vector3>();
            for (int i = 0; i + 1 < g.Count; i++) { int parts = Math.Max(1, (int)(g[i].DistanceTo(g[i + 1]) / 3f)); for (int q = 0; q < parts; q++) { var x = g[i].Lerp(g[i + 1], q / (float)parts); fine.Add(new Vector3(x.X, md.GroundY(x.X, x.Z), x.Z)); } }
            fine.Add(g[^1]);
            bool loop = g[0].DistanceTo(g[^1]) < 25f;
            if (!loop) { for (int i = fine.Count - 2; i > 0; i--) fine.Add(fine[i]); }
            Add(_apcVizes.Count > 1 ? $"Bradley {bi}" : "Bradley", ApcPrefab, fine, true, 6f, 4f);
        }
    }



    // how far the camera stands off when a marker's name is clicked: round the placed prefabs near it (a custom monument), 40–300 m
    // xz: Pf2WvInstXz(), made once for all the markers of an export (it was two engine calls per marker per prefab)
    float WvMarkerRadius(Vector3 at, List<Vector2> xz)
    {
        float r = 40f;
        foreach (var q in xz)
        {
            float d = new Vector2(q.X - at.X, q.Y - at.Z).Length();
            if (d < 250f && d + 10f > r) r = d + 10f;
        }
        return MathF.Round(Mathf.Min(r, 300f));
    }

    // (x, z) of every placed prefab in the scene that is not a monument marker
    List<Vector2> Pf2WvInstXz()
    {
        var xz = new List<Vector2>(instances.Count);
        foreach (var o in instances)
        {
            if (!InstAlive(o) || !o.Node.IsInsideTree() || IsMonumentMarker(InstPath(o))) continue;
            var q = o.Node.GlobalPosition;
            xz.Add(new Vector2(q.X, q.Z));
        }
        return xz;
    }

    // The sea only where the map's topology says ocean (as the editor draws it, Main.cs ocean mesh): a sea plane at 0 everywhere
    // put water in every dry canyon below sea level. No topology: anything below 0.
    bool WvOceanAt(float gx, float gz)
    {
        float size = _heightSize, half = size * 0.5f; int tr = _topoRes;
        if (_topo == null || tr < 2) return HeightAt(gx, gz) < 0f;
        float tmps = size / tr;
        int c = Math.Clamp((int)((gx + half) / tmps), 0, tr - 1), r = Math.Clamp((int)((gz + half) / tmps), 0, tr - 1);
        return (_topo[r * tr + c] & OceanMask) != 0;
    }

    // Water height at a ground point for the web views: a lake / river / swamp surface above the ground (the editor's water
    // map and water bodies), else the sea at 0 where the ocean topology is and the ground is below it; NaN = dry.
    float WvWaterAt(float gx, float gz, float ground)
    {
        float s = WaterSurfaceAt(gx, gz, out bool over, sea: false);
        if (over && s > ground + 0.05f) return s;
        if (ground < 0f && WvOceanAt(gx, gz)) return 0f;
        return float.NaN;
    }

    // Ground heights and water heights (NaN = dry) on an n × n grid from (x0, z0), `cell` apart (Godot x / z, row = z), for the
    // web views. The same answers as HeightAt and WvWaterAt for every point, but the height map, the water map and the ocean
    // topology are read on every core, and a water body (swamp, pool) is only tested on the points inside its own box: a
    // million points one after another, each asking every water body, took 6 seconds on a 2.5 km map.
    (float[] h, float[] w) WvSampleGrid(float x0, float z0, float cell, int n)
    {
        var h = new float[n * n]; var w = new float[n * n];
        float size = _heightSize, half = size * 0.5f, yoff = YOff, maxh = MaxH;
        var wb = PftWaterBlob()?.data; int wres = 0;
        if (wb != null && wb.Length >= 8) { wres = (int)Math.Round(Math.Sqrt(wb.Length / 2.0)); if (wres * wres * 2 != wb.Length || wres < 2) wres = 0; }
        float X(int j) => Mathf.Clamp(x0 + j * cell, -half, half); float Z(int i) => Mathf.Clamp(z0 + i * cell, -half, half);
        Parallel.For(0, n, i =>
        {
            float gz = Z(i);
            for (int j = 0; j < n; j++)
            {
                float gx = X(j), y = HeightAt(gx, gz), s = float.NaN;
                if (wres > 0)
                {
                    float mps = size / (wres - 1);
                    float fj = Mathf.Clamp((gx + half) / mps, 0f, wres - 1.001f), fi = Mathf.Clamp((-gz + half) / mps, 0f, wres - 1.001f);   // the water map is in Unity row order (south first)
                    int jj = (int)fj, ii = (int)fi; float u = fj - jj, v = fi - ii;
                    float W(int a, int b) => yoff + BitConverter.ToInt16(wb, (a * wres + b) * 2) / 32766f * maxh;
                    float wv = Mathf.Lerp(Mathf.Lerp(W(ii, jj), W(ii, jj + 1), u), Mathf.Lerp(W(ii + 1, jj), W(ii + 1, jj + 1), u), v);
                    if (wv > y + 0.05f) s = wv;   // lake / river
                }
                h[i * n + j] = y; w[i * n + j] = s;
            }
        });
        // water bodies: their real outline (WaterBodyCovers: node calls, this thread), only on the points in their box
        foreach (var mi in _waterBodies)
        {
            if (!GodotObject.IsInstanceValid(mi) || !mi.IsInsideTree() || !mi.IsVisibleInTree()) continue;
            var b = WorldAabb(mi); float top = b.End.Y;
            int j0 = Math.Max(0, (int)MathF.Floor((b.Position.X - x0) / cell)), j1 = Math.Min(n - 1, (int)MathF.Ceiling((b.End.X - x0) / cell));
            int i0 = Math.Max(0, (int)MathF.Floor((b.Position.Z - z0) / cell)), i1 = Math.Min(n - 1, (int)MathF.Ceiling((b.End.Z - z0) / cell));
            for (int i = i0; i <= i1; i++)
                for (int j = j0; j <= j1; j++)
                {
                    int k = i * n + j; float gx = X(j), gz = Z(i);
                    if (gx < b.Position.X || gx > b.End.X || gz < b.Position.Z || gz > b.End.Z || top <= h[k] + 0.05f) continue;
                    if (!float.IsNaN(w[k]) && w[k] >= top) continue;
                    if (WaterBodyCovers(mi, gx, gz)) w[k] = top;
                }
        }
        // the sea, at sea level: where the ground is below it and the topology says ocean
        Parallel.For(0, n, i =>
        {
            float gz = Z(i);
            for (int j = 0; j < n; j++) { int k = i * n + j; if (float.IsNaN(w[k]) && h[k] < 0f && WvOceanAt(X(j), gz)) w[k] = 0f; }
        });
        return (h, w);
    }

    // quantised heights, planar prediction (left + up − up-left), zig-zag residuals as low / high byte planes, gzip.
    // |residual| ≤ 2·Q, so zig-zag ≤ 4·Q < 65536 with Q ≤ 16383 levels.
    static (byte[] data, float step, float bas) WvPack(float[] v, int n, float lo, float hi)
    {
        float step = MathF.Max(0.05f, (hi - lo) / 16000f);
        int N = n * n; var q = new int[N]; var planes = new byte[N * 2];
        for (int k = 0; k < N; k++) q[k] = Math.Clamp((int)MathF.Round((v[k] - lo) / step), 0, 16383);
        for (int k = 0; k < N; k++)
        {
            int x = k % n, y = k / n;
            int p = x > 0 && y > 0 ? q[k - 1] + q[k - n] - q[k - n - 1] : x > 0 ? q[k - 1] : y > 0 ? q[k - n] : 0;
            int r = q[k] - p, z = (r << 1) ^ (r >> 31);
            planes[k] = (byte)z; planes[N + k] = (byte)(z >> 8);
        }
        using var ms = new System.IO.MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.SmallestSize, true)) gz.Write(planes, 0, planes.Length);
        return (ms.ToArray(), step, lo);
    }
}
