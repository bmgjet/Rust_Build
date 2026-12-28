using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RustBuild;

// Tools ▸ Utilities ▸ Server Plugin… (plugbuild23): lists the RustBuildHelper features with how often the open map uses each,
// ticks the used ones, leaves out what an installed server extension already does and saves a trimmed RustBuildHelper.cs
// (ServerPluginBuilder strips the unticked feature blocks). Sizes before / after shown live.
public partial class Main
{
    PanelContainer _pbWin;
    VBoxContainer _pbList;
    CheckBox _pbHarmony, _pbOxide, _pbAll, _pbRuns;
    OptionButton _pbBranch;   // plugin26: game branch the plugin is built for
    Button _pbSaveLast;
    Label _pbSize, _pbInfo;
    FileDialog _pbDlg;
    readonly Dictionary<string, CheckBox> _pbChecks = new();
    readonly Dictionary<string, Label> _pbUse = new();
    Dictionary<string, int> _pbCounts = new();
    string _pbSrc;

    string PbSource()
    {
        if (_pbSrc != null) return _pbSrc;
        using var s = typeof(Main).Assembly.GetManifestResourceStream("RustBuild.RustBuildHelper.cs");
        if (s == null) return null;
        using var r = new System.IO.StreamReader(s);
        return _pbSrc = r.ReadToEnd();
    }

    // prefab paths / ids of a plugin list (the ext-* regions decide by these)
    static HashSet<string> PbPaths(string src, string field)
    {
        var res = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int a = src?.IndexOf(field + " =", StringComparison.Ordinal) ?? -1;
        if (a < 0) return res;
        int b = src.IndexOf("};", a, StringComparison.Ordinal);
        foreach (Match m in Regex.Matches(src.Substring(a, b - a), "\"(assets/[^\"]+\\.prefab)\"")) res.Add(m.Groups[1].Value);
        return res;
    }
    static HashSet<uint> PbIds(string src, string field)
    {
        var res = new HashSet<uint>();
        int a = src?.IndexOf(field + " =", StringComparison.Ordinal) ?? -1;
        if (a < 0) return res;
        int b = src.IndexOf("};", a, StringComparison.Ordinal);
        foreach (Match m in Regex.Matches(src.Substring(a, b - a), @"\b\d{4,10}\b")) if (uint.TryParse(m.Value, out var v)) res.Add(v);
        return res;
    }

    // how many items of the open map each feature acts on
    public Dictionary<string, int> PbScan()
    {
        var c = new Dictionary<string, int>();
        foreach (var f in ServerPluginBuilder.Features) c[f.Id] = 0;
        int W(Func<XElement, int> w) { try { return w(new XElement("RustBuildData")); } catch (Exception ex) { GD.PrintErr("[plugbuild] " + ex.Message); return 0; } }
        c["boats"] = W(BoatsWriteXml);
        c["ch47"] = W(Ch47WriteXml);
        c["crate"] = W(r => CevWriteXml(r, _ => 0));
        c["cargo"] = W(CargoAdvWriteXml);
        c["tpdoor"] = W(r => TpDoorWriteXml(r, _ => 0));
        c["dig"] = W(DigWriteXml);
        c["bskins"] = W(BuildingSkinsWriteXml);
        c["uwlab"] = W(UnderwaterLabsBuildWriteXml);
        c["boombox"] = W(r => BoomboxWriteXml(r, _ => 0));
        c["safezone"] = MonumentServerSettingsCount("safezone"); c["quarry"] = MonumentServerSettingsCount("quarry"); c["puzzle"] = MonumentServerSettingsCount("puzzle");   // MonumentServerSettings.cs
        c["spawn"] = SpawnMonumentsPluginCount();   // SpawnMonuments.cs
        c["tropical"] = _tropic ? 1 : 0;   // TropicalMap.cs
        c["loadout"] = _lo.Items.Count; c["spawnpop"] = _sp.Any ? Math.Max(1, SpSwaps().Count + _sp.Folders.Count) : 0;   // SpawnLoadout.cs / SpawnPopulations.cs
        c["sprays"] = SkSprays().Count();   // CustomImages.cs
        c["items"] = LootItemDetailsAllJson().Count() + _ext.Values.Count(r => r.RespMin > 0 || r.RespMax > 0);   // LootItemDetails.cs / LootRespawn.cs
        c["ext-npc"] = _npc.Count;
        c["ext-vehicles"] = _vehicle.Count;
        c["ext-loot"] = _loot?.Count ?? 0;
        c["ext-vending"] = _vending?.Count ?? 0;
        c["ext-io"] = _io.Count;
        c["ext-cargo-path"] = _oceanViz != null ? 1 : 0;
        c["ext-apc"] = _apcVizes.Count;
        string src = PbSource();
        var animals = PbIds(src, "XaIds"); animals.UnionWith(PbIds(src, "XaExtraIds"));
        var managed = PbPaths(src, "XmManaged"); var boxes = PbPaths(src, "XlBoxDefs"); var cards = PbPaths(src, "XkPrefabs");
        int core = _ext.Count;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            string p = InstPath(ins) ?? "";
            if (animals.Contains(ins.Id)) c["ext-animals"]++;
            if (managed.Contains(p)) c["ext-vehicles"]++;
            if (boxes.Contains(p)) c["ext-loot"]++;
            if (cards.Contains(p)) c["ext-keycards"]++;
            if (p.Contains("/lock.key.") || p.Contains("/lock.code.")) c["locks"]++;
            if (p.Contains("codelockedhackablecrate") || p.Contains("chinooklockedcrate/effects/landing")) c["ext-extras"]++;
            if (!_ext.ContainsKey(ins) && ExtIsScaled(ins) && IsExtInst(ins)) core++;
        }
        c["core"] = core;
        return c;
    }

    public void TogglePluginBuildWindow()
    {
        if (_pbWin == null) PbBuildWindow();
        _pbWin.Visible = !_pbWin.Visible;
        if (_pbWin.Visible) { _pbWin.MoveToFront(); PbRescan(); }
    }

    void PbBuildWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _pbWin = new PanelContainer { Name = "ServerPlugin", Position = new Vector2(140, 100), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
        vb.AddChild(new Label
        {
            Text = "Builds the RustBuildHelper server plugin (Oxide / Carbon) for this map with only the features it needs, so it stays small. Features the map uses are ticked. Save writes RustBuildHelper.cs into the folder you pick: your server's oxide/plugins (or carbon/plugins) folder, or the server folder itself.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(560, 0), Modulate = new Color(1, 1, 1, 0.75f),
        });
        var br = new HBoxContainer(); br.AddThemeConstantOverride("separation", 6);
        br.AddChild(new Label { Text = "Game branch" });
        _pbBranch = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "The Rust branch your server runs: the plugin is built to compile on that branch's game code" };
        _pbBranch.AddItem("Main (the normal game)", 0); _pbBranch.AddItem("Staging (test branch)", 1); _pbBranch.AddItem("Older game (before the November 2026 update)", 2);
        _pbBranch.Selected = PbPref("branch") == "staging" ? 1 : PbPref("branch") == "legacy" ? 2 : 0;
        _pbBranch.ItemSelected += _ => { PbPrefSet("branch", PbBranch()); PbSizeRefresh(); };
        br.AddChild(_pbBranch); vb.AddChild(br);
        _pbHarmony = new CheckBox { Text = $"My server has {ServerPluginBuilder.ExtHarmonyFile} (HarmonyMods)", TooltipText = "That mod already runs NPC spawners, animals, vehicles, loot, vending, keycards, IO, the cargo path, hack alarm and CH47 landing: the plugin leaves them out" };
        _pbOxide = new CheckBox { Text = $"My server has {ServerPluginBuilder.ExtOxideFile}", TooltipText = "That extension already runs NPC spawners, vehicles, loot, vending, keycards, IO and the cargo path: the plugin leaves them out" };
        _pbAll = new CheckBox { Text = "Include everything (all features, also ones this map does not use)" };
        foreach (var cb in new[] { _pbHarmony, _pbOxide, _pbAll }) { cb.Toggled += _ => PbApplyRules(); vb.AddChild(cb); }
        _pbRuns = new CheckBox
        {
            Text = "This map: the Oxide extension runs everything it can (2.0.19 or newer)", ButtonPressed = _extensionRuns,
            TooltipText = "Saved with the map. The server extension then also puts up signs with still pictures and skinned building blocks, and docks the cargo ship at your cargo stops, so these work without this plugin.\nStill done by the plugin: GIF signs, photo frames, container colours, wallpaper, locks, teleport doors, the time of each cargo stop, no-leave areas and sinking.\nOn a server without the extension the plugin does all of it.",
        };
        _pbRuns.Toggled += on => { ExtensionRunsSet(on); PbSizeRefresh(); };
        vb.AddChild(_pbRuns);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(560, 380), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _pbList = new VBoxContainer(); _pbList.AddThemeConstantOverride("separation", 2);
        _pbList.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        scroll.AddChild(_pbList); vb.AddChild(scroll);
        var coreRow = new HBoxContainer();
        coreRow.AddChild(new CheckBox { Text = "Map data, sign images, skins, scale, map size (always included)", ButtonPressed = true, Disabled = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        var coreUse = new Label(); _pbUse["core"] = coreUse; coreRow.AddChild(coreUse);
        _pbList.AddChild(coreRow);
        foreach (var f in ServerPluginBuilder.Features)
        {
            var row = new HBoxContainer();
            var cb = new CheckBox { Text = f.Name, TooltipText = f.Info, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            cb.Toggled += _ => PbSizeRefresh();
            _pbChecks[f.Id] = cb; row.AddChild(cb);
            var use = new Label(); _pbUse[f.Id] = use; row.AddChild(use);
            _pbList.AddChild(row);
        }
        _pbSize = new Label(); vb.AddChild(_pbSize);
        _pbInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(560, 0), Modulate = new Color(0.75f, 0.8f, 0.88f) };
        vb.AddChild(_pbInfo);
        var btns = new HBoxContainer(); btns.AddThemeConstantOverride("separation", 6);
        var rescan = new Button { Text = "Scan Map Again" }; rescan.Pressed += PbRescan;
        var save = new Button { Text = "Save…", TooltipText = "Pick the folder: RustBuildHelper.cs is written there (the file name must stay RustBuildHelper.cs)" }; save.Pressed += PbSaveDialog;
        _pbSaveLast = new Button { Visible = false }; _pbSaveLast.Pressed += () => PbSaveTo(PbPref("folder"));
        btns.AddChild(rescan); btns.AddChild(save); btns.AddChild(_pbSaveLast);
        vb.AddChild(btns);
        _pbWin.AddChild(vb);
        _uiLayer.AddChild(_pbWin);
        MakeFloating(_pbWin, "Server Plugin", 600, 0);
    }

    void PbRescan()
    {
        PbSaveLastRefresh();
        _pbRuns.SetPressedNoSignal(_extensionRuns);
        _pbCounts = PbScan();
        foreach (var kv in _pbUse)
        {
            int n = _pbCounts.TryGetValue(kv.Key, out var v) ? v : 0;
            kv.Value.Text = n > 0 ? $"used on this map ({n})" : "not used";
            kv.Value.Modulate = n > 0 ? new Color(0.55f, 0.95f, 0.55f) : new Color(1, 1, 1, 0.5f);
        }
        PbApplyRules();
    }

    // ticks = used (or all), minus what a ticked extension covers (those are greyed out)
    void PbApplyRules()
    {
        if (_pbWin == null) return;
        bool h = _pbHarmony.ButtonPressed, o = _pbOxide.ButtonPressed, all = _pbAll.ButtonPressed;
        foreach (var f in ServerPluginBuilder.Features)
        {
            var cb = _pbChecks[f.Id];
            bool covered = ServerPluginBuilder.CoveredBy(f.Id, h, o) && !PbRe2Map29();   // LiveServerBlocks.cs: the extension skips these on such maps
            cb.Disabled = covered;
            cb.SetPressedNoSignal(!covered && (all || (_pbCounts.TryGetValue(f.Id, out var n) && n > 0)));
            cb.TooltipText = covered ? f.Info + " — your server extension does this, so it is left out" : f.Info;
        }
        PbSizeRefresh();
    }

    List<string> PbChosen() => ServerPluginBuilder.Features.Where(f => _pbChecks[f.Id].ButtonPressed && !_pbChecks[f.Id].Disabled).Select(f => f.Id).ToList();

    string PbBuild(List<string> chosen, out string error)
    {
        error = null;
        string src = PbSource();
        if (src == null) { error = "The plugin is missing from this build."; return null; }
        string note = "Built by Rust Build for the " + PbBranch() + " game branch with these features: " + (chosen.Count == 0 ? "map data, signs, skins, scale only" : string.Join(", ", chosen));
        try { return ServerPluginBuilder.Build(src, chosen, note, PbBranch()); }
        catch (Exception ex) { error = "Could not build the plugin: " + ex.Message; return null; }
    }

    void PbSizeRefresh()
    {
        if (_pbSize == null) return;
        var chosen = PbChosen();
        string full = PbBuild(ServerPluginBuilder.Features.Select(f => f.Id).ToList(), out _), cut = PbBuild(chosen, out string err);
        if (cut == null) { _pbSize.Text = err; return; }
        _pbSize.Text = $"Plugin size: {System.Text.Encoding.UTF8.GetByteCount(full ?? "") / 1024.0:0} KB with everything → {System.Text.Encoding.UTF8.GetByteCount(cut) / 1024.0:0} KB with {chosen.Count} of {ServerPluginBuilder.Features.Length} features";
        bool h = _pbHarmony.ButtonPressed, o = _pbOxide.ButtonPressed;
        _pbInfo.Text = !o && _extensionRuns
            ? "This map is saved for the server extension. Tick the extension above to leave out what it runs. Leave it unticked when the map is also used on servers without it."
            : !h && !o
            ? "No server extension ticked: the plugin runs the map's NPC spawners, vehicles, loot, vending, IO and the other extension features itself."
            : PbRe2Map29() ? "This map has the other editor's protected data (for example NPC patrols): on such maps the server extension reads only that data, so the plugin runs the map's IO, APC paths, spawners and profiles itself."
            : "Features your server extension runs are left out." + (h && chosen.Contains("cargo") ? " Cargo stops at stop markers are left to the Harmony mod (no double stops)." : "");
    }

    string PbBranch() => _pbBranch == null ? "main" : _pbBranch.Selected == 1 ? "staging" : _pbBranch.Selected == 2 ? "legacy" : "main";

    // remembered folder / branch (user file server_plugin.cfg)
    static string PbPrefFile => UserFile("server_plugin.cfg");
    static string PbPref(string key)
    {
        var cf = new ConfigFile();
        return cf.Load(PbPrefFile) == Error.Ok ? (string)cf.GetValue("plugin", key, "") : "";
    }
    static void PbPrefSet(string key, string v)
    {
        var cf = new ConfigFile();
        cf.Load(PbPrefFile);
        cf.SetValue("plugin", key, v);
        cf.Save(PbPrefFile);
    }

    void PbSaveDialog()
    {
        if (_pbDlg == null)
        {
            _pbDlg = new FileDialog { ModeOverridesTitle = false, Title = "Choose your server's oxide/plugins folder (or the server folder)", Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenDir };
            _pbDlg.DirSelected += PbSaveTo;
            AddChild(_pbDlg);
        }
        string last = PbPref("folder");
        if (last.Length > 0 && System.IO.Directory.Exists(last)) _pbDlg.CurrentDir = last;
        _pbDlg.PopupCenteredRatio(0.7f);
    }

    // the plugins folder for a picked folder: a server folder -> its oxide/plugins (or carbon/plugins)
    public static string PbPluginDir(string dir)
    {
        if (string.IsNullOrEmpty(dir)) return dir;
        foreach (var sub in new[] { "oxide/plugins", "carbon/plugins" })
        {
            string d = System.IO.Path.Combine(dir, sub);
            if (System.IO.Directory.Exists(d)) return System.IO.Path.GetFullPath(d);
        }
        return dir;
    }

    // asks before replacing an existing RustBuildHelper.cs
    void PbSaveTo(string dir)
    {
        dir = PbPluginDir(dir);
        if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) { ShowNotice("Server plugin", "That folder does not exist."); return; }
        string path = System.IO.Path.Combine(dir, "RustBuildHelper.cs");
        if (!System.IO.File.Exists(path)) { ShowNotice("Server plugin", PbSave(dir)); return; }
        _pbConfirm?.QueueFree();
        _pbConfirm = new ConfirmationDialog { Title = "Server plugin", DialogText = path + " already exists.\nReplace it with the new plugin?", OkButtonText = "Replace" };
        var d = _pbConfirm;
        AddChild(d);
        d.Confirmed += () => { d.Hide(); ShowNotice("Server plugin", PbSave(dir)); d.QueueFree(); _pbConfirm = null; };
        d.Canceled += () => { d.QueueFree(); _pbConfirm = null; };
        d.PopupCentered();
    }
    ConfirmationDialog _pbConfirm;

    void PbSaveLastRefresh()
    {
        if (_pbSaveLast == null) return;
        string last = PbPref("folder");
        _pbSaveLast.Visible = last.Length > 0 && System.IO.Directory.Exists(last);
        _pbSaveLast.Text = "Save to " + (last.Length > 46 ? "…" + last.Substring(last.Length - 45) : last);
        _pbSaveLast.TooltipText = "Write RustBuildHelper.cs into " + last + " again (asks before replacing it)";
    }

    // writes RustBuildHelper.cs into dir (Oxide names the plugin after the file, so the name is fixed)
    public string PbSave(string dir)
    {
        dir = PbPluginDir(dir);
        string path = System.IO.Path.Combine(dir ?? "", "RustBuildHelper.cs");
        string s = PbBuild(PbChosen(), out string err);
        if (s == null) return err;
        try { System.IO.File.WriteAllText(path, s); }
        catch (Exception ex) { return "Could not save the plugin: " + ex.Message; }
        PbPrefSet("folder", dir);
        PbSaveLastRefresh();
        GD.Print($"[plugbuild] saved {path} ({s.Length / 1024} KB, {PbChosen().Count} features, {PbBranch()} branch)");
        return $"Saved {path} ({System.Text.Encoding.UTF8.GetByteCount(s) / 1024} KB, for the {PbBranch()} game branch). Oxide / Carbon load it by themselves; on a running server: oxide.reload RustBuildHelper.";
    }

}
