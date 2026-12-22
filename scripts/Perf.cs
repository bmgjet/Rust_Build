using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Performance: load profiling (AssetStudio object parse time per class), FPS measurement at a camera pose,
// DebugPerf() verifier for the FPS modes (LOD, occlusion, per-category render distance) and threaded loading.
public partial class Main
{
    string _perfFpsLast = "";
    bool _perfFpsBusy;


    // Frame statistics of the last rendered frame + scene counts.
    string PerfFrameStats()
    {
        int mi = 0, vis = 0;
        foreach (var ins in instances)
            if (ins.Node != null && GodotObject.IsInstanceValid(ins.Node)) PerfCountMeshes(ins.Node, ref mi, ref vis);
        return $"draws={Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame)} objs={Performance.GetMonitor(Performance.Monitor.RenderTotalObjectsInFrame)} " +
            $"prims={Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame) / 1000:F0}k meshInst={mi} ranged={vis}";
    }
    static void PerfCountMeshes(Node n, ref int mi, ref int ranged)
    {
        if (n is GeometryInstance3D g) { mi++; if (g.VisibilityRangeEnd > 0f) ranged++; }
        foreach (var ch in n.GetChildren()) PerfCountMeshes(ch, ref mi, ref ranged);
    }

    void PerfSetCamera(Vector3 pos, float yawDeg, float pitchDeg)
    {
        if (_cam == null) return;
        if (pos.Y < 0f) pos.Y = Math.Max(SampleTerrain(pos.X, pos.Z), 0f) - pos.Y;   // negative y = metres above ground
        _cam.GlobalPosition = pos;
        _yaw = Mathf.DegToRad(yawDeg); _pitch = Mathf.DegToRad(pitchDeg);
        _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
    }


    async System.Threading.Tasks.Task PerfMeasureFps(Vector3 pos, float yawDeg, float pitchDeg, float seconds, Action<string> done)
    {
        _perfFpsBusy = true;
        var vs = DisplayServer.WindowGetVsyncMode(); int maxFps = Engine.MaxFps;
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled); Engine.MaxFps = 0;
        try
        {
            PerfSetCamera(pos, yawDeg, pitchDeg);
            for (int i = 0; i < 20; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);   // settle
            var (avg, min, max, frames) = await PerfSampleFps(seconds);
            done($"fps avg={avg:F1} min={min:F1} max={max:F1} frames={frames} | {PerfFrameStats()}");
        }
        finally
        {
            DisplayServer.WindowSetVsyncMode(vs); Engine.MaxFps = maxFps;
            _perfFpsBusy = false;
        }
    }

    // Average / worst / best FPS over `seconds` (1 s windows for min/max so single hitches do not dominate).
    async System.Threading.Tasks.Task<(double avg, double min, double max, int frames)> PerfSampleFps(float seconds)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int frames = 0, winFrames = 0; double winStart = 0, min = double.MaxValue, max = 0;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            frames++; winFrames++;
            double now = sw.Elapsed.TotalSeconds;
            if (now - winStart >= 0.5)
            {
                double f = winFrames / (now - winStart);
                min = Math.Min(min, f); max = Math.Max(max, f);
                winStart = now; winFrames = 0;
            }
        }
        double avg = frames / Math.Max(0.001, sw.Elapsed.TotalSeconds);
        if (min == double.MaxValue) min = max = avg;
        return (avg, min, max, frames);
    }
}

public partial class Main
{
}

public partial class Main
{
}

public partial class Main
{


}
