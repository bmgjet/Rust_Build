using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace RustBuild;

// proc43: memory + speed of a full procedural map creation. Per-step memory log ([genmem] lines in the console: process
// private bytes / working set, Godot static memory, managed heap, node count, prefab instances, undo steps) after the world
// generator and after every extra step, plus the peak private bytes of the whole run (sampled every 200 ms on a worker).
public partial class Main
{
    bool _generatorMemoryRun; long _generatorMemoryPeak, _generatorMemoryPeak0; ulong _generatorMemoryT0;
    public readonly List<string> GeneratorMemoryLog = new();

    void GeneratorMemoryRunBegin(string what)
    {
        GeneratorMemoryLog.Clear(); FastGenerationTunnelsMatched = "";
        _generatorMemoryT0 = Time.GetTicksMsec(); _generatorMemoryPeak = _generatorMemoryPeak0 = MemPrivateBytes(); _generatorMemoryRun = true;
        var t = new Thread(() => { while (_generatorMemoryRun) { long p = MemPrivateBytes(); if (p > _generatorMemoryPeak) _generatorMemoryPeak = p; Thread.Sleep(200); } }) { IsBackground = true, Name = "mem43" };
        t.Start();
        LogGeneratorMemory("start " + what);
    }

    void GeneratorMemoryRunEnd()
    {
        if (!_generatorMemoryRun) return;
        LogGeneratorMemory("end");
        _generatorMemoryRun = false;
        string s = $"[genmem] run: {(Time.GetTicksMsec() - _generatorMemoryT0) / 1000.0:0.0} s, peak private {_generatorMemoryPeak >> 20} MB (start {_generatorMemoryPeak0 >> 20} MB)";
        GeneratorMemoryLog.Add(s); GD.Print(s);
    }

    // Map load placement loop (LoadSliceHook): the arrays the read-ahead prepared become garbage as each prefab is built, but
    // the managed heap was only collected after the whole build ("compacting collection 13498 -> 8823 MB" on a 2500 m map):
    // a background collection whenever the heap grew by 1.5 GB keeps the load's peak near what the map needs.
    long _generatorMemoryGcMark; ulong _generatorMemoryGcT; public int GeneratorMemoryLoadGcs;
    void GeneratorMemoryLoadGcTick()
    {
        ulong now = Time.GetTicksMsec();
        if (now - _generatorMemoryGcT < 500) return;
        _generatorMemoryGcT = now;
        long heap = System.GC.GetTotalMemory(false);
        if (_generatorMemoryGcMark == 0 || heap < _generatorMemoryGcMark) { _generatorMemoryGcMark = heap; return; }
        if (heap - _generatorMemoryGcMark < (3L << 29)) return;
        System.GC.Collect(System.GC.MaxGeneration, System.GCCollectionMode.Forced, false);
        _generatorMemoryGcMark = heap; GeneratorMemoryLoadGcs++;
    }

    void LogGeneratorMemory(string label)
    {
        FloatingRocksTraceMark(label);   // FloatingRocks.cs
        if (!_generatorMemoryRun) return;
        long priv = 0, ws = 0;
        try { using var p = System.Diagnostics.Process.GetCurrentProcess(); priv = p.PrivateMemorySize64; ws = p.WorkingSet64; } catch { }
        if (priv > _generatorMemoryPeak) _generatorMemoryPeak = priv;
        int live = 0; foreach (var i in instances) if (i.Node != null && !i.Deleted) live++;
        string s = $"[genmem] {(Time.GetTicksMsec() - _generatorMemoryT0) / 1000.0,6:0.0}s {label}: priv={priv >> 20} ws={ws >> 20} godot={(long)OS.GetStaticMemoryUsage() >> 20} gc={System.GC.GetTotalMemory(false) >> 20} MB nodes={(int)Performance.GetMonitor(Performance.Monitor.ObjectNodeCount)} orphans={(int)Performance.GetMonitor(Performance.Monitor.ObjectOrphanNodeCount)} res={(int)Performance.GetMonitor(Performance.Monitor.ObjectResourceCount)} inst={live}/{instances.Count} undo={_undoTop} peak={_generatorMemoryPeak >> 20}";
        GeneratorMemoryLog.Add(s); GD.Print(s);
        FastGenerationOverlayStep(label);
    }
}

// DebugGeneratorMemory(op): verification (eval).
//   "usual"           the usual steps on in this session's generator values (not saved): road tunnels, caves, dungeons, ice rooms,
//                     bridges, road clear, island link, stray water, spawn beaches, cargo path, double check, multi island
//   "gen:size:seed"   New Procedural Map (async; poll "status")
//   "status" / "log"  running state / the [genmem] lines of the last run
public partial class Main
{
    string _generatorMemoryDbg = "";
    string _generatorMemoryDbgFile; int _generatorMemoryDbgInst; long _generatorMemoryDbgHash;
    long GeneratorMemoryHeightHash() { long h = 17; if (_heightRaw != null) for (int i = 0; i < _heightRaw.Length; i += 7) h = h * 31 + _heightRaw[i]; return h; }
    async Task GeneratorMemoryDbgRerun(List<int> steps)
    {
        try { _generatorMemoryDbg = "done " + await GeneratorStepsRerunAsync(steps, PmSeed()); }
        catch (System.Exception ex) { _generatorMemoryDbg = "failed " + ex.Message; }
    }

    // after a New Procedural Map: overlay gone, 3-D view on, run state cleared, scene built once (fast) and peak under maxGb
    string GeneratorMemoryDbgCheck(double maxGb)
    {
        var f = new List<string>();
        if (_loadLayer != null && _loadLayer.Visible) f.Add("loading screen still up");
        if (GetViewport().Disable3D) f.Add("3-D view still off");
        if (_fastGenerationFast || _generatorMemoryRun || _ld != null) f.Add($"run state left (fast={_fastGenerationFast} run={_generatorMemoryRun} session={_ld != null})");
        bool fast = GeneratorMemoryLog.Any(l => l.Contains("scene built once"));
        if (FastGenerationFastOn && GeneratorStepsBool("x26.tunnels") && !fast) f.Add("fast: no single rebuild");
        string run = GeneratorMemoryLog.LastOrDefault(l => l.Contains("run:")) ?? "";
        var m = System.Text.RegularExpressions.Regex.Match(run, @"peak private (\d+) MB");
        double peak = m.Success ? double.Parse(m.Groups[1].Value) / 1024.0 : -1;
        if (peak < 0) f.Add("no run log");
        else if (peak > maxGb) f.Add($"peak {peak:0.0} GB > {maxGb:0.#} GB");
        int alive = instances.Count(InstAlive);
        if (alive < 1000) f.Add($"only {alive} prefabs");
        if (fast && FastGenerationTunnelsMatched.Split('/') is var tm && tm.Length == 2 && tm[0] != tm[1]) f.Add($"tunnel pieces found again after the rebuild: {FastGenerationTunnelsMatched}");
        return (f.Count == 0 ? "ok" : "FAIL " + string.Join("; ", f)) + $" | fast={fast} prefabs={alive} undo={_undoTop} tunnels={FastGenerationTunnelsMatched} | {run}";
    }

    async Task GeneratorMemoryDbgGen()
    {
        try { await RunProcGen(); _generatorMemoryDbg = "done"; }
        catch (System.Exception ex) { _generatorMemoryDbg = "failed " + ex.Message; }
    }
}
