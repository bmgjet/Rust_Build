using Godot;
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using RustBuild.Core;
using RustBuild.Save;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Start screen: Open Demo (.dem), Open Server Save (.sav) and PNG to Prefab without making a map first.
//   .dem: the map the demo names in the Rust maps folder → open it; procedural demo → generate its size + seed; otherwise
//         ask: choose the .map, or a blank map of the demo's size.
//   .sav: <level>.<size>.<seed>.<protocol>.sav → generate that procedural map; <map>.<protocol>.sav → the newest <map>*.map
//         next to the save, in the Rust maps folder or the recent maps; otherwise ask: choose the .map, or a blank map of the
//         size the save's entities span.
//   PNG to Prefab: a blank 1000 m map, then the Create Prefabs from PNG window.
public partial class Main
{
    string _startOpenLast = "";
    bool _startOpenDbgNoCache; int _startOpenDbgBlank;   // verifier: act as if the demo's map is not in the Rust maps folder
    void StartOpenMsg(string s) { _startOpenLast = s; GD.Print("[start] " + s); }

    bool StartOpenGenReady(out string why)
    {
        why = !GenSourceValid
            ? "the Rust client folder is not set (Settings… ▸ Folders)"
            : GenNativeDll(_serverRoot, ClientRoot) == null ? RustNativeHint : null;
        return why == null;
    }

    async Task<bool> StartOpenWaitLoaded()
    {
        for (int k = 0; k < 5; k++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        for (int k = 0; k < 36000 && MapLoading; k++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        return !LoadCancelled && _world != null && !string.IsNullOrEmpty(MapFile);
    }

    // Generate a procedural map (size, seed) with the user's other generator settings; their size/seed are put back after.
    async Task<bool> StartOpenGenerate(uint size, uint seed)
    {
        if (_genValues.Count == 0) LoadGenSettings();
        string s0 = _genValues.TryGetValue("map.size", out var a) ? a : null, d0 = _genValues.TryGetValue("map.seed", out var b) ? b : null;
        _genValues["map.size"] = size.ToString(); _genValues["map.seed"] = seed.ToString();
        string before = MapFile;
        HideStartMenu();
        try { await RunProcGen(); }
        finally { if (s0 != null) _genValues["map.size"] = s0; if (d0 != null) _genValues["map.seed"] = d0; }
        bool ok = await StartOpenWaitLoaded() && MapFile != before;
        if (!ok && !LoadCancelled && string.IsNullOrEmpty(MapFile)) ShowStartMenu($"The procedural map ({size} m, seed {seed}) could not be made: {_genLastStatus}");
        return ok;
    }

    // "The map was not found" choice: pick the .map, or a blank map of `size`.
    void StartOpenNoMap(string title, string text, int size, Action<string> withMap, Action blank)
    {
        var (win, body, btns) = TerrainSetupDialog("S35NoMap", title, 560);
        body.AddChild(new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        StartScreenBtn(btns, "Cancel", () => win.Visible = false);
        StartScreenBtn(btns, "Choose the .map file…", () =>
        {
            win.Visible = false;
            StartScreenPickFile("Map for " + title, new[] { "*.map ; Rust map" }, withMap);
            string dir = string.IsNullOrEmpty(ClientRoot) ? "" : Path.Combine(ClientRoot, "maps");
            if (Directory.Exists(dir)) _startScreenDlg.CurrentDir = dir;
        });
        var bl = StartScreenBtn(btns, $"Blank {size} m map", () => { win.Visible = false; blank(); }, true, "A flat map of that size; positions line up, the terrain is not the real one");
        win.Visible = true;
        bl.CallDeferred(Control.MethodName.GrabFocus);
        StartOpenMsg($"no map: {text.Replace('\n', ' ')}");
    }

    // ------------------------------------------------------------------ .dem
    void StartOpenDemStart() => StartScreenPickFile("Open Rust Demo (.dem)", new[] { "*.dem ; Rust demo" }, p => StartOpenDemPicked(p));

    public string StartOpenDemPicked(string path)
    {
        if (_cinPlaying) { ShowStartMenu("Stop the cinematic preview / recording first."); return "busy"; }
        DemoHeaderInfo h;
        try { h = DemoFile.ReadHeader(path); }
        catch (Exception e) { ShowStartMenu($"Cannot open {Path.GetFileName(path)}: {e.Message}"); StartOpenMsg("dem unreadable: " + e.Message); return _startOpenLast; }
        DemoClose();
        _demPendingHdr = h;
        DemStartLoad(path);   // DemoPlayer.cs: the whole demo is read in the background meanwhile
        string cached = _startOpenDbgNoCache ? null : DemFindCachedMap(h);
        int size = _startOpenDbgBlank > 0 ? _startOpenDbgBlank : MapSizeOk(h.Size) ? (int)h.Size : 4000;
        if (cached != null) { StartOpenMsg($"dem: map {Path.GetFileName(cached)}"); _ = StartOpenDemGo(path, 1, cached, 0); return _startOpenLast; }
        bool procOk = h.Procedural && h.Size >= 1000 && h.Size <= 6000;
        if (procOk && StartOpenGenReady(out _)) { StartOpenMsg($"dem: procedural {h.Size} seed {h.Seed}"); _ = StartOpenDemGo(path, 2, null, 0); return _startOpenLast; }
        string why = h.Procedural
            ? (procOk ? $"This demo was recorded on a procedural map ({h.Size} m, seed {h.Seed}), but it can't be generated here: {(StartOpenGenReady(out var w) ? "" : w)}." : $"This demo was recorded on a {h.Size} m procedural map; the generator makes 1000–6000 m maps.")
            : $"This demo was recorded on the custom map {h.MapFileName} ({h.Size} m). It is not in the Rust maps folder{(string.IsNullOrEmpty(ClientRoot) ? "" : $" ({Path.Combine(ClientRoot, "maps")})")}.";
        StartOpenNoMap("Open Demo", why + "\n\nChoose the map file, or play the demo on a blank map of the same size (players and buildings in the right places, flat ground).", size,
            m => _ = StartOpenDemGo(path, 1, m, 0), () => _ = StartOpenDemGo(path, 0, null, size));
        return _startOpenLast;
    }

    async Task StartOpenDemGo(string demPath, int mode, string mapPath, int blankSize)
    {
        await AskUnsavedAsync("Open a demo");   // UnsavedChanges.cs
        HideStartMenu();
        if (mode == 2)
        {
            var h = _demPendingHdr;
            if (h == null || !await StartOpenGenerate(h.Size, h.Seed)) { _demLoadCts?.Cancel(); return; }
            _demPendingHdr = h;
            mode = 0;
        }
        else if (mode == 0 && blankSize > 0 && !await StartScreenBlank(blankSize, 20f, "Creating a blank map for the demo…")) { _demLoadCts?.Cancel(); return; }
        await DemoOpenWithMap(demPath, mode, mapPath);   // DemoPlayer.cs: reads the rest, opens the Demo Player
        if (_dem == null && string.IsNullOrEmpty(MapFile)) ShowStartMenu();   // map password not entered, or the load was cancelled
        StartOpenMsg($"dem opened on {(string.IsNullOrEmpty(MapFile) ? "-" : Path.GetFileName(MapFile))}: demo={(_dem != null)}");
    }

    // ------------------------------------------------------------------ .sav
    void StartOpenSavStart() => StartScreenPickFile("Open server save (.sav)", new[] { "*.sav ; Rust server save" }, p => StartOpenSavPicked(p));

    // Maps that may belong to a save: <stem>.map / <stem>_<hash>.map next to it, in the Rust maps folder, or among the recent maps.
    string StartOpenFindMapFor(string stem, string savDir)
    {
        var dirs = new System.Collections.Generic.List<string> { savDir };
        if (!string.IsNullOrEmpty(ClientRoot)) dirs.Add(Path.Combine(ClientRoot, "maps"));
        foreach (var r in _recentMaps) { try { dirs.Add(Path.GetDirectoryName(r)); } catch { } }
        bool Match(string f)
        {
            string n = Path.GetFileNameWithoutExtension(f);
            return n.Equals(stem, StringComparison.OrdinalIgnoreCase) || n.StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase) || n.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase);
        }
        string best = null; DateTime bt = DateTime.MinValue;
        foreach (var d in dirs.Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(d)) continue;
                foreach (var f in Directory.GetFiles(d, "*.map"))
                    if (Match(f) && File.GetLastWriteTimeUtc(f) > bt) { best = f; bt = File.GetLastWriteTimeUtc(f); }
            }
            catch { }
        }
        return best;
    }

    // Size of the map a save's entities span, from what grows on the land (trees, bushes, ore, logs: never outside the map), else
    // 98 % of the top-level entities. Held items do not count (saved at 0,0,0; one save had 460,000 of them). Rounded up to 500 m, 1000–8000 (custom maps).
    static int StartOpenSavSize(SavFile f)
    {
        var land = f.Entities.Where(e => e.ParentUid == 0 && e.Category is SaveCategory.Tree or SaveCategory.Bush or SaveCategory.Ore or SaveCategory.Log)
            .Select(e => Math.Max(Math.Abs(e.Pos.X), Math.Abs(e.Pos.Z))).ToList();
        if (land.Count >= 500) return Round(land.Max());
        var r = f.Entities.Where(e => e.ParentUid == 0 && e.Category != SaveCategory.System && e.Category != SaveCategory.HeldItem).Select(e => Math.Max(Math.Abs(e.Pos.X), Math.Abs(e.Pos.Z))).OrderBy(v => v).ToList();
        if (r.Count == 0) return 3000;
        float m = r[Math.Clamp((int)(r.Count * 0.98f), 0, r.Count - 1)];
        return Round(m);
        static int Round(float m) => Math.Clamp((int)Math.Ceiling((m * 2f + 50f) / 500f) * 500, 1000, MapSizeMax);
    }

    public string StartOpenSavPicked(string path)
    {
        if (_coopHost || _coopClient) { ShowStartMenu("Server saves can't be edited during a co-op session."); return "co-op"; }
        string file = Path.GetFileNameWithoutExtension(path), dir = Path.GetDirectoryName(Path.GetFullPath(path));
        var pm = Regex.Match(file, @"^(.+)\.(\d{3,5})\.(\d+)\.(\d+)$");
        if (pm.Success && uint.TryParse(pm.Groups[2].Value, out uint psize) && uint.TryParse(pm.Groups[3].Value, out uint pseed))
        {
            if (psize >= 1000 && psize <= 6000 && StartOpenGenReady(out _)) { StartOpenMsg($"sav: procedural {psize} seed {pseed}"); _ = StartOpenSavGo(path, null, psize, pseed, 0); return _startOpenLast; }
            string why = psize < 1000 || psize > 6000 ? $"the generator makes 1000–6000 m maps" : (StartOpenGenReady(out var w) ? "" : w);
            StartOpenNoMap("Open Server Save", $"This save is for a procedural map ({psize} m, seed {pseed}), which can't be generated here: {why}.\n\nChoose the map file, or open the save on a blank {psize} m map.",
                ClampMapSize((int)Math.Min(psize, int.MaxValue)), m => _ = StartOpenSavGo(path, m, 0, 0, 0), () => _ = StartOpenSavGo(path, null, 0, 0, ClampMapSize((int)Math.Min(psize, int.MaxValue))));
            return _startOpenLast;
        }
        string stem = Regex.Replace(file, @"\.\d+$", "");
        string map = StartOpenFindMapFor(stem, dir);
        if (map != null) { StartOpenMsg($"sav: map {Path.GetFileName(map)}"); _ = StartOpenSavGo(path, map, 0, 0, 0); return _startOpenLast; }
        _ = StartOpenSavNoMap(path, stem);
        return "sav: no map, measuring";
    }

    async Task StartOpenSavNoMap(string path, string stem, string why = null)
    {
        int size = 3000; string err = null; int force = _startOpenDbgBlank;
        var b = BusyBegin("Reading the server save", cancellable: false);
        var pl = pool;
        try { size = await Task.Run(() => { var f = SavFile.Load(path); f.PrefabPath = id => pl?.TryGet(id); f.Classify(); return StartOpenSavSize(f); }); }
        catch (Exception e) { err = e.Message; }
        finally { BusyEnd(b); }
        StartOpenMsg($"sav: entities span about {size} m");
        if (force > 0) size = force;
        if (err != null) { ShowStartMenu("This file could not be read as a Rust server save:\n" + err); StartOpenMsg("sav unreadable: " + err); return; }
        why ??= $"No map called {stem}.map (or {stem}_….map) was found next to the save, in the Rust maps folder or in your recent maps.";
        StartOpenNoMap("Open Server Save", $"{why}\n\nChoose the map file, or open the save on a blank {size} m map (the size its entities span).",
            size, m => _ = StartOpenSavGo(path, m, 0, 0, 0), () => _ = StartOpenSavGo(path, null, 0, 0, size));
    }

    async Task StartOpenSavGo(string savPath, string mapPath, uint genSize, uint genSeed, int blankSize)
    {
        await AskUnsavedAsync("Open a server save");   // UnsavedChanges.cs
        HideStartMenu();
        bool ok;
        if (mapPath != null) { await ReloadMapAsync(mapPath); ok = await StartOpenWaitLoaded() && DemMapIsOpen(mapPath); }   // not the map that was open before
        else if (genSize > 0) ok = await StartOpenGenerate(genSize, genSeed);
        else ok = await StartScreenBlank(blankSize, 20f, "Creating a blank map for the server save…") && await StartOpenWaitLoaded();
        if (!ok)
        {
            StartOpenMsg("sav: the map did not open");
            if (string.IsNullOrEmpty(MapFile)) ShowStartMenu();
            // password not entered, or unreadable: the save can still be opened on another map or a blank one
            if (mapPath != null && !LoadCancelled) await StartOpenSavNoMap(savPath, null, $"The map {Path.GetFileName(mapPath)} was not opened.");
            return;
        }
        SavOpenFileUi(savPath);   // CancelButtons.cs: progress + Cancel, then the Server Save panel
        StartOpenMsg($"sav opening {Path.GetFileName(savPath)} on {Path.GetFileName(MapFile)}");
    }

    // ------------------------------------------------------------------ PNG to Prefab
    void StartOpenPngStart() => _ = StartOpenPngGo();
    async Task StartOpenPngGo()
    {
        if (!await AskUnsavedAsync("New map") || !await StartScreenBlank(1000, 20f, "Creating a blank map for PNG to Prefab…")) return;
        if (_pngPanel == null || !_pngPanel.Visible) TogglePngPanel();   // PrefabBreak.cs: Create Prefabs from PNG
        StartOpenMsg($"png: blank {_heightSize} m map, window={_pngPanel?.Visible}");
    }
}
