using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// Map switch timing + leak checks (open A, B, B, A …): per open the time before the teardown (picture / copy of the open map),
// the teardown (sync part, node freeing, cache purge) and the load, peak + settled private bytes, node / instance / cache counts.
// Poll DebugAsyncResult().
public partial class Main
{
    double _mapSwitchCheckSyncMs, _mapSwitchCheckFreeMs, _mapSwitchCheckPurgeMs; int _mapSwitchCheckFrames, _mapSwitchCheckFreed;


    sealed class MapSwitchRow { public string Map; public double Total, Pre, Td, Load; public long Peak, Settled; public int Nodes, Orphans, Inst, Placed, Mesh, Mat, Tex, Undo; public long Objs; }

    async Task DbgUnload(string[] paths, double settleSec)
    {
        var rows = new List<MapSwitchRow>();
        var lines = new List<string> { "start " + PlMem() };
        try
        {
            foreach (var spec in paths)
            {
                var sp = spec.Split('#'); string p = sp[0];
                if (sp.Length > 1) _rkOff = sp[1] == "0";
                var smp = new PlSample();
                var th = new System.Threading.Thread(() => { while (smp.Run) { long v = MemPrivateBytes(); if (v > smp.Peak) smp.Peak = v; System.Threading.Thread.Sleep(100); } }) { IsBackground = true };
                th.Start();
                _mapSwitchCheckSyncMs = _mapSwitchCheckFreeMs = _mapSwitchCheckPurgeMs = 0; _mapSwitchCheckFrames = _mapSwitchCheckFreed = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                double tdStart = -1, tdEnd = -1;
                var task = ReloadMapAsync(p);
                while (!task.IsCompleted || MapLoading)
                {
                    if (tdStart < 0 && _ld != null && (_tdDefer || _tdOld != null)) tdStart = sw.Elapsed.TotalMilliseconds;
                    if (tdStart >= 0 && tdEnd < 0 && _ld != null && _ld.Armed) tdEnd = sw.Elapsed.TotalMilliseconds;
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
                await task;
                double total = sw.Elapsed.TotalMilliseconds;
                var settle = System.Diagnostics.Stopwatch.StartNew();
                while (settle.Elapsed.TotalSeconds < settleSec) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                smp.Run = false; th.Join(500);
                double td = _mapSwitchCheckSyncMs + _mapSwitchCheckFreeMs + _mapSwitchCheckPurgeMs;
                var r = new MapSwitchRow
                {
                    Map = System.IO.Path.GetFileName(p) + (sp.Length > 1 ? (_rkOff ? " noreuse" : " reuse") : ""), Total = total, Td = td, Pre = tdStart < 0 ? 0 : tdStart, Peak = smp.Peak, Settled = MemPrivateBytes(),
                    Nodes = (int)Performance.GetMonitor(Performance.Monitor.ObjectNodeCount), Orphans = (int)Performance.GetMonitor(Performance.Monitor.ObjectOrphanNodeCount),
                    Objs = (long)Performance.GetMonitor(Performance.Monitor.ObjectCount), Inst = instances.Count, Placed = placed,
                    Mesh = meshCache.Count, Mat = matCache.Count, Tex = godotTexCache.Count, Undo = _undoStack.Count,
                };
                r.Load = total - r.Pre - td;
                rows.Add(r);
                string l = $"{r.Map}: total {total / 1000:0.0} s = pre {r.Pre / 1000:0.0} + teardown {td / 1000:0.00} (sync {_mapSwitchCheckSyncMs:0} free {_mapSwitchCheckFreeMs:0}/{_mapSwitchCheckFreed} nodes/{_mapSwitchCheckFrames} fr, purge {_mapSwitchCheckPurgeMs:0} ms) + load {r.Load / 1000:0.0} s | peak {r.Peak >> 20} settled {r.Settled >> 20} MB | nodes {r.Nodes} orphans {r.Orphans} objs {r.Objs} inst {r.Inst} placed {r.Placed} mesh {r.Mesh} mat {r.Mat} tex {r.Tex} undo {r.Undo} | {MapSwitchCheckReuse}";
                lines.Add(l); GD.Print("[mapswitch] " + l);
            }
            var fails = new List<string>();
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Undo != 0) fails.Add($"{r.Map}#{i}: undo {r.Undo}");
                if (r.Inst != r.Placed && r.Inst < r.Placed) fails.Add($"{r.Map}#{i}: inst {r.Inst} < placed {r.Placed}");
                if (r.Orphans > 200) fails.Add($"{r.Map}#{i}: {r.Orphans} orphan nodes");
                for (int j = 0; j < i; j++)
                {
                    if (rows[j].Map != r.Map) continue;
                    if (Math.Abs(rows[j].Nodes - r.Nodes) > Math.Max(50, rows[j].Nodes / 100)) fails.Add($"{r.Map}: nodes {rows[j].Nodes} → {r.Nodes}");
                    if (rows[j].Inst != r.Inst) fails.Add($"{r.Map}: instances {rows[j].Inst} → {r.Inst}");
                    if (r.Settled > rows[j].Settled + Math.Max(600L << 20, rows[j].Settled / 8)) fails.Add($"{r.Map}: settled {rows[j].Settled >> 20} → {r.Settled >> 20} MB");
                    break;
                }
            }
            if (_tdOld != null) fails.Add("old world still held");
            if (_selected != null || _selection.Count > 0) fails.Add("selection survived");
            lines.Add("end " + PlMem());
            _dbgAsync = (fails.Count == 0 ? "ok" : "FAIL " + string.Join("; ", fails)) + "\n" + string.Join("\n", lines);
        }
        catch (Exception e) { _dbgAsync = "fail: " + e + "\n" + string.Join("\n", lines); }
        GD.Print("[mapswitch] " + _dbgAsync);
    }

    string MapSwitchCheckReuse => _rkLast;

}
