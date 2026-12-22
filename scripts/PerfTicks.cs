using Godot;
using System;
using System.Linq;

namespace RustBuild;

// Where a frame's script time goes: Main._Process calls PpLap(i) after each of its tick functions. Off unless a measurement
// is running (one bool test per call). DebugPerfTicks(seconds) measures; DebugPerfTicksResult() reads it.
public partial class Main
{
    static readonly string[] PpNames = { "DrainNormalDecodes", "ZipTick", "PathEdTick", "CircuitSimTick", "CoopTick", "WaterViewsTick", "TickTerrainStrokes", "UpdateTerrainPanels", "SelectionToolsTick", "InspectorModernTick", "IOEditTick", "EntTick", "AniTick", "PftGhostTick", "FxTick", "EnvFxTick", "BpTick", "UiPassTick", "PerfTick", "MapExtTick", "SimTick", "ServerDataTick", "CustomPrefabCreateTick", "RelayTick", "UpdateCompass", "UpdateBrushCursor", "UpdateGhost", "UpdateCustomGhost", "LibTick", "UpdateCoord", "UpdateMinimap", "UpdateToolbar", "UpdateGizmo", "UpdateTransformGizmo", "ViewOptionsTick", "UiPolishTick", "CinemaDemo", "Hud", "Inspector" };
    bool _ptkOn; long _ptkT, _ptkFrames; readonly long[] _ptkAcc = new long[PpNames.Length]; readonly long[] _ptkMax = new long[PpNames.Length]; string _ptkResult = "";

    void PpBegin() { if (_ptkOn) { _ptkT = System.Diagnostics.Stopwatch.GetTimestamp(); _ptkFrames++; } }
    void PpLap(int i)
    {
        if (!_ptkOn) return;
        long n = System.Diagnostics.Stopwatch.GetTimestamp(), d = n - _ptkT;
        _ptkAcc[i] += d; if (d > _ptkMax[i]) _ptkMax[i] = d; _ptkT = n;
    }

    // Inside a tick function: the time since the last lap goes to `name` (the tick's own lap then holds only its tail).
    readonly System.Collections.Generic.Dictionary<string, long> _ptkSub = new();
    void PtkSub(string name)
    {
        if (!_ptkOn) return;
        long n = System.Diagnostics.Stopwatch.GetTimestamp();
        _ptkSub[name] = (_ptkSub.TryGetValue(name, out long v) ? v : 0) + n - _ptkT; _ptkT = n;
    }

}
