extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using RustBuild.MapIO;
using WGen = wg::RustWorldGen;
using NVec3 = System.Numerics.Vector3;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Rerun Generation Steps (was the Procedural Manager): runs chosen world-setup steps of Rust's generator on the CURRENT
// map through RustWorldGen.StepRunner — the terrain layers go in, existing paths/monuments are registered like in the
// game (so road/rail/powerline/decor steps see them), and everything the steps change comes back as ONE undo step:
// terrain layers (PftCommit diff), new prefabs, new paths and changed paths. It is a mode of the generator window
// (GeneratorWindow.cs): the settings tabs (tiers, biomes, toggles, black/whitelist…) and the seed (Map tab) are shared with
// New Procedural Map; step i uses seed + i as in a full generation. This file builds its "Steps to Run" tab.
public partial class Main
{
    Label _pmStatus; Button _pmRun; ProgressBar _pmProgress; CheckBox _pmCustom, _pmCargo, _pmCheck;
    List<WGen.Island> _pmLastIslands = new(); WGen.WorldGenReport _pmLastReport;

    void PmSyncGenToggles() => PmSyncExtras();

    static string GenIslandSummary(List<WGen.Island> islands) => islands == null || islands.Count == 0 ? "" : $" — {islands.Count} island(s): " + string.Join("; ", islands.Select(i => $"#{i.Index} {i.AreaKm2:F2} km² at ({i.CenterX:F0}, {i.CenterZ:F0})"));
    readonly List<(int index, CheckBox cb)> _pmChecks = new();
    readonly HashSet<int> _pmSelected = new();
    bool _pmBusy;
    string _pmLast = "";

    static string PmCategory(string type)
    {
        if (type.Contains("River")) return "Rivers";
        if (type.Contains("Road") || type == "PlaceWaterTreatmentPipes") return "Roads";
        if (type.Contains("Rail") || type == "CollateTrainTracks") return "Rails";
        if (type.Contains("Powerline") || type == "GenerateWireMeshes") return "Power Lines";
        if (type.StartsWith("PlaceMonuments") || type.StartsWith("GenerateDungeon")) return "Monuments";
        if (type.StartsWith("PlaceCliffs") || type.StartsWith("PlaceDecor") || type == "PlaceJungleVines") return "Cliffs, Rocks & Decor";
        if (type.EndsWith("Topology")) return "Topology";
        return "Terrain";
    }

    void PmMsg(string s) { _pmLast = s; if (_pmStatus != null && IsInstanceValid(_pmStatus)) _pmStatus.Text = s; GD.Print("[procmanager] " + s); }

    /// <summary>Tools ▸ Generation ▸ Rerun Generation Steps…: the generator window in its open-map mode (GeneratorWindow.cs).</summary>
    void ShowProcManager() => GenSetMode(true);

    static readonly string PmChainNote = "Steps build on earlier ones: Splat Map after Biome Map, Cliff Topology after Topology Map, road / rail / river / power line steps after their Layout step. Hover a step for details.";

    /// <summary>The "Steps to Run" tab of Rerun Generation Steps: grouped step list, All / None, extras after the steps.</summary>
    Control PmStepsTab()
    {
        var root = new VBoxContainer { Name = GenStepsTabRerun };
        root.AddThemeConstantOverride("separation", 4);
        _pmSizeLabel = new Label { Modulate = new Color(0.75f, 0.9f, 1f), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(580, 0) };
        root.AddChild(_pmSizeLabel);
        PmSyncSizeLabel();
        root.AddChild(new Label { Text = PmChainNote, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(580, 0), Modulate = new Color(1f, 0.9f, 0.7f) });

        var top = new HBoxContainer();
        top.AddChild(new Label { Text = "Tick:", TooltipText = "Quick ticks; the groups below have their own all / none" });
        var all = new Button { Text = "All steps", TooltipText = "Tick every step (like a whole new map, on top of what is there)" }; all.Pressed += () => PmSetAll(true); top.AddChild(all);
        var none = new Button { Text = "No steps", TooltipText = "Untick every step" }; none.Pressed += () => PmSetAll(false); top.AddChild(none);
        root.AddChild(top);
        root.AddChild(PmExtrasRow());   // ProcGenExtras.cs

        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(580, 150), SizeFlagsVertical = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var list = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        List<WGen.PipelineEntry> pipeline = null;
        try { pipeline = WGen.WorldSetupPipeline.LoadEmbedded(); } catch (System.Exception ex) { GD.PrintErr("[procmanager] " + ex.Message); }
        _pmChecks.Clear();
        if (pipeline != null)
        {
            // grouped by category (pipeline order inside a group); steps still run in pipeline order
            foreach (var grp in Enumerable.Range(0, pipeline.Count).GroupBy(i => PmCategory(pipeline[i].Type)))
            {
                var head = new HBoxContainer();
                head.AddChild(new Label { Text = grp.Key, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Modulate = new Color(1f, 0.85f, 0.5f) });
                var idxs = grp.ToArray();
                var ga = new Button { Text = "all", Flat = true, TooltipText = $"Tick every {grp.Key} step" }; ga.Pressed += () => PmSetSome(idxs, true); head.AddChild(ga);
                var gn = new Button { Text = "none", Flat = true, TooltipText = $"Untick every {grp.Key} step" }; gn.Pressed += () => PmSetSome(idxs, false); head.AddChild(gn);
                list.AddChild(head);
                foreach (int i in idxs)
                {
                    int idx = i; var e = pipeline[i];
                    bool can = WGen.WorldGenerator.ComponentTypes.ContainsKey(e.Type);
                    var cb = new CheckBox { Text = $"{i,2}. {e.Description}{(can ? "" : "  (not available)")}{(can ? RerunStepsStepMark(i) : "")}", Disabled = !can, ButtonPressed = can && _pmSelected.Contains(i), TooltipText = GenStepTip(i, e) };   // GeneratorWindow.cs
                    cb.Toggled += on => { if (on) _pmSelected.Add(idx); else _pmSelected.Remove(idx); GenUpdateGoText(); SaveGenSettings(); };   // preset56: remembered (settings file + presets)
                    list.AddChild(cb);
                    if (can) _pmChecks.Add((i, cb));
                }
            }
        }
        GeneratorStepsStepRows(list);   // GeneratorSteps.cs: road tunnels, caves, dungeons
        list.AddChild(CpStepRow());   // CustomPrefabsProcWindow.cs: Custom Prefabs step
        scroll.AddChild(list);
        root.AddChild(scroll);
        return root;
    }

    void PmSetAll(bool on) => PmSetSome(_pmChecks.Select(c => c.index).ToArray(), on);
    void PmSetSome(int[] idxs, bool on)
    {
        var set = new HashSet<int>(idxs);
        foreach (var (i, cb) in _pmChecks) if (set.Contains(i)) cb.ButtonPressed = on;   // Toggled keeps _pmSelected in sync
    }

    // ---- run ----
    // An instance as the generator sees it (Unity space).
    WGen.ExistingPrefab PmExistingOf(Inst ins, string path)
    {
        var xf = ins.Node.GlobalTransform; var b = xf.Basis;
        var e = GodotQuatToUnityEuler(b.Orthonormalized().GetRotationQuaternion());
        string cat = ins.MapIndex >= 0 && ins.MapIndex < _world.prefabs.Count ? _world.prefabs[ins.MapIndex].category : ins.Orig?.category;
        return new WGen.ExistingPrefab { Path = path, Category = string.IsNullOrEmpty(cat) ? "Decor" : cat, Position = new NVec3(xf.Origin.X, xf.Origin.Y, -xf.Origin.Z), Euler = new NVec3(e.X, e.Y, e.Z), Scale = new NVec3(b.X.Length(), b.Y.Length(), b.Z.Length()) };
    }

    // Generated rocks / decor taken off the map before their steps run again: what they marked in the topology (decor …) is
    // taken back in the run (StepRunner.UnmarkRemoved). Left there, the steps avoided those places: fewer rocks each time.
    readonly List<WGen.ExistingPrefab> _pmRemoved = new();
    void PmNoteRemoved(IEnumerable<Inst> l) { foreach (var i in l) if (InstAlive(i) && InstPath(i) is { Length: > 0 } p) _pmRemoved.Add(PmExistingOf(i, p)); }

    List<WGen.ExistingPrefab> PmExistingPrefabs()
    {
        var res = new List<WGen.ExistingPrefab>();
        var placed = new HashSet<int>();
        foreach (var ins in instances)
        {
            if (ins.MapIndex >= 0) placed.Add(ins.MapIndex);
            if (!InstAlive(ins)) continue;
            string path = InstPath(ins);
            if (string.IsNullOrEmpty(path)) continue;
            res.Add(PmExistingOf(ins, path));
        }
        // prefabs kept verbatim without an instance (unresolvable ones survive the save the same way)
        for (int i = 0; i < _world.prefabs.Count; i++)
        {
            if (placed.Contains(i) || deletedMapIndices.Contains(i)) continue;
            var pd = _world.prefabs[i]; string path = pool.TryGet(pd.id);
            if (string.IsNullOrEmpty(path) || pd.position == null) continue;
            res.Add(new WGen.ExistingPrefab { Path = path, Category = pd.category ?? "Decor", Position = new NVec3(pd.position.x, pd.position.y, pd.position.z), Euler = pd.rotation == null ? NVec3.Zero : new NVec3(pd.rotation.x, pd.rotation.y, pd.rotation.z), Scale = pd.scale == null ? NVec3.One : new NVec3(pd.scale.x, pd.scale.y, pd.scale.z) });
        }
        return res;
    }

    string _pmStop = "";   // why the last run changed nothing: "cancelled" / "failed: …"
    public async Task<string> RunProcManagerAsync(List<int> steps, uint seed)
    {
        _pmStop = ""; _pmLastReport = null;
        if (_pmBusy || _genRunning || _pftBusy) { PmMsg("busy — wait for the running generation / stamp"); return _pmLast; }
        if (_heightRaw == null || _world == null) { PmMsg("no map loaded"); return _pmLast; }
        if ((steps == null || steps.Count == 0) && PmAnyExtra()) { PmMsg(await PmRunExtras("", _undoTop)); return _pmLast; }
        if (steps == null || steps.Count == 0) { PmMsg("no steps selected"); return _pmLast; }
        if (!GenSourceValid) { PmMsg("set the Rust client folder first (Edit ▸ Preferences ▸ Folders)"); return _pmLast; }
        string native = GenNativeDll(_serverRoot, ClientRoot);
        if (native == null) { PmMsg(RustNativeHint); return _pmLast; }
        if (_genValues.Count == 0) LoadGenSettings();
        if (_sculptTouched != null) CommitSculpt();
        if (_paintTouched != null && _paintTouchedType != 3) CommitPaint();
        if (_topoTouched != null) CommitTopoPaint();
        _paintTouched = null;

        if (_rerunStepsRules) { steps = RerunStepsRerunRules(steps.Distinct().OrderBy(i => i).ToList()); if (steps.Count == 0) { PmMsg("nothing to run: " + RerunStepsRerunNote); return _pmLast; } }   // RerunSteps.cs
        var cfg = BuildGenConfig((uint)System.Math.Round((double)_heightSize), seed == 0 ? 1u : seed);
        var job = new PftJob { Items = { new PftItem { Path = "procedural steps" } }, HeightRef = _heightRaw, UndoTop = _undoTop, UndoCount = _undoStack.Count };
        job.Lib = PftToLibrary(out job.Water, out job.WaterRes);
        cfg.Removed.AddRange(_pmRemoved); _pmRemoved.Clear();
        var existing = PmExistingPrefabs();
        var paths = new List<PathData>(_world.paths);
        string clientRoot = ClientRoot, cacheDir = GenCacheDir;
        var order = steps.Distinct().OrderBy(i => i).ToList();
        _pmBusy = true; if (_pmRun != null && IsInstanceValid(_pmRun)) _pmRun.Disabled = true;
        PmMsg($"running {order.Count} step(s) (seed {cfg.Seed})…");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        WGen.StepRunResult r = null;
        var busy = BusyBegin($"Rerun Generation Steps ({order.Count} step(s), {cfg.Size} m)", cancellable: true);   // ProgressUI.cs
        cfg.Cancel = busy.Token;
        try
        {
            r = await Task.Run(() =>
            {
                WGen.RustNativeLoader.DllPath = native;
                var src = GenSource(clientRoot, cacheDir, "procmanager");
                return WGen.StepRunner.Run(cfg, src, job.Lib, existing, paths, order, (step, frac) =>
                {
                    BusyReport(busy, frac, step);
                    Callable.From(() => { if (!_pmBusy) return; PmMsg($"{(int)(frac * 100)}%  {step}"); if (_pmProgress != null && IsInstanceValid(_pmProgress)) _pmProgress.Value = frac * 100; }).CallDeferred();
                });
            });
            _genWarm = true;
        }
        catch (System.OperationCanceledException) { _pmStop = "cancelled"; PmMsg("cancelled — the map was not changed"); }
        catch (System.Exception ex) { GD.PrintErr("[procmanager] " + ex); PmMsg(_pmStop = "failed: " + ex.Message); }
        finally { BusyEnd(busy); _pmBusy = false; RefreshGenPanel(); if (_pmProgress != null && IsInstanceValid(_pmProgress)) _pmProgress.Value = 0; }
        GD.Print($"[procmanager] steps ran in {sw.Elapsed.TotalSeconds:F1} s"); LogGeneratorMemory("steps generated");
        if (r == null) return _pmLast;
        _pmLastReport = r.Report;
        _pmLastIslands = r.Report?.Islands ?? new List<WGen.Island>();
        KoReport(r.Report, false);   // FixedAreas.cs
        if (_heightRaw != job.HeightRef || _undoTop != job.UndoTop || _undoStack.Count != job.UndoCount || _world.paths.Count != paths.Count)
        { PmMsg("the map changed while the steps ran — nothing applied, run again"); return _pmLast; }
        int pre = _undoTop;
        var swc = System.Diagnostics.Stopwatch.StartNew();
        string commit = await SlowStep("Applying procedural steps", () => PmCommit(job, r, order, sw.Elapsed.TotalSeconds));   // SlowOps.cs
        GD.Print($"[procmanager] applied {r.AddedPrefabs.Count} prefab(s) in {swc.Elapsed.TotalSeconds:F1} s"); LogGeneratorMemory("steps applied");
        if (_rerunStepsRules && RerunStepsRerunNote.Length > 0) commit += " | " + RerunStepsRerunNote;   // RerunSteps.cs
        r = null; WGen.WorldGenerator.ReleaseScene(); LogGeneratorMemory("generator scene released");   // proc43: the step runner's scene (spawned prefabs, maps: ~4 GB on 2500 m) was kept until the next run
        PmMsg(PmAnyExtra() && !_pmNoExtras ? await PmRunExtras(commit, pre) : commit);
        return _pmLast;
    }

    string PmCommit(PftJob job, WGen.StepRunResult r, List<int> order, double secs)
    {
        if (_generatorMemoryDataCommit) return FastGenerationCommitData(job, r, order, secs);   // FastGeneration.cs: data only, the scene is built once later
        var ops = new List<IUndoable>();
        // terrain layers: whole-map diff through the prefab-terrain write-back, then folded into this step
        var lib = job.Lib;
        WGen.StampRect Full(int res) => res >= 2 ? new WGen.StampRect { X0 = 0, Z0 = 0, X1 = res - 1, Z1 = res - 1 } : WGen.StampRect.Empty;
        var tr = new WGen.TerrainStampResult { Applied = true, Height = Full(lib.HeightRes), Splat = Full(lib.SplatRes), Biome = Full(lib.BiomeRes), Alpha = Full(lib.AlphaRes), Topology = Full(lib.TopologyRes), Water = Full(lib.WaterRes) };
        if (_undoTop < _undoStack.Count) _undoStack.RemoveRange(_undoTop, _undoStack.Count - _undoTop);   // redo entries: else PftCommit's push truncates them and the terrain step is not folded in (procstep22)
        int depth = _undoStack.Count;
        var (_, texels) = PftCommit(job, tr, null);
        if (texels > 0 && _undoStack.Count == depth + 1 && _undoTop == _undoStack.Count)
        { ops.Add(_undoStack[_undoTop - 1]); _undoStack.RemoveAt(_undoTop - 1); _undoTop--; }

        // new prefabs (kept verbatim with their generator category until moved)
        int placed = 0, unresolved = 0;
        var newInsts = new List<Inst>(); var extra = new List<PrefabData>();
        for (int i = 0; i < r.AddedPrefabs.Count; i++)
        {
            var pd = r.AddedPrefabs[i]; string path = r.AddedPrefabPaths[i];
            var go = string.IsNullOrEmpty(path) ? null : ResolveDataGo(path);
            Node3D node = go != null ? PlacePrefabXf(go, path, MapTransform(pd)) : null;
            if (node == null) { extra.Add(pd); unresolved++; continue; }
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = pd.id, MapIndex = -1, IsNew = true, NewPath = path, Orig = pd, Modified = false };
            instances.Add(ins); _newPlacements.Add(path);
            newInsts.Add(ins); placed++;
        }
        if (newInsts.Count > 0) ops.Add(new ScatterOp(this, newInsts, world));
        if (extra.Count > 0)
        {
            int at = _world.prefabs.Count; _world.prefabs.AddRange(extra);   // no model: saved verbatim like unresolvable map prefabs
            var ex = extra.ToArray();
            ops.Add(new DelegateOp("procedural prefabs (no model)", () => _world.prefabs.RemoveRange(at, ex.Length), () => _world.prefabs.InsertRange(at, ex)));
        }

        // paths: new ones appended, changed ones swapped in place
        foreach (var pd in r.AddedPaths)
        {
            _world.paths.Add(pd);
            int ix = _world.paths.Count - 1;
            ops.Add(new PathAddOp(this, MakePathViz(pd, ix), ix, "procedural path"));
        }
        foreach (var (index, now) in r.ChangedPaths)
        {
            if (index < 0 || index >= _world.paths.Count) continue;
            var pd = _world.paths[index]; var pv = _pathVizes.Find(p => p.Data == pd);
            var before = PmClonePath(pd); var after = PmClonePath(now);
            void Put(PathData v) { PmCopyPath(v, pd); if (pv != null) RebuildPathViz(pv); }
            Put(after);
            ops.Add(new DelegateOp("procedural path change", () => Put(before), () => Put(after)));
        }
        if (ops.Count > 0) Push(new CompositeOp($"procedural steps ({string.Join(",", order)})", ops));
        var rep = r.Report;
        int failed = rep?.Steps.Count(s => s.Status == "failed") ?? 0, skipped = rep?.Steps.Count(s => s.Status.StartsWith("skipped")) ?? 0;
        if (rep != null) foreach (var s in rep.Steps.Where(s => s.Status != "ran")) GD.Print($"[procmanager] #{s.Index} {s.Type} ({s.Description}): {s.Status} {s.Error}");
        string flags = string.Join("/", new[] { (r.HeightChanged, "height"), (r.SplatChanged, "splat"), (r.BiomeChanged, "biome"), (r.AlphaChanged, "alpha"), (r.TopologyChanged, "topology"), (r.WaterChanged, "water") }.Where(t => t.Item1).Select(t => t.Item2));
        return $"{order.Count} step(s) in {secs:F0} s: terrain {(flags.Length > 0 ? flags : "unchanged")} ({texels} texels), {placed} prefab(s) placed{(unresolved > 0 ? $" + {unresolved} without model" : "")}, "
             + $"{r.AddedPaths.Count} new / {r.ChangedPaths.Count} changed path(s); registered {r.RegisteredPrefabs} prefabs ({r.RegisteredMonuments} monuments), {r.RegisteredPaths} paths"
             + (failed > 0 ? $"; {failed} step(s) FAILED (see log)" : "") + (skipped > 0 ? $"; {skipped} skipped" : "") + (ops.Count > 0 ? " — one undo step" : "") + GenIslandSummary(rep?.Islands);
    }

    static PathData PmClonePath(PathData p)
    {
        var c = (PathData)p.GetType().GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(p, null);
        c.nodes = p.nodes?.Select(n => new VectorData(n.x, n.y, n.z)).ToArray();
        return c;
    }
    static void PmCopyPath(PathData s, PathData d)
    {
        d.name = s.name; d.spline = s.spline; d.start = s.start; d.end = s.end; d.width = s.width; d.innerPadding = s.innerPadding; d.outerPadding = s.outerPadding;
        d.innerFade = s.innerFade; d.outerFade = s.outerFade; d.randomScale = s.randomScale; d.meshOffset = s.meshOffset; d.terrainOffset = s.terrainOffset;
        d.splat = s.splat; d.topology = s.topology; d.hierarchy = s.hierarchy; d.nodes = s.nodes?.Select(n => new VectorData(n.x, n.y, n.z)).ToArray();
    }

    // ---- verification (eval) ----
    // Runs `steps` ("1,2,3,4" pipeline indices) on the open map, then checks: something changed, Undo restores height
    // byte-exactly and removes the added prefabs/paths, Redo re-applies. Leaves the result applied (redo state).
    string _pmDebug = "";
    async Task<string> DebugProcManagerAsync(string steps, int seed)
    {
        string R(string s) { s = "[procmanager] DEBUG " + s; GD.Print(s); _pmDebug = s; return s; }
        if (_heightRaw == null) return R("ok=False (no map)");
        var idx = steps.Split(',', System.StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();
        var h0 = (short[])_heightRaw.Clone(); int inst0 = instances.Count, paths0 = _world.paths.Count, prefabs0 = _world.prefabs.Count, depth0 = _undoTop;
        string msg = await RunProcManagerAsync(idx, (uint)seed);
        if (_undoTop == depth0) return R($"ok=False nothing applied: {msg}");
        var h1 = (short[])_heightRaw.Clone(); int inst1 = instances.Count, paths1 = _world.paths.Count, prefabs1 = _world.prefabs.Count;
        bool hChanged = !h0.AsSpan().SequenceEqual(h1);
        Undo();
        bool undoOk = h0.AsSpan().SequenceEqual(_heightRaw) && instances.Count == inst0 && _world.paths.Count == paths0 && _world.prefabs.Count == prefabs0;
        Redo();
        bool redoOk = h1.AsSpan().SequenceEqual(_heightRaw) && instances.Count == inst1 && _world.paths.Count == paths1 && _world.prefabs.Count == prefabs1;
        return R($"ok={undoOk && redoOk} heightChanged={hChanged} prefabs+{inst1 - inst0} (+{prefabs1 - prefabs0} no model) paths+{paths1 - paths0} undo={undoOk} redo={redoOk} | {msg}");
    }
}
