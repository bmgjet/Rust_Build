using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Terrain Sampler. Tools ▸ Terrain Sampler / I key (menu only: no toolbar button, user 2026-10-24). Hovering reads the point under the cursor live; a click pins the reading
// (marker on the ground, re-read every 0.5 s so edits and undo show); Copy puts the reading on the clipboard as text.
// Every layer is addressed with the same cell mapping the painter writes with (round((w + size/2) / (size/res)), runtime rows =
// Godot z), so the numbers are the bytes a brush at that point would change; the water map is kept in file orientation
// (row = Unity z), like MapRender reads it. Read-only, also for co-op viewers. AI assistant: terrain_info (McpToolsTerrain.cs).
public partial class Main
{
    bool _tsMode, _tsPinned, _tsLive = true;
    Vector2 _tsPin; string _tsPinUnder;
    PanelContainer _tsPanel; RichTextLabel _tsText; Label _tsState; Button _tsUnpin, _tsCopy; CheckBox _tsLiveCb;
    MeshInstance3D _tsMarker;
    TsData _tsLast; string _tsLastText = "";
    ulong _tsNextMs; Vector2 _tsLastMouse = new(-1, -1); Transform3D _tsLastCam;
    bool _tsHooked;

    sealed class TsData
    {
        public float Gx, Gz, H, Slope, WaterLevel, Depth; public float? WaterMap; public string Grid;
        public int HRes, HRow, HCol, HRaw;
        public int SRes, SRow, SCol; public float[] Splat;
        public int BRes, BRow, BCol; public float[] Biome;
        public int ARes, ARow, ACol, Alpha = -1;
        public int TRes, TRow, TCol, Topo; public List<string> TopoNames = new();
        public List<string> Custom = new();
        public string PathName, PathKind; public float PathDist = -1, PathWidth;
        public string Prefab, PrefabPath; public float PrefabDist = -1;
        public string Monument; public float MonumentDist = -1;
        public string Under;
    }

    static int TsCell(float w, float size, int res) => Math.Clamp((int)Math.Round((w + size * 0.5f) / (size / res)), 0, res - 1);

    // Everything stored at Godot point (gx, gz). null when no map is open.
    TsData TsSample(float gx, float gz)
    {
        if (_heightRaw == null || _heightRes < 2 || _heightSize <= 0) return null;
        float size = _heightSize, half = size * 0.5f;
        var d = new TsData { Gx = gx, Gz = gz, H = HeightBilinear(gx, gz), Grid = GridCell(gx, gz) };
        AutoTexHeightSlope(gx, gz, out _, out float s);
        d.Slope = Mathf.RadToDeg(MathF.Acos(Math.Clamp(1f - s, -1f, 1f)));
        d.HRes = _heightRes;
        float hm = (_heightRes - 1) / size;
        d.HCol = Math.Clamp((int)Math.Round((gx + half) * hm), 0, _heightRes - 1); d.HRow = Math.Clamp((int)Math.Round((gz + half) * hm), 0, _heightRes - 1);
        d.HRaw = _heightRaw[d.HRow * _heightRes + d.HCol];
        // water: the ocean is always at 0; maps with a water map (procedural) also store lake / river surfaces
        var wb = _world?.maps?.Find(m => m.name == "water");
        if (wb?.data != null)
        {
            int wr = (int)Math.Round(Math.Sqrt(wb.data.Length / 2));
            if (wr >= 2 && wr * wr * 2 == wb.data.Length)
            {
                float wm = (wr - 1) / size;
                int wc = Math.Clamp((int)Math.Round((gx + half) * wm), 0, wr - 1), wrow = Math.Clamp((int)Math.Round((-gz + half) * wm), 0, wr - 1);
                int wi = (wrow * wr + wc) * 2;
                d.WaterMap = YOff + (short)(wb.data[wi] | (wb.data[wi + 1] << 8)) / 32766f * MaxH;
            }
        }
        d.WaterLevel = Math.Max(0f, d.WaterMap ?? 0f);
        d.Depth = Math.Max(0f, d.WaterLevel - d.H);
        if (_splat != null && _splatRes >= 2)
        {
            int sr = _splatRes, plane = sr * sr;
            d.SRes = sr; d.SCol = TsCell(gx, _splatSize, sr); d.SRow = TsCell(gz, _splatSize, sr);
            d.Splat = new float[8];
            for (int j = 0; j < 8; j++) d.Splat[j] = _splat[j * plane + d.SRow * sr + d.SCol] / 255f;
        }
        if (_biomeMap?.data != null && _biomeRes >= 2)
        {
            int br = _biomeRes, plane = br * br, ch = Math.Min(_biomeChannels, _biomeMap.data.Length / plane);
            d.BRes = br; d.BCol = TsCell(gx, size, br); d.BRow = TsCell(gz, size, br);
            d.Biome = new float[ch];
            for (int j = 0; j < ch; j++) d.Biome[j] = _biomeMap.data[j * plane + d.BRow * br + d.BCol] / 255f;
        }
        if (_alphaMap?.data != null && _alphaRes >= 2)
        {
            d.ARes = _alphaRes; d.ACol = TsCell(gx, size, _alphaRes); d.ARow = TsCell(gz, size, _alphaRes);
            d.Alpha = _alphaMap.data[d.ARow * _alphaRes + d.ACol];
        }
        if (_topo != null && _topoRes >= 2)
        {
            d.TRes = _topoRes; d.TCol = TsCell(gx, size, _topoRes); d.TRow = TsCell(gz, size, _topoRes);
            d.Topo = _topo[d.TRow * _topoRes + d.TCol];
            for (int b = 0; b < 32; b++) if ((d.Topo & (1 << b)) != 0) d.TopoNames.Add(b < TopologyLayerNames.Length ? TopologyLayerNames[b] : $"Bit {b}");
        }
        foreach (var L in _customTopo)
        {
            if (L?.grid == null || L.res < 2 || L.grid.Length < L.res * L.res) continue;
            int v = L.grid[TsCell(gz, size, L.res) * L.res + TsCell(gx, size, L.res)];
            for (int b = 0; b < 31; b++)
                if ((v & (1 << b)) != 0) d.Custom.Add($"{L.name ?? "Custom"}: {(L.layers != null && b < L.layers.Length && !string.IsNullOrWhiteSpace(L.layers[b]) ? L.layers[b] : "Bit " + b)}");
        }
        // nearest path (roads, rails, rivers, powerlines…): distance to its centre line in metres (path nodes are Unity x/z)
        if (_world?.paths != null)
        {
            float ux = gx, uz = -gz, best = float.MaxValue; RustBuild.MapIO.PathData bp = null;
            foreach (var p in _world.paths)
            {
                if (p?.nodes == null || p.nodes.Length == 0) continue;
                for (int i = 0; i < p.nodes.Length; i++)
                {
                    var a = p.nodes[i]; var b = p.nodes[Math.Min(i + 1, p.nodes.Length - 1)];
                    if (a == null || b == null) continue;
                    float dx = b.x - a.x, dz = b.z - a.z, l2 = dx * dx + dz * dz;
                    float t = l2 > 1e-6f ? Math.Clamp(((ux - a.x) * dx + (uz - a.z) * dz) / l2, 0f, 1f) : 0f;
                    float ex = a.x + dx * t - ux, ez = a.z + dz * t - uz, dd = ex * ex + ez * ez;
                    if (dd < best) { best = dd; bp = p; }
                }
            }
            if (bp != null)
            {
                d.PathDist = MathF.Sqrt(best); d.PathName = string.IsNullOrWhiteSpace(bp.name) ? "(unnamed)" : bp.name; d.PathWidth = bp.width;
                string nm = (bp.name ?? "").ToLowerInvariant();
                d.PathKind = nm.Contains("rail") ? "Rail" : nm.Contains("river") ? "River" : nm.Contains("power") ? "Powerline" : nm.Contains("road") ? "Road" : "Path";
            }
        }
        // nearest prefab and nearest monument (horizontal distance to the pivot)
        float bpd = float.MaxValue, bmd = float.MaxValue; Inst bpi = null; string bmn = null;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            var gp = ins.Node.GlobalPosition;
            float dd = (gp.X - gx) * (gp.X - gx) + (gp.Z - gz) * (gp.Z - gz);
            if (dd < bpd) { bpd = dd; bpi = ins; }
            if (dd < bmd)
            {
                string path = InstPath(ins);
                if (path != null && path.Contains("/monument/", StringComparison.OrdinalIgnoreCase) && MonumentMapName(path) is string mn) { bmd = dd; bmn = mn; }
            }
        }
        if (bpi != null) { d.PrefabPath = InstPath(bpi); d.Prefab = PrettyPrefabName(d.PrefabPath ?? "?"); d.PrefabDist = MathF.Sqrt(bpd); }
        if (bmn != null) { d.Monument = bmn; d.MonumentDist = MathF.Sqrt(bmd); }
        return d;
    }

    // Rows: (section, label, value, swatch). The panel and the clipboard text are both made from these.
    List<(string sec, string k, string v, Color? sw)> TsRows(TsData d)
    {
        var r = new List<(string, string, string, Color?)>();
        string P(float f) => (f * 100f).ToString("0.0") + " %";
        r.Add(("Position", "x, y, z", $"{d.Gx:F2}, {d.H:F2}, {-d.Gz:F2}", null));
        r.Add(("Position", "Grid", d.Grid ?? "-", null));
        r.Add(("Terrain", "Height", $"{d.H:F2} m", null));
        r.Add(("Terrain", "Slope", $"{d.Slope:F1}°", null));
        r.Add(("Terrain", "Water", d.Depth > 0.01f ? $"underwater, {d.Depth:F2} m deep (surface {d.WaterLevel:F2} m)" : $"dry, {d.H - d.WaterLevel:F2} m above the water", null));
        if (d.WaterMap is float wm) r.Add(("Terrain", "Water map", wm <= YOff + 0.5f ? "no lake / river water here" : $"{wm:F2} m", null));
        if (d.Alpha >= 0) r.Add(("Terrain", "Alpha", $"{d.Alpha} ({(d.Alpha >= 128 ? "terrain shown" : "hole: terrain cut away")})", null));
        // layers in use, highest first; the unused ones on one line (all 8 splat / every biome layer is listed)
        void Weights(string sec, float[] w, Func<int, string> name, Func<int, Color?> sw)
        {
            foreach (var j in Enumerable.Range(0, w.Length).Where(j => w[j] > 0f).OrderByDescending(j => w[j]).ThenBy(j => j)) r.Add((sec, name(j), P(w[j]), sw(j)));
            var zero = Enumerable.Range(0, w.Length).Where(j => w[j] <= 0f).Select(name).ToList();
            if (zero.Count > 0) r.Add((sec, "0 %", string.Join(", ", zero), null));
        }
        if (d.Splat != null) Weights("Splat", d.Splat, j => SplatLayerNames[j], j => SplatLayerColors[j]);
        if (d.Biome != null) Weights("Biome", d.Biome, j => j < BiomeLayerNames.Length ? BiomeLayerNames[j] : $"Biome {j}", _ => null);
        if (d.TRes > 0) r.Add(("Topology", d.TopoNames.Count == 0 ? "None" : string.Join(", ", d.TopoNames), "", null));
        foreach (var c in d.Custom) r.Add(("Custom topology", c, "", null));
        if (d.Under != null) r.Add(("Nearby", "Under cursor", d.Under, null));
        if (d.PathDist >= 0) r.Add(("Nearby", "Path", $"{d.PathName} ({d.PathKind}, {d.PathWidth:0.#} m wide) {d.PathDist:F1} m{(d.PathDist <= d.PathWidth * 0.5f ? " — on it" : "")}", null));
        if (d.Monument != null) r.Add(("Nearby", "Monument", $"{d.Monument} {d.MonumentDist:F0} m", null));
        if (d.PrefabDist >= 0) r.Add(("Nearby", "Prefab", $"{d.Prefab} {d.PrefabDist:F1} m", null));
        var cells = new List<string> { $"height {d.HRes}² [{d.HCol}, {d.HRow}] = {d.HRaw}" };
        if (d.SRes > 0) cells.Add($"splat {d.SRes}² [{d.SCol}, {d.SRow}]");
        if (d.BRes > 0) cells.Add($"biome {d.BRes}² [{d.BCol}, {d.BRow}]");
        if (d.ARes > 0) cells.Add($"alpha {d.ARes}² [{d.ACol}, {d.ARow}]");
        if (d.TRes > 0) cells.Add($"topology {d.TRes}² [{d.TCol}, {d.TRow}] = 0x{d.Topo:X8}");
        foreach (var c in cells) r.Add(("Map cells", c, "", null));
        return r;
    }

    string TsText(TsData d)
    {
        if (d == null) return "";
        var sb = new StringBuilder("Terrain Sampler\n");
        string sec = null;
        foreach (var (s, k, v, _) in TsRows(d))
        {
            if (s != sec) { sb.Append('\n').Append(s).Append('\n'); sec = s; }
            sb.Append("  ").Append(k);
            if (v.Length > 0) sb.Append(": ").Append(v);
            sb.Append('\n');
        }
        return sb.ToString();
    }

    string TsBb(TsData d)
    {
        var sb = new StringBuilder();
        string sec = null;
        static string Esc(string t) => t.Replace("[", "[lb]");
        foreach (var (s, k, v, sw) in TsRows(d))
        {
            if (s != sec) { sb.Append(sec == null ? "" : "\n").Append("[color=#bfd9ff]").Append(s.ToUpperInvariant()).Append("[/color]\n"); sec = s; }
            if (sw is Color c) sb.Append("[color=#").Append(c.ToHtml(false)).Append("]■[/color] ");
            if (v.Length == 0) { sb.Append(Esc(k)).Append('\n'); continue; }
            sb.Append("[color=#9aa4b2]").Append(Esc(k)).Append("[/color]  ").Append(Esc(v)).Append('\n');
        }
        return sb.ToString();
    }

    // ---------------- tool mode + panel ----------------
    void ToggleTerrainSampler() => TsSetMode(!_tsMode);

    void TsSetMode(bool on)
    {
        if (on == _tsMode) { if (on && _tsPanel != null) _tsPanel.Visible = true; return; }
        if (on)
        {
            SetSelectMode();   // one tool at a time
            if (_heightRaw == null) { if (_status != null) _status.Text = "Open a map to use the Terrain Sampler."; return; }
            if (_tsPanel == null) TsBuildPanel();   // before the mode is on: building hides the panel, which leaves the mode
            _tsMode = true;
            _tsPanel.Visible = true; _tsPanel.MoveToFront();
            if (!_tsHooked) { GetTree().ProcessFrame += TsTick; _tsHooked = true; }
            _tsNextMs = 0; _tsLastMouse = new(-1, -1);
            TsRefreshUi();
        }
        else
        {
            _tsMode = false;
            if (_tsHooked) { GetTree().ProcessFrame -= TsTick; _tsHooked = false; }
            if (_tsPanel != null && _tsPanel.Visible) _tsPanel.Visible = false;
            if (_tsMarker != null && GodotObject.IsInstanceValid(_tsMarker)) _tsMarker.Visible = false;
        }
        UpdateToolbar();
        GD.Print($"[sampler] mode={_tsMode}");
    }

    void TsBuildPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _tsPanel = new PanelContainer { Name = "TerrainSamplerPanel", Position = new Vector2(Mathf.Max(300f, vs.X - 760f), 64), Size = new Vector2(340, 560) };
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 4);
        _tsState = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        _tsState.AddThemeColorOverride("font_color", new Color(0.8f, 0.82f, 0.86f));
        box.AddChild(_tsState);
        var row = new HBoxContainer();
        _tsLiveCb = new CheckBox { Text = "Follow the cursor", ButtonPressed = _tsLive, TooltipText = "Read the point under the cursor while nothing is pinned", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _tsLiveCb.Toggled += on => { _tsLive = on; _tsLastMouse = new(-1, -1); };
        _tsUnpin = new Button { Text = "Unpin", TooltipText = "Go back to reading the point under the cursor" };
        _tsUnpin.Pressed += TsUnpin;
        _tsCopy = new Button { Text = "Copy", TooltipText = "Copy the reading as text" };
        _tsCopy.Pressed += () => { if (_tsLast == null) return; DisplayServer.ClipboardSet(TsText(_tsLast)); if (_status != null) _status.Text = "Terrain reading copied."; };
        row.AddChild(_tsLiveCb); row.AddChild(_tsUnpin); row.AddChild(_tsCopy);
        box.AddChild(row);
        _tsText = new RichTextLabel { BbcodeEnabled = true, FitContent = true, ScrollActive = false, SelectionEnabled = true, CustomMinimumSize = new Vector2(320, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _tsText.AddThemeFontSizeOverride("normal_font_size", 13);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(320, 440), SizeFlagsVertical = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        scroll.AddChild(_tsText);
        box.AddChild(scroll);
        _tsPanel.AddChild(box);
        _uiLayer.AddChild(_tsPanel);
        MakeFloating(_tsPanel, "Terrain Sampler", 340, 560);
        _tsPanel.VisibilityChanged += () => { if (!_tsPanel.Visible && _tsMode) TsSetMode(false); };
        _tsPanel.Visible = false;
    }

    void TsRefreshUi()
    {
        if (_tsPanel == null) return;
        _tsState.Text = _tsPinned ? "Pinned. Click the terrain to pin another point." : _tsLive ? "Point at the terrain to read it; click to pin the reading." : "Click the terrain to read a point.";
        _tsUnpin.Disabled = !_tsPinned;
        _tsCopy.Disabled = _tsLast == null;
        string t = _tsLast == null ? "[color=#9aa4b2]No point yet.[/color]" : TsBb(_tsLast);
        if (t != _tsLastText) { _tsLastText = t; _tsText.Text = t; }
    }

    void TsShow(TsData d)
    {
        _tsLast = d;
        TsRefreshUi();
        if (_tsPinned && d != null) TsMarkerAt(new Vector3(d.Gx, d.H, d.Gz));
        else if (_tsMarker != null && GodotObject.IsInstanceValid(_tsMarker)) _tsMarker.Visible = false;
    }

    void TsMarkerAt(Vector3 p)
    {
        if (_tsMarker == null || !GodotObject.IsInstanceValid(_tsMarker))
        {
            var mat = new StandardMaterial3D { AlbedoColor = new Color(1f, 0.62f, 0.15f), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true, RenderPriority = 10 };
            _tsMarker = new MeshInstance3D { Name = "TerrainSamplerMarker", Mesh = new CylinderMesh { TopRadius = 0.12f, BottomRadius = 0.02f, Height = 6f, RadialSegments = 8, Rings = 1 }, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            AddChild(_tsMarker);
        }
        float k = _cam != null ? Mathf.Clamp(_cam.GlobalPosition.DistanceTo(p) / 60f, 1f, 40f) : 1f;
        _tsMarker.Scale = new Vector3(k, k, k);
        _tsMarker.GlobalPosition = p + new Vector3(0, 3f * k, 0);
        _tsMarker.Visible = true;
    }

    void TsPinAt(Vector3 hit, string under)
    {
        _tsPinned = true; _tsPin = new Vector2(hit.X, hit.Z); _tsPinUnder = under;
        var d = TsSample(hit.X, hit.Z);
        if (d != null) d.Under = under;
        TsShow(d);
        GD.Print($"[sampler] pinned ({hit.X:F1}, {hit.Z:F1}) h={d?.H:F2}");
    }

    void TsUnpin() { _tsPinned = false; _tsPinUnder = null; _tsLastMouse = new(-1, -1); _tsNextMs = 0; TsShow(_tsLast); }

    string TsUnderCursor(Vector2 mouse)
    {
        var hits = PickAllFast(mouse, true);
        if (hits == null || hits.Count == 0 || !InstAlive(hits[0].ins)) return null;
        string path = InstPath(hits[0].ins);
        return path == null ? null : $"{PrettyPrefabName(path)} ({System.IO.Path.GetFileName(path)})";
    }

    void TsTick()
    {
        if (!_tsMode) return;
        if (_playMode || _bpMode || CoopEditModeActive() || _heightRaw == null) { TsSetMode(false); return; }
        ulong now = Time.GetTicksMsec();
        if (now < _tsNextMs) return;
        if (_tsPinned)
        {
            _tsNextMs = now + 500;
            var d = TsSample(_tsPin.X, _tsPin.Y);
            if (d != null) d.Under = _tsPinUnder;
            TsShow(d);
            return;
        }
        if (!_tsLive || _cam == null || _captured) return;
        var mouse = GetViewport().GetMousePosition();
        var camX = _cam.GlobalTransform;
        if (mouse == _tsLastMouse && camX.IsEqualApprox(_tsLastCam)) return;
        if (GetViewport().GuiGetHoveredControl() != null) return;
        _tsLastMouse = mouse; _tsLastCam = camX; _tsNextMs = now + 80;
        if (!RayTerrain(_cam.ProjectRayOrigin(mouse), _cam.ProjectRayNormal(mouse), out var hit)) return;
        var s = TsSample(hit.X, hit.Z);
        if (s != null) s.Under = TsUnderCursor(mouse);
        TsShow(s);
    }

    // _UnhandledInput hook (before the co-op view-only filter: reading the terrain is not an edit).
    bool SamplerInput(InputEvent e)
    {
        if (e is InputEventKey k && k.Pressed && !k.Echo && KB("tool.sampler", k)) { ToggleTerrainSampler(); return true; }
        if (!_tsMode) return false;
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && !_captured)
        {
            if (mb.Pressed && _cam != null && RayTerrain(_cam.ProjectRayOrigin(mb.Position), _cam.ProjectRayNormal(mb.Position), out var hit))
                TsPinAt(hit, TsUnderCursor(mb.Position));
            return true;
        }
        return false;
    }

    // ---------------- AI assistant: terrain_info ----------------
    void McpTerrainInfoTool()
    {
        McpRegSync("terrain_info", "terrain", "Everything at a point (Terrain Sampler)",
            "Read everything the map stores at one point, like the editor's Terrain Sampler: ground height and slope, water (underwater depth, water map), " +
            "the 8 splat weights and the biome weights (0-1, sorted, highest first), every topology flag set, custom topology bits, alpha (hole or not), " +
            "the nearest path (name, kind, width, distance to its centre line), nearest prefab and nearest monument, and the map cell of each layer. " +
            "Use it to check what painting / generation did at a spot. Example: {\"x\": 120, \"z\": -340}.",
            McpS.Obj(new[] { "x", "z" }, ("x", McpS.Num("x (east +)")), ("z", McpS.Num("z (north +)"))), "map", a =>
            {
                float ux = a.F("x"), uz = a.F("z"); McpInMap(ux, uz);
                var d = TsSample(ux, -uz);
                if (d == null) return McpResult.Err("no terrain loaded");
                var o = new JsonObject { ["x"] = ux, ["z"] = uz, ["y"] = R2(d.H), ["slope_deg"] = Math.Round(d.Slope, 1), ["grid"] = d.Grid };
                var wat = new JsonObject { ["level"] = R2(d.WaterLevel), ["underwater"] = d.Depth > 0.01f, ["depth"] = R2(d.Depth) };
                if (d.WaterMap is float wm && wm > YOff + 0.5f) wat["water_map"] = R2(wm);
                o["water"] = wat;
                if (d.Splat != null) { var s = new JsonObject(); foreach (var j in Enumerable.Range(0, 8).OrderByDescending(j => d.Splat[j]).ThenBy(j => j)) s[SplatLayerNames[j]] = Math.Round(d.Splat[j], 3); o["splat"] = s; }
                if (d.Biome != null) { var s = new JsonObject(); foreach (var j in Enumerable.Range(0, d.Biome.Length).OrderByDescending(j => d.Biome[j]).ThenBy(j => j)) s[j < BiomeLayerNames.Length ? BiomeLayerNames[j] : $"Biome{j}"] = Math.Round(d.Biome[j], 3); o["biome"] = s; }
                if (d.TRes > 0) { o["topology"] = new JsonArray(d.TopoNames.Select(t => (JsonNode)JsonValue.Create(t)).ToArray()); o["topology_bits"] = d.Topo; }
                if (d.Custom.Count > 0) o["custom_topology"] = new JsonArray(d.Custom.Select(t => (JsonNode)JsonValue.Create(t)).ToArray());
                if (d.Alpha >= 0) o["alpha"] = new JsonObject { ["value"] = d.Alpha, ["hole"] = d.Alpha < 128 };
                if (d.PathDist >= 0) o["nearest_path"] = new JsonObject { ["name"] = d.PathName, ["kind"] = d.PathKind, ["width"] = R2(d.PathWidth), ["distance"] = R2(d.PathDist), ["on_path"] = d.PathDist <= d.PathWidth * 0.5f };
                if (d.PrefabDist >= 0) o["nearest_prefab"] = new JsonObject { ["name"] = d.Prefab, ["path"] = d.PrefabPath, ["distance"] = R2(d.PrefabDist) };
                if (d.Monument != null) o["nearest_monument"] = new JsonObject { ["name"] = d.Monument, ["distance"] = Math.Round(d.MonumentDist, 1) };
                var cells = new JsonObject { ["height"] = new JsonObject { ["res"] = d.HRes, ["col"] = d.HCol, ["row"] = d.HRow, ["raw"] = d.HRaw } };
                if (d.SRes > 0) cells["splat"] = new JsonObject { ["res"] = d.SRes, ["col"] = d.SCol, ["row"] = d.SRow };
                if (d.BRes > 0) cells["biome"] = new JsonObject { ["res"] = d.BRes, ["col"] = d.BCol, ["row"] = d.BRow };
                if (d.ARes > 0) cells["alpha"] = new JsonObject { ["res"] = d.ARes, ["col"] = d.ACol, ["row"] = d.ARow };
                if (d.TRes > 0) cells["topology"] = new JsonObject { ["res"] = d.TRes, ["col"] = d.TCol, ["row"] = d.TRow };
                o["cells"] = cells;
                return McpResult.Of(o);
            });
    }

}
