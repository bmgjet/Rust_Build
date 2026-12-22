extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using RustBuild.Core;
using WGen = wg::RustWorldGen;
using WGData = wg::RustWorldGen.Data;

namespace RustBuild;

// Procedural maps (Tools ▸ Generation ▸ New Procedural Map…; window modes in GeneratorWindow.cs), generated in-process by RustWorldGen — Rust's own world generator
// ported from the server's code (libs/RustWorldGen). It reads monument/decor prefab data and terrain stamps from the
// Rust CLIENT bundles (the same monument prefabs, placements, MonumentInfo/DungeonGridInfo and stamp textures as the
// server; no server folder needed) and the native height/biome/splat noise from the client's RustNative.dll. The library is referenced through `extern alias wg` because the ported game code defines global
// types (StringPool, World, Enum…) that would otherwise shadow the editor's.
public partial class Main
{
    // ---------------------------------------------------------------- settings model
    enum GenKind { Text, Int, Float, Bool }
    sealed record GenField(string Key, string Label, GenKind Kind, string Def, double Min = 0, double Max = 0, double Step = 1, string Tip = null, bool Unbounded = false);

    // Settings tabs: Map / World here, then one tab per RustWorldGen.TuneRegistry group (GenTuneTabs, ProcGenSettings.cs).
    // Further tabs (e.g. a custom-prefab placement mode) can be appended in GenTabList().
    static readonly (string tab, GenField[] fields)[] GenBaseTabs =
    {
        ("Map", new[]
        {
            new GenField("map.size", "Map size (1000 – 6000)", GenKind.Int, "3000", 1000, 6000, 50),
            new GenField("map.seed", "Seed (0 = random)", GenKind.Int, "1337", 0, 2147483647),
        }),
        ("World", new[]
        {
            new GenField("wc.tier0", "Tier 0 zone % (easiest monuments)", GenKind.Float, "0.3", 0, 1, 0.01),
            new GenField("wc.tier1", "Tier 1 zone %", GenKind.Float, "0.3", 0, 1, 0.01),
            new GenField("wc.tier2", "Tier 2 zone % (hardest monuments)", GenKind.Float, "0.4", 0, 1, 0.01),
            new GenField("wc.biome.arid", "Arid biome %", GenKind.Float, "0.4", 0, 1, 0.01),
            new GenField("wc.biome.temperate", "Temperate biome %", GenKind.Float, "0.15", 0, 1, 0.01),
            new GenField("wc.biome.tundra", "Tundra biome %", GenKind.Float, "0.15", 0, 1, 0.01),
            new GenField("wc.biome.arctic", "Arctic biome %", GenKind.Float, "0.3", 0, 1, 0.01),
            new GenField("wc.biome.jungle", "Jungle biome %", GenKind.Float, "0.5", 0, 1, 0.01),
            new GenField("wc.mainroads", "Main roads", GenKind.Bool, "true"),
            new GenField("wc.sideroads", "Side roads", GenKind.Bool, "true"),
            new GenField("wc.trails", "Trails", GenKind.Bool, "true"),
            new GenField("wc.rivers", "Rivers", GenKind.Bool, "true"),
            new GenField("wc.powerlines", "Power lines", GenKind.Bool, "true"),
            new GenField("wc.aboverails", "Above-ground rails", GenKind.Bool, "true"),
            new GenField("wc.belowrails", "Below-ground rails", GenKind.Bool, "true"),
            new GenField("wc.underwaterlabs", "Underwater labs", GenKind.Bool, "true"),
            new GenField("wc.prefabblacklist", "Prefab blacklist (comma separated)", GenKind.Text, ""),
            new GenField("wc.prefabwhitelist", "Prefab whitelist (comma separated)", GenKind.Text, ""),
        }),
    };

    static (string tab, GenField[] fields)[] _genTabs;
    static (string tab, GenField[] fields)[] GenTabs => _genTabs ??= GenTabList();
    static (string tab, GenField[] fields)[] GenTabList() => GenRetab(GenMergeTabs(GenBaseTabs.Concat(GenTuneTabs()).Concat(GenExtraTabs()).Concat(GenLandTabs()).Concat(GenUniqueTabs())));   // GeneratorTabs.cs

    readonly Dictionary<string, string> _genValues = new();
    readonly HashSet<int> _genDisabledSteps = new();
    static string GenSettingsPath => System.IO.Path.Combine(UserDataDir, "procgen_settings.json");

    void LoadGenSettings()
    {
        Dictionary<string, string> d = null;
        try { if (File.Exists(GenSettingsPath)) d = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(GenSettingsPath)); }
        catch (System.Exception ex) { GD.Print($"[procgen] settings unreadable: {ex.Message}"); }
        GenSetValues(d);
    }

    /// <summary>Defaults, then <paramref name="d"/> (a saved settings file or preset): every setting it holds, the disabled steps
    /// (New Procedural Map) and the ticked steps (Rerun Generation Steps).</summary>
    void GenSetValues(Dictionary<string, string> d)
    {
        _genValues.Clear(); _genDisabledSteps.Clear();
        if (d == null || d.ContainsKey("_rerun")) _pmSelected.Clear();   // a preset saved before the ticks were kept leaves them as they are
        foreach (var (_, fs) in GenTabs) foreach (var f in fs) _genValues[f.Key] = f.Def;
        if (d == null) return;
        foreach (var kv in d)
        {
            if (kv.Key == "_disabled") { foreach (var s in kv.Value.Split(',', System.StringSplitOptions.RemoveEmptyEntries)) if (int.TryParse(s, out int i)) _genDisabledSteps.Add(i); }
            else if (kv.Key == "_rerun") { foreach (var s in kv.Value.Split(',', System.StringSplitOptions.RemoveEmptyEntries)) if (int.TryParse(s, out int i)) _pmSelected.Add(i); }
            else _genValues[kv.Key] = kv.Value;   // preset56: every saved setting (options outside the tabs' fields were dropped: Fast, island link, ice rooms…)
        }
    }

    Dictionary<string, string> GenCurrentValues() => new Dictionary<string, string>(_genValues) { ["_disabled"] = string.Join(",", _genDisabledSteps.OrderBy(i => i)), ["_rerun"] = string.Join(",", _pmSelected.OrderBy(i => i)) };

    void SaveGenSettings()
    {
        try { File.WriteAllText(GenSettingsPath, System.Text.Json.JsonSerializer.Serialize(GenCurrentValues(), new System.Text.Json.JsonSerializerOptions { WriteIndented = true })); }
        catch { }
        PmSyncGenToggles();
    }

    // ---------------------------------------------------------------- server folder (prefab data + spawners)
    void SetServerRoot(string dir)
    {
        _serverRoot = dir?.Trim() ?? "";
        SavePrefs();
        _proxyPathCache.Clear();
        if (ServerFolderValid) InitServerData();
        RefreshGenPanel();
    }

    void OpenServerFolderDialog(System.Action after = null)
    {
        var dlg = new FileDialog { FileMode = FileDialog.FileModeEnum.OpenDir, Access = FileDialog.AccessEnum.Filesystem, Title = "Rust server folder (contains RustDedicated.exe and Bundles)", UseNativeDialog = true };
        if (Directory.Exists(_serverRoot)) dlg.CurrentDir = _serverRoot;
        dlg.DirSelected += d =>
        {
            if (!IsServerFolder(d)) { GenStatus($"No RustDedicated.exe in {d}. Pick the server's install folder."); return; }
            SetServerRoot(d);
            after?.Invoke();
        };
        AddChild(dlg);
        dlg.PopupCentered(new Vector2I(900, 600));
    }

    // ---------------------------------------------------------------- prefab data (client bundles / ferrite packs)
    // Unity installs read the .bundle content; ferrite installs (data\content\*.fpack) read the cooked
    // packs through FerritePrefabSource (the generator consumes plain data, FieldBinder converts it).
    bool GenSourceValid => ClientLayout.IsUnity(ClientRoot) || ClientLayout.IsFerrite(ClientRoot);
    static string GenCacheDir => System.IO.Path.Combine(UserDataDir, "worldgen_cache");
    readonly object _genSourceLock = new();
    WGData.IPrefabSource GenSource(string clientRoot, string cacheDir, string tag)
    {
        // a command line job that only generates has not opened the client's packs yet
        lock (_genSourceLock) if (_genSource == null && _ferrite == null && ClientLayout.IsFerrite(clientRoot)) FerriteOpenStore();
        lock (_genSourceLock) return _genSource ??= ClientLayout.IsFerrite(clientRoot) && _ferrite != null
            ? new FerritePrefabSource(this, s => GD.Print($"[{tag}] " + s))   // FerritePrefabSource.cs: worldgen over the ferrite packs
            : new WGData.ServerPrefabSource(clientRoot, clientRoot, cacheDir, s => GD.Print($"[{tag}] " + s));
    }

    // ---------------------------------------------------------------- generation
    bool _genRunning, _genProgressOn;
    WGData.IPrefabSource _genSource;   // kept between runs: its index/caches make the next generation start fast

    static string GenNativeDll(string serverRoot, string clientRoot) => FindRustNative(serverRoot, clientRoot);   // per-OS library names (Platform.cs)

    WGen.WorldGenConfig BuildGenConfig(uint size, uint seed)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        float F(string k) => float.TryParse(_genValues[k], System.Globalization.NumberStyles.Float, inv, out var v) ? v : 0f;
        bool B(string k) => _genValues[k] == "true";
        List<string> L(string k) => _genValues[k].Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries).ToList();
        var cfg = new WGen.WorldGenConfig
        {
            Size = size, Seed = seed,
            PercentageTier0 = F("wc.tier0"), PercentageTier1 = F("wc.tier1"), PercentageTier2 = F("wc.tier2"),
            PercentageBiomeArid = F("wc.biome.arid"), PercentageBiomeTemperate = F("wc.biome.temperate"), PercentageBiomeTundra = F("wc.biome.tundra"),
            PercentageBiomeArctic = F("wc.biome.arctic"), PercentageBiomeJungle = F("wc.biome.jungle"),
            MainRoads = B("wc.mainroads"), SideRoads = B("wc.sideroads"), Trails = B("wc.trails"), Rivers = B("wc.rivers"), Powerlines = B("wc.powerlines"),
            AboveGroundRails = B("wc.aboverails"), BelowGroundRails = B("wc.belowrails"), UnderwaterLabs = B("wc.underwaterlabs"),
            PrefabBlacklist = L("wc.prefabblacklist"), PrefabWhitelist = L("wc.prefabwhitelist"),
        };
        foreach (int i in _genDisabledSteps) cfg.DisabledSteps.Add("#" + i);
        GenApplyTuning(cfg);
        GenApplyExtras(cfg);
        GenApplyUnique(cfg);   // MultiIslandUnique.cs
        GenApplyKeepOut(cfg);   // FixedAreas.cs
        GenApplyP(cfg);   // GeneratorSteps.cs: road tunnel keep-out areas
        return cfg;
    }

    async Task RunProcGen()
    {
        if (_genRunning) return;
        if (CoopBigChangesWrap()) { await CoopBigChangesRun("is making a new procedural map", RunProcGen); return; }   // CoopBigChanges.cs: the other players are asked, then see the loading screen
        if (!GenSourceValid) { GenStatus("Set the Rust client folder first (Edit ▸ Preferences ▸ Folders): its bundles hold the monument and decor data."); return; }
        string native = GenNativeDll(_serverRoot, ClientRoot);
        if (native == null) { GenStatus(RustNativeHint + "."); return; }
        if (_genValues.Count == 0) LoadGenSettings();
        uint size = uint.TryParse(_genValues["map.size"], out var sz) ? System.Math.Clamp(sz, 1000u, 6000u) : 3000u;
        uint seed = uint.TryParse(_genValues["map.seed"], out var sd) && sd != 0 ? sd : (uint)System.Random.Shared.Next(1, int.MaxValue);
        var cfg = BuildGenConfig(size, seed);
        var generatorStepsRest = GeneratorStepsSplitForTunnels(cfg);   // GeneratorSteps.cs: early road tunnels split the run
        _genRunning = true; _genProgressOn = true; RefreshGenPanel();
        GeneratorMemoryRunBegin($"new procedural map {size} m seed {seed}");   // GeneratorMemory.cs: per-step memory log
        _fastGenerationFast = FastGenerationCanFast; _fastGenerationDone = 0;   // FastGeneration.cs: loading screen over the whole run, scene built once
        LoadCancelled = false;   // MapLoadingView.cs
        string clientRoot = ClientRoot, cacheDir = GenCacheDir;
        string mapPath = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        GenStatus($"Generating {size} map, seed {seed}…");
        var busy = BusyBegin($"Generating a {size} m map (seed {seed})", cancellable: true);   // ProgressUI.cs
        cfg.Cancel = busy.Token;
        try
        {
            var data = await Task.Run(() =>
            {
                WGen.RustNativeLoader.DllPath = native;
                return WGen.WorldGenerator.Generate(cfg, GenSource(clientRoot, cacheDir, "procgen"), (step, frac) =>
                    { BusyReport(busy, frac, step); Callable.From(() => GenProgress(step, frac)).CallDeferred(); });
            });
            BusyEnd(busy); busy = null; _genProgressOn = false;
            LogGeneratorMemory("world generator");
            _genWarm = true;
            string dir = System.IO.Path.Combine(UserDataDir, "newmaps");
            Directory.CreateDirectory(dir);
            mapPath = System.IO.Path.Combine(dir, GenMapFileName(size, seed));
            RustBuild.MapIO.WorldFile.Save(mapPath, data);
            WGen.WorldGenerator.ReleaseScene();   // free the generator's scene before the map loads
            var rep = WGen.WorldGenerator.LastReport;
            int ran = rep?.Steps.Count(s => s.Status == "ran") ?? 0, failed = rep?.Steps.Count(s => s.Status == "failed") ?? 0;
            GenStatus($"Generated in {sw.Elapsed.TotalSeconds:F0} s: {data.prefabs?.Count ?? 0} prefabs, {data.paths?.Count ?? 0} paths, {ran} steps ran{(failed > 0 ? $", {failed} failed (see log)" : "")}.{GenIslandSummary(rep?.Islands)}{GenLandNote(data)}");
            if (rep != null)
                GD.Print("[procgen] slowest: " + string.Join(", ", rep.Steps.OrderByDescending(x => x.Seconds).Take(8).Select(x => $"{x.Description} {x.Seconds:F1}s (+{x.PrefabsAdded})")));
            if (rep != null)
                foreach (var s in rep.Steps.Where(s => s.Status != "ran"))
                    GD.Print($"[procgen] #{s.Index} {s.Type} ({s.Description}): {s.Status} {s.Error}");
            KoReport(rep, true);   // FixedAreas.cs
        }
        catch (System.OperationCanceledException) { GenStatus("Generation cancelled."); mapPath = null; LoadMarkCancelled(); }
        catch (System.Exception ex) { GenStatus("Generation failed: " + ex.Message); GD.PrintErr("[procgen] " + ex); mapPath = null; }
        finally { if (busy != null) BusyEnd(busy); _genRunning = false; _genProgressOn = false; RefreshGenPanel(); }
        if (mapPath != null)
        {
            if (_genPanel != null) _genPanel.Visible = false;
            // the rest of the steps runs on the loaded map: cancelling or failing there brings the old one back
            var old = generatorStepsRest != null ? GenKeepOpenMap(mapPath) : null;
            await ReloadMapAsync(mapPath);
            LogGeneratorMemory("map loaded");
            if (LoadCancelled) GenDropKept(old);
            if (!LoadCancelled) FastGenerationOverlayOn("Applying procedural steps…", mapPath);
            if (LoadCancelled) { GeneratorMemoryRunEnd(); GenStatus($"Loading the generated map was cancelled; it is kept as {System.IO.Path.GetFileName(mapPath)} (File ▸ Open Recent)."); return; }   // MapLoadingView.cs
            string ex = await GeneratorStepsNewMapAfterLoad(generatorStepsRest, seed);   // GeneratorSteps.cs: road tunnels + the rest of the steps, then the extras
            if (ex == null)
            {
                string why = _pmStop == "cancelled" ? "Generation cancelled." : "Generation " + _pmStop;
                FastGenerationOverlayOff(); _fastGenerationFast = false;
                GeneratorMemoryRunEnd();
                try { if (old.HadMap && string.Equals(old.PrevFile, mapPath, System.StringComparison.OrdinalIgnoreCase) && old.Snapshot != null) System.IO.File.Copy(old.Snapshot, mapPath, true); else System.IO.File.Delete(mapPath); } catch { }   // it holds only the first steps
                LoadSessBegin(old);
                await LoadRestoreAsync();   // MapLoadingView.cs
                GenStatus(why);
                return;
            }
            GenDropKept(old);
            if (ex.Length > 0) GenStatus(_genLastStatus + " " + ex);
            GenShowLandWarn();   // ProcLandSeed.cs
        }
        if (_fastGenerationFast) { if (mapPath != null) await FastGenerationTrim(); FastGenerationOverlayOff(); _fastGenerationFast = false; }
        GeneratorMemoryRunEnd();
    }

    LoadSess GenKeepOpenMap(string newPath)
    {
        var s = new LoadSess { Path = MapFile ?? "", Fast = true, Cancellable = false, PrevFile = MapFile ?? "", HadMap = _world != null && !string.IsNullOrEmpty(MapFile), PrevPw = _mapPassword, PrevPwLocked = _mapPasswordLocked };
        if (!s.HadMap) return s;
        if (_cam != null) { s.CamPos = _cam.GlobalPosition; s.Yaw = _yaw; s.Pitch = _pitch; s.Speed = _moveSpeed; s.CamSaved = true; }
        if (!LoadNeedsSnapshot() && !string.Equals(MapFile, newPath, System.StringComparison.OrdinalIgnoreCase)) return s;   // same size and seed again: the file is already the new one
        string tmp = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(LoadSnapshotPath()), $"generate_restore_{System.Environment.ProcessId}.map");
        try { if (SaveTo(tmp)) s.Snapshot = tmp; } catch (System.Exception e) { GD.PrintErr("[procgen] copy of the open map failed: " + e.Message); }
        try { System.IO.File.Delete(tmp + "_cctv_ids.txt"); } catch { }
        return s;
    }
    static void GenDropKept(LoadSess s) { if (s?.Snapshot != null) try { System.IO.File.Delete(s.Snapshot); } catch { } }

    void GenProgress(string step, float frac)
    {
        if (!_genProgressOn) return;   // a late progress callback must not overwrite the result line
        GenStatus($"Generating… {(int)(frac * 100)}%  {step}");
        if (_genProgressBar != null) _genProgressBar.Value = frac * 100;
    }

    // ---------------------------------------------------------------- UI
    PanelContainer _genPanel; Label _genStatus, _genServerLabel; Button _genGo; ProgressBar _genProgressBar;
    string _genLastStatus = "";

    void GenStatus(string s) { _genLastStatus = s; if (_genStatus != null) _genStatus.Text = s; GD.Print("[procgen] " + s); }

    void ShowGenPanel() => GenSetMode(false);   // New Procedural Map (GeneratorWindow.cs); Rerun Generation Steps = ShowProcManager

    void BuildGenPanel()
    {
        if (_genValues.Count == 0) LoadGenSettings();
        var vs = GetViewport().GetVisibleRect().Size;
        _genPanel = new PanelContainer { Name = "ProcGenPanel", Position = new Vector2(vs.X * 0.5f - 310, 60), Size = new Vector2(620, 680) };
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        box.AddChild(GenModeRow());   // GeneratorWindow.cs: New Procedural Map | Rerun Generation Steps + what this mode does

        var srv = new HBoxContainer();
        _genServerLabel = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart };   // wraps instead of cutting the client path (UiFix)
        srv.AddChild(_genServerLabel);
        var pick = new Button { Text = "Client Folder…", TooltipText = "The Rust client folder: the generator reads monument and decor data from its bundles" };
        pick.Pressed += () => OpenSetClientDialog();
        srv.AddChild(pick);
        box.AddChild(srv);
        box.AddChild(GenPresetRow());

        var tabs = new TabContainer { Name = "GenTabs", CustomMinimumSize = new Vector2(600, 330), SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        if (_genRerun) tabs.AddChild(PmStepsTab());   // ProcManager.cs: Steps to Run comes first in this mode
        foreach (var (tab, fields) in GenTabs)
        {
            if (tab == "Custom Prefabs") continue;   // CustomPrefabsProcWindow.cs: its own window (Tools ▸ Generation ▸ Custom Prefabs)
            var scroll = new ScrollContainer { Name = tab, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
            var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            grid.AddThemeConstantOverride("h_separation", 10);
            string prev = null;
            Control seedCtl = null;
            foreach (var f in fields)
            {
                string tip = GenFieldTip(f, prev);   // GeneratorWindow.cs
                if (!f.Label.StartsWith("…")) prev = f.Label;
                string label = _genRerun && f.Key == "map.size" ? $"Map size (open map: {PmMapSize} m)" : f.Label;
                grid.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(330, 0), AutowrapMode = TextServer.AutowrapMode.WordSmart, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
                var gc = GenControl(f);
                gc.TooltipText = tip;
                if (_genRerun && f.Key == "map.size" && gc is SpinBox sz) sz.Editable = false;
                if (f.Key == "map.seed") seedCtl = gc;
                grid.AddChild(gc);
            }
            if (tab == "Map")
            {
                var rnd = new Button { Text = "Random seed", TooltipText = "Pick a new random seed" };
                // set the seed field in place: rebuilding the panel re-measured the window (wider, then back, on every click)
                rnd.Pressed += () =>
                {
                    int n = System.Random.Shared.Next(1, int.MaxValue);
                    if (seedCtl is SpinBox sb) { sb.Value = n; return; }   // ValueChanged stores + saves
                    _genValues["map.seed"] = n.ToString();
                    if (seedCtl is LineEdit le) le.Text = n.ToString();
                    SaveGenSettings();
                    if (seedCtl == null) RebuildGenPanel();
                };
                grid.AddChild(new Control()); grid.AddChild(rnd);
                GenLandSeedRow(grid);   // ProcLandSeed.cs
            }
            scroll.AddChild(GenTabContent(tab, grid));
            tabs.AddChild(scroll);
        }
        tabs.AddChild(GenStepParamsTab());
        tabs.AddChild(KoGenTab());   // FixedAreas.cs
        if (!_genRerun) tabs.AddChild(GenIncludedStepsTab());   // GeneratorWindow.cs: which steps a new map runs
        tabs.TabChanged += _ => PmSyncSizeLabel();
        box.AddChild(tabs);

        // ONE action button: Generate New Map, or Run N Checked Steps on the open map (GeneratorWindow.cs)
        var row = new HBoxContainer();
        _genGo = new Button { CustomMinimumSize = new Vector2(200, 32) };
        foreach (var st in new[] { "normal", "hover", "pressed", "focus", "disabled" }) GenAccent(_genGo, st);
        _genGo.Pressed += GenGoPressed;   // estimate + confirm (ProcConfirm.cs)
        row.AddChild(_genGo);
        row.AddChild(SbsButton());   // StepByStep.cs
        _pmRun = _genRerun ? _genGo : null;
        GenUpdateGoText();
        var reset = new Button { Text = "Reset all settings to defaults", Flat = true, TooltipText = "Every setting on every tab back to the game's own values (saved presets are kept)" };
        reset.Pressed += () => { GenSetValues(null); SaveGenSettings(); RebuildGenPanel(); };
        row.AddChild(reset);
        box.AddChild(row);
        _genProgressBar = new ProgressBar { MinValue = 0, MaxValue = 100, CustomMinimumSize = new Vector2(520, 14) };
        box.AddChild(_genProgressBar);
        _genStatus = new Label { Text = _genRerun ? _pmLast : _genLastStatus, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(520, 0) };
        box.AddChild(_genStatus);
        _pmProgress = _genRerun ? _genProgressBar : null; _pmStatus = _genRerun ? _genStatus : null;

        _genPanel.AddChild(box);
        _uiLayer.AddChild(_genPanel);
        MakeFloating(_genPanel, _genRerun ? GenTitleRerun : GenTitleNew, 620, 680);
        _genPanel.Visible = false;
    }

    void RebuildGenPanel()
    {
        if (_genPanel == null) return;
        bool vis = _genPanel.Visible;
        var pos = _genPanel.Position;
        string tab = _genPanel.FindChild("GenTabs", true, false) is TabContainer tc ? tc.GetTabTitle(tc.CurrentTab) : "";
        var sizeKeep = GeneratorWindowSizeKeep();   // GeneratorWindowSize.cs: size + scroll kept
        FreeFloating(_genPanel); _genPanel = null;   // WindowNames.cs: the new one gets "ProcGenPanel" (its saved size / position)
        BuildGenPanel();
        _genPanel.Visible = vis; _genPanel.Position = pos; GeneratorWindowSizeRestore(sizeKeep);
        GenSelectTab(tab == GenStepsTabNew || tab == GenStepsTabRerun ? (_genRerun ? GenStepsTabRerun : GenStepsTabNew) : tab);   // by name: the steps tab moves with the mode
        RefreshGenPanel();
    }

    Control GenControl(GenField f)
    {
        string v = _genValues.TryGetValue(f.Key, out var cur) ? cur : f.Def;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        switch (f.Kind)
        {
            case GenKind.Bool:
            {
                var c = new CheckBox { ButtonPressed = v == "true" };
                c.Toggled += on => { _genValues[f.Key] = on ? "true" : "false"; SaveGenSettings(); };
                if (f.Key == "mon.every") GeneratorRampsRocksEveryWarnHook(c);   // GeneratorRampsRocks.cs
                return c;
            }
            case GenKind.Int:
            case GenKind.Float:
            {
                if (GenChoiceControl(f, v) is OptionButton ob) return ob;   // MultiIslandNetworks.cs
                var s = new SpinBox { MinValue = f.Min, MaxValue = f.Max, Step = f.Step, CustomMinimumSize = new Vector2(150, 0), AllowGreater = f.Unbounded, AllowLesser = f.Unbounded };
                if (double.TryParse(v, System.Globalization.NumberStyles.Float, inv, out var d)) s.Value = d;
                s.ValueChanged += x => { _genValues[f.Key] = f.Kind == GenKind.Int ? ((long)x).ToString(inv) : x.ToString("0.###", inv); SaveGenSettings(); };
                return s;
            }
            default:
            {
                var e = new LineEdit { Text = v, CustomMinimumSize = new Vector2(220, 0) };
                e.TextChanged += t => { _genValues[f.Key] = t; SaveGenSettings(); };
                return e;
            }
        }
    }

    void RefreshGenPanel()
    {
        if (_genPanel == null) return;
        _genServerLabel.Text = GenSourceValid ? "Prefab data: client bundles in " + ClientRoot
            : "Client folder not set (needs Bundles\\ or data\\content\\)";
        GenUpdateGoText();   // text + enabled state (GeneratorWindow.cs)
    }

}
