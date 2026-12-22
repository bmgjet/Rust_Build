extern alias wg;
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Terrain setup after Load Height Map (also usable on any open map): Rust's own generator steps run on the imported
// terrain through Rerun Generation Steps (RunProcManagerAsync): topology (ocean, beach, cliffs, mainland, tiers), biomes
// (the game's biome weights, optional arctic above a height), ground textures (the game's splat by biome, slope and height,
// or the editor's height-and-slope Auto-Texture), ocean / cliff topology. Rivers, rocks and beaches are left to New Procedural
// Map / Rerun Generation Steps (ui46: running both doubled them). Previews of the height, topology, biome and texture layers;
// Run again undoes the last run first.
public partial class Main
{
    PanelContainer _terrainSetupWiz; TextureRect _terrainSetupWizImg; Label _terrainSetupWizStatus; Button _terrainSetupWizRun; OptionButton _terrainSetupWizView;
    int _terrainSetupWizMark = -1; bool _terrainSetupWizRan, _terrainSetupWizBusy;
    readonly Dictionary<string, double> _terrainSetupWizVal = new();
    readonly Dictionary<string, bool> _terrainSetupWizOn = new()
    {
        ["topo"] = true, ["biome"] = true, ["splat"] = true, ["splatgame"] = true,
    };
    string _terrainSetupWizLast = "";

    double TerrainSetupWizGen(string key, double def)
    {
        if (_genValues.Count == 0) LoadGenSettings();
        return _genValues.TryGetValue(key, out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def;
    }

    public void TerrainSetupWizShow()
    {
        if (_terrainSetupWiz == null) TerrainSetupWizBuild();
        _terrainSetupWizMark = _undoTop; _terrainSetupWizRan = false;
        var w = world;   // another map replaces this one: the setup belongs to the old map
        w.TreeExiting += () => { if (_terrainSetupWiz != null && IsInstanceValid(_terrainSetupWiz)) _terrainSetupWiz.Visible = false; _terrainSetupWizMark = -1; _terrainSetupWizRan = false; };
        _terrainSetupWizRun.Text = "Run";
        TerrainSetupWizStatus(StartOpenGenReady(out var why) ? "Choose what to paint and press Run. Nothing changes until then." : $"Rust's generator steps can't run: {why}. Only \"By height and slope\" textures work.");
        var vs = GetViewport().GetVisibleRect().Size;
        _terrainSetupWiz.Visible = true; _terrainSetupWiz.MoveToFront();
        Callable.From(() => { if (IsInstanceValid(_terrainSetupWiz)) _terrainSetupWiz.Position = new Vector2(Mathf.Max(8, vs.X - Mathf.Max(470f, _terrainSetupWiz.Size.X) - 16), 64); }).CallDeferred();
        TerrainSetupWizPreview();
    }

    void TerrainSetupWizStatus(string s) { _terrainSetupWizLast = s; if (_terrainSetupWizStatus != null) _terrainSetupWizStatus.Text = s; GD.Print("[start] wizard: " + s); }

    void TerrainSetupWizBuild()
    {
        _terrainSetupWiz = new PanelContainer { Name = "TerrainSetup", Visible = false };
        var vb = new VBoxContainer { CustomMinimumSize = new Vector2(440, 0) };
        vb.AddThemeConstantOverride("separation", 6);
        _terrainSetupWiz.AddChild(vb);
        vb.AddChild(new Label { Text = "Sets up topology, biomes and ground textures from the map's heights with Rust's own generator steps. Change settings and press Run again as often as you like: each run replaces the last one (one undo step per part).", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(1, 1, 1, 0.7f) });

        _terrainSetupWizView = new OptionButton { TooltipText = "Which layer the preview shows" };
        foreach (var n in new[] { "Height", "Topology", "Biomes", "Textures" }) _terrainSetupWizView.AddItem(n);
        _terrainSetupWizView.Selected = 1;
        _terrainSetupWizView.ItemSelected += _ => TerrainSetupWizPreview();
        var pv = new HBoxContainer(); pv.AddChild(new Label { Text = "Preview" }); _terrainSetupWizView.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; pv.AddChild(_terrainSetupWizView);
        vb.AddChild(pv);
        _terrainSetupWizImg = new TextureRect { CustomMinimumSize = new Vector2(256, 256), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered };
        vb.AddChild(_terrainSetupWizImg);
        TerrainSetupAxesOverlay(_terrainSetupWizImg);   // TerrainSetupAxes.cs: biome / tier direction arrows

        var seedRow = new HBoxContainer(); seedRow.AddThemeConstantOverride("separation", 6);
        seedRow.AddChild(new Label { Text = "Seed", CustomMinimumSize = new Vector2(150, 0) });
        var seed = new SpinBox { MinValue = 1, MaxValue = 2147483647, Step = 1, Value = Math.Max(1, TerrainSetupWizGen("map.seed", 1337)), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Same seed + settings = same result" };
        seed.ValueChanged += v => _terrainSetupWizVal["seed"] = v;
        _terrainSetupWizVal["seed"] = seed.Value;
        seed.ValueChanged += _ => TerrainSetupAxesChanged();
        seedRow.AddChild(seed);
        var rnd = new Button { Text = "Random" }; rnd.Pressed += () => seed.Value = Random.Shared.Next(1, int.MaxValue);
        seedRow.AddChild(rnd);
        vb.AddChild(seedRow);

        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(420, 260), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        var list = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        list.AddThemeConstantOverride("separation", 4);
        scroll.AddChild(list);
        vb.AddChild(scroll);
        CheckBox Chk(string key, string text, string tip)
        {
            var cb = new CheckBox { Text = text, ButtonPressed = _terrainSetupWizOn.GetValueOrDefault(key, true), TooltipText = tip };
            cb.Toggled += on => _terrainSetupWizOn[key] = on;
            list.AddChild(cb);
            return cb;
        }
        void Pct(string key, string text, double def, string tip, double max = 100)
        {
            var r = new HBoxContainer { TooltipText = tip };
            r.AddChild(new Label { Text = "      " + text, CustomMinimumSize = new Vector2(190, 0) });
            var sb = new SpinBox { MinValue = 0, MaxValue = max, Step = 1, Value = def, Suffix = max == 100 ? "%" : "m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = tip };
            sb.ValueChanged += v => _terrainSetupWizVal[key] = v;
            _terrainSetupWizVal[key] = def;
            r.AddChild(sb);
            list.AddChild(r);
        }
        Chk("topo", "Topology: ocean, beach, cliffs, mainland, tiers", "Rust's Topology Map step plus its Ocean and Cliff topology steps. Water shows wherever the ocean topology is.");
        Pct("wc.tier0", "Tier 0 (outer, easy)", Math.Round(TerrainSetupWizGen("wc.tier0", 0.3) * 100), "Share of the map that is monument tier 0 (from the edge in)");
        Pct("wc.tier1", "Tier 1 (middle)", Math.Round(TerrainSetupWizGen("wc.tier1", 0.3) * 100), "Share of the map that is monument tier 1");
        Pct("wc.tier2", "Tier 2 (centre, hard)", Math.Round(TerrainSetupWizGen("wc.tier2", 0.4) * 100), "Share of the map that is monument tier 2");
        TerrainSetupAxesAngleRow(list, "terrain.lootangle");
        Chk("biome", "Biomes", "Rust's Biome Map step with these weights");
        Pct("wc.biome.arid", "Arid (desert)", Math.Round(TerrainSetupWizGen("wc.biome.arid", 0.4) * 100), "Weight of the arid biome");
        Pct("wc.biome.temperate", "Temperate", Math.Round(TerrainSetupWizGen("wc.biome.temperate", 0.15) * 100), "Weight of the temperate biome");
        Pct("wc.biome.tundra", "Tundra", Math.Round(TerrainSetupWizGen("wc.biome.tundra", 0.15) * 100), "Weight of the tundra biome");
        Pct("wc.biome.arctic", "Arctic (snow)", Math.Round(TerrainSetupWizGen("wc.biome.arctic", 0.3) * 100), "Weight of the arctic biome");
        Pct("wc.biome.jungle", "Jungle", Math.Round(TerrainSetupWizGen("wc.biome.jungle", 0.5) * 100), "Weight of the jungle biome");
        TerrainSetupAxesAngleRow(list, "terrain.biomeangle");
        Pct("snowabove", "Arctic above (0 = off)", 0, "Make everything higher than this arctic (snow peaks), after the biome step", 500);
        Chk("splat", "Ground textures", "Paint the ground textures (splat)");
        var how = new OptionButton { TooltipText = "Game: Rust's Splat Map step (by biome, slope and height, like a procedural map). By height and slope: the editor's Auto-Texture (rock on steep slopes, snow high up, sand at the shore)." };
        how.AddItem("Game textures (biome, slope, height)"); how.AddItem("By height and slope");
        how.ItemSelected += i => _terrainSetupWizOn["splatgame"] = i == 0;
        var hr = new HBoxContainer(); hr.AddChild(new Label { Text = "      Method", CustomMinimumSize = new Vector2(190, 0) }); how.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; hr.AddChild(how);
        list.AddChild(hr);
        Pct("snowline", "Snow line (height and slope)", 110, "Snow above this height when painting by height and slope", 500);
        list.AddChild(new Label { Text = "Rivers, rocks, cliffs, decor and spawn beaches: use New Procedural Map or Tools ▸ Generation ▸ Rerun Generation Steps after this.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0), Modulate = new Color(1, 1, 1, 0.6f) });

        _terrainSetupWizStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        _terrainSetupWizStatus.AddThemeColorOverride("font_color", new Color(0.75f, 0.9f, 1f));
        vb.AddChild(_terrainSetupWizStatus);
        var btns = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End }; btns.AddThemeConstantOverride("separation", 8);
        var undo = new Button { Text = "Undo Run", TooltipText = "Back to the terrain as it was before the first run", CustomMinimumSize = new Vector2(0, 36) };
        undo.Pressed += () => { if (_terrainSetupWizBusy) return; TerrainSetupWizUndo(); TerrainSetupWizPreview(); TerrainSetupWizStatus("Back to the imported terrain."); };
        btns.AddChild(undo);
        _terrainSetupWizRun = new Button { Text = "Run", CustomMinimumSize = new Vector2(110, 36) };
        StartScreenBigButtonStyle(_terrainSetupWizRun, StartScreenAccent);
        _terrainSetupWizRun.Pressed += () => _ = TerrainSetupWizRun();
        btns.AddChild(_terrainSetupWizRun);
        var done = new Button { Text = "Done", CustomMinimumSize = new Vector2(90, 36), TooltipText = "Close; the map stays as it is (save it with File ▸ Save Map As…)" };
        done.Pressed += () => _terrainSetupWiz.Visible = false;
        btns.AddChild(done);
        vb.AddChild(btns);
        MakeFloating(_terrainSetupWiz, "Set Up the Terrain", 460, 0);
        _terrainSetupWiz.Visible = false;
    }

    void TerrainSetupWizUndo()
    {
        if (!_terrainSetupWizRan || _terrainSetupWizMark < 0) return;
        while (_undoTop > _terrainSetupWizMark) Undo();
        _terrainSetupWizRan = false;
        if (_terrainSetupWizRun != null) _terrainSetupWizRun.Text = "Run";
    }

    static List<int> TerrainSetupStepIdx(List<WGen.PipelineEntry> p, Func<string, bool> type, bool firstOnly)
    {
        var l = new List<int>();
        var seen = new HashSet<string>();
        for (int i = 0; i < p.Count; i++) if (type(p[i].Type) && (!firstOnly || seen.Add(p[i].Type))) l.Add(i);
        return l;
    }

    public async Task<string> TerrainSetupWizRun()
    {
        if (_terrainSetupWizBusy) return "busy";
        if (_world == null || _heightRaw == null) { TerrainSetupWizStatus("No map is open."); return _terrainSetupWizLast; }
        if (CoopBigChangesWrap()) return await CoopBigChangesRun("is setting up the terrain", TerrainSetupWizRun, "busy");   // CoopBigChanges.cs
        _terrainSetupWizBusy = true; if (_terrainSetupWizRun != null) _terrainSetupWizRun.Disabled = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var keys = new[] { "wc.tier0", "wc.tier1", "wc.tier2", "wc.biome.arid", "wc.biome.temperate", "wc.biome.tundra", "wc.biome.arctic", "wc.biome.jungle", "wc.rivers", "terrain.biomeangle", "terrain.lootangle" };
        if (_genValues.Count == 0) LoadGenSettings();
        var saved = keys.ToDictionary(k => k, k => _genValues.TryGetValue(k, out var v) ? v : null);
        var parts = new List<string>();
        try
        {
            TerrainSetupWizUndo();
            _terrainSetupWizMark = _undoTop;
            FloatingRocksBegin(true);   // FloatingRocks.cs
            RailTrackBedBegin(true);   // RailTrackBed.cs
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            foreach (var k in keys.Where(k => k.StartsWith("wc.tier") || k.StartsWith("wc.biome."))) _genValues[k] = (_terrainSetupWizVal[k] / 100.0).ToString(inv);
            _genValues["wc.rivers"] = "false";   // ui46: no rivers here (New Procedural Map / Rerun Generation Steps make them)
            TerrainSetupAxesApply();
            uint seed = (uint)Math.Max(1, _terrainSetupWizVal["seed"]);
            bool gen = StartOpenGenReady(out var why);
            var pipe = WGen.WorldSetupPipeline.LoadEmbedded();
            var first = new List<int>(); var second = new List<int>();
            if (gen)
            {
                if (_terrainSetupWizOn["biome"]) first.AddRange(TerrainSetupStepIdx(pipe, t => t == "GenerateBiome", true));
                if (_terrainSetupWizOn["topo"]) first.AddRange(TerrainSetupStepIdx(pipe, t => t == "GenerateTopology", true));
                if (_terrainSetupWizOn["splat"] && _terrainSetupWizOn["splatgame"]) second.AddRange(TerrainSetupStepIdx(pipe, t => t == "GenerateSplat", true));
                if (_terrainSetupWizOn["topo"]) second.AddRange(TerrainSetupStepIdx(pipe, t => t == "GenerateOceanTopology" || t == "GenerateCliffTopology", true));
            }
            else if (_terrainSetupWizOn["topo"] || _terrainSetupWizOn["biome"] || (_terrainSetupWizOn["splat"] && _terrainSetupWizOn["splatgame"])) parts.Add($"generator steps skipped ({why})");
            _rerunStepsRules = true;   // RerunSteps.cs: steps whose output is on the map are replaced / skipped
            _pmNoExtras = true;   // no custom prefab / cargo / double-check extras from the generator settings
            try
            {
                if (first.Count > 0) { TerrainSetupWizStatus("Topology and biomes…"); parts.Add(TerrainSetupWizShort(await RunProcManagerAsync(first, seed), string.Join(" and ", new[] { _terrainSetupWizOn["topo"] ? "topology" : null, _terrainSetupWizOn["biome"] ? "biomes" : null }.Where(x => x != null)))); }
                if (_terrainSetupWizOn["biome"] && _terrainSetupWizVal["snowabove"] > 0) parts.Add(TerrainSetupWizSnow((float)_terrainSetupWizVal["snowabove"]));
                if (second.Count > 0) { TerrainSetupWizStatus("Textures, ocean and cliffs…"); parts.Add(TerrainSetupWizShort(await RunProcManagerAsync(second, seed), string.Join(", ", new[] { _terrainSetupWizOn["splat"] && _terrainSetupWizOn["splatgame"] ? "textures" : null, _terrainSetupWizOn["topo"] ? "ocean and cliffs" : null }.Where(x => x != null)))); }
            }
            finally { _pmNoExtras = false; _rerunStepsRules = false; }
            if (_terrainSetupWizOn["splat"] && !_terrainSetupWizOn["splatgame"])
            {
                float hs = _heightSize * 0.5f;
                AutoTextureTerrain(false, (float)_terrainSetupWizVal["snowline"], 30f, -hs, hs, -hs, hs); parts.Add("textures by height and slope");
            }
            { string r52 = RailTrackBedFinal("set up the terrain"); if (r52.Length > 0) parts.Add(r52); }   // RailTrackBed.cs: rail bed
            { string r51 = FloatingRocksFinal("set up the terrain"); if (r51.Length > 0) parts.Add(r51); }   // FloatingRocks.cs: rocks over ground the steps changed (edge fade)
            { string f56 = RunFinalCheck("set up the terrain"); if (f56.Length > 0) parts.Add(f56); }   // FinalCheck.cs: nothing left flying
            _terrainSetupWizRan = _undoTop > _terrainSetupWizMark;
        }
        catch (Exception e) { GD.PrintErr("[start] " + e); parts.Add("failed: " + e.Message); }
        finally
        {
            foreach (var kv in saved) { if (kv.Value != null) _genValues[kv.Key] = kv.Value; else _genValues.Remove(kv.Key); }
            _terrainSetupWizBusy = false;
            if (_terrainSetupWizRun != null && IsInstanceValid(_terrainSetupWizRun)) { _terrainSetupWizRun.Disabled = false; _terrainSetupWizRun.Text = _terrainSetupWizRan ? "Run Again" : "Run"; }
        }
        TerrainSetupWizStatus($"Done in {sw.Elapsed.TotalSeconds:F0} s: {string.Join("; ", parts)}.{(_terrainSetupWizRan ? " Save with File ▸ Save Map As…" : "")}");
        TerrainSetupWizPreview();
        return _terrainSetupWizLast;
    }

    static string TerrainSetupWizShort(string msg, string what)
    {
        GD.Print("[start] steps: " + msg);
        if (msg.Contains("FAILED") || msg.Contains("nothing applied") || msg.StartsWith("failed") || msg.StartsWith("cancelled") || msg.StartsWith("busy")) return what + ": " + msg;
        var pf = System.Text.RegularExpressions.Regex.Match(msg, @"(\d+) prefab\(s\) placed"); var np = System.Text.RegularExpressions.Regex.Match(msg, @"(\d+) new /");
        string extra = (pf.Success && pf.Groups[1].Value != "0" ? $", {pf.Groups[1].Value} prefabs" : "") + (np.Success && np.Groups[1].Value != "0" ? $", {np.Groups[1].Value} paths" : "");
        return what + " painted" + extra;
    }

    // Arctic above a height (after the biome step): one undo step.
    string TerrainSetupWizSnow(float above)
    {
        if (_biomeMap?.data == null || _biomeRes < 2 || _biomeChannels < 4) return "arctic above: no biome layer";
        int br = _biomeRes, plane = br * br; var d = _biomeMap.data; var olds = (byte[])d.Clone();
        float cell = _heightSize / (float)br, half = _heightSize * 0.5f; int n = 0;
        for (int r = 0; r < br; r++)
            for (int c = 0; c < br; c++)
            {
                float y = SampleTerrain(-half + (c + 0.5f) * cell, -half + (r + 0.5f) * cell);
                if (y < above) continue;
                int i = r * br + c;
                for (int k = 0; k < _biomeChannels; k++) d[k * plane + i] = 0;
                d[3 * plane + i] = 255; n++;
            }
        if (n == 0) return $"arctic above {above:0} m: no ground that high";
        RebakeTerrainTextures();
        Push(new LayerImportOp(this, new List<(byte[], byte[], byte[])> { (d, olds, (byte[])d.Clone()) }));
        return $"arctic above {above:0} m: {100.0 * n / plane:F1} % of the map";
    }

    // ---- layer previews (256 px)
    void TerrainSetupWizPreview()
    {
        if (_terrainSetupWizImg == null || _heightRaw == null) return;
        var img = TerrainSetupLayerImage(_terrainSetupWizView?.Selected ?? 1, 256);
        if (img != null) _terrainSetupWizImg.Texture = ImageTexture.CreateFromImage(img);
        _terrainSetupAxesArrows?.QueueRedraw();
    }

    static readonly Color[] TerrainSetupBiomeCol = { new(0.85f, 0.72f, 0.45f), new(0.42f, 0.66f, 0.32f), new(0.6f, 0.62f, 0.42f), new(0.95f, 0.97f, 1f), new(0.15f, 0.45f, 0.2f) };
    static readonly Color[] TerrainSetupSplatCol = { new(0.5f, 0.38f, 0.25f), new(0.95f, 0.97f, 1f), new(0.9f, 0.82f, 0.55f), new(0.5f, 0.5f, 0.5f), new(0.45f, 0.7f, 0.3f), new(0.2f, 0.42f, 0.2f), new(0.6f, 0.55f, 0.48f), new(0.72f, 0.7f, 0.65f) };

    public Image TerrainSetupLayerImage(int kind, int n)
    {
        if (kind == 0) return HmiPreviewImage(_heightRaw, _heightRes, out _);
        var px = new byte[n * n * 3];
        float half = _heightSize * 0.5f;
        for (int a = 0; a < n; a++)
            for (int b = 0; b < n; b++)
            {
                float u = (b + 0.5f) / n, v = (a + 0.5f) / n;
                float y = YOff + _heightRaw[Math.Clamp((int)(v * _heightRes), 0, _heightRes - 1) * _heightRes + Math.Clamp((int)(u * _heightRes), 0, _heightRes - 1)] / 32766f * MaxH;
                Color col = new(0.1f, 0.1f, 0.1f);
                if (kind == 1 && _topo != null && _topoRes > 1)
                {
                    int t = _topo[Math.Clamp((int)(v * _topoRes), 0, _topoRes - 1) * _topoRes + Math.Clamp((int)(u * _topoRes), 0, _topoRes - 1)];
                    col = (t & (1 << 7)) != 0 ? new Color(0.12f, 0.3f, 0.6f)
                        : (t & ((1 << 14) | (1 << 16))) != 0 ? new Color(0.3f, 0.75f, 0.95f)
                        : (t & (1 << 4)) != 0 ? new Color(0.92f, 0.85f, 0.55f)
                        : (t & (1 << 1)) != 0 ? new Color(0.45f, 0.42f, 0.4f)
                        : (t & (1 << 28)) != 0 ? new Color(0.75f, 0.35f, 0.3f)
                        : (t & (1 << 27)) != 0 ? new Color(0.8f, 0.7f, 0.3f)
                        : (t & (1 << 26)) != 0 ? new Color(0.4f, 0.68f, 0.38f)
                        : (t & (1 << 29)) != 0 ? new Color(0.5f, 0.6f, 0.45f) : new Color(0.25f, 0.25f, 0.28f);
                }
                else if (kind == 2 && _biomeMap?.data != null && _biomeRes > 1)
                {
                    int i = Math.Clamp((int)(v * _biomeRes), 0, _biomeRes - 1) * _biomeRes + Math.Clamp((int)(u * _biomeRes), 0, _biomeRes - 1), pl = _biomeRes * _biomeRes, best = 0;
                    for (int k = 1; k < Math.Min(_biomeChannels, 5); k++) if (_biomeMap.data[k * pl + i] > _biomeMap.data[best * pl + i]) best = k;
                    col = TerrainSetupBiomeCol[best];
                }
                else if (kind == 3 && _splat != null && _splatRes > 1)
                {
                    int i = Math.Clamp((int)(v * _splatRes), 0, _splatRes - 1) * _splatRes + Math.Clamp((int)(u * _splatRes), 0, _splatRes - 1), pl = _splatRes * _splatRes;
                    float r = 0, g = 0, bl = 0, wsum = 0;
                    for (int k = 0; k < 8; k++) { float wgt = _splat[k * pl + i]; r += TerrainSetupSplatCol[k].R * wgt; g += TerrainSetupSplatCol[k].G * wgt; bl += TerrainSetupSplatCol[k].B * wgt; wsum += wgt; }
                    if (wsum > 0) col = new Color(r / wsum, g / wsum, bl / wsum);
                }
                if (kind != 1 && y < 0f) col = col.Lerp(new Color(0.12f, 0.3f, 0.6f), 0.6f);
                int o = (a * n + b) * 3;
                px[o] = (byte)(col.R * 255); px[o + 1] = (byte)(col.G * 255); px[o + 2] = (byte)(col.B * 255);
            }
        return Image.CreateFromData(n, n, false, Image.Format.Rgb8, px);
    }
}
