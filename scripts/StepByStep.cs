extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// procstep22: "Step by Step…" in the generator window (both modes). Runs the steps one at a time through Rerun Generation
// Steps (RunProcManagerAsync: one undo step per step, progress + Cancel) and pauses after each so the user can look
// around: Continue, Regen… (that step's settings + its seed, then the step is undone and run again), Cancel (keep what
// you have, or undo the last step). New Procedural Map mode starts from an empty map of the Map size; at the end the
// extras run and the whole run is folded into one undo step.
// Mesh steps (river / road / rail meshes) only leave colliders in the generator's scene that later steps read (road
// terrain, the late Process Procedural Objects bake), so once run they are run again silently with every later step.
public partial class Main
{
    bool _sbsActive, _sbsRerunMode, _sbsStepRunning;
    List<int> _sbsSteps = new();
    int _sbsK;
    uint _sbsBaseSeed;
    readonly HashSet<int> _sbsCarry = new();
    readonly Dictionary<int, uint> _sbsSeed = new();
    readonly Dictionary<int, IUndoable> _sbsApplied = new();
    readonly List<IUndoable> _sbsAllOps = new();
    TaskCompletionSource<string> _sbsWait;
    string _sbsLast = "";
    Button _sbsBtn;
    PanelContainer _sbsPanel, _sbsRegenPanel;
    Label _sbsHead, _sbsInfo, _sbsNext;
    Button _sbsCont, _sbsRegen, _sbsCancel;
    AcceptDialog _sbsAsk;
    List<WGen.PipelineEntry> _sbsPipe;
    List<WGen.PipelineEntry> SbsPipe => _sbsPipe ??= WGen.WorldSetupPipeline.LoadEmbedded();

    string SbsName(int i) => i >= 0 && i < SbsPipe.Count ? $"{i}. {SbsPipe[i].Description}" : i.ToString();

    // ---------------------------------------------------------------- the button on the generator window
    Control SbsButton()
    {
        _sbsBtn = new Button { Text = "Step by Step…", CustomMinimumSize = new Vector2(0, 32), Name = "StepByStep" };
        _sbsBtn.Pressed += SbsStart;
        SbsSyncButton();
        return _sbsBtn;
    }

    void SbsSyncButton()
    {
        if (_sbsBtn == null || !IsInstanceValid(_sbsBtn)) return;
        bool idle = !_genRunning && !_pmBusy && GenSourceValid && !_sbsActive;
        int n = SbsStepList(_genRerun).Count;
        _sbsBtn.Disabled = !idle || n == 0 || (_genRerun && _heightRaw == null);
        _sbsBtn.TooltipText = (_genRerun
            ? $"Run the {n} ticked step(s) on the open map one at a time"
            : $"Make a new map one step at a time ({n} steps; starts from an empty {GenMapSize()} m map and replaces the open map)")
            + ", pausing after each so you can look around. Then Continue, Regen (change that step's settings or seed and run it again) or Cancel. The whole run is one undo step."
            + (n == 0 ? "\nTick at least one step." : "");
    }

    List<int> SbsStepList(bool rerun)
    {
        List<WGen.PipelineEntry> pipe;
        try { pipe = SbsPipe; } catch { return new List<int>(); }
        bool Can(int i) => i >= 0 && i < pipe.Count && WGen.WorldGenerator.ComponentTypes.ContainsKey(pipe[i].Type);
        return rerun ? _pmSelected.Where(Can).OrderBy(i => i).ToList() : Enumerable.Range(0, pipe.Count).Where(i => Can(i) && !_genDisabledSteps.Contains(i)).ToList();
    }

    void SbsStart()
    {
        if (_sbsActive || _genRunning || _pmBusy) return;
        if (!GenSourceValid) { GenStatus("Set the Rust client folder first (Edit ▸ Preferences ▸ Folders): its bundles hold the monument and decor data."); return; }
        if (GenNativeDll(_serverRoot, ClientRoot) == null) { GenStatus(RustNativeHint + "."); return; }
        bool rerun = _genRerun;
        if (rerun && _heightRaw == null) { GenStatus("Open or create a map first."); return; }
        var steps = SbsStepList(rerun);
        if (steps.Count == 0) { GenStatus("No steps to run: tick at least one step."); return; }
        if (rerun) _ = SbsRunAsync(true, steps);
        else AskUnsaved("Step by Step", () => _ = SbsRunAsync(false, steps));   // it replaces the open map
    }

    // ---------------------------------------------------------------- the run
    async Task SbsRunAsync(bool rerun, List<int> steps)
    {
        _sbsActive = true; _sbsRerunMode = rerun; _sbsSteps = steps; _sbsK = 0;
        _sbsCarry.Clear(); _sbsSeed.Clear(); _sbsApplied.Clear(); _sbsAllOps.Clear();
        RefreshGenPanel();
        string end = null;
        try
        {
            if (_genValues.Count == 0) LoadGenSettings();
            SaveGenSettings();
            if (!rerun)
            {
                uint size = GenMapSize();
                _sbsBaseSeed = uint.TryParse(_genValues.GetValueOrDefault("map.seed"), out var sd) && sd != 0 ? sd : (uint)System.Random.Shared.Next(1, int.MaxValue);
                string dir = System.IO.Path.Combine(UserDataDir, "newmaps");
                System.IO.Directory.CreateDirectory(dir);
                HideStartMenu();
                if (_genPanel != null) _genPanel.Visible = false;
                ShowLoading("Creating new map…");
                ReloadFromWorld(MakeEmptyWorld((int)size, 20f), GenNewMapPath(dir, size, _sbsBaseSeed));
                HideLoading();
                GD.Print($"[stepbystep] new {size} m map, seed {_sbsBaseSeed}, {steps.Count} steps");
            }
            else
            {
                PmSyncSize();
                _sbsBaseSeed = PmSeed();
                GD.Print($"[stepbystep] open {PmMapSize} m map, seed {_sbsBaseSeed}, steps {string.Join(",", steps)}");
            }
            if (_genPanel != null) _genPanel.Visible = false;
            SbsShowPanel();
            var world0 = _world;
            for (_sbsK = 0; _sbsK < steps.Count;)
            {
                string r = await SbsRunStep(steps[_sbsK]);
                if (_world != world0) { end = "stopped: another map was opened"; break; }
                string choice = r.StartsWith("cancelled") ? "cancel" : await SbsPause();
                bool stop = false;
                while (true)
                {
                    if (_world != world0) { end = "stopped: another map was opened"; stop = true; break; }
                    if (choice == "continue") { _sbsK++; break; }
                    if (choice == "rerun")
                    {
                        string u = SbsUndoStep(steps[_sbsK]);
                        if (u != null) { _sbsLast = u; choice = await SbsPause(); continue; }
                        r = await SbsRunStep(steps[_sbsK]);
                        choice = r.StartsWith("cancelled") ? "cancel" : await SbsPause();
                        continue;
                    }
                    // cancel: keep / undo the last step / back
                    string a = await SbsAskCancel();
                    if (a == "back") { choice = await SbsPause(); continue; }
                    if (a == "undo")
                    {
                        var last = _sbsAllOps.LastOrDefault(o => _undoTop > 0 && _undoStack[_undoTop - 1] == o);
                        if (last != null) Undo();
                        end = last != null ? "cancelled — the last step was undone, the steps before it are kept" : "cancelled — nothing to undo, the steps so far are kept";
                    }
                    else end = "cancelled — the steps so far are kept";
                    stop = true; break;
                }
                if (stop) break;
            }
            if (end == null)
            {
                SbsSetBusy("Extras…");
                int mark = SbsMark();
                string ex = PmAnyExtra() ? await GenRunExtras(true, true, true, "procedural extras") : "";
                end = $"all {steps.Count} steps done" + (ex.Length > 0 ? " | " + ex : "");
                if (mark >= 0) _sbsAllOps.AddRange(_undoStack.Skip(mark).Take(_undoTop - mark).Where(o => !_sbsAllOps.Contains(o)));
            }
        }
        catch (System.Exception ex) { GD.PrintErr("[stepbystep] " + ex); end = "failed: " + ex.Message; }
        finally
        {
            int m = SbsMark();
            if (m >= 0) UndoFold(m, _sbsRerunMode ? "procedural steps (step by step)" : "procedural map (step by step)");   // ProcGenExtras.cs
            _sbsActive = false; _sbsWait = null;
            if (_sbsRegenPanel != null && IsInstanceValid(_sbsRegenPanel)) _sbsRegenPanel.Visible = false;
            if (_sbsPanel != null && IsInstanceValid(_sbsPanel)) _sbsPanel.Visible = false;
            string msg = "Step by step: " + (end ?? "stopped") + (m >= 0 ? " — one undo step" : "") + (!rerun && m >= 0 ? ". Save the map with File ▸ Save Map." : ".");
            _sbsLast = msg;
            if (rerun) PmMsg(msg); else GenStatus(msg);
            RefreshGenPanel();
        }
    }

    // first index of a step-by-step op on the undo stack (up to _undoTop), -1 = none
    int SbsMark()
    {
        for (int i = 0; i < _undoTop; i++) if (_sbsAllOps.Contains(_undoStack[i])) return i;
        return -1;
    }

    async Task<string> SbsRunStep(int i)
    {
        await GeneratorStepsSbsBefore(i);   // GeneratorSteps.cs: early road tunnels
        var order = _sbsCarry.Where(c => c < i).Append(i).ToList();
        uint stepSeed = _sbsSeed.TryGetValue(i, out var s) ? s : _sbsBaseSeed + (uint)i;
        uint baseSeed = unchecked(stepSeed - (uint)i);
        var top0 = _undoTop > 0 ? _undoStack[_undoTop - 1] : null;
        SbsSetBusy($"Running step {_sbsK + 1} of {_sbsSteps.Count}: {SbsName(i)}…");
        string msg;
        _sbsStepRunning = true; _pmNoExtras = true;
        try { msg = await RunProcManagerAsync(order, baseSeed == 0 ? 1u : baseSeed); }
        finally { _pmNoExtras = false; _sbsStepRunning = false; }
        var op = _undoTop > 0 && _undoStack[_undoTop - 1] != top0 ? _undoStack[_undoTop - 1] : null;
        if (op != null) { _sbsApplied[i] = op; _sbsAllOps.Add(op); } else _sbsApplied.Remove(i);
        if (SbsPipe[i].Type.EndsWith("Meshes") && !msg.StartsWith("cancelled") && !msg.StartsWith("failed")) _sbsCarry.Add(i);
        _sbsLast = (op == null && !msg.StartsWith("cancelled") && !msg.StartsWith("failed") ? "(no change to the map) " : "") + GeneratorStepsSbsMsg(i, msg);   // GeneratorSteps.cs: + tunnel / every-monument results
        GD.Print($"[stepbystep] step {i} seed {stepSeed}: {_sbsLast}");
        return msg;
    }

    /// <summary>Undoes step <paramref name="i"/>'s result before it runs again; null = ok, else why not.</summary>
    string SbsUndoStep(int i)
    {
        if (!_sbsApplied.TryGetValue(i, out var op)) return null;   // it changed nothing
        int at = _undoStack.IndexOf(op);
        if (at < 0 || at >= _undoTop) { _sbsApplied.Remove(i); return null; }   // already undone (Ctrl+Z)
        if (at != _undoTop - 1) return "Undo your own changes made after this step first (Edit ▸ Undo), then Regen again.";
        Undo();
        _sbsApplied.Remove(i);
        _sbsAllOps.Remove(op);
        return null;
    }

    // ---------------------------------------------------------------- the pause panel
    void SbsShowPanel()
    {
        if (_sbsPanel == null || !IsInstanceValid(_sbsPanel))
        {
            var vs = GetViewport().GetVisibleRect().Size;
            _sbsPanel = new PanelContainer { Name = "StepByStepPanel", Position = new Vector2(vs.X - 470, 90) };
            var box = new VBoxContainer();
            box.AddThemeConstantOverride("separation", 6);
            _sbsHead = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(1f, 0.85f, 0.5f) };
            _sbsInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
            _sbsNext = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(0.75f, 0.9f, 1f) };
            box.AddChild(_sbsHead); box.AddChild(_sbsInfo); box.AddChild(_sbsNext);
            box.AddChild(new Label { Text = "Look around: the camera is free and the map shows the result so far.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(0.7f, 0.7f, 0.7f) });
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 6);
            _sbsCont = new Button { Text = "Continue", Name = "SbsContinue", CustomMinimumSize = new Vector2(120, 30), TooltipText = "Run the next step" };
            foreach (var st in new[] { "normal", "hover", "pressed", "focus", "disabled" }) GenAccent(_sbsCont, st);
            _sbsCont.Pressed += () => SbsChoose("continue");
            _sbsRegen = new Button { Text = "Regen…", Name = "SbsRegen", CustomMinimumSize = new Vector2(100, 30), TooltipText = "Change this step's settings or seed and run it again (its result so far is undone first)" };
            _sbsRegen.Pressed += SbsShowRegen;
            _sbsCancel = new Button { Text = "Cancel", Name = "SbsCancel", CustomMinimumSize = new Vector2(100, 30), TooltipText = "Stop running steps: keep what you have, or undo the last step" };
            _sbsCancel.Pressed += () => SbsChoose("cancel");
            row.AddChild(_sbsCont); row.AddChild(_sbsRegen); row.AddChild(_sbsCancel);
            box.AddChild(row);
            _sbsPanel.AddChild(box);
            _uiLayer.AddChild(_sbsPanel);
            MakeFloating(_sbsPanel, "Step by Step", 440, 0);
            _sbsPanel.VisibilityChanged += () => { if (!_sbsPanel.Visible && _sbsActive && _sbsWait != null) { _sbsPanel.Visible = true; SbsChoose("cancel"); } };   // ✕ = Cancel
        }
        _sbsPanel.Visible = true;
        _sbsPanel.MoveToFront();
    }

    void SbsSetBusy(string text)
    {
        if (_sbsPanel == null || !IsInstanceValid(_sbsPanel)) return;
        _sbsHead.Text = text; _sbsInfo.Text = ""; _sbsNext.Text = "";
        _sbsCont.Disabled = _sbsRegen.Disabled = _sbsCancel.Disabled = true;
    }

    Task<string> SbsPause()
    {
        int i = _sbsSteps[_sbsK];
        bool last = _sbsK == _sbsSteps.Count - 1;
        SbsShowPanel();
        _sbsHead.Text = $"Step {_sbsK + 1} of {_sbsSteps.Count} done: {SbsName(i)} (seed {(_sbsSeed.TryGetValue(i, out var s) ? s : _sbsBaseSeed + (uint)i)})";
        _sbsInfo.Text = _sbsLast;
        _sbsNext.Text = last ? "That was the last step. Finish runs the ticked extras (custom prefabs, cargo path, double check)." : $"Next: {SbsName(_sbsSteps[_sbsK + 1])}";
        _sbsCont.Text = last ? "Finish" : "Continue";
        _sbsCont.Disabled = _sbsRegen.Disabled = _sbsCancel.Disabled = false;
        _sbsWait = new TaskCompletionSource<string>();
        return _sbsWait.Task;
    }

    void SbsChoose(string c)
    {
        var w = _sbsWait;
        if (w == null || _sbsStepRunning) return;
        _sbsWait = null;
        if (_sbsRegenPanel != null && IsInstanceValid(_sbsRegenPanel) && c != "rerun") _sbsRegenPanel.Visible = false;
        w.TrySetResult(c);
    }

    Task<string> SbsAskCancel()
    {
        var tcs = new TaskCompletionSource<string>();
        if (_sbsAsk != null && IsInstanceValid(_sbsAsk)) { _sbsAsk.Hide(); _sbsAsk.QueueFree(); }
        int i = _sbsSteps[System.Math.Min(_sbsK, _sbsSteps.Count - 1)];
        bool any = _sbsAllOps.Any(o => _undoTop > 0 && _undoStack[_undoTop - 1] == o);
        var dlg = _sbsAsk = new AcceptDialog
        {
            Title = "Stop running steps",
            DialogText = $"Stop after step {_sbsK + 1} of {_sbsSteps.Count} ({SbsName(i)})?\n\nKeep what you have, or undo the last step that changed the map. Either way the steps run so far are one undo step.",
            OkButtonText = "Keep What I Have",
        };
        dlg.GetLabel().AutowrapMode = TextServer.AutowrapMode.WordSmart;
        dlg.GetLabel().CustomMinimumSize = new Vector2(420, 0);
        var undo = dlg.AddButton("Undo the Last Step", false, "undo");
        undo.Disabled = !any;
        dlg.AddCancelButton("Back");
        void Done(string a) { if (tcs.TrySetResult(a)) { dlg.Hide(); dlg.QueueFree(); if (_sbsAsk == dlg) _sbsAsk = null; } }
        dlg.Confirmed += () => Done("keep");
        dlg.Canceled += () => Done("back");
        dlg.CustomAction += a => Done(a.ToString());
        AddChild(dlg);
        dlg.PopupCentered();
        return tcs.Task;
    }

    // ---------------------------------------------------------------- Regen: the settings that affect this step + its seed
    static readonly string[] SbsTierKeys = { "wc.tier0", "wc.tier1", "wc.tier2", "wc.prefabblacklist", "wc.prefabwhitelist" };
    static readonly string[] SbsBiomeKeys = { "wc.biome.arid", "wc.biome.temperate", "wc.biome.tundra", "wc.biome.arctic", "wc.biome.jungle", "terrain.biomeangle", "terrain.biomeblend", "terrain.arcticmin", "terrain.arcticheight", "terrain.warmocean" };
    static readonly string[] SbsListKeys = { "wc.prefabblacklist", "wc.prefabwhitelist" };

    /// <summary>The settings that change what step <paramref name="i"/> does, grouped by heading (a tab or a few World keys).</summary>
    static List<(string head, GenField[] fields)> SbsFields(int i, string type)
    {
        var res = new List<(string, GenField[])>();
        void Tab(string t) { var f = GenTabs.FirstOrDefault(x => x.tab == t).fields; if (f != null && f.Length > 0) res.Add((t, f)); }
        void Keys(string head, params string[] keys) { var f = keys.Select(k => GenTabs.SelectMany(t => t.fields).FirstOrDefault(g => g.Key == k)).Where(g => g != null).ToArray(); if (f.Length > 0) res.Add((head, f)); }
        if (type == "GenerateHeight") { Tab("Terrain"); Tab("Multi Island"); }   // the Heightmap tab: its own PNG Heightmap tab (GeneratorHeightPng.cs)
        else if (type == "GenerateBiome") Keys("Biomes", SbsBiomeKeys);
        else if (type is "GenerateErosion" or "GenerateSplat" or "GenerateTopology" or "GenerateTextures" or "GenerateTerrainMesh") Tab("Terrain");
        else if (type.Contains("River")) { Keys("World", "wc.rivers"); Tab("Rivers"); }
        else if (type.Contains("Road") || type == "PlaceWaterTreatmentPipes") { Keys("World", "wc.mainroads", "wc.sideroads", "wc.trails"); Tab("Roads"); if (type == "GenerateRoadRing") Tab("Multi Island"); if (type == "PlaceMonumentsRoadside") { Keys("Monuments (World)", SbsTierKeys); Tab("Monuments"); } }
        else if (type == "GenerateDungeonGrid") Tab("Underground");
        else if (type == "GenerateDungeonBase") Tab("Underwater Labs");
        else if (type.Contains("Rail") || type == "CollateTrainTracks") { Keys("World", "wc.aboverails"); Tab("Rails"); if (type == "GenerateRailRing") Tab("Multi Island"); }
        else if (type.Contains("Powerline") || type == "GenerateWireMeshes") { Keys("World", "wc.powerlines"); Tab("Power Lines"); }
        else if (type.StartsWith("PlaceMonuments")) { Keys("World", SbsTierKeys); Tab("Monuments"); Tab("Multi Island"); }
        else if (type.StartsWith("PlaceCliffs") || type.StartsWith("PlaceDecor") || type == "PlaceJungleVines") Keys("World", SbsListKeys);
        return res;
    }

    void SbsShowRegen()
    {
        if (_sbsWait == null || _sbsStepRunning) return;
        int i = _sbsSteps[_sbsK];
        var e = SbsPipe[i];
        FreeFloating(_sbsRegenPanel);   // WindowNames.cs
        var vs = GetViewport().GetVisibleRect().Size;
        _sbsRegenPanel = new PanelContainer { Name = "StepRegenPanel", Position = new Vector2(System.Math.Max(10, vs.X - 1040), 90) };
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        box.AddChild(new Label { Text = $"Step {SbsName(i)}: change its seed or settings and run it again for a different result. Its result so far is undone first. Changed settings are saved like on the generator window; the seed is for this run only.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(520, 0) });
        var seedRow = new HBoxContainer();
        seedRow.AddThemeConstantOverride("separation", 6);
        seedRow.AddChild(new Label { Text = "Step seed", TooltipText = $"The seed this step runs with. Normally map seed + {i} ({_sbsBaseSeed + (uint)i})." });
        var seed = new SpinBox { Name = "SbsSeed", MinValue = 0, MaxValue = uint.MaxValue, Step = 1, Rounded = true, CustomMinimumSize = new Vector2(160, 0), Value = _sbsSeed.TryGetValue(i, out var s0) ? s0 : _sbsBaseSeed + (uint)i, TooltipText = "The seed this step runs with" };
        seedRow.AddChild(seed);
        var rnd = new Button { Text = "Random", TooltipText = "Pick a random seed for this step" };
        rnd.Pressed += () => seed.Value = System.Random.Shared.Next(1, int.MaxValue);
        seedRow.AddChild(rnd);
        var def = new Button { Text = "Map seed + " + i, Flat = true, TooltipText = "Back to the seed a normal generation gives this step" };
        def.Pressed += () => seed.Value = _sbsBaseSeed + (uint)i;
        seedRow.AddChild(def);
        box.AddChild(seedRow);

        var tabs = new TabContainer { CustomMinimumSize = new Vector2(520, 340), SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        var groups = SbsFields(i, e.Type);
        var scroll = new ScrollContainer { Name = "Settings", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 10);
        if (groups.Count == 0) { grid.AddChild(new Label { Text = "No settings on the generator tabs change this step: try another seed, or its Step Parameters.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(480, 0) }); grid.AddChild(new Control()); }
        foreach (var (head, fields) in groups)
        {
            grid.AddChild(new Label { Text = head, Modulate = new Color(1f, 0.85f, 0.5f) }); grid.AddChild(new Control());
            string prev = null;
            foreach (var f in fields)
            {
                string tip = GenFieldTip(f, prev);
                if (!f.Label.StartsWith("…")) prev = f.Label;
                grid.AddChild(new Label { Text = f.Label, CustomMinimumSize = new Vector2(300, 0), AutowrapMode = TextServer.AutowrapMode.WordSmart, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
                var gc = GenControl(f); gc.TooltipText = tip;
                grid.AddChild(gc);
            }
        }
        scroll.AddChild(grid);
        tabs.AddChild(scroll);
        if (e.Type == "GenerateHeight") tabs.AddChild(HpPngTab());   // GeneratorHeightPng.cs
        _genParamStep = i;
        var sp = GenStepParamsTab();   // ProcGenSettings.cs, fixed on this step
        foreach (var ob in sp.FindChildren("*", "OptionButton", true, false).Cast<OptionButton>().Take(1)) ob.Disabled = true;
        tabs.AddChild(sp);
        box.AddChild(tabs);

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        var run = new Button { Text = "Run This Step Again", Name = "SbsRegenRun", CustomMinimumSize = new Vector2(180, 30), TooltipText = "Undo this step's result and run it again with the seed and settings above" };
        foreach (var st in new[] { "normal", "hover", "pressed", "focus", "disabled" }) GenAccent(run, st);
        run.Pressed += () =>
        {
            uint v = (uint)System.Math.Clamp(seed.Value, 0, uint.MaxValue);
            if (v == _sbsBaseSeed + (uint)i) _sbsSeed.Remove(i); else _sbsSeed[i] = v;
            SaveGenSettings();
            _sbsRegenPanel.Visible = false;
            SbsChoose("rerun");
        };
        var close = new Button { Text = "Close", TooltipText = "Close without running (setting changes stay)" };
        close.Pressed += () => _sbsRegenPanel.Visible = false;
        row.AddChild(run); row.AddChild(close);
        box.AddChild(row);
        _sbsRegenPanel.AddChild(box);
        _uiLayer.AddChild(_sbsRegenPanel);
        MakeFloating(_sbsRegenPanel, "Regen Step " + SbsName(i), 540, 0);
        _sbsRegenPanel.Visible = true;
        _sbsRegenPanel.MoveToFront();
    }

    // ---------------------------------------------------------------- verification (eval)
    /// <summary>
    /// "start": presses Step by Step on the generator window (its current mode). "state": where the run is.
    /// "continue" / "cancel": the pause panel's buttons. "regen": opens Regen; "regenrun &lt;seed&gt;" sets the step seed and
    /// presses Run This Step Again. "keep" / "undo" / "back": the Cancel question's buttons.
    /// </summary>
    public string DebugStepByStep(string op, string arg)
    {
        Button B(Node root, string name) => root?.FindChild(name, true, false) as Button;
        switch (op)
        {
            case "start":
                if (_genPanel == null) GenSetMode(false);
                SbsSyncButton();
                if (_sbsBtn == null || _sbsBtn.Disabled) return "FAIL button disabled: " + _sbsBtn?.TooltipText;
                _sbsBtn.EmitSignal(BaseButton.SignalName.Pressed); return "started";
            case "continue": if (_sbsCont == null || _sbsCont.Disabled) return "FAIL not paused"; _sbsCont.EmitSignal(BaseButton.SignalName.Pressed); return "ok";
            case "cancel": if (_sbsCancel == null || _sbsCancel.Disabled) return "FAIL not paused"; _sbsCancel.EmitSignal(BaseButton.SignalName.Pressed); return "ok";
            case "regen": if (_sbsRegen == null || _sbsRegen.Disabled) return "FAIL not paused"; _sbsRegen.EmitSignal(BaseButton.SignalName.Pressed); return _sbsRegenPanel != null ? "ok " + SbsRegenInfo() : "FAIL no window";
            case "regenrun":
            {
                if (_sbsRegenPanel == null || !_sbsRegenPanel.Visible) return "FAIL regen window closed";
                if (_sbsRegenPanel.FindChild("SbsSeed", true, false) is SpinBox sb && uint.TryParse(arg, out var v)) sb.Value = v;
                B(_sbsRegenPanel, "SbsRegenRun").EmitSignal(BaseButton.SignalName.Pressed); return "ok";
            }
            case "keep": case "undo": case "back":
                if (_sbsAsk == null || !IsInstanceValid(_sbsAsk) || !_sbsAsk.Visible) return "FAIL no question";
                if (op == "keep") _sbsAsk.EmitSignal(AcceptDialog.SignalName.Confirmed);
                else if (op == "back") _sbsAsk.EmitSignal(AcceptDialog.SignalName.Canceled);
                else _sbsAsk.EmitSignal(AcceptDialog.SignalName.CustomAction, "undo");
                return "ok";
            case "regeninfo": return SbsRegenInfo();
            case "select":   // Rerun Generation Steps: tick exactly these steps ("52,53,54")
            {
                GenSetMode(true);
                var want = arg.Split(',', System.StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet();
                foreach (var (ci, cb) in _pmChecks) cb.ButtonPressed = want.Contains(ci);
                return "ticked " + string.Join(",", _pmSelected.OrderBy(x => x));
            }
        }
        int idx = _sbsActive && _sbsK < _sbsSteps.Count ? _sbsSteps[_sbsK] : -1;
        return $"active={_sbsActive} running={_sbsStepRunning} paused={_sbsWait != null} k={_sbsK}/{_sbsSteps.Count} step={idx} ops={_sbsAllOps.Count} undo={_undoTop}/{_undoStack.Count} top='{(_undoTop > 0 ? _undoStack[_undoTop - 1].Label : "")}' prefabs={instances.Count(InstAlive)} paths={_world?.paths.Count} ask={(_sbsAsk != null && IsInstanceValid(_sbsAsk) && _sbsAsk.Visible)} head='{_sbsHead?.Text}' | {_sbsLast}";
    }

    string SbsRegenInfo()
    {
        if (_sbsRegenPanel == null || !IsInstanceValid(_sbsRegenPanel)) return "no window";
        var labels = _sbsRegenPanel.FindChildren("*", "Label", true, false).Cast<Label>().Select(l => l.Text).Where(t => t.Length > 0 && t.Length < 60).Take(14);
        string seed = _sbsRegenPanel.FindChild("SbsSeed", true, false) is SpinBox sb ? sb.Value.ToString("0") : "?";
        return $"seed={seed} labels=[{string.Join(" | ", labels)}]";
    }
}
