using Godot;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Smooth remote movement (co-op protocol 7). Each presence sample carries the sender's clock; it is mapped onto the local
// clock (offset = the smallest arrival delay seen, drifting up slowly) and kept in a short buffer. Every frame the avatar,
// view cone, play-mode feet, gizmo, brush ring and placement ghost are drawn at "now − delay" (100 ms, more when samples
// come further apart), interpolated between the two samples around that time — so movement keeps the sender's real
// spacing instead of chasing the newest sample. Past the newest sample it extrapolates for up to 250 ms, then holds.
// Jumps over 200 m snap.
public partial class Main
{
    sealed class CoopSample { public double T; public Vector3 Pos, Feet, Brush, Pivot; public float Yaw, Pitch; public Basis Axes; public GTransform Ghost; public byte Tool; public string GhostPath; public bool HasFeet; }
    sealed class CoopInterpState
    {
        public readonly List<CoopSample> S = new();
        public double Off = double.NaN, Interval = 1.0 / 15.0;
        public Vector3 RFeet; public bool HasFeet, Extrap;
        public int Pushed;
    }
    readonly Dictionary<int, CoopInterpState> _coopInterp = new();
    double _coopInterpDelay = 0.1; bool _coopInterpOff;   // verifier: off = the old exponential smoothing
    const double CoopExtrapMax = 0.25;

    void CoopInterpPush(int id, CoopPeerViz v, double sendT)
    {
        if (!_coopInterp.TryGetValue(id, out var st)) _coopInterp[id] = st = new CoopInterpState();
        double now = CoopNow, o = now - sendT;
        if (double.IsNaN(st.Off) || o < st.Off || System.Math.Abs(o - st.Off) > 30) st.Off = o; else st.Off += (o - st.Off) * 0.02;
        double t = sendT + st.Off;
        if (st.S.Count > 0)
        {
            var last = st.S[^1];
            if (t <= last.T) t = last.T + 1e-4;
            double gap = t - last.T;
            if (gap < 0.8) st.Interval = st.Interval * 0.8 + System.Math.Clamp(gap, 0.02, 0.6) * 0.2;   // keep-alive gaps don't count (far players come at 2–4 Hz: CoopScale.cs)
        }
        var s = new CoopSample { T = t, Pos = v.Target, Yaw = v.TYaw, Pitch = v.TPitch, Tool = v.Tool, Brush = v.BrushPos, Pivot = v.Pivot, Axes = v.Axes, Ghost = v.GhostXf, GhostPath = v.GhostPath };
        if (_coopAnim.TryGetValue(id, out var a) && a.Has) { s.Feet = a.Feet; s.HasFeet = true; }
        st.S.Add(s); st.Pushed++;
        while (st.S.Count > 3 && st.S[0].T < now - 2.0) st.S.RemoveAt(0);
        if (st.S.Count > 64) st.S.RemoveRange(0, st.S.Count - 64);
    }

    // Writes the interpolated pose into v (Pos / Yaw / Pitch + the R* tool values); false when interpolation is off.
    bool CoopInterpApply(int id, CoopPeerViz v, double now)
    {
        if (_coopInterpOff || !_coopInterp.TryGetValue(id, out var st) || st.S.Count == 0) return false;
        double delay = System.Math.Clamp(System.Math.Max(_coopInterpDelay, st.Interval * 1.25), _coopInterpDelay, 0.7);
        double r = now - delay;
        var S = st.S; int n = S.Count;
        CoopSample a, b; float f;
        st.Extrap = false;
        if (n == 1 || r <= S[0].T) { a = b = r <= S[0].T ? S[0] : S[n - 1]; f = 0f; }
        else if (r >= S[n - 1].T)
        {
            a = S[n - 2]; b = S[n - 1];
            double span = b.T - a.T, over = System.Math.Min(r - b.T, CoopExtrapMax);
            f = span > 1e-4 && span < 0.5 ? 1f + (float)(over / span) : 1f;
            st.Extrap = f > 1f;
        }
        else
        {
            int i = n - 2;
            while (i > 0 && S[i].T > r) i--;
            a = S[i]; b = S[i + 1];
            f = (float)((r - a.T) / System.Math.Max(1e-4, b.T - a.T));
        }
        bool jump = (b.Pos - a.Pos).LengthSquared() > 40000f;   // 200 m: snap
        if (jump) { a = b; f = 0f; }
        float fc = Mathf.Clamp(f, 0f, 1f);
        v.Pos = a.Pos + (b.Pos - a.Pos) * f;
        v.Yaw = a.Yaw + Mathf.AngleDifference(a.Yaw, b.Yaw) * f;
        v.Pitch = Mathf.Lerp(a.Pitch, b.Pitch, fc);
        bool sameTool = a.Tool == b.Tool;
        v.RBrush = sameTool && a.Tool is 2 or 3 or 4 ? a.Brush.Lerp(b.Brush, fc) : v.BrushPos;
        if (sameTool && a.Tool == 1) { v.RPivot = a.Pivot.Lerp(b.Pivot, fc); v.RAxes = a.Axes.Orthonormalized().Slerp(b.Axes.Orthonormalized(), fc); }
        else { v.RPivot = v.Pivot; v.RAxes = v.Axes; }
        v.RGhost = sameTool && a.Tool == 5 && a.GhostPath == b.GhostPath ? a.Ghost.InterpolateWith(b.Ghost, fc) : v.GhostXf;
        st.HasFeet = a.HasFeet && b.HasFeet;
        if (st.HasFeet) st.RFeet = a.Feet + (b.Feet - a.Feet) * f;
        return true;
    }

    // PlayAnim.cs hook: the play-mode feet position for this frame (false: not interpolated, smooth as before).
    bool CoopInterpFeet(int id, ref Vector3 feet)
    {
        if (_coopInterpOff || !_coopInterp.TryGetValue(id, out var st) || !st.HasFeet) return false;
        feet = st.RFeet;
        return true;
    }


    async System.Threading.Tasks.Task CamPathAsync(float x0, float z0, float x1, float z1, float h, float seconds)
    {
        double t0 = CoopNow;
        while (_cam != null)
        {
            float f = (float)System.Math.Min(1.0, (CoopNow - t0) / System.Math.Max(0.01, seconds));
            _cam.GlobalPosition = new Vector3(Mathf.Lerp(x0, x1, f), h, Mathf.Lerp(z0, z1, f));
            if (f >= 1f) break;
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    // Drawn speed of peer `id` over `seconds` (every frame): how far each frame's speed strays from the median while the peer
    // moves steadily (stutter / rubber-banding) and frames where it stood still. Result via DebugCoopSmoothResult().
    string _coopSmooth = "";
    async System.Threading.Tasks.Task SmoothAsync(int id, float seconds)
    {
        var speeds = new List<float>(); Vector3? prev = null; double t0 = CoopNow, tp = 0; int frames = 0, still = 0;
        while (CoopNow - t0 < seconds)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (!_coopViz.TryGetValue(id, out var v)) continue;
            double t = CoopNow; frames++;
            if (prev is Vector3 p && t - tp > 1e-4) { float d = (v.Pos - p).Length(); speeds.Add((float)(d / (t - tp))); if (d < 1e-4f) still++; }
            prev = v.Pos; tp = t;
        }
        if (speeds.Count < 3) { _coopSmooth = "no samples"; return; }
        var sorted = new List<float>(speeds); sorted.Sort();
        float med = sorted[sorted.Count / 2];
        var dev = new List<float>(); foreach (var sp in speeds) dev.Add(System.Math.Abs(sp - med) / System.Math.Max(med, 1e-3f)); dev.Sort();
        _coopSmooth = $"frames={frames} speed median={med:F1} m/s jitter p50={dev[dev.Count / 2] * 100:F0}% p95={dev[(int)(dev.Count * 0.95)] * 100:F0}% max={dev[^1] * 100:F0}% still={still}";
    }
}
