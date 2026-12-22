using Godot;
using System;

namespace RustBuild;

// Preferences ▸ Graphics ▸ "Slow down in the background". The editor drew at full speed whether or not anyone was looking:
// alt-tabbed to the game to test a map, it kept a whole graphics card busy. When its window has not had the focus for
// 2 seconds (or is minimized) and nothing is running that needs the frames, drawing is capped to 30 frames a second
// (10 minimized); the focus coming back lifts the cap on the same frame.
// "Nothing running": a map load, a busy window, a benchmark or auto-tune, a screenshot, a recording or an encode, a job,
// play mode, a co-op session, remote control or a demo.
// Debug runs (the test bridge drives an unfocused window) leave it alone unless DebugBgSaver forces it.
//
// SweepCount: the per-frame slice of a round-robin scan (effect markers, environment volumes, underwater sorting, spawn
// layouts). They checked a fixed number of items every frame, so at 144 frames a second they did eight times the work
// they did at 18; now a whole pass takes about the same time at any frame rate, and never more per frame than before.
public partial class Main
{
    bool _bgSaver = true, _bgForce, _bgPretendAway; int _bgApplied = -1; ulong _bgAwaySince;

    static int SweepCount(int count, double delta, double passSeconds, int min, int max)
    {
        if (count <= 0) return 0;
        int n = (int)Math.Ceiling(count * Math.Clamp(delta, 0.001, 0.25) / passSeconds);
        return Math.Min(count, Math.Clamp(n, min, max));
    }

    bool BgAway(out bool minimized)
    {
        minimized = false;
        var w = GetWindow();
        if (w == null) return false;
        minimized = w.Mode == Window.ModeEnum.Minimized;
        if (minimized || _bgPretendAway) return true;
        foreach (int id in DisplayServer.GetWindowList()) if (DisplayServer.WindowIsFocused(id)) return false;   // a dialog of ours has the focus
        return true;
    }

    bool BgWorking => MapLoading || BusyActive || _benchRunning || _tuneRunning || _shotBusy || _perfFpsBusy || _gfxApplying || _ptkOn || _playMode || CoopActive || _rcOn
        || _demRecActive || _encBusy || JobRunning || _dem != null || Cli.Active || (_recSession != null && _recSession.State == "recording")
        || _cmjJob != null || _spBusy || _spQueued || _spTplQueue.Count > 0   // a model import, Server Spawns: a slice per frame
        || (_drvActive && !_drvConfirmed);   // DriverGuard.cs: the start is confirmed by drawn frames

    // PerfTick. The cap is the engine's low-processor mode (a sleep between frames), not Engine.MaxFps: tools that measure
    // save MaxFps, change it and put it back, and one that started while the cap was on would have put the cap back for good.
    void BgSaverTick()
    {
        bool on = _bgSaver && (_bgForce || !OS.IsDebugBuild());
        bool minimized = false;
        bool away = on && BgAway(out minimized) && !BgWorking;
        if (!away)
        {
            _bgAwaySince = 0;
            if (_bgApplied >= 0) { OS.LowProcessorUsageMode = false; _bgApplied = -1; }
            return;
        }
        ulong now = Time.GetTicksMsec();
        if (_bgAwaySince == 0) _bgAwaySince = now;
        if (now - _bgAwaySince < 2000) return;
        int cap = minimized ? 10 : 30;
        if (cap == _bgApplied) return;
        OS.LowProcessorUsageModeSleepUsec = 1000000 / cap;
        OS.LowProcessorUsageMode = true; _bgApplied = cap;
    }

    void BgSaverLoad(ConfigFile cf) => _bgSaver = (bool)cf.GetValue("graphics", "backgroundSaver", true);
    void BgSaverSave(ConfigFile cf) => cf.SetValue("graphics", "backgroundSaver", _bgSaver);

}
