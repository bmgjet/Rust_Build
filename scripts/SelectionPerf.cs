using Godot;
using System;
using System.Collections.Generic;

namespace RustBuild;

// Selection performance (with PickCache.cs):
//  - the "selected prefabs are never culled" re-ranging (PerfDrawDistances.cs) walks every mesh of the instance; for a harbor that
//    was 40–100 ms inside the select frame. It now runs from a queue, ~3 ms per frame, resumable inside an instance;
//  - the inspector component tree of a prefab path is built once and reused (16–44 ms cold per select).
public partial class Main
{
    sealed class PerfSlice { public Inst Ins; public Stack<Node> Todo; public bool Hide; public float CatMax, Floor; }
    readonly LinkedList<PerfSlice> _perfSliceQ = new();
    readonly Dictionary<Inst, LinkedListNode<PerfSlice>> _perfSliceOf = new();
    const double PerfSliceMs = 3.0;

    void PerfSliceEnqueue(Inst ins)
    {
        if (ins == null) return;
        if (_perfSliceOf.TryGetValue(ins, out var ln)) { ln.Value.Todo = null; return; }   // restart with the new boost state
        _perfSliceOf[ins] = _perfSliceQ.AddLast(new PerfSlice { Ins = ins });
    }

    void PerfSliceFlush() => PerfSliceRunFor(double.MaxValue);
    void PerfSliceRun() { if (_perfSliceQ.Count > 0) PerfSliceRunFor(PerfSliceMs); else InstGeoWarm(); SelCacheTick(); }   // SelCache.cs

    // Idle frames build the picking cache (PickCache.cs) ahead of the first click: ~2 ms per frame, more of a long frame.
    int _igWarmIx;
    void InstGeoWarm()
    {
        if (_igWarmIx >= instances.Count) return;
        double ms = Math.Clamp(GetProcessDeltaTime() * 60.0, 2.0, 15.0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (_igWarmIx < instances.Count && sw.Elapsed.TotalMilliseconds < ms)
        {
            var ins = instances[_igWarmIx++];
            if (InstAlive(ins) && ins.Node.IsInsideTree() && !_instGeo.ContainsKey(ins)) InstGeoOf(ins);
        }
    }

    void PerfSliceRunFor(double budgetMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        float det = _gfx.Detail, veg = Math.Clamp(_gfx.Vegetation, 0f, 1f);
        int ranged = 0, k = 0;
        while (_perfSliceQ.First != null)
        {
            var s = _perfSliceQ.First.Value;
            var ins = s.Ins;
            if (ins.Node == null || !GodotObject.IsInstanceValid(ins.Node) || !ins.Node.IsInsideTree()) { PerfSliceDone(s); continue; }
            if (s.Todo == null)
            {
                // same set-up as GfxApplyDetailInst
                string path = ins.NewPath ?? pool?.TryGet(ins.Id);
                uint h = (uint)ins.MapIndex * 2654435761u + ins.Id;
                bool boost = _perfBoosted.Contains(ins);
                s.Hide = !boost && veg < 0.999f && GfxIsVegetation(path) && (h % 1000) / 1000f >= veg;
                s.CatMax = _perf.CatMax[PerfCategory(path)];
                s.Floor = boost ? float.PositiveInfinity : PerfMinDist;
                s.Todo = new Stack<Node>(); s.Todo.Push(ins.Node);
            }
            float saveCat = _perfCatMax, saveFloor = _perfFloor;
            _perfCatMax = s.CatMax; _perfFloor = s.Floor;
            while (s.Todo.Count > 0)
            {
                var n = s.Todo.Pop();
                if (!GodotObject.IsInstanceValid(n)) continue;
                if (n is MeshInstance3D mi && mi.Mesh != null) GfxApplyDetailMesh(mi, s.Hide, det, ref ranged);
                foreach (var c in n.GetChildren()) s.Todo.Push(c);
                if ((++k & 31) == 0 && sw.Elapsed.TotalMilliseconds > budgetMs) break;
            }
            _perfCatMax = saveCat; _perfFloor = saveFloor;
            if (s.Todo.Count == 0) PerfSliceDone(s);
            if (sw.Elapsed.TotalMilliseconds > budgetMs) break;
        }
    }

    void PerfSliceDone(PerfSlice s)
    {
        if (_perfSliceOf.Remove(s.Ins, out var ln)) _perfSliceQ.Remove(ln);
        else _perfSliceQ.RemoveFirst();
    }

    // Undo / redo of a step with many trigger volumes (Break of a harbor: 4.3 s) rebuilt the water once per volume.
    int _waterDefer; bool _waterPending;
    void WaterBatch(Action a)
    {
        _waterDefer++;
        try { a(); }
        finally
        {
            if (--_waterDefer == 0 && _waterPending) { _waterPending = false; RebuildWaterCullVolumes(); BuildWaterMeshSoon(); }
        }
    }

    // New Map / Rotate / World Creator import rebuild the map synchronously (ReloadFromWorld), so their loading screen was
    // never drawn: show it, let two frames paint it, then run the step.
    async void MapRebuildUi(string title, Action step)
    {
        ShowLoading(title);
        await BusyFrames(2);
        try { step(); } finally { HideLoading(); }
    }

        // Selection-wide steps (duplicate 300 prefabs: 1.3 s): the progress window when the selection is big.
    void BigOp(string title, int count, Action step)
    {
        if (count < 150) { step(); return; }
        _ = BusyRunSync(title, step, $"{count} prefabs…");
    }

        // TeardownMap hook.
    void PerfMapReset()
    {
        InstGeoClear(); _pickTriUse.Clear(); _igWarmIx = 0; lock (_cargoFaces) _cargoFaces.Clear();
        _perfSliceQ.Clear(); _perfSliceOf.Clear();
    }

    // ---- inspector component tree, cached per prefab path and paging state ----
    readonly Dictionary<(string, int, int), (string txt, int hidden, bool capHit)> _compCache = new();

    string CompSummaryCached(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return BuildComponentSummary(path);
        bool same = path == _compPath;
        int lc = same ? _compLineCap : 16, gc = same ? _compGoCap : 24;   // CompPagingBegin defaults
        if (_compCache.TryGetValue((path, lc, gc), out var c))
        {
            _compPath = path; _compLineCap = lc; _compGoCap = gc; _compHidden = c.hidden; _compGoCapHit = c.capHit;
            SyncCompMoreBtn();
            return c.txt;
        }
        var txt = BuildComponentSummary(path);
        if (_compCache.Count > 1024) _compCache.Clear();
        _compCache[(path, lc, gc)] = (txt, _compHidden, _compGoCapHit);
        return txt;
    }
}
