using Godot;
using System.Collections.Generic;
using System.IO;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Remote tool ghosts (batch 13). Editor tools already travel in the presence stream (CoopVisuals.cs: gizmo, brush rings,
// placement / planner ghost, interpolated by CoopInterp.cs, sent only on change at 10–20 Hz). Added here:
//   • play mode: the held Building Plan is the tool others see — block, grade, ghost at the aim point, green (fits) or red;
//     nothing else of the editor (selection gizmo, brushes) leaks out while walking;
//   • the label names the block and grade ("Ann: Foundation (Stone)") instead of the prefab file;
//   • idle: a tool that has not moved for 30 s is hidden until it moves again.
public partial class Main
{
    const double CoopToolIdleSecs = 30.0;
    readonly Dictionary<int, (int sig, double at)> _coopToolIdle = new();

    // CoopVisuals.cs CoopWriteTool hook: true = written.
    bool CoopToolGhostPlay(BinaryWriter w)
    {
        if (!_playMode) return false;
        var def = BpCurrent;
        if (_ppOn && !_coopPlayDead && def != null && _bpGhost != null && GodotObject.IsInstanceValid(_bpGhost) && _bpGhost.Visible && _bpGhost.IsInsideTree())
        {
            w.Write((byte)5); w.Write(def.Path); w.Write(_bpGrade); CoopWX(w, _bpGhost.GlobalTransform); w.Write(_bpLastOk);
        }
        else w.Write((byte)0);
        return true;
    }

    // CoopVisuals.cs label hook: building blocks by name + grade, other prefabs by file name.
    string CoopGhostLabel(string path, int grade)
    {
        var def = bundles == null ? null : BpCatalog().Find(d => string.Equals(d.Path, path, System.StringComparison.OrdinalIgnoreCase));
        return def != null ? $"{def.Name} ({GradeNames[System.Math.Clamp(grade, 0, GradeNames.Length - 1)]})" : System.IO.Path.GetFileNameWithoutExtension(path);
    }

    // CoopVisuals.cs CoopVisualsTick hook, after CoopToolViz: hide a tool that has not changed for a while.
    void CoopToolIdle(int id, CoopPeerViz v)
    {
        if (v.Tool == 0) { _coopToolIdle.Remove(id); return; }
        static int Q(Vector3 p) => System.HashCode.Combine(Mathf.RoundToInt(p.X * 20f), Mathf.RoundToInt(p.Y * 20f), Mathf.RoundToInt(p.Z * 20f));
        int sig = System.HashCode.Combine(v.Tool, v.GhostPath, v.GhostGrade, v.GhostOk, Q(v.GhostXf.Origin), Q(v.GhostXf.Basis.X), Q(v.BrushPos), System.HashCode.Combine(Q(v.Pivot), v.GzDrag, v.GzMode, v.BrushR, v.Label));
        double now = CoopNow;
        if (!_coopToolIdle.TryGetValue(id, out var e) || e.sig != sig) { _coopToolIdle[id] = (sig, now); return; }
        if (now - e.at < CoopToolIdleSecs) return;
        foreach (Node3D n in new Node3D[] { v.Gizmo, v.Ring, v.Ghost, v.ToolLabel }) if (n != null && GodotObject.IsInstanceValid(n) && n.Visible) n.Visible = false;
    }
    bool CoopToolIdleHidden(int id) => _coopToolIdle.TryGetValue(id, out var e) && CoopNow - e.at >= CoopToolIdleSecs;
}
