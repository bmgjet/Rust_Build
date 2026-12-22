using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RustBuild.Core;

namespace RustBuild;

// Startup + map-load performance (batch 9 perfload):
//  - the bundle scan and the GameObject name index run on a worker while the start splash plays (they used to start only
//    after it, on the main thread);
//  - DebugPerfLoad(path, opens, preset, capGb, newMapSize) times opening a map n times in a row (each over the previous
//    one) with peak / settled memory, GC pauses and allocations, then optionally a New Map, and reports the boot timings.
public partial class Main
{
    Task _bootPrefetch;
    bool _bootPrefetched;
    readonly System.Diagnostics.Stopwatch _bootSw = new();
    readonly List<string> _bootMarks = new();
    string _perfBootInfo = "";

    void BootMark(string s) { _bootMarks.Add($"{s} {_bootSw.ElapsedMilliseconds}"); }

    // ReadyInner hook (before the splash): start reading the bundles when the client folder is already known.
    void PerfBootPrefetch()
    {
        _bootSw.Restart();
        if (!ResolveClientRoot(out _)) return;
        CacheStampCheck();   // DataReset.cs
        string dir = ClientLayout.ContentDir(ClientRoot);   // Bundles\ (Unity) or data\content\ (Ferrite)
        bool ferrite = ClientLayout.IsFerrite(ClientRoot);  // ClientLayout.cs: a Ferrite install has no .bundle files to read (Boot explains)
        _bootPrefetch = Task.Run(() =>
        {
            // protobuf-net's model of every map type made once, by this thread alone (libs/mapio/MapProto.cs): co-op and the
            // load threads read map data from several threads, and two first uses at once could time out
            try { RustBuild.MapIO.MapProto.Warm(); BootMark($"proto({RustBuild.MapIO.MapProto.Types} types{(RustBuild.MapIO.MapProto.Error != null ? ", " + RustBuild.MapIO.MapProto.Error : "")})"); }
            catch (Exception ex) { GD.PrintErr($"[boot] map type warm-up failed: {ex.Message}"); }
            if (!ferrite) try { bundles.LoadBundleDirectory(dir); }
            catch (Exception ex) { GD.PrintErr($"[boot] bundle scan failed: {ex}"); }   // boot with whatever loaded (as Boot does)
            BootMark("bundles");
            if (!ferrite) bundles.BuildGameObjectNameIndex();   // Ferrite: nothing to index (Boot explains)
            BootMark("goIndex");
            if (ferrite && !FerriteOpenStore()) return;   // FerriteAssets.cs (Boot tries again and says so)
            TerrLayersPrefetch();   // TerrainLayerCache.cs
            BootMark("groundTextures");
        });
    }

    // Boot hook: wait for the prefetch (frames keep drawing). False = not started: Boot loads the bundles itself.
    async Task<bool> PerfBootBundlesAsync()
    {
        var t = _bootPrefetch;
        if (t == null) return false;
        _bootPrefetch = null;
        BootMark("splashDone");
        while (!t.IsCompleted) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (t.IsFaulted) { GD.PrintErr($"[boot] GameObject index failed: {t.Exception?.GetBaseException().Message}"); return true; }   // Boot builds the index itself
        _bootPrefetched = true;
        return true;
    }

    // Boot hook at "ready".
    void PerfBootDone()
    {
        BootMark("ready");
        ClientBranchCheck();   // DataReset.cs
        double sinceStart = -1;
        try { using var p = System.Diagnostics.Process.GetCurrentProcess(); sinceStart = (DateTime.Now - p.StartTime).TotalMilliseconds; } catch { }
        _perfBootInfo = $"process start → ready {sinceStart:0} ms; boot marks (ms since _Ready): {string.Join(", ", _bootMarks)}; prefetched={_bootPrefetched}; gc={(System.Runtime.GCSettings.IsServerGC ? "server" : "workstation")}";
        GD.Print("[boot] " + _perfBootInfo);
    }

    // ---------------------------------------------------------------- verifier
    string _plResult = "";


    sealed class PlSample { public volatile bool Run = true; public long Peak; }

    string PlMem()
    {
        long priv = 0, ws = 0;
        try { using var p = System.Diagnostics.Process.GetCurrentProcess(); priv = p.PrivateMemorySize64; ws = p.WorkingSet64; } catch { }
        var rs = RenderingServer.Singleton;
        return $"priv={priv >> 20} ws={ws >> 20} gcHeap={GC.GetTotalMemory(false) >> 20} gcCommitted={GC.GetGCMemoryInfo().TotalCommittedBytes >> 20} godot={(long)OS.GetStaticMemoryUsage() >> 20} " +
               $"vram={(long)rs.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed) >> 20} tex={(long)rs.GetRenderingInfo(RenderingServer.RenderingInfo.TextureMemUsed) >> 20} " +
               $"buf={(long)rs.GetRenderingInfo(RenderingServer.RenderingInfo.BufferMemUsed) >> 20} MB objs={Performance.GetMonitor(Performance.Monitor.ObjectCount)} " +
               $"asObjs={bundles.Manager.assetsFileList.Sum(f => f.Objects.Count)}";
    }

    async Task PerfLoadRun(string path, int opens, int preset, double capGb, int newMapSize, double flyHoverSec, bool teardownProbe)
    {
        var lines = new List<string> { "boot: " + _perfBootInfo };
        double capSave = _memCapGb;
        var gfxSave = GfxCapture();
        try
        {
            if (preset >= 0) GfxApplyPreset(preset);
            if (capGb > 0) _memCapGb = capGb;
            lines.Add($"settings: preset={GfxPresetNames[Math.Clamp(_gfx.Preset, 0, 5)]} maxTex={_gfx.MaxTex} cap={MemCapGb:0.#} GB budget={LoadBudget((long)(MemCapGb * 1073741824.0)) >> 20} MB threads={PerfThreads()} gc={(System.Runtime.GCSettings.IsServerGC ? "server" : "workstation")}/{System.Runtime.GCSettings.LatencyMode}");
            lines.Add("start: " + PlMem());
            for (int i = 0; i < opens + (newMapSize > 0 ? 1 : 0); i++)
            {
                bool nm = i >= opens;
                if (nm && flyHoverSec > 0) await PerfLoadFly(flyHoverSec, lines);
                if (teardownProbe && nm && !string.IsNullOrEmpty(MapFile)) await PerfLoadTeardownProbe(lines);
                var smp = new PlSample();
                var th = new System.Threading.Thread(() => { while (smp.Run) { long v = MemPrivateBytes(); if (v > smp.Peak) smp.Peak = v; System.Threading.Thread.Sleep(150); } }) { IsBackground = true };
                th.Start();
                int g2 = GC.CollectionCount(2); var pause = GC.GetTotalPauseDuration(); long alloc = GC.GetTotalAllocatedBytes(false);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                if (nm) { NewMap(newMapSize, 20f); for (int k = 0; k < 5; k++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
                else await ReloadMapAsync(path);
                while (MapLoading) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                double ms = sw.Elapsed.TotalMilliseconds;
                string gcs = $"gen2={GC.CollectionCount(2) - g2} gcPause={(GC.GetTotalPauseDuration() - pause).TotalMilliseconds:0} ms alloc={(GC.GetTotalAllocatedBytes(false) - alloc) >> 20} MB";
                var settle = System.Diagnostics.Stopwatch.StartNew();
                while (settle.Elapsed.TotalSeconds < 6) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);   // LoadMemAfterBuild's background compaction
                smp.Run = false; th.Join(500);
                string settled = PlMem();
                long pb = MemPrivateBytes();
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();   // what unreachable C# wrappers of native objects still held
                for (int k = 0; k < 3; k++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                long pa = MemPrivateBytes();
                lines.Add($"{(nm ? $"new map {newMapSize}" : $"open #{i + 1}")}: {ms / 1000:0.0} s placed={placed} peakPriv={smp.Peak >> 20} MB {gcs} | settled {settled} | full GC then frees {(pb - pa) >> 20} MB | warm: {PerfLastWarm}");
                GD.Print("[perfload] " + lines[^1]);
            }
            if (newMapSize <= 0 && flyHoverSec > 0) await PerfLoadFly(flyHoverSec, lines);
            lines.Add("native at the end: " + DebugPerfHeap(true));
            _plResult = "ok\n" + string.Join("\n", lines);
        }
        catch (Exception e) { _plResult = "fail: " + e + "\n" + string.Join("\n", lines); }
        finally
        {
            _memCapGb = capSave;
            if (preset >= 0) GfxRestore(gfxSave);
        }
        GD.Print("[perfload] " + _plResult);
    }

    // Tears the open map down as a reload does and measures what is left: right away, after 60 frames, after a full GC.
    async Task PerfLoadTeardownProbe(List<string> lines)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ShowLoading("Unloading…");
        await TeardownMapAsync();
        world = new Node3D { Name = "World" };   // what ReloadMapAsync does next; the reload frees it again
        AddChild(world);
        double ms = sw.Elapsed.TotalMilliseconds;
        string m0 = PlMem();
        for (int k = 0; k < 60; k++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        string m1 = PlMem();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        for (int k = 0; k < 30; k++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        lines.Add($"teardown {ms / 1000:0.0} s: right after {m0} | +60 frames {m1} | full GC +30 frames {PlMem()} | {DebugMemAssets()} | native: {DebugPerfHeap(false)}");
        GD.Print("[perfload] " + lines[^1]);
    }

    // The benchmark's monument tour over the open map (Bench.cs), memory before / after and the collections that grew.
    async Task PerfLoadFly(double hover, List<string> lines)
    {
        DebugMemSnap(true);
        long p0 = MemPrivateBytes(); string a0 = DebugMemAssets();
        BenchPlanStops();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _benchHoverSec = hover; _benchRunning = true; _benchCancel = false;
        try { if (_benchStops.Count > 0) await BenchFly(); }
        finally { _benchRunning = false; BenchShowOverlay(false); }
        double sec = sw.Elapsed.TotalSeconds;
        var settle = System.Diagnostics.Stopwatch.StartNew();
        while (settle.Elapsed.TotalSeconds < 6) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        long p1 = MemPrivateBytes();
        lines.Add($"fly {_benchStops.Count} monuments {sec:0} s avg {BenchAvg:0.0} fps: priv {p0 >> 20} -> {p1 >> 20} MB (+{(p1 - p0) >> 20}) | {DebugMemSnap(false)} | assets before {a0} after {DebugMemAssets()} | {PlMem()}");
        GD.Print("[perfload] " + lines[^1]);
    }

}

// Native memory diagnostics (Windows): process heaps (committed / allocated, optional HeapCompact) and the private committed
// regions by size, to tell heap retention from driver / runtime allocations.
public partial class Main
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct HeapSummaryS { public uint cb; public nuint cbAllocated, cbCommitted, cbReserved, cbMaxReserve; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct MemBasicInfo { public nint BaseAddress, AllocationBase; public uint AllocationProtect; public ushort PartitionId; public nuint RegionSize; public uint State, Protect, Type; }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint GetProcessHeaps(uint n, nint[] heaps);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern int HeapSummary(nint heap, uint flags, ref HeapSummaryS s);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern nuint HeapCompact(nint heap, uint flags);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern nuint VirtualQuery(nint addr, out MemBasicInfo info, nuint len);

    public string DebugPerfHeap(bool compact)
    {
        if (!OperatingSystem.IsWindows()) return "windows only";
        string Heaps()
        {
            var hs = new nint[512]; uint n = Math.Min(GetProcessHeaps(512, hs), 512u);
            ulong com = 0, alloc = 0;
            for (int i = 0; i < n; i++) { var s = new HeapSummaryS { cb = (uint)System.Runtime.InteropServices.Marshal.SizeOf<HeapSummaryS>() }; if (HeapSummary(hs[i], 0, ref s) != 0) { com += s.cbCommitted; alloc += s.cbAllocated; } }
            return $"heaps={n} committed={com >> 20} allocated={alloc >> 20} MB";
        }
        // private committed memory by allocation (VirtualAlloc reservation) size
        var byAlloc = new Dictionary<nint, ulong>();
        nint a = 0;
        while (VirtualQuery(a, out var mbi, (nuint)System.Runtime.InteropServices.Marshal.SizeOf<MemBasicInfo>()) != 0)
        {
            if (mbi.State == 0x1000 && mbi.Type == 0x20000) byAlloc[mbi.AllocationBase] = (byAlloc.TryGetValue(mbi.AllocationBase, out var v) ? v : 0) + mbi.RegionSize;   // MEM_COMMIT, MEM_PRIVATE
            long next = (long)mbi.BaseAddress + (long)mbi.RegionSize;
            if (next <= (long)a || next >= 0x7FFFFFFF0000L) break;
            a = (nint)next;
        }
        ulong big = 0, mid = 0, small = 0; int nBig = 0, nMid = 0, nSmall = 0;
        foreach (var v in byAlloc.Values) { if (v >= 64UL << 20) { big += v; nBig++; } else if (v >= 1UL << 20) { mid += v; nMid++; } else { small += v; nSmall++; } }
        string r = $"priv={MemPrivateBytes() >> 20} MB {Heaps()} | private committed by allocation: >=64MB {big >> 20} MB in {nBig}, 1-64MB {mid >> 20} MB in {nMid}, <1MB {small >> 20} MB in {nSmall} | gcCommitted={GC.GetGCMemoryInfo().TotalCommittedBytes >> 20} godot={(long)OS.GetStaticMemoryUsage() >> 20} vram={(long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed) >> 20}";
        if (compact)
        {
            var hs = new nint[512]; uint n = Math.Min(GetProcessHeaps(512, hs), 512u);
            for (int i = 0; i < n; i++) HeapCompact(hs[i], 0);
            r += $" || after HeapCompact: priv={MemPrivateBytes() >> 20} MB {Heaps()}";
        }
        return r;
    }
}
