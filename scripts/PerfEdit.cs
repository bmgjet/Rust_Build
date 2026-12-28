using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Editor interaction profiler (batch 9 perfedit). DebugPerfEdit(genSize, genSeed, savePath, frames, count, phases) → "started";
// poll DebugPerfEditResult(). genSize > 0 first generates a procedural map (fixed seed) and saves a copy to savePath.
// phases (comma list): idle (frames at an editing view: none / one / `count` / all selected, hierarchy + library open:
// node-processing ms per frame from the frame start to a last-priority ticker, main-thread bytes per frame), ticks (each
// per-frame tick called `frames` times: avg / max µs + bytes per call), ops (select all / type / box, move / rotate /
// duplicate / delete / copy+paste of `count` with undo/redo, hierarchy, library search, inspector, minimap: ms of the call,
// ms of the next 3 frames, MB allocated), brush (sculpt + paint strokes of `frames` frames, commit, undo).
public partial class Main
{
    string _peResult = "";
    readonly List<(double proc, long bytes, double wall, double main)> _peFrames = new();
    bool _peRec; long _peLastBytes; double _peLastEnd, _peStart, _pePre, _pePost;
    ServerSpawnsTicker _peEnd, _pePreT, _pePostT;
    static readonly System.Diagnostics.Stopwatch _peSw = System.Diagnostics.Stopwatch.StartNew();


    void PeFrame() => _peStart = _peSw.Elapsed.TotalMilliseconds;   // SceneTree process_frame: before any node's _Process
    void PeFrameEnd()   // last-priority node: after every _Process of this frame
    {
        if (!_peRec) return;
        long b = System.GC.GetAllocatedBytesForCurrentThread(); double now = _peSw.Elapsed.TotalMilliseconds;
        _peFrames.Add((now - _peStart, b - _peLastBytes, now - _peLastEnd, _pePost - _pePre));
        _peLastBytes = b; _peLastEnd = now;
    }
    void PeRecStart() { _peFrames.Clear(); _peLastBytes = System.GC.GetAllocatedBytesForCurrentThread(); _peLastEnd = _peSw.Elapsed.TotalMilliseconds; _peRec = true; }

    static string PeStats(List<(double proc, long bytes, double wall, double main)> f)
    {
        if (f.Count == 0) return "no frames";
        var p = f.Select(x => x.proc).OrderBy(x => x).ToList();
        var b = f.Select(x => (double)x.bytes).OrderBy(x => x).ToList();
        return $"main avg={f.Average(x => x.main):0.00} proc avg={p.Average():0.00} p50={p[p.Count / 2]:0.00} p99={p[(int)(p.Count * 0.99)]:0.00} max={p[^1]:0.0} ms, alloc avg={b.Average() / 1024.0:0.0} p50={b[b.Count / 2] / 1024.0:0.0} KB/frame, wall avg={f.Average(x => x.wall):0.0} max={f.Max(x => x.wall):0} ms";
    }

    async Task<string> PeIdle(string name, int frames)
    {
        await LvFrames(20);
        PeRecStart(); await LvFrames(frames + 1); _peRec = false;
        return $"{name}: " + PeStats(_peFrames.Skip(1).ToList());
    }

    string PeTicks(int n)
    {
        var res = new List<(string, double, double, double)>();
        float dt = 1f / 60f;
        void T(string name, System.Action a)
        {
            a();
            long b0 = System.GC.GetAllocatedBytesForCurrentThread(); double mx = 0, tot = 0;
            for (int i = 0; i < n; i++) { long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); a(); double us = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1e6 / System.Diagnostics.Stopwatch.Frequency; tot += us; mx = System.Math.Max(mx, us); }
            res.Add((name, tot / n, mx, (System.GC.GetAllocatedBytesForCurrentThread() - b0) / (double)n));
        }
        T("DrainNormalDecodes", DrainNormalDecodes); T("ZipTick", ZipTick); T("PathEdTick", PathEdTick); T("CoopTick", CoopTick);
        T("WaterViewsTick", WaterViewsTick); T("TickTerrainStrokes", () => TickTerrainStrokes(dt)); T("UpdateTerrainPanels", UpdateTerrainPanels);
        T("SelTools2Tick", SelectionToolsTick); T("IOEditTick", () => IOEditTick(dt)); T("EntTick", EntTick); T("PftGhostTick", PftGhostTick);
        T("FxTick", () => FxTick(dt)); T("EnvFxTick", () => EnvFxTick(dt)); T("BpTick", () => BpTick()); T("UiPassTick", () => UiStartAndCameraTick(dt));
        T("PerfTick", () => PerfTick(dt)); T("MapExtTick", () => MapExtTick(dt)); T("SimTick", () => SimTick(dt));
        T("UpdateCompass", UpdateCompass); T("UpdateBrushCursor", UpdateBrushCursor); T("UpdateGhost", UpdateGhost); T("UpdateCustomGhost", UpdateCustomGhost);
        T("LibTick", LibTick); T("UpdateCoord", UpdateCoord); T("UpdateMinimap", UpdateMinimap); T("UpdateToolbar", UpdateToolbar);
        T("UpdateGizmo", UpdateGizmo); T("UpdateTransformGizmo", UpdateTransformGizmo); T("UiPolishTick", UiFloatingPanelsTick); T("HudKeysText", () => HudKeysText());
        if (_monTickHooked) T("MonumentMapTick", MonumentMapTick);
        T("NoticeTick", () => NoticeTick(dt)); T("SelOutlineTick", SelOutlineTick);
        double tot = res.Sum(r => r.Item2), totB = res.Sum(r => r.Item4);
        return $"ticks total={tot:0} µs {totB / 1024.0:0.0} KB/frame | " + string.Join(" ", res.OrderByDescending(r => r.Item2).Where(r => r.Item2 >= 5 || r.Item3 >= 200 || r.Item4 >= 256).Select(r => $"{r.Item1}={r.Item2:0}µs(max {r.Item3:0})/{r.Item4:0}B"));
    }

    string _peMap;
    async Task<string> PeOp(string name, System.Action a, int after = 3)
    {
        await LvFrames(2);
        if (_peMap != null && MapFile != _peMap) throw new System.Exception("the open map changed during the run");
        long b0 = System.GC.GetAllocatedBytesForCurrentThread();
        double t0 = _peSw.Elapsed.TotalMilliseconds;
        a();
        double t1 = _peSw.Elapsed.TotalMilliseconds;
        long b1 = System.GC.GetAllocatedBytesForCurrentThread();
        var fr = new List<double>(); double last = t1;
        for (int i = 0; i < after; i++) { await LvFrames(1); double now = _peSw.Elapsed.TotalMilliseconds; fr.Add(now - last); last = now; }
        string s = $"{name}={t1 - t0:0.0}ms (+{string.Join("/", fr.Select(x => x.ToString("0")))}) {(b1 - b0) / 1048576.0:0.0}MB";
        GD.Print("[perfedit] " + s);
        return s;
    }

    List<Inst> PeLive() => instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && !SelBlocked(i) && !EntProxySet.Contains(i)).ToList();

    void PeSelect(List<Inst> l) { l.RemoveAll(i => !InstAlive(i)); _selection.Clear(); _selection.AddRange(l); SetPrimaryBox(l.Count > 0 ? l[0] : null); }
    bool PeBig(Inst i) { int n = 0; var st = new Stack<Node>(); st.Push(i.Node); while (st.Count > 0 && n <= 40) { var x = st.Pop(); n++; foreach (var c in x.GetChildren()) st.Push(c); } return n > 40; }

    void PeOverview()
    {
        float h = _heightSize > 0 ? _heightSize : 2000f;
        LvLookAt(new Vector3(0, 0, 0), new Vector3(0, h * 0.55f, h * 0.35f));
    }

    // Typical editing view: 60 m above the ground near the map centre, looking ~30° down.
    Vector3 _peEditAt;
    void PeEditView()
    {
        var c = _peEditAt; float y = SampleTerrain(c.X, c.Z);
        LvLookAt(new Vector3(c.X, y, c.Z), new Vector3(c.X, y + 60f, c.Z + 100f));
    }

    async Task PeRun(int genSize, int genSeed, string savePath, int frames, int count, string phases)
    {
        var lines = new List<string>();
        var ph = new HashSet<string>(phases.Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries));
        GetTree().ProcessFrame += PeFrame;
        _peEnd = new ServerSpawnsTicker { Name = "PerfEditEnd", ProcessPriority = int.MaxValue, OnTick = _ => PeFrameEnd() };
        AddChild(_peEnd);
        // first node processed / right after Main._Process (first child of Main, same priority): "main" = Main._Process (+ the bridge)
        _pePreT = new ServerSpawnsTicker { Name = "PerfEditPre", ProcessPriority = int.MinValue, OnTick = _ => _pePre = _peSw.Elapsed.TotalMilliseconds };
        AddChild(_pePreT);
        _pePostT = new ServerSpawnsTicker { Name = "PerfEditPost", OnTick = _ => _pePost = _peSw.Elapsed.TotalMilliseconds };
        AddChild(_pePostT); MoveChild(_pePostT, 0);
        _peMap = null;
        double cap0 = _memCapGb;
        if (MemCapGb < 28) _memCapGb = 28;   // the shared-prefs RAM cap must not unload caches while measuring
        try
        {
            if (genSize > 0)
            {
                if (_genValues.Count == 0) LoadGenSettings();
                _genValues["map.size"] = genSize.ToString(); _genValues["map.seed"] = genSeed.ToString();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await RunProcGen();
                for (int k = 0; k < 5; k++) await LvFrames(1);
                for (int k = 0; k < 20000 && (MapLoading || BusyActive); k++) await LvFrames(1);
                await LvFrames(30);
                lines.Add($"gen {genSize}/{genSeed}: {instances.Count} prefabs in {sw.Elapsed.TotalSeconds:0} s");
                if (!string.IsNullOrEmpty(savePath)) { System.IO.File.Copy(MapFile, savePath, true); lines.Add("copied to " + savePath); }
            }
            if (world == null) { _peResult = "fail: no map"; return; }
            for (int k = 0; k < 20000 && (MapLoading || BusyActive); k++) await LvFrames(1);
            var live = PeLive(); _peMap = MapFile;
            lines.Add($"map={System.IO.Path.GetFileName(MapFile)} size={_heightSize} live={live.Count} frames={frames} count={count}");
            var rnd = new System.Random(5);
            var some = live.Where(i => !PeBig(i)).OrderBy(_ => rnd.Next()).Take(count).ToList();   // props / rocks / trees: no monuments
            var bigType = live.GroupBy(i => PathOf(i)).OrderByDescending(g => g.Count()).First();
            var mid = live.Where(i => i.Node.GlobalPosition.Y > 8f).OrderBy(i => i.Node.GlobalPosition.LengthSquared()).FirstOrDefault();
            _peEditAt = mid != null ? mid.Node.GlobalPosition : Vector3.Zero;
            PeEditView(); Select(null);
            if (ph.Contains("idle"))
            {
                for (int k = 0; k < 600 && (_igWarmIx < instances.Count || _perfSliceQ.Count > 0); k++) await LvFrames(1);   // idle-frame cache warm-up done
                lines.Add(await PeIdle("idle none", frames));
                Select(some[0]); lines.Add(await PeIdle("idle 1 sel", frames));
                PeSelect(some); lines.Add(await PeIdle($"idle {some.Count} sel", frames));
                PeSelect(live); lines.Add(await PeIdle($"idle all {live.Count} sel", frames));
                Select(null);
                if (_hier == null) BuildHierarchy();
                bool hv = _hier.Visible; _hier.Visible = true; RefreshHierarchy(_hierSearch?.Text);
                lines.Add(await PeIdle("idle hierarchy open", frames)); _hier.Visible = hv;
                if (_browser != null) { bool bv = _browser.Visible; _browser.Visible = true; lines.Add(await PeIdle("idle library open", frames)); _browser.Visible = bv; }
            }
            if (ph.Contains("ticks"))
            {
                Select(null); await LvFrames(3); lines.Add("none: " + PeTicks(frames));
                Select(some[0]); await LvFrames(3); lines.Add("1 sel: " + PeTicks(frames));
                PeSelect(some); await LvFrames(3); lines.Add($"{some.Count} sel: " + PeTicks(frames));
                Select(null);
            }
            if (ph.Contains("ops"))
            {
                var ops = new List<string>();
                Select(null);
                ops.Add(await PeOp("selectAll", () => SelectAllInstances()));
                Select(bigType.First());
                ops.Add(await PeOp($"selectType[{bigType.Count()}]", SelectAllOfType));
                Select(null);
                PeOverview(); await LvFrames(3);
                var vs = GetViewport().GetVisibleRect().Size;
                ops.Add(await PeOp("boxSelectScreen", () => MarqueeSelect(new Vector2(2, 40), vs - new Vector2(2, 2), false)));
                ops.Add($"boxed={_selection.Count}");
                if (_mqPanel != null) _mqPanel.Visible = false;
                Select(null); PeEditView(); await LvFrames(3);
                PeSelect(some);
                ops.Add(await PeOp($"nudge{some.Count}", () => NudgeSelected(new Vector3(1, 0, 0))));
                ops.Add(await PeOp($"rotate{some.Count}", () => RotateSelected(15f)));
                ops.Add(await PeOp("undoRotate", Undo));
                ops.Add(await PeOp("undoNudge", Undo));
                ops.Add(await PeOp("redoNudge", Redo));
                ops.Add(await PeOp("undoNudge2", Undo));
                PeSelect(some);
                ops.Add(await PeOp($"duplicate{some.Count}", DuplicateSelected));
                ops.Add(await PeOp("undoDuplicate", Undo));
                ops.Add(await PeOp("redoDuplicate", Redo));
                ops.Add(await PeOp("undoDuplicate2", Undo));
                PeSelect(some);
                ops.Add(await PeOp($"delete{some.Count}", DeleteSelected));
                ops.Add(await PeOp("undoDelete", Undo));
                ops.Add(await PeOp("redoDelete", Redo));
                ops.Add(await PeOp("undoDelete2", Undo));
                PeSelect(some);
                ops.Add(await PeOp($"copy{some.Count}", CopySelected));
                ops.Add(await PeOp("paste", () => PasteClipboard(vs * 0.5f)));
                ops.Add(await PeOp("undoPaste", Undo));
                Select(null);
                if (_hier == null) BuildHierarchy();
                bool hv = _hier.Visible; _hier.Visible = true;
                ops.Add(await PeOp("hierRefresh", () => RefreshHierarchy("")));
                ops.Add(await PeOp("hierFilter", () => RefreshHierarchy("rock")));
                ops.Add(await PeOp("hierClickType", () => HierActivateRowFor(bigType.Key)));
                RefreshHierarchy(""); _hier.Visible = hv; Select(null);
                if (_tree != null)
                {
                    bool bv = _browser.Visible; _browser.Visible = true;
                    foreach (var q in new[] { "", "r", "ro", "roc", "rock", "rock cliff", "" })
                        ops.Add(await PeOp($"lib'{q}'", () => RebuildPrefabTree(q)));
                    _browser.Visible = bv;
                }
                var mon = live.Where(i => (PathOf(i) ?? "").Contains("monument")).OrderByDescending(i => i.Node.GetChildCount()).FirstOrDefault() ?? some[0];
                ops.Add(await PeOp("selectMonument", () => Select(mon)));
                ops.Add(await PeOp("inspPopulate", PopulateInspectorFields));
                Select(null);
                ops.Add(await PeOp("minimapBuild", BuildMinimap));
                ops.Add(await PeOp("wiresRebuild", () => RebuildPowerWires(true)));
                lines.Add("ops: " + string.Join(" ", ops));
                PeEditView();
            }
            if (ph.Contains("brush"))
            {
                var c = new Vector2(_peEditAt.X + 30f, _peEditAt.Z + 30f);
                float y = SampleTerrain(c.X, c.Y);
                LvLookAt(new Vector3(c.X, y, c.Y), new Vector3(c.X, y + 250f, c.Y + 150f));
                Select(null); await LvFrames(5);
                var sp = GetViewport().GetVisibleRect().Size * 0.5f;
                foreach (int mode in new[] { 0, 1 })
                {
                    if (mode == 0) { _sculptMode = true; _paintMode = false; _sculptOp = 0; _sculptRadius = 40f; _sculptStrength = 30f; }
                    else { _sculptMode = false; _paintMode = true; _paintLayerType = 0; _paintLayer = 3; _paintRadius = 40f; _paintOpacity = 0.5f; _paintTool = 0; _paintReplace = false; }
                    await LvFrames(5);
                    LvMove(sp, sp);
                    LvBtn(sp, MouseButton.Left, true);
                    PeRecStart();
                    var prev = sp;
                    for (int k = 0; k < frames; k++) { var p = sp + new Vector2(Mathf.Sin(k * 0.1f) * 120f, Mathf.Cos(k * 0.13f) * 60f); LvMove(p, prev); prev = p; await LvFrames(1); }
                    _peRec = false;
                    var f = _peFrames.Skip(1).ToList();
                    double t0 = _peSw.Elapsed.TotalMilliseconds;
                    LvBtn(prev, MouseButton.Left, false);
                    double commit = _peSw.Elapsed.TotalMilliseconds - t0;
                    string nm = mode == 0 ? "sculpt" : "paint";
                    lines.Add($"{nm} stroke {f.Count} frames: {PeStats(f)}; commit={commit:0.0} ms");
                    lines.Add(await PeOp($"undo{nm}", Undo));
                    _sculptMode = false; _paintMode = false; _sculpting = false; _painting = false;
                    await LvFrames(3);
                }
                PeEditView();
            }
            if (ph.Contains("verify")) lines.Add(await PeVerify(some));
            if (ph.Contains("memcap"))
            {
                // over the cap: the first pass unloads what it can, then nothing is left; unload passes and frame stalls in 120 s
                PeEditView(); Select(null); await LvFrames(10);
                long priv = await Task.Run(MemPrivateBytes);
                _memCapGb = priv / 1073741824.0 - 1.0;
                int p0 = _mcPasses; double t0 = _peSw.Elapsed.TotalSeconds;
                PeRecStart();
                while (_peSw.Elapsed.TotalSeconds - t0 < 120) await LvFrames(1);
                _peRec = false;
                while (_memEvicting) await LvFrames(1);
                _memCapGb = 28;
                lines.Add($"memcap: cap {priv / 1073741824.0 - 1.0:0.0} GB under use for 120 s: {_mcPasses - p0} unload passes, {PeStats(_peFrames.Skip(1).ToList())}");
            }
            _peResult = "ok " + string.Join("\n", lines);
        }
        catch (System.Exception ex) { _peResult = "fail: " + ex + "\n" + string.Join("\n", lines); }
        finally { _memCapGb = cap0; _peRec = false; GetTree().ProcessFrame -= PeFrame; foreach (var t in new[] { _peEnd, _pePreT, _pePostT }) if (IsInstanceValid(t)) t.QueueFree(); _peEnd = _pePreT = _pePostT = null; }
        GD.Print("[perfedit] " + _peResult.Replace("\n", " | "));
    }

    // ---- optimisations ----

    // FxTick: the effect selection roots were rebuilt into a new list and compared every frame (O(selection) garbage per frame).
    readonly HashSet<Node> _fxSelSet = new();
    bool FxSelChanged()
    {
        int k = 0, n = _fxSelRoots.Count;
        if (_selection.Count > 0) { foreach (var i in _selection) if (InstAlive(i)) { if (k >= n || _fxSelRoots[k] != i.Node) return true; k++; } }
        else if (InstAlive(_selected)) { if (n == 0 || _fxSelRoots[0] != _selected.Node) return true; k = 1; }
        foreach (var r in _ioFxRoots) { if (k >= n || _fxSelRoots[k] != r) return true; k++; }   // IOSim.cs: running IO entities
        return k != n;
    }
    void FxSelRebuild()
    {
        _fxSelRoots.Clear();
        _fxUnderWas.Clear(); _fxUnderWas.AddRange(_fxUnderRoots); _fxUnderRoots.Clear();
        if (_selection.Count > 0) { foreach (var i in _selection) if (InstAlive(i)) _fxSelRoots.Add(i.Node); }
        else if (InstAlive(_selected)) _fxSelRoots.Add(_selected.Node);
        _fxSelRoots.AddRange(_ioFxRoots);
        if (_fxTestRoot != null && GodotObject.IsInstanceValid(_fxTestRoot)) _fxSelRoots.Add(_fxTestRoot);   // FxTester.cs
        _fxSelSet.Clear(); foreach (var r in _fxSelRoots) _fxSelSet.Add(r);
        _fxUnderRoots.AddRange(_fxSelRoots);
        if (!_fxUnderRoots.SequenceEqual(_fxUnderWas)) _fxUnder.Clear();
    }
    // Which markers are under the selection, kept while the selection stays: a map has tens of thousands of effect and sound
    // markers, and starting a group's effects a few per frame asked for every one of them again each time.
    readonly Dictionary<Node3D, bool> _fxUnder = new(ReferenceEqualityComparer.Instance);
    readonly List<Node3D> _fxUnderRoots = new(), _fxUnderWas = new();
    // Same answer as "some root is n or an ancestor of n": walk n's parents once instead of one IsAncestorOf per root
    // (every effect / sound marker × every selected prefab on each selection change: select-all froze for seconds).
    bool FxUnderSelSet(Node3D n)
    {
        if (_fxSelSet.Count != _fxSelRoots.Count) { _fxSelSet.Clear(); foreach (var r in _fxSelRoots) _fxSelSet.Add(r); }
        for (Node p = n; p != null; p = p.GetParent()) if (_fxSelSet.Contains(p)) return true;
        return false;
    }

    // PlaceOp undo (duplicate / paste of thousands): the instance and its path were removed with front-to-back scans of the
    // whole list; the newest entries are at the end. _newPlacements is only counted, so which equal path goes doesn't matter.
    void PlaceUndoRemove(Inst ins)
    {
        int k = instances.LastIndexOf(ins); if (k >= 0) instances.RemoveAt(k);
        k = _newPlacements.LastIndexOf(ins.NewPath); if (k >= 0) _newPlacements.RemoveAt(k);
    }

    // MemCap: over the cap with nothing left to unload, every 2 s monitor tick ran another full pass (aggressive compacting
    // GCs: 7-14 s, main thread stalled) and showed the same "0.0 GB freed" notice. After a pass that freed < 256 MB the next
    // one waits until the process grew by 512 MB or the cap changed.
    long _mcHoldAt; long _mcHoldCap;
    bool MemCapRetryOk(long priv, long cap) => _mcHoldAt == 0 || cap != _mcHoldCap || priv > _mcHoldAt + (512L << 20);
    int _mcPasses;
    void MemCapPassDone(long before, long now, long cap) { _mcPasses++; _mcHoldAt = before - now < (256L << 20) ? now : 0; _mcHoldCap = cap; }

    // Transform gizmo: the pivot (mean of the selected positions) was recomputed every frame — 2 interop calls per selected
    // prefab plus a LINQ list (~1 ms and 40 KB per frame with 5000 selected). Large selections reuse it until the selection,
    // the undo state or the primary changes, while a body drag runs, or 0.25 s passed (moves from co-op peers).
    Vector3 _pvCache; int _pvN = -1, _pvUndo, _pvUndoN; Inst _pvA, _pvB, _pvSel; double _pvAt;
    Vector3 SelectionPivotCached()
    {
        int n = _selection.Count;
        if (n <= 256 || _dragging) { _pvN = -1; return SelectionPivot(); }
        double now = _peSw.Elapsed.TotalSeconds;
        if (n != _pvN || _selection[0] != _pvA || _selection[n - 1] != _pvB || _selected != _pvSel || _undoTop != _pvUndo || _undoStack.Count != _pvUndoN || now - _pvAt > 0.25)
        {
            _pvCache = SelectionPivot();
            _pvN = n; _pvA = _selection[0]; _pvB = _selection[n - 1]; _pvSel = _selected; _pvUndo = _undoTop; _pvUndoN = _undoStack.Count; _pvAt = now;
        }
        return _pvCache;
    }

    // SelCache hover pre-build: every 0.1 s the mouse ray was tested against every prefab's box (10k boxes ~ 1 ms) even with
    // the mouse and camera still; the two nearest prefabs were already queued.
    Vector3 _shO, _shD; int _shN = -1;
    bool SelHoverSame(Vector3 o, Vector3 d)
    {
        if (o == _shO && d == _shD && _instGeo.Count == _shN) return true;
        _shO = o; _shD = d; _shN = _instGeo.Count;
        return false;
    }

    // Power line wires / zip line cables: ~1M SurfaceTool.SetNormal/AddVertex interop calls for 1144 spans (1.1 s hitch after
    // any edit that moved a pole); the same non-indexed vertex + normal arrays are now filled in C# and uploaded once.
    sealed class TubeBuf
    {
        readonly List<Vector3> _v = new(), _n = new(); Vector3 _cur;
        public void Begin(Godot.Mesh.PrimitiveType t) { }   // triangles only
        public void SetNormal(Vector3 n) => _cur = n;
        public void AddVertex(Vector3 v) { _v.Add(v); _n.Add(_cur); }
        public ArrayMesh Commit()
        {
            var am = new ArrayMesh();
            if (_v.Count == 0) return am;
            var arr = new Godot.Collections.Array(); arr.Resize((int)Godot.Mesh.ArrayType.Max);
            arr[(int)Godot.Mesh.ArrayType.Vertex] = _v.ToArray(); arr[(int)Godot.Mesh.ArrayType.Normal] = _n.ToArray();
            am.AddSurfaceFromArrays(Godot.Mesh.PrimitiveType.Triangles, arr);
            return am;
        }
    }

    // Each optimisation against the code it replaced (kept here as the reference).
    async Task<string> PeVerify(List<Inst> some)
    {
        var fails = new List<string>(); var info = new List<string>();
        // 1. effect playback roots: parent walk + set == "some root is n or an ancestor of n"
        foreach (var sel in new[] { some.Take(1).ToList(), some.Take(30).ToList(), some })
        {
            PeSelect(sel); await LvFrames(2);
            if (FxSelChanged()) fails.Add("fx roots not rebuilt");
            int bad = 0, under = 0, n = 0;
            var nodes = _fxMarkers.Select(m => m.Node).Concat(_fxSounds.Select(s => s.Node)).Where(x => GodotObject.IsInstanceValid(x)).ToList();
            nodes.AddRange(sel.Take(20).Select(i => i.Node));   // roots themselves
            foreach (var x in nodes)
            {
                bool want = false; foreach (var r in _fxSelRoots) if (GodotObject.IsInstanceValid(r) && (r == x || r.IsAncestorOf(x))) { want = true; break; }
                bool got = FxUnderSelection(x); n++; if (want) under++;
                if (got != want) bad++;
            }
            if (bad > 0) fails.Add($"fx under-selection {bad}/{n} differ (sel {sel.Count})");
            info.Add($"fx sel{sel.Count}: {n} nodes, {under} under");
        }
        // 2. gizmo pivot: cached == recomputed after selection change, nudge, undo, and 0.3 s after an untracked move
        PeSelect(some); await LvFrames(2);
        Vector3 Ref() => SelectionPivot();
        var steps = new List<(string, System.Action)> { ("select", () => { }), ("nudge", () => NudgeSelected(new Vector3(2, 0, 0))), ("undo", Undo) };
        foreach (var (nm, a) in steps)
        {
            a(); await LvFrames(1);
            if (!SelectionPivotCached().IsEqualApprox(Ref())) fails.Add("pivot after " + nm);
        }
        var mv = some[0].Node; var p0 = mv.GlobalPosition; mv.GlobalPosition = p0 + new Vector3(500, 0, 0);
        double t0 = _peSw.Elapsed.TotalSeconds; while (_peSw.Elapsed.TotalSeconds - t0 < 0.3) await LvFrames(1);
        if (!SelectionPivotCached().IsEqualApprox(Ref())) fails.Add("pivot after an untracked move + 0.3 s");
        mv.GlobalPosition = p0;
        // 3. duplicate + undo leaves instances / new-placement count exactly as before
        var small = some.Take(60).ToList(); var inst0 = instances.ToList(); int np0 = _newPlacements.Count;
        PeSelect(small); DuplicateSelected(); int added = instances.Count - inst0.Count; Undo(); await LvFrames(1);
        if (!instances.SequenceEqual(inst0) || _newPlacements.Count != np0) fails.Add($"duplicate+undo changed instances ({instances.Count} vs {inst0.Count}) or new count ({_newPlacements.Count} vs {np0})");
        info.Add($"dup+undo {added}");
        // 4. tube mesh: C# arrays == SurfaceTool
        var rnd = new System.Random(3); var tb = new TubeBuf(); var st = new SurfaceTool(); st.Begin(Godot.Mesh.PrimitiveType.Triangles);
        for (int k = 0; k < 40; k++)
        {
            var a = new Vector3(rnd.Next(-500, 500), rnd.Next(0, 60), rnd.Next(-500, 500)); var b = a + new Vector3(rnd.Next(-60, 60), rnd.Next(-5, 5), rnd.Next(-60, 60));
            var pts = WireSag(a, b); if (k == 7) pts.Insert(3, pts[3]);   // zero-length segment
            AddTube(tb, pts, 0.02f + k * 0.001f);
            AddTubeRef(st, pts, 0.02f + k * 0.001f);
        }
        var m1 = tb.Commit(); var m2 = st.Commit();
        var a1 = m1.SurfaceGetArrays(0); var a2 = m2.SurfaceGetArrays(0);
        var v1 = a1[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array(); var v2 = a2[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array();
        var n1 = a1[(int)Godot.Mesh.ArrayType.Normal].AsVector3Array(); var n2 = a2[(int)Godot.Mesh.ArrayType.Normal].AsVector3Array();
        if (!v1.SequenceEqual(v2) || !n1.SequenceEqual(n2) || m1.SurfaceGetFormat(0) != m2.SurfaceGetFormat(0) || m1.SurfaceGetPrimitiveType(0) != m2.SurfaceGetPrimitiveType(0))
            fails.Add($"tube mesh differs (verts {v1.Length}/{v2.Length}, format {m1.SurfaceGetFormat(0)}/{m2.SurfaceGetFormat(0)})");
        info.Add($"tube verts {v1.Length}");
        // 5. oil rig crate scan: same rigs as the old check order
        var oldRigs = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && i.Node.IsVisibleInTree() && RigInfoFor(InstPath(i)) != null).ToHashSet();
        var newRigs = instances.Where(i => InstAlive(i) && RigInfoFor(InstPath(i)) != null && i.Node.IsInsideTree() && i.Node.IsVisibleInTree()).ToHashSet();
        if (!oldRigs.SetEquals(newRigs)) fails.Add("rig scan differs");
        info.Add($"rigs {newRigs.Count}");
        // 6. hover pre-build skip: only an unchanged ray (and cache size) is skipped
        _shN = -1; var o = new Vector3(1, 2, 3); var d = Vector3.Down;
        bool s1 = SelHoverSame(o, d), s2 = SelHoverSame(o, d), s3 = SelHoverSame(o + Vector3.Right * 0.01f, d);
        if (s1 || !s2 || s3) fails.Add($"hover skip {s1}/{s2}/{s3}");
        // 7. RAM cap retry: held after a pass that freed little, resumes on +512 MB or a cap change
        long G = 1L << 30, hA = _mcHoldAt, hC = _mcHoldCap; int pc = _mcPasses;
        MemCapPassDone(14 * G, 14 * G - (100L << 20), 12 * G);
        bool r1 = MemCapRetryOk(14 * G, 12 * G), r2 = MemCapRetryOk(14 * G + (600L << 20), 12 * G), r3 = MemCapRetryOk(14 * G, 11 * G);
        MemCapPassDone(14 * G, 13 * G, 12 * G); bool r4 = MemCapRetryOk(14 * G, 12 * G);
        _mcHoldAt = hA; _mcHoldCap = hC; _mcPasses = pc;
        if (r1 || !r2 || !r3 || !r4) fails.Add($"memcap retry {r1}/{r2}/{r3}/{r4}");
        // 8. box selection filter rows: one pass == per-type scans
        if (_uiLayer != null)
        {
            foreach (float md in new[] { 0f, 150f })
            {
                OpenMarqueeFilter(some, new List<Inst>(), null); _mqMaxDist.Value = md; MqRefreshInfo();
                int badRows = 0;
                foreach (var kv in _mqTypeChk)
                {
                    var group = _mqCands.Where(i => InstAlive(i) && (PathOf(i) ?? "?") == kv.Key).ToList();
                    int inRange = group.Count(i => md <= 0f || MqDist(i) <= md);
                    string name = System.IO.Path.GetFileNameWithoutExtension(kv.Key);
                    if (kv.Value.Text != (md > 0f ? $"{name}   {inRange} / {group.Count}" : $"{name}   {group.Count}")) badRows++;
                }
                if (badRows > 0) fails.Add($"box filter rows {badRows}/{_mqTypeChk.Count} (max dist {md})");
                info.Add($"box rows {_mqTypeChk.Count}");
            }
            _mqMaxDist.Value = 0; _mqPanel.Visible = false;
        }
        // 9. terrain chunks: reused buffers / cached indices give the same mesh, also after a chunk of another size
        if (_chunks != null && _chunksX > 1)
        {
            int last = _chunksX - 1; while (last > 1 && _terrSamples - 1 - last * Chunk <= 0) last--;
            Godot.Collections.Array Arr(int cx, int cz) { RebuildChunk(cx, cz); return _chunks[cx, cz].Mesh.SurfaceGetArrays(0); }
            var c0 = Arr(0, 0); Arr(last, last); var c1 = Arr(0, 0);
            bool same = c0[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array().SequenceEqual(c1[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array())
                && c0[(int)Godot.Mesh.ArrayType.Color].AsColorArray().SequenceEqual(c1[(int)Godot.Mesh.ArrayType.Color].AsColorArray())
                && c0[(int)Godot.Mesh.ArrayType.Index].AsInt32Array().SequenceEqual(c1[(int)Godot.Mesh.ArrayType.Index].AsInt32Array());
            int nx = System.Math.Min(Chunk, _terrSamples - 1 - last * Chunk), nz = nx;
            var idx = ChunkIdx(nx, nz); bool idxOk = idx.Length == nx * nz * 6;
            for (int i = 0, q = 0; i < nz && idxOk; i++) for (int j = 0; j < nx; j++)
            {
                int ia = i * (nx + 1) + j, ib = ia + 1, ic = ia + nx + 1, id = ic + 1;
                if (idx[q++] != ia || idx[q++] != id || idx[q++] != ic || idx[q++] != ia || idx[q++] != ib || idx[q++] != id) { idxOk = false; break; }
            }
            if (!same || !idxOk) fails.Add($"terrain chunk same={same} idx={idxOk}");
            info.Add($"chunk {nx}");
        }
        Select(null);
        return (fails.Count == 0 ? "verify ok" : "verify FAIL " + string.Join("; ", fails)) + " (" + string.Join(", ", info) + ")";
    }

    // Ziplines.AddTube as it was (SurfaceTool), for the verifier.
    static void AddTubeRef(SurfaceTool st, List<Vector3> pts, float r)
    {
        const int sides = 6;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i]; var b = pts[i + 1];
            var d = (b - a); if (d.LengthSquared() < 1e-8f) continue; d = d.Normalized();
            var u = Mathf.Abs(d.Y) < 0.95f ? d.Cross(Vector3.Up).Normalized() : d.Cross(Vector3.Right).Normalized();
            var v = d.Cross(u);
            for (int s = 0; s < sides; s++)
            {
                float a0 = Mathf.Tau * s / sides, a1 = Mathf.Tau * (s + 1) / sides;
                var n0 = u * Mathf.Cos(a0) + v * Mathf.Sin(a0); var n1 = u * Mathf.Cos(a1) + v * Mathf.Sin(a1);
                st.SetNormal(n0); st.AddVertex(a + n0 * r); st.SetNormal(n0); st.AddVertex(b + n0 * r); st.SetNormal(n1); st.AddVertex(b + n1 * r);
                st.SetNormal(n0); st.AddVertex(a + n0 * r); st.SetNormal(n1); st.AddVertex(b + n1 * r); st.SetNormal(n1); st.AddVertex(a + n1 * r);
            }
        }
    }

    // Terrain chunk rebuild (every frame under the sculpt / paint brush): 4 vertex arrays + a 393k index array (~4.7 MB per
    // 256² chunk) were allocated per call and the index pattern recomputed; Godot copies the arrays when the mesh is built.
    readonly Dictionary<int, (Vector3[] v, Color[] c, Vector3[] n, Vector2[] uv)> _chunkBufs = new();
    readonly Dictionary<(int, int), int[]> _chunkIdx = new();
    void ChunkBufs(int vs, out Vector3[] verts, out Color[] cols, out Vector3[] norms, out Vector2[] uvs)
    {
        if (!_chunkBufs.TryGetValue(vs, out var b)) { if (_chunkBufs.Count > 8) _chunkBufs.Clear(); _chunkBufs[vs] = b = (new Vector3[vs], new Color[vs], new Vector3[vs], new Vector2[vs]); }
        (verts, cols, norms, uvs) = b;
    }
    int[] ChunkIdx(int nx, int nz)
    {
        if (_chunkIdx.TryGetValue((nx, nz), out var idx)) return idx;
        if (_chunkIdx.Count > 8) _chunkIdx.Clear();
        idx = new int[nx * nz * 6];
        int o = 0;
        for (int i = 0; i < nz; i++)
            for (int j = 0; j < nx; j++)
            {
                // Clockwise seen from above = Godot front face. The old a,c,d order faced down: with cull_disabled
                // Godot flips the normal of the back face it was drawing, so the terrain only ever got ambient light.
                int a = i * (nx + 1) + j, b = a + 1, c = a + nx + 1, d = c + 1;
                idx[o++] = a; idx[o++] = d; idx[o++] = c;
                idx[o++] = a; idx[o++] = b; idx[o++] = d;
            }
        return _chunkIdx[(nx, nz)] = idx;
    }

    void HierActivateRowFor(string path)
    {
        int ix = _hierFiltered.IndexOf(path);
        if (ix >= 0) HierActivateRow(ix);
    }
}
