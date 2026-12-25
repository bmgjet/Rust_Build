extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// proc26: Rust Build's own generators as steps of New Procedural Map / Rerun Generation Steps / Step by Step, like the
// Custom Prefabs step:
//   Road tunnels (Road Tunnel Generator, auto mode) run EARLY, right after generator step x26.tunnels.after (default 16,
//   River Objects: terrain, erosion and rivers are settled, no monuments yet). A new map is generated up to that step,
//   loaded, the tunnels are built, then the remaining steps run on it (Rerun Generation Steps machinery) with every
//   tunnel piece, portal, cutting, cover and approach as a keep-out area (RustWorldGen KeepOut: monuments, decor, roads,
//   rails, rivers stay out). Their roads to the nearest road are added at the end, once the roads exist.
//   Caves and dungeons / sewers run after the generator and the custom prefabs, in free spots (away from monuments,
//   tunnels, other generated structures, roads, rails, rivers and water; flattest first).
// Settings: x26.* keys in the generator settings (presets, saved values); "Settings…" opens each generator's window,
// whose own settings (cover, rocks, pieces, depth…) are used.
public partial class Main
{
    bool _generatorStepsTunnelsRan;
    List<WGen.KeepOutArea> _generatorStepsKeepOuts;
    List<RtlPlan> _generatorStepsPlans;
    List<Inst> _generatorStepsTunnelInsts = new();
    bool _generatorStepsTunnelRoads;
    public string GeneratorStepsLastLog = ""; public int GeneratorStepsKeepOutCount;
    public readonly List<(string kind, float x, float z, float w, float h)> GeneratorStepsPlaced = new();

    // ---------------------------------------------------------------- settings
    int GeneratorStepsInt(string k, int def) => int.TryParse(GenS(k), out int v) ? v : def;
    bool GeneratorStepsBool(string k) => GenS(k) == "true";
    bool GeneratorStepsAnyStep() => GeneratorStepsBool("x26.tunnels") || GeneratorStepsBool("x26.caves") || GeneratorStepsBool("x26.dungeons") || IcebergRoomsStep() || GeneratorStepsBool("x26.bridges") || BridgesRoadClearOn || IslandLinkOn() || SpawnBeachesStep() || GeneratorRampsRocksFloatOn();   // SpawnBeaches.cs; IcebergRoomsUi.cs; gen28: Bridges*.cs, RoadClear.cs; IslandLinkOn: IslandLinkUi.cs
    int GeneratorStepsAfter => System.Math.Clamp(GeneratorStepsInt("x26.tunnels.after", 16), 1, 40);
    static readonly string[] GeneratorStepsDgSets = { "Halloween tunnels", "Christmas tunnels", "Sewers" };

    void GeneratorStepsSet(string k, string v) { _genValues[k] = v; SaveGenSettings(); GenUpdateGoText(); }

    /// <summary>The three step rows (checkbox, main settings, Settings…) on the steps tab of both modes.</summary>
    void GeneratorStepsStepRows(VBoxContainer list)
    {
        var head = new Label { Text = "Rust Build generators", Modulate = new Color(1f, 0.85f, 0.5f) };
        list.AddChild(head);
        HBoxContainer Row(string key, string text, string tip, string btn, string btnTip, System.Action open)
        {
            var row = new HBoxContainer();
            var cb = new CheckBox { Text = text, ButtonPressed = GeneratorStepsBool(key), TooltipText = tip, Name = "P26_" + key.Replace(".", "_") };
            cb.Toggled += on => GeneratorStepsSet(key, on ? "true" : "false");
            row.AddChild(cb);
            row.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
            var b = new Button { Text = btn + " Settings…", TooltipText = btnTip };
            b.Pressed += () => open();
            row.AddChild(b);
            list.AddChild(row);
            var sub = new HBoxContainer();
            sub.AddChild(new Control { CustomMinimumSize = new Vector2(28, 0) });
            list.AddChild(sub);
            return sub;
        }
        void Spin(HBoxContainer row, string key, int def, int min, int max, string label, string tip)
        {
            row.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
            var s = new SpinBox { MinValue = min, MaxValue = max, Step = 1, Value = System.Math.Clamp(GeneratorStepsInt(key, def), min, max), TooltipText = tip, CustomMinimumSize = new Vector2(70, 0) };
            s.ValueChanged += v => GeneratorStepsSet(key, ((int)v).ToString(GenInv));
            row.AddChild(s);
        }
        string after = GeneratorStepsAfter < SbsPipe.Count ? SbsName(GeneratorStepsAfter) : GeneratorStepsAfter.ToString();
        var t = Row("x26.tunnels", "Road tunnels (early)", $"Road Tunnel Generator, auto mode: joins the largest islands with road tunnels. Runs early, right after step {after}, so the tunnels get the best spots; monuments, roads, rocks and the later generators then keep clear of the portals. Needs at least two islands. Portals are never at or below sea level.",
            "Tunnel", "Road Tunnel Generator window: cover, ground raise, rocks, roads, topology (its settings are used)", () => { if (_rtlWin == null || !_rtlWin.Visible) ToggleRoadTunnelWindow(); });
        Spin(t, "x26.tunnels.islands", 2, 2, 20, "join islands", "Join this many of the largest islands");
        Spin(t, "x26.tunnels.perpair", 1, 1, 6, "tunnels per pair", "Tunnels between each pair of joined islands");
        Spin(t, "x26.tunnels.after", 16, 1, 40, "after step", "Generator step after which the tunnels are built (16 = River Objects: terrain and rivers are done, no monuments yet)");
        var c = Row("x26.caves", "Caves", "Cave Generator: builds caves in free spots after the generator steps and the custom prefabs, away from monuments, tunnels, roads, rails, rivers and water.",
            "Cave", "Cave Generator window: pockets, entrances, slopes, depth, rocks (its settings are used)", () => { if (_cvWin == null || !_cvWin.Visible) ToggleCaveWindow(); });
        Spin(c, "x26.caves.count", 2, 1, 20, "how many", "How many caves");
        Spin(c, "x26.caves.size", 8, 3, 30, "size (15 m cells)", "Width and length of each cave in 15 m cells");
        var d = Row("x26.dungeons", "Dungeons / sewers", "Dungeon Generator: builds dungeons or sewers in free spots after the generator steps, the custom prefabs and the caves.",
            "Dungeon", "Dungeon Generator window: fill, branching, loops, entrances, height, sewer ladders and rooms (its settings are used)", () => { if (_dgWin == null || !_dgWin.Visible) ToggleDungeonWindow(); });
        Spin(d, "x26.dungeons.count", 1, 1, 10, "how many", "How many dungeons");
        var set = new OptionButton { TooltipText = "Which pieces: the Halloween or Christmas event tunnels, or a sewer system" };
        foreach (var n in GeneratorStepsDgSets) set.AddItem(n);
        set.Selected = System.Math.Clamp(GeneratorStepsInt("x26.dungeons.set", 2), 0, 2);
        set.ItemSelected += i => GeneratorStepsSet("x26.dungeons.set", ((int)i).ToString(GenInv));
        d.AddChild(set);
        Spin(d, "x26.dungeons.size", 24, 4, 120, "size (cells)", "Width and length of each dungeon in grid cells (12 m event tunnels, 6 m sewers)");
        IcebergRoomsStepRows(list);   // IcebergRoomsUi.cs: rooms under icebergs
        BridgesStepRows(list);   // BridgesUi.cs: bridges, roads kept clear
        IslandLinkStepRow(list);   // IslandLinkUi.cs: island link step
        SpawnBeachesStepRow(list);   // SpawnBeaches.cs: beach spawn areas
        GeneratorRampsRocksStepRow(list);   // GeneratorRampsRocks.cs: floating rocks check
    }

    // ---------------------------------------------------------------- run plumbing
    void GeneratorStepsRunStart() { _generatorStepsTunnelsRan = false; _generatorStepsKeepOuts = null; _generatorStepsPlans = null; _generatorStepsTunnelInsts = new(); GeneratorStepsPlaced.Clear(); GeneratorStepsLastLog = ""; FloatingRocksBegin(_rerunStepsRules); RailTrackBedBegin(_rerunStepsRules); }   // FloatingRocks.cs, RailTrackBed.cs

    void GenApplyP(WGen.WorldGenConfig cfg)   // Hook (BuildGenConfig): the tunnels' keep-out areas while a run uses them
    {
        if (_generatorStepsKeepOuts != null) cfg.KeepOuts.AddRange(_generatorStepsKeepOuts);
        McpStepsConfig(cfg);   // McpToolsSteps.cs
        BridgePropsKeepOuts(cfg);   // BridgeProps.cs: Rerun keeps rocks / decor off the bridges
    }

    /// <summary>New Procedural Map: with early road tunnels the generator stops after step x26.tunnels.after; returns the steps to run after the tunnels (null = no split).</summary>
    List<int> GeneratorStepsSplitForTunnels(WGen.WorldGenConfig cfg)   // Hook (RunProcGen)
    {
        GeneratorStepsRunStart();
        if (!GeneratorStepsBool("x26.tunnels")) return null;
        List<WGen.PipelineEntry> pipe;
        try { pipe = SbsPipe; } catch { return null; }
        int T = GeneratorStepsAfter;
        var rest = Enumerable.Range(T + 1, System.Math.Max(0, pipe.Count - T - 1)).Where(i => !_genDisabledSteps.Contains(i) && WGen.WorldGenerator.ComponentTypes.ContainsKey(pipe[i].Type)).ToList();
        if (rest.Count == 0) return null;
        foreach (int i in rest) cfg.DisabledSteps.Add("#" + i);
        // mesh steps only leave colliders in the generator's scene that later steps read: run them again with the rest
        var carry = Enumerable.Range(0, T + 1).Where(i => pipe[i].Type.EndsWith("Meshes") && !_genDisabledSteps.Contains(i) && WGen.WorldGenerator.ComponentTypes.ContainsKey(pipe[i].Type));
        GD.Print($"[gensteps] new map split: steps 0–{T}, road tunnels, then {rest.Count} steps (+ mesh steps {string.Join(",", carry)})");
        return carry.Concat(rest).ToList();
    }

    /// <summary>New Procedural Map after the (first part of the) map loaded: tunnels + the rest of the steps, then the extras; all one undo step.</summary>
    // null = the second part was cancelled or failed: the caller brings the old map back.
    async Task<string> GeneratorStepsNewMapAfterLoad(List<int> rest, uint seed)   // Hook (RunProcGen)
    {
        int mark = _undoTop;
        var msgs = new List<string>();
        if (rest != null)
        {
            _pmStop = "";
            msgs.Add(await GeneratorStepsTunnelsAsync()); LogGeneratorMemory("road tunnels (early)");
            if (_pmStop != "") return null;
            if (_fastGenerationFast) msgs.Add(await FastGenerationRestSteps(rest, seed));   // FastGeneration.cs: as map data, then the scene is built once
            else
            {
            _pmNoExtras = true;
            try { msgs.Add(await RunProcManagerAsync(rest, seed)); }
            finally { _pmNoExtras = false; }
            LogGeneratorMemory("generator steps after the tunnels");
            }
            if (_pmStop != "") return null;
        }
        msgs.Add(await GenRunExtras(true, true, true, "procedural extras"));
        UndoFold(mark, "procedural map");
        msgs.Add(GeneratorStepsEveryNote());
        return string.Join(" | ", msgs.Where(m => !string.IsNullOrEmpty(m)));
    }

    /// <summary>Rerun Generation Steps: tunnels first, the ticked steps (tunnel keep-outs on), then caves / dungeons and the extras. One undo step.</summary>
    async Task<string> GeneratorStepsRerunAsync(List<int> steps, uint seed)
    {
        if (CoopBigChangesWrap()) return await CoopBigChangesRun("is running generation steps on the map", () => GeneratorStepsRerunAsync(steps, seed), "not started: the co-op players were not ready");   // CoopBigChanges.cs
        _rerunStepsRules = true;   // RerunSteps.cs: steps whose output is on the map are replaced / skipped
        try { return await GeneratorStepsRerunInner(steps, seed); } finally { _rerunStepsRules = false; }
    }
    async Task<string> GeneratorStepsRerunInner(List<int> steps, uint seed)
    {
        if (FastGenerationRerunFast(steps)) return await FastGenerationRerunAsync(steps, seed);   // FastGeneration.cs
        if (!GeneratorStepsAnyStep()) { string r0 = await RunProcManagerAsync(steps, seed); string en = GeneratorStepsEveryNote(); if (en.Length > 0) PmMsg(r0 + " | " + en); return _pmLast; }
        if (_pmBusy || _genRunning || _pftBusy || _heightRaw == null) return await RunProcManagerAsync(steps, seed);   // its own messages
        GeneratorStepsRunStart();
        int mark = _undoTop;
        var msgs = new List<string>();
        _pmBusy = true; RefreshGenPanel();
        try { if (GeneratorStepsBool("x26.tunnels")) msgs.Add(await GeneratorStepsTunnelsAsync()); }
        finally { _pmBusy = false; RefreshGenPanel(); }
        if (steps.Count > 0)
        {
            _pmNoExtras = true;
            try { msgs.Add(await RunProcManagerAsync(steps, seed)); }
            finally { _pmNoExtras = false; }
        }
        _pmBusy = true;
        try { msgs.Add(await GenRunExtras(true, true, true, "procedural extras")); }
        finally { _pmBusy = false; RefreshGenPanel(); }
        UndoFold(mark, "procedural steps + generators");
        msgs.Add(GeneratorStepsEveryNote());
        PmMsg(string.Join(" | ", msgs.Where(m => !string.IsNullOrEmpty(m))));
        return _pmLast;
    }

    /// <summary>Step by Step: the tunnels run before the first step after x26.tunnels.after.</summary>
    async Task GeneratorStepsSbsBefore(int step)   // Hook (SbsRunStep)
    {
        if (_sbsK == 0 && _sbsAllOps.Count == 0) GeneratorStepsRunStart();
        if (_generatorStepsTunnelsRan || !GeneratorStepsBool("x26.tunnels") || step <= GeneratorStepsAfter) return;
        var top0 = _undoTop > 0 ? _undoStack[_undoTop - 1] : null;
        _sbsLast = _generatorStepsSbsNote = await GeneratorStepsTunnelsAsync();
        if (_undoTop > 0 && _undoStack[_undoTop - 1] != top0) _sbsAllOps.Add(_undoStack[_undoTop - 1]);
    }

    // fix27: the road tunnel result (it runs just before a step) and the every-monument result of a monument step stay in
    // the step's message on the pause panel (they were overwritten by the step's own message)
    string _generatorStepsSbsNote;
    string GeneratorStepsSbsMsg(int step, string msg)   // Hook (SbsRunStep)
    {
        string t = _generatorStepsSbsNote; _generatorStepsSbsNote = null;
        if (msg.StartsWith("cancelled") || msg.StartsWith("failed")) return t != null ? t + " | " + msg : msg;
        string ev = SbsPipe[step].Type.StartsWith("PlaceMonuments") ? GeneratorStepsEveryNote() : "";
        return (t != null ? t + " | " : "") + msg + (ev.Length > 0 ? " | " + ev : "");
    }

    /// <summary>After the generator and the custom prefabs (GenRunExtras): late tunnels if they did not run yet, caves, dungeons, the tunnels' roads.</summary>
    async Task<List<string>> GeneratorStepsRunGenerators()   // Hook (GenRunExtras)
    {
        var msgs = new List<string>();
        try
        {
            if (GeneratorStepsBool("x26.tunnels") && !_generatorStepsTunnelsRan) { msgs.Add(await GeneratorStepsTunnelsAsync()); LogGeneratorMemory("road tunnels"); }
            if (_generatorStepsTunnelRoads && _generatorStepsPlans != null && _generatorStepsPlans.Count > 0) { msgs.Add(await GeneratorStepsTunnelRoadsAsync()); LogGeneratorMemory("tunnel roads"); }
            if (IslandLinkOn()) { msgs.Add(await IslandLinkStepAsync()); LogGeneratorMemory("island link"); }   // IslandLinkUi.cs: island link (rails exist now)
            if (GeneratorStepsBool("x26.caves")) { msgs.Add(await GeneratorStepsCavesAsync()); LogGeneratorMemory("caves"); }
            if (GeneratorStepsBool("x26.dungeons")) { msgs.Add(await GeneratorStepsDungeonsAsync()); LogGeneratorMemory("dungeons"); }
            if (IcebergRoomsStep()) { msgs.Add(await IcebergRoomsStepAsync()); LogGeneratorMemory("ice rooms"); }   // IcebergRoomsUi.cs
            if (GeneratorStepsBool("x26.bridges")) { BigMapPreBridges(); msgs.Add(await BridgesAsync()); BigMapPostBridges(); LogGeneratorMemory("bridges"); }   // gen28
            if (BridgesRoadClearOn) { msgs.Add(await RoadClearAsync()); LogGeneratorMemory("road clear"); }   // gen28: last
            if (SpawnBeachesStep()) { msgs.Add(await SpawnBeachesStepAsync()); LogGeneratorMemory("spawn beaches"); }   // SpawnBeaches.cs: after everything that could take the shore
            if (GeneratorRampsRocksFloatOn()) { msgs.Add(await GeneratorRampsRocksFloatStepAsync()); LogGeneratorMemory("floating prefabs grounded"); }   // GeneratorRampsRocks.cs: last: floating rocks / prefabs grounded
            { string ce = await EntranceClearanceStepAsync(); if (ce.Length > 0) msgs.Add(ce); }   // gen45 (EntranceClearance.cs): nothing over a cave / sewer entrance (after every step that places rocks)
            { string p51 = RoadEndsStep(); if (p51.Length > 0) msgs.Add(p51); }   // RoadEnds.cs: road ends joined, poles / props out of river water
            { string b50 = BridgePropsStep(); if (b50.Length > 0) msgs.Add(b50); }   // BridgeProps.cs: last: signs / poles / boxes / rocks round the bridges
            { string rv = RiverFinalPass("generation"); if (rv.Length > 0) msgs.Add(rv); }   // RiverFinalPass.cs: river water map + banks after every step that reshapes the ground (bridges, road clear)
            { string r54 = RailJunctions("generation"); if (r54.Length > 0) msgs.Add(r54); }   // rail54 (RailJunctions.cs): tight junction lead-ins reshaped (before the rail bed pass)
            { string r52 = RailTrackBedFinal("generation"); if (r52.Length > 0) msgs.Add(r52); }   // RailTrackBed.cs: the rail bed clear of ground later steps raised, slope kinks eased (before the rocks' last pass)
            { string c54 = RailJunctionsClear("generation"); if (c54.Length > 0) msgs.Add(c54); }   // rail54: poles / cliffs / rocks in the train's way
            if (GeneratorRampsRocksFloatOn()) { string r51 = FloatingRocksFinal("generation"); if (r51.Length > 0) msgs.Add(r51); }   // FloatingRocks.cs: very last: rocks over ground changed since they were placed
            { string f56 = RunFinalCheck("generation"); if (f56.Length > 0) msgs.Add(f56); }   // FinalCheck.cs: last of all: nothing left flying or in the way, whichever steps ran
        }
        catch (System.Exception ex) { GD.PrintErr("[gensteps] " + ex); msgs.Add("generators failed: " + ex.Message); }
        finally { _generatorStepsKeepOuts = null; _generatorStepsTunnelsRan = false; _generatorStepsTunnelRoads = false; }
        GeneratorStepsLastLog = string.Join(" | ", msgs);
        return msgs;
    }

    // ---------------------------------------------------------------- road tunnels
    async Task<string> GeneratorStepsTunnelsAsync()
    {
        _generatorStepsTunnelsRan = true;
        if (world == null || bundles == null) return "road tunnels: no map";
        if (_rtlWin == null) RtlLoadCfg();
        var s = _rtl.Clone();
        s.Islands = System.Math.Clamp(GeneratorStepsInt("x26.tunnels.islands", 2), 2, 20); s.PerPair = System.Math.Clamp(GeneratorStepsInt("x26.tunnels.perpair", 1), 1, 6);
        foreach (var k in new[] { "str", "slope_a", "slope_b", "bend", "exit" }) if (RtlGet(k) == null) return "road tunnels: pieces not found in the game files";
        RtlPrepObstacles();
        var b = BusyBegin("Road tunnels: searching", true);
        List<RtlPlan> plans;
        try { plans = await Task.Run(() => RtlAutoPlans(s, () => b.Cancelled, (f, t) => BusyReport(b, f, t))); if (b.Cancelled) { _pmStop = "cancelled"; return "road tunnels: cancelled"; } }
        finally { BusyEnd(b); }
        if (plans.Count == 0) { GD.Print("[gensteps] road tunnels: none — " + _rtlAutoLog); return "road tunnels: none found (" + _rtlAutoLog + ")"; }
        _generatorStepsTunnelRoads = s.Roads; s.Roads = false;   // roads to the nearest road once the roads exist (GeneratorStepsTunnelRoadsAsync)
        string r = await RtlBuild(plans, s, true);
        if (!r.StartsWith("placed")) return "road tunnels: " + r;
        _generatorStepsPlans = plans; _generatorStepsTunnelInsts = new List<Inst>(_rtlLastBuilt);
        _generatorStepsKeepOuts = GeneratorStepsTunnelAreas(plans);
        GeneratorStepsKeepOutCount = _generatorStepsKeepOuts.Count;
        GD.Print($"[gensteps] road tunnels: {r}; {_generatorStepsKeepOuts.Count} keep-out areas; portals at " + string.Join(", ", plans.SelectMany(p => p.Items.Where(t => t.Kind == "exit")).Select(t => $"({t.Pos.X:0}, {t.Pos.Y:0.0}, {t.Pos.Z:0})")));
        return "road tunnels: " + r;
    }

    // keep-out quads (Unity x / z): every piece's footprint, and per portal its cutting, cover slab and approach
    List<WGen.KeepOutArea> GeneratorStepsTunnelAreas(List<RtlPlan> plans)
    {
        var res = new List<WGen.KeepOutArea>();
        int n = 0;
        foreach (var pl in plans)
            foreach (var it in pl.Items)
            {
                Vector3[] loc;
                if (it.Kind == "exit")
                {
                    float z1 = Mathf.Max(it.ApronEnd, RtlRampZ0 + RtlRampSize.Z) + 6f;
                    loc = new[] { new Vector3(-30, 0, RtlSlabBack - 6f), new Vector3(30, 0, RtlSlabBack - 6f), new Vector3(30, 0, z1), new Vector3(-30, 0, z1) };
                }
                else
                {
                    var bb = it.P.Bb;
                    loc = new[] { new Vector3(bb.Position.X, 0, bb.Position.Z), new Vector3(bb.End.X, 0, bb.Position.Z), new Vector3(bb.End.X, 0, bb.End.Z), new Vector3(bb.Position.X, 0, bb.End.Z) };
                }
                var w = loc.Select(l => RtlWorld(it, l)).ToArray();
                res.Add(new WGen.KeepOutArea { Name = $"road tunnel {(it.Kind == "exit" ? "portal" : "piece")} {++n}", Margin = it.Kind == "exit" ? 25f : 12f, X = w.Select(p => p.X).ToArray(), Z = w.Select(p => p.Z).ToArray() });
            }
        return res;
    }

    async Task<string> GeneratorStepsTunnelRoadsAsync()
    {
        var all = _generatorStepsPlans.SelectMany(p => p.Items).ToList();
        var portals = all.Where(t => t.Kind == "exit").ToList();
        var mine = new List<RustBuild.MapIO.PathData>();
        var decor = new List<RtlObs>();
        var ops = new List<IUndoable>();
        int ok = 0; float len = 0; var why = new List<string>();
        RtlPrepObstacles(); RoadTunnelEntrancesLateRoadsBegin();   // RoadTunnelEntrances.cs
        await BusyRunSync("Road tunnels: roads to the nearest road", () =>
        {
            foreach (var it in portals)
            {
                var rd = RtlRoute(it, all, mine);
                if (rd.Why != null) { why.Add(rd.Why); continue; }
                int before = _world.paths.Count;
                RoadTunnelEntrancesSnapRoad(rd);
                ops.AddRange(RtlBuildRoads(new List<RtlRoad> { rd }, decor));
                mine.AddRange(_world.paths.Skip(before));
                ok++; len += rd.Len;
            }
            foreach (var o in decor.Distinct())
            {
                if (o.Ins.Deleted || o.Ins.Node == null) continue;
                var dop = new DeleteOp(this, o.Ins, o.Ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop);
            }
            RoadTunnelEntrancesLateRoadsEnd(ops);   // RoadTunnelEntrances.cs: portal rocks on the ground after the roads, old prefabs settled
        });
        if (ops.Count > 0) Push(new CompositeOp("road tunnel roads", ops));
        return $"tunnel roads: {ok} of {portals.Count} portals joined to the nearest road ({len:0} m)" + (why.Count > 0 ? "; " + string.Join("; ", why.Distinct().Take(3)) : "");
    }

    // ---------------------------------------------------------------- free spots for caves / dungeons
    // 8 m raster over the map (Unity x / z): monuments (MonumentInfo bounds), road tunnels, caves, dungeons and other
    // structures (not decor), roads, rails, rivers, water and the map edge are blocked.
    const float GeneratorStepsCell = 8f;
    byte[] GeneratorStepsBlocked(out int n)   // 0 free, 1 soft (roads, rails, small props: a few cells may be crossed), 2 hard
    {
        float size = _heightSize, half = size * 0.5f;
        n = System.Math.Max(8, (int)(size / GeneratorStepsCell));
        int N = n;
        var bl = new byte[N * N];
        void Circle(float x, float z, float r, byte lv)
        {
            int j0 = System.Math.Max(0, (int)((x - r + half) / GeneratorStepsCell)), j1 = System.Math.Min(N - 1, (int)((x + r + half) / GeneratorStepsCell));
            int i0 = System.Math.Max(0, (int)((z - r + half) / GeneratorStepsCell)), i1 = System.Math.Min(N - 1, (int)((z + r + half) / GeneratorStepsCell));
            for (int i = i0; i <= i1; i++) for (int j = j0; j <= j1; j++)
            {
                float cx = -half + (j + 0.5f) * GeneratorStepsCell - x, cz = -half + (i + 0.5f) * GeneratorStepsCell - z;
                if (cx * cx + cz * cz <= r * r && bl[i * N + j] < lv) bl[i * N + j] = lv;
            }
        }
        void Rect(float x0, float z0, float x1, float z1, byte lv)
        {
            int j0 = System.Math.Max(0, (int)((x0 + half) / GeneratorStepsCell)), j1 = System.Math.Min(N - 1, (int)((x1 + half) / GeneratorStepsCell));
            int i0 = System.Math.Max(0, (int)((z0 + half) / GeneratorStepsCell)), i1 = System.Math.Min(N - 1, (int)((z1 + half) / GeneratorStepsCell));
            for (int i = i0; i <= i1; i++) for (int j = j0; j <= j1; j++) if (bl[i * N + j] < lv) bl[i * N + j] = lv;
        }
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            string p = InstPath(ins);
            if (p == null || RtlIsDecor(p)) continue;
            if (p.IndexOf("/monument/", System.StringComparison.OrdinalIgnoreCase) >= 0 && BsMonBounds(p) is var bb && bb != null)
            {
                var xf = ins.Node.GlobalTransform; var e = bb.Value.e; var c = xf * bb.Value.c; var inv = xf.AffineInverse();
                float r = new Vector2(e.X, e.Z).Length() * Mathf.Max(xf.Basis.X.Length(), xf.Basis.Z.Length()) + 30f;
                int j0 = System.Math.Max(0, (int)((c.X - r + half) / GeneratorStepsCell)), j1 = System.Math.Min(N - 1, (int)((c.X + r + half) / GeneratorStepsCell));
                int i0 = System.Math.Max(0, (int)((-c.Z - r + half) / GeneratorStepsCell)), i1 = System.Math.Min(N - 1, (int)((-c.Z + r + half) / GeneratorStepsCell));
                for (int i = i0; i <= i1; i++) for (int j = j0; j <= j1; j++)   // the monument's bounds + 30 m (Godot local box)
                {
                    var l = inv * new Vector3(-half + (j + 0.5f) * GeneratorStepsCell, c.Y, -(-half + (i + 0.5f) * GeneratorStepsCell)) - bb.Value.c;
                    if (Mathf.Abs(l.X) <= e.X + 30f && Mathf.Abs(l.Z) <= e.Z + 30f) bl[i * N + j] = 2;
                }
                continue;
            }
            if (!InstanceAabb(ins, out var g) || g.Size.X > 1500f || g.Size.Z > 1500f) continue;
            bool small = g.Size.X < 12f && g.Size.Z < 12f;   // signs, poles, small props: only their own spot, soft
            float m = small ? 4f : 15f;
            Rect(g.Position.X - m, -g.End.Z - m, g.End.X + m, -g.Position.Z + m, small ? (byte)1 : (byte)2);
        }
        foreach (var pd in _world?.paths ?? new List<RustBuild.MapIO.PathData>())
        {
            string nm = pd?.name ?? "";
            if (pd?.nodes == null || nm.StartsWith("Powerline", System.StringComparison.OrdinalIgnoreCase)) continue;
            float r = pd.width * 0.5f + 8f;
            byte lv = nm.StartsWith("River", System.StringComparison.OrdinalIgnoreCase) ? (byte)2 : (byte)1;
            for (int k = 0; k + 1 < pd.nodes.Length; k++)
            {
                var a = new Vector2(pd.nodes[k].x, pd.nodes[k].z); var b2 = new Vector2(pd.nodes[k + 1].x, pd.nodes[k + 1].z);
                int steps = System.Math.Max(1, (int)(a.DistanceTo(b2) / (GeneratorStepsCell * 0.5f)));
                for (int s = 0; s <= steps; s++) { var q = a.Lerp(b2, s / (float)steps); Circle(q.X, q.Y, r, lv); }
            }
        }
        for (int i = 0; i < N; i++) for (int j = 0; j < N; j++)
        {
            float x = -half + (j + 0.5f) * GeneratorStepsCell, z = -half + (i + 0.5f) * GeneratorStepsCell;
            if (SampleTerrain(x, -z) < 3f || Mathf.Abs(x) > half - 60f || Mathf.Abs(z) > half - 60f || CaveEntranceGroundWetCell(x, z)) bl[i * N + j] = 2;   // gen28: lakes, swamps, rivers without paths
        }
        return bl;
    }

    /// <summary>Up to <paramref name="count"/> free rectangles (w × h m, centred, Unity x / z), flattest first, spaced apart.</summary>
    List<Vector2> GeneratorStepsFindSpots(float w, float h, int count, int seed, string kind)
    {
        var res = new List<Vector2>();
        var bl = GeneratorStepsBlocked(out int N);
        float half = _heightSize * 0.5f;
        var rng = new System.Random(seed);
        int hw = (int)Mathf.Ceil(w * 0.5f / GeneratorStepsCell), hh = (int)Mathf.Ceil(h * 0.5f / GeneratorStepsCell);
        var hgt = new float[N * N];
        for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) hgt[i * N + j] = SampleTerrain(-half + (j + 0.5f) * GeneratorStepsCell, -(-half + (i + 0.5f) * GeneratorStepsCell));
        int M = N + 1;
        for (int k = 0; k < count; k++)
        {
            // summed-area tables: hard / soft cells, height and height² → O(1) per candidate rectangle
            var sh = new int[M * M]; var ss = new int[M * M]; var sy = new double[M * M]; var sy2 = new double[M * M];
            for (int i = 0; i < N; i++)
                for (int j = 0; j < N; j++)
                {
                    int a = (i + 1) * M + j + 1, up = i * M + j + 1, lf = (i + 1) * M + j, ul = i * M + j;
                    byte b = bl[i * N + j]; double y = hgt[i * N + j];
                    sh[a] = sh[up] + sh[lf] - sh[ul] + (b == 2 ? 1 : 0); ss[a] = ss[up] + ss[lf] - ss[ul] + (b == 1 ? 1 : 0);
                    sy[a] = sy[up] + sy[lf] - sy[ul] + y; sy2[a] = sy2[up] + sy2[lf] - sy2[ul] + y * y;
                }
            float bestScore = float.MaxValue; int bi = -1, bj = -1;
            int cnt = (2 * hh + 1) * (2 * hw + 1);
            for (int i = hh; i < N - hh; i++)
                for (int j = hw; j < N - hw; j++)
                {
                    int r0 = i - hh, r1 = i + hh + 1, c0 = j - hw, c1 = j + hw + 1;
                    int hard = sh[r1 * M + c1] - sh[r0 * M + c1] - sh[r1 * M + c0] + sh[r0 * M + c0];
                    if (hard > 0) continue;
                    int soft = ss[r1 * M + c1] - ss[r0 * M + c1] - ss[r1 * M + c0] + ss[r0 * M + c0];
                    if (soft > cnt * 0.15f) continue;
                    double sum = sy[r1 * M + c1] - sy[r0 * M + c1] - sy[r1 * M + c0] + sy[r0 * M + c0], sum2 = sy2[r1 * M + c1] - sy2[r0 * M + c1] - sy2[r1 * M + c0] + sy2[r0 * M + c0];
                    float sd = (float)System.Math.Sqrt(System.Math.Max(0, sum2 / cnt - (sum / cnt) * (sum / cnt))) + 30f * soft / cnt + (float)rng.NextDouble() * 0.2f;
                    if (sd < bestScore) { bestScore = sd; bi = i; bj = j; }
                }
            if (bi < 0) break;
            var c = new Vector2(-half + (bj + 0.5f) * GeneratorStepsCell, -half + (bi + 0.5f) * GeneratorStepsCell);
            res.Add(c);
            for (int di = -hh - 4; di <= hh + 4; di++) for (int dj = -hw - 4; dj <= hw + 4; dj++)   // + 32 m between them
            {
                int ii = bi + di, jj = bj + dj;
                if (ii >= 0 && jj >= 0 && ii < N && jj < N) bl[ii * N + jj] = 2;
            }
            GD.Print($"[gensteps] {kind} spot {k + 1}: ({c.X:0}, {c.Y:0}) score {bestScore:0.0}");
        }
        return res;
    }


    uint GeneratorStepsSeed => uint.TryParse(GenS("map.seed"), out var s) && s != 0 ? s : 1u;

    async Task<string> GeneratorStepsCavesAsync()
    {
        if (world == null || bundles == null) return "caves: no map";
        if (_cvWin == null) CvLoadCfg();
        int count = System.Math.Clamp(GeneratorStepsInt("x26.caves.count", 2), 1, 20), cells = System.Math.Clamp(GeneratorStepsInt("x26.caves.size", 8), 3, 30);
        float span = cells * CvCell + 40f;
        var spots = GeneratorStepsFindSpots(span, span, count + ManholeClearanceExtraSpots(count), (int)(GeneratorStepsSeed * 31 + 7), "cave");   // clear50: spare spots
        int built = 0; var notes = new List<string>();
        for (int k = 0; k < spots.Count && built < count; k++)
        {
            var s = _cv.Clone(); s.W = s.H = cells; s.X = spots[k].X; s.Z = spots[k].Y; s.Seed = (int)((GeneratorStepsSeed + 101u * (uint)k) % 999999u);
            string r = await CvBuild(s, true);
            if (r.StartsWith("placed")) { built++; GeneratorStepsPlaced.Add(("cave", s.X, s.Z, span, span)); } else notes.Add(r);
        }
        return $"caves: {built} of {count} built" + (spots.Count < count ? $" ({count - spots.Count} found no free spot)" : "") + (notes.Count > 0 ? "; " + notes[0] : "");
    }

    async Task<string> GeneratorStepsDungeonsAsync()
    {
        if (world == null || bundles == null) return "dungeons: no map";
        if (_dgWin == null) DgLoadCfg();
        int count = System.Math.Clamp(GeneratorStepsInt("x26.dungeons.count", 1), 1, 10), cells = System.Math.Clamp(GeneratorStepsInt("x26.dungeons.size", 24), 4, 120), set = System.Math.Clamp(GeneratorStepsInt("x26.dungeons.set", 2), 0, 2);
        float span = cells * DgSpacing(set) + (set == 2 ? 80f : 30f);
        var spots = GeneratorStepsFindSpots(span, span, count + ManholeClearanceExtraSpots(count), (int)(GeneratorStepsSeed * 17 + 3), "dungeon");   // clear50: spare spots
        for (int tries = 0; spots.Count < count && tries < 2 && cells > 8; tries++)   // gen35: no free spot that big: smaller dungeons
        {
            cells = System.Math.Max(8, cells * 3 / 4); span = cells * DgSpacing(set) + (set == 2 ? 80f : 30f);
            spots = GeneratorStepsFindSpots(span, span, count + ManholeClearanceExtraSpots(count), (int)(GeneratorStepsSeed * 17 + 3), "dungeon");
        }
        int built = 0; var notes = new List<string>();
        for (int k = 0; k < spots.Count && built < count; k++)
        {
            var s = _dg.Clone(); s.Set = set; s.W = s.H = cells; s.X = spots[k].X; s.Z = spots[k].Y; s.Seed = (int)((GeneratorStepsSeed + 211u * (uint)k) % 999999u);
            if (s.HeightAbsolute) { s.HeightAbsolute = false; s.Height = 0f; }   // the window's absolute height belongs to its own spot
            string r = await ManholeClearanceProcDg(s);   // clear50: DgBuild; a sewer whose ladders find no clear spot moves to the next spot
            if (r.StartsWith("placed")) { built++; GeneratorStepsPlaced.Add((GeneratorStepsDgSets[set], s.X, s.Z, span, span)); } else notes.Add(r);
        }
        return $"{GeneratorStepsDgSets[set].ToLowerInvariant()}: {built} of {count} built" + (spots.Count < count ? $" ({count - spots.Count} found no free spot)" : "") + (notes.Count > 0 ? "; " + notes[0] : "");
    }
}

public partial class Main
{
    // "every monument" result of the last generator run (RustWorldGen EveryMonumentLog), once per run
    int _generatorStepsEveryShown = -1;
    string GeneratorStepsEveryNote()
    {
        string more = GeneratorStepsMoreNote();
        string every = GeneratorStepsEveryNoteCore();
        return more.Length == 0 ? every : every.Length == 0 ? more : every + " | " + more;
    }

    // More fishing villages / More stables (RustWorldGen PlaceMonuments.More.cs), once per run
    int _generatorStepsMoreShown = -1;
    string GeneratorStepsMoreNote()
    {
        if (!GenBool("mon.more.fishing") && !GenBool("mon.more.stables")) return "";
        var lines = WGen.MoreMonumentsLog.LastLines;
        int h = lines.Count == 0 ? 0 : string.Join("|", lines).GetHashCode();
        if (h == _generatorStepsMoreShown || lines.Count == 0) return "";
        _generatorStepsMoreShown = h;
        foreach (var l in lines) GD.Print("[more] " + l);
        return "more monuments: " + string.Join("; ", lines);
    }

    string GeneratorStepsEveryNoteCore()
    {
        if (!GenBool("mon.every")) return "";
        var lines = WGen.EveryMonumentLog.LastLines;
        int h = lines.Count == 0 ? 0 : string.Join("\n", lines).GetHashCode();
        if (h == _generatorStepsEveryShown) return "";
        _generatorStepsEveryShown = h;
        if (lines.Count == 0) return "every monument: all types were placed by the generator";
        var flat = lines.Where(l => l.Contains("FLATTENED")).Select(l => l.Substring(0, l.IndexOf(':'))).ToList();
        var relaxed = lines.Count(l => l.Contains("spacing relaxed"));
        var left = lines.Where(l => l.Contains("left out")).Select(l => l.Substring(0, l.IndexOf(':'))).ToList();
        foreach (var l in lines) GD.Print("[every] " + l);
        string s = $"every monument: {relaxed} placed with relaxed spacing, {flat.Count} needed flattening" + (flat.Count > 0 ? $" ({string.Join(", ", flat)})" : "") + (left.Count > 0 ? $", {left.Count} left out ({string.Join(", ", left)})" : "");
        if (flat.Count > 0) Notify("Every monument: flattened ground for " + string.Join(", ", flat));
        return s;
    }
}
