using Godot;
using System;

namespace RustBuild;

// Low-memory guard: a big custom map (45 MB file, 39 000 prefabs: 15 GB and more while it loads) plus a demo's models on
// top could use up everything Windows can still commit (RAM + page file; an integrated GPU's video memory counts too).
// At that point every program's allocations fail, the display driver included, and the whole PC locks up or restarts —
// "opening a .dem crashes my computer". The RAM cap (MemCap.cs) only looks at this process against the installed RAM,
// not at what is actually left.
//  • map load (every cancel point: placement slices, prefab preparation, Pump): under 2× the stop level the load frees
//    what it can spare (parsed bundle data, decoded mesh arrays, a compacting collection — LoadMem.cs); still under the
//    stop level after that, the load is cancelled the same way as the Cancel button (previous map / start screen come
//    back) with a message that says why. A demo waiting for that map is not opened.
//  • demo models (warm-up and playback): no more models are built while the room is under the stop level; what is
//    built plays, with a notice.
// Room = the smaller of the commit room and twice the free physical RAM. DebugLowMem(gb) sets the stop level (verifier).
public partial class Main
{
    const double LowMemStopDefaultGb = 1.5;
    double _lowMemStopGb = -1;   // < 0 = default
    double LowMemStopGb => _lowMemStopGb > 0 ? _lowMemStopGb : LowMemStopDefaultGb;
    readonly System.Diagnostics.Stopwatch _lowMemSw = new(), _lowMemFreedSw = new(), _demLowMemSw = new();
    string _lowMemStop;   // why the last map load was stopped (null: it was not)
    int _lowMemStops, _lowMemFrees;
    bool _demLowMem, _demLowMemTold;

    static double LowMemRoomGb()
    {
        var (avail, commit) = Win32Native.MemoryRoom();
        double a = avail == ulong.MaxValue ? double.MaxValue : avail * 2.0, c = commit == ulong.MaxValue ? double.MaxValue : commit;
        return Math.Min(a, c) / 1073741824.0;
    }

    static string LowMemText()
    {
        var (avail, commit) = Win32Native.MemoryRoom();
        string c = commit == ulong.MaxValue ? "" : $", {commit / 1073741824.0:0.0} GB left for all programs (RAM + page file)";
        return $"{avail / 1073741824.0:0.0} GB of RAM free{c}; the editor is using {MemPrivateBytes() / 1073741824.0:0.0} GB";
    }

    // LoadCheckCancel hook (main thread, between whole steps of a map load).
    void LowMemLoadCheck()
    {
        var s = _ld;
        if (s == null || !s.Armed || s.Restoring || !s.Cancellable || _ldCancelReq) return;
        if (_lowMemSw.IsRunning && _lowMemSw.ElapsedMilliseconds < 250) return;
        _lowMemSw.Restart();
        double room = LowMemRoomGb(), stop = LowMemStopGb;
        if (room >= stop * 2) { _lowMemFreedSw.Reset(); return; }
        if (!_lowMemFreedSw.IsRunning || _lowMemFreedSw.Elapsed.TotalSeconds > 20)
        {
            // first what the load can spare: LoadMemTick (next placement slice) drops parsed bundle data and compacts
            _loadMemOver = true; _loadWarmStop = true; _loadMemFloor = 0;
            _lowMemFreedSw.Restart(); _lowMemFrees++;
            GD.Print($"[lowmem] {LowMemText()} while loading: freeing what the load can spare");
            return;
        }
        if (room >= stop || _lowMemFreedSw.ElapsedMilliseconds < 1500) return;
        _lowMemStops++;
        _lowMemStop = $"Loading {System.IO.Path.GetFileName(s.Path)} was stopped because this PC was about to run out of memory ({LowMemText()}).\n"
            + "Close other programs, lower Preferences ▸ Graphics or make the Windows page file bigger, then open it again.";
        GD.PrintErr("[lowmem] " + _lowMemStop.Replace('\n', ' '));
        LoadCancelRequest();   // MapLoadingView.cs: the same way out as the Cancel button
    }

    // Vulkan out of allocations (DriverGuard.cs DrvVulkanRefusedCheck): once the driver refuses objects during a load
    // (VkResult -10), every further mesh / texture fails and Godot itself soon crashes (seen in mesh read-backs and in
    // PrimitiveMesh.GetMeshArrays). The prefab builder (Main.cs Recurse) then builds nothing more and the load is cancelled
    // at its next check, like the guard above, with a message; DriverGuard offers Direct3D 12. Counted per load: after the
    // cancel the GPU objects are freed again, so a smaller map can still be opened.
    int _vkTooManyAtLoad;
    bool VkGiveUp => Volatile.Read(ref _vramTooMany) > _vkTooManyAtLoad && _drvCur == "vulkan";
    void VkLoadCheck()
    {
        var s = _ld;
        if (!VkGiveUp || s == null || !s.Armed || s.Restoring || !s.Cancellable || _ldCancelReq) return;
        _lowMemStops++;
        _lowMemStop = $"Loading {System.IO.Path.GetFileName(s.Path)} was stopped: this graphics card ran out of room for graphics data with the Vulkan rendering driver.\n"
            + "Rust Build uses Direct3D 12 from the next start, which handles this card's memory better: restart Rust Build, then open the map again.";
        GD.PrintErr("[vkstop] " + _lowMemStop.Replace('\n', ' '));
        LoadCancelRequest();   // MapLoadingView.cs: the same way out as the Cancel button
    }

    // ReloadMapAsync hooks: a new load forgets the last stop; after a cancelled load the reason is shown.
    void LowMemLoadBegin() { _lowMemStop = null; _lowMemFreedSw.Reset(); _vkTooManyAtLoad = Volatile.Read(ref _vramTooMany); }
    void LowMemLoadCancelled()
    {
        if (_lowMemStop == null) return;
        Notify(_lowMemStop.Replace('\n', ' '), LogError);
        if (StartMenuVisible) ShowStartMenu(_lowMemStop);
    }

    // DemUpdate hook: true = build no more demo models now.
    bool DemLowMem()
    {
        if (_demLowMemSw.IsRunning && _demLowMemSw.ElapsedMilliseconds < 250) return _demLowMem;
        _demLowMemSw.Restart();
        _demLowMem = LowMemRoomGb() < LowMemStopGb;
        return _demLowMem;
    }
    void DemLowMemNotice(int left)
    {
        if (_demLowMemTold) return;
        _demLowMemTold = true;
        GD.PrintErr($"[lowmem] demo: {left} models not built ({LowMemText()})");
        Notify($"This PC is almost out of memory ({LowMemText()}): {left} of the demo's models were not built. Close other programs or lower the demo's draw distance.", LogWarn);
    }

}
