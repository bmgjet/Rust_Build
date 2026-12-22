using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Demo streaming:
// • root cause in the reader (DemoGroups.cs): parented entities never followed their parent's network group, so leaving the
//   first grid cell closed a boat's blocks / sails / deployables;
// • models stream around the watched player (or the free camera) — after a seek / event jump the old camera spot is not
//   where the view is going;
// • an entity that moves between two updates only (e.g. re-sent somewhere else) is placed every frame, not once;
// • game LOD switches stay on the demo models (all LOD levels were drawn on top of each other), no final cull distance.
public partial class Main
{
    Vector3 DemStreamCenter()
    {
        var s = _dem;
        if (s != null && s.Cam != DemCamFree && s.Watch >= 0 && s.Watch < s.D.Players.Count)
        {
            var p = DemPlayerPos(s.D.Players[s.Watch], s.Ms, out bool ok);
            if (ok) return p;
        }
        return _cam.GlobalPosition;
    }

    static bool DemEverMoves(DemEnt e)
    {
        var x = e.Xf;
        for (int i = 1; i < x.Count; i++) if (System.Numerics.Vector3.DistanceSquared(x.P[0], x.P[i]) > 0.0025f || x.Par[i] != x.Par[0]) return true;
        return false;
    }

    // DemBuildViz: LOD levels keep their switch distances (LOD bias), nothing gets a final cull or distance cap
    void DemModelRanges(Node3D n)
    {
        foreach (var gi in n.FindChildren("*", "GeometryInstance3D", true, false).OfType<GeometryInstance3D>())
        {
            if (gi is MeshInstance3D mi && (mi.HasMeta("lods") || mi.HasMeta("lodr"))) { PerfApplyRange(mi, 0f, 0f, 0f, float.PositiveInfinity); continue; }
            gi.VisibilityRangeEnd = 0; gi.VisibilityRangeBegin = 0;
        }
    }


    string DemoDebugInfo(string op, string a, string b, float x, float y, float z)
    {
        var s = _dem;
        switch (op)
        {
            case "parse":
            {
                int kept = 0;
                string Run(bool old, out int lost)
                {
                    DemoFile.NoGroupInherit = old;
                    try
                    {
                        var d = DemoFile.Load(a, id => pool.TryGet(id), DemProjParams);
                        // at every second: children (by their parent at that time) closed while the parent is alive
                        lost = 0; int lostMax = 0, worstT = 0;
                        var alive = new List<DemEnt>();
                        for (int t = 0; t <= d.DurationMs; t += 1000)
                        {
                            int n = 0;
                            foreach (var e in d.Ents)
                            {
                                if (e.FirstSeen < 0 || e.FirstSeen > t || e.Alive(t) || e.Player != null) continue;
                                int k = e.Xf.Find(t); if (k < 0) continue;
                                ulong par = e.Xf.Par[k];
                                if (par != 0 && d.ByUid.TryGetValue(par, out var pe) && pe.Alive(t)) n++;
                            }
                            lost += n; if (n > lostMax) { lostMax = n; worstT = t; }
                        }
                        kept = d.GroupClosedParentKept;
                        return $"groupChanges={d.GroupChanges} inherited={d.GroupInherited} closedByGroupLeave={d.GroupClosed} (parent still there {d.GroupClosedParentKept}); children missing while their parent is there: max {lostMax} at {worstT / 1000} s, {lost} entity-seconds";
                    }
                    finally { DemoFile.NoGroupInherit = false; }
                }
                string o = Run(true, out int lostOld), n2 = Run(false, out int lostNew);
                // what is still missing with the parent there was destroyed on its own (EntityDestroy), not by a group leave
                return (kept == 0 && lostNew * 100 <= Math.Max(100, lostOld) ? "ok " : "FAIL ") + $"old: {o} || new: {n2}";
            }
            case "sweep": case "jump":
            {
                if (s == null) return "no demo";
                if (s.Watch < 0) return "no watched player";
                float radius = y > 0 ? y : s.DrawDist;
                var times = new List<int>();
                var w = s.D.Players[s.Watch];
                var start = DemPlayerPos(w, Math.Max(w.Ent.FirstSeen, 0) + 100, out _);
                if (op == "sweep") { int step = (int)Math.Max(1000, x * 1000); for (int t = Math.Max(0, w.Ent.FirstSeen + 100); t <= s.D.DurationMs; t += step) times.Add(t); }
                else
                {
                    // the events farthest from where the watched player started
                    times = s.D.Events.Where(e => e.Pos != default).OrderByDescending(e => DG(e.Pos).DistanceTo(start)).Take(Math.Max(1, (int)x)).Select(e => e.T).ToList();
                }
                if (s.Cam == DemCamFree) DemSetCam(DemCamFollow);
                long sumAlive = 0, sumDrawn = 0, sumEmpty = 0; int worstMiss = 0, worstT = 0; float far = 0f;
                var miss = new List<string>(); var lines = new List<string>();
                foreach (int t in times)
                {
                    if (op == "jump")
                    {
                        var ev = s.D.Events.First(e => e.T == t);
                        int who = ev.Player >= 0 ? ev.Player : ev.Other;
                        if (who >= 0 && who != s.Watch) DemWatch(who);
                    }
                    DemSeek(t);
                    _demCamBlending = false; DemCamTick(1f, null); _demCamBlending = false;
                    var c = DemCount(radius, miss);
                    float d0 = DemStreamCenter().DistanceTo(start);
                    far = Math.Max(far, d0);
                    sumAlive += c.alive; sumDrawn += c.drawn; sumEmpty += c.empty;
                    int m = c.alive - c.drawn - c.empty;
                    if (m > worstMiss) { worstMiss = m; worstT = t; }
                    if (lines.Count < 40) lines.Add($"{t / 1000.0:F0}s {s.D.Players[s.Watch].Name} {d0:F0} m from start: {c.drawn}/{c.alive - c.empty} drawn ({c.empty} nothing to draw, {c.misplaced} misplaced)");
                }
                bool ok = worstMiss == 0;
                return (ok ? "ok " : "FAIL ") + $"{op} {times.Count} times, radius {radius:F0} m, farthest {far:F0} m from the start: alive in view {sumAlive}, drawn {sumDrawn}, nothing to draw {sumEmpty}, missing {sumAlive - sumDrawn - sumEmpty} (worst {worstMiss} at {worstT / 1000.0:F1} s); models {s.BuiltModels} | "
                    + string.Join("; ", lines) + (miss.Count > 0 ? " | missing e.g. " + string.Join(", ", miss.Take(12)) : "");
            }
            case "playcheck":
            {
                if (s == null) return "no demo";
                _dbgAsync = "running";
                _ = DemPlayCheck(x <= 0 ? 4f : x, y <= 0 ? 30f : y, z <= 0 ? s.DrawDist : z);
                return "started";
            }
            case "roll": case "rollinfo": case "snap":
            {
                var p = _floatPanels.FirstOrDefault(q => GodotObject.IsInstanceValid(q) && q.Name == a);
                if (p == null) return "no window " + a;
                if (op == "roll")
                {
                    if (!_rollable.Contains(p)) return "FAIL not rollable " + a;
                    p.Visible = true; p.MoveToFront();
                    switch ((int)x)
                    {
                        case 0: RollSet(p, false); break;
                        case 1: RollSet(p, true); break;
                        case 2: if (_rollBtns.TryGetValue(p, out var rb)) rb.EmitSignal(BaseButton.SignalName.Pressed); break;
                        case 3:
                        {
                            var bar = p.GetNodeOrNull<Control>("FloatRoot/TitleBar");
                            if (bar == null) return "FAIL no title bar";
                            var pt = bar.GetGlobalRect().GetCenter() - new Vector2(40, 0);
                            float k = UiScale();
                            Input.ParseInputEvent(new InputEventMouseButton { Position = pt * k, GlobalPosition = pt * k, ButtonIndex = MouseButton.Left, Pressed = true, DoubleClick = true, ButtonMask = MouseButtonMask.Left });
                            Input.ParseInputEvent(new InputEventMouseButton { Position = pt * k, GlobalPosition = pt * k, ButtonIndex = MouseButton.Left, Pressed = false });
                            break;
                        }
                    }
                }
                if (op == "snap")
                {
                    _dbgAsync = "running";
                    _ = DemSnap(p, (int)x);
                    return "started";
                }
                return RollInfo(p);
            }
        }
        return "unknown op " + op;
    }

    string RollInfo(PanelContainer p)
    {
        float k = UiScale();
        string btn = _rollBtns.TryGetValue(p, out var rb) && GodotObject.IsInstanceValid(rb) && rb.IsVisibleInTree() ? $"({rb.GetGlobalRect().GetCenter().X * k:F0},{rb.GetGlobalRect().GetCenter().Y * k:F0})" : "none";
        var bar = p.GetNodeOrNull<Control>("FloatRoot/TitleBar");
        return $"{p.Name}: visible={p.Visible} rolled={RollIs(p)} pos=({p.Position.X:F0},{p.Position.Y:F0}) size={p.Size.X:F0}x{p.Size.Y:F0} bar={(bar != null ? bar.Size.Y : 0):F0} saved={(_winSize != null && _winSize.TryGetValue(p.Name, out var ws) ? $"{ws.X:F0}x{ws.Y:F0}" : "-")} button={btn} torn={_torn.ContainsKey(p)}";
    }

    async Task DemSnap(PanelContainer p, int edge)
    {
        try
        {
            async Task Frames(int n) { for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
            var vs = GetViewport().GetVisibleRect().Size; float k = UiScale();
            var bar = p.GetNodeOrNull<Control>("FloatRoot/TitleBar");
            p.Position = new Vector2(200, vs.Y * 0.4f); await Frames(2);
            var c = bar.GetGlobalRect().GetCenter() - new Vector2(40, 0);
            var to = new Vector2(c.X + 30, edge == 0 ? 32f + 12f : vs.Y - 10f);
            void M(Vector2 at, bool? press) => Input.ParseInputEvent(press == null ? new InputEventMouseMotion { Position = at * k, GlobalPosition = at * k, ButtonMask = MouseButtonMask.Left }
                : new InputEventMouseButton { Position = at * k, GlobalPosition = at * k, ButtonIndex = MouseButton.Left, Pressed = press.Value, ButtonMask = press.Value ? MouseButtonMask.Left : 0 });
            M(c, true); await Frames(1);
            for (int i = 1; i <= 5; i++) { M(c.Lerp(to, i / 5f), null); await Frames(1); }
            M(to, false); await Frames(3);
            float want = edge == 0 ? 32f : vs.Y - p.Size.Y;
            bool ok = Mathf.Abs(p.Position.Y - want) < 1.5f;
            _dbgAsync = (ok ? "ok " : "FAIL ") + $"snap {(edge == 0 ? "top" : "bottom")}: y={p.Position.Y:F0} want {want:F0} | " + RollInfo(p);
        }
        catch (Exception e) { _dbgAsync = "FAIL exception " + e.Message; }
    }

    // entities the demo says are alive, have a model and are within radius of the view vs those drawn there
    (int alive, int drawn, int empty, int misplaced) DemCount(float radius, List<string> miss)
    {
        var s = _dem; var c = DemStreamCenter(); var cam = _cam.GlobalPosition;
        int alive = 0, drawn = 0, empty = 0, misplaced = 0;
        float r2 = radius * radius;
        foreach (var e in s.Alive)
        {
            if (!DemRenders(e) || !DemWorldXf(e, s.Ms, out var xf)) continue;
            if (xf.Origin.DistanceSquaredTo(c) > r2 && xf.Origin.DistanceSquaredTo(cam) > r2) continue;
            alive++;
            if (s.Viz.TryGetValue(e.Ix, out var v))
            {
                if (v.Empty) { empty++; continue; }
                if (GodotObject.IsInstanceValid(v.Node) && v.Node.IsVisibleInTree())
                {
                    drawn++;
                    if (v.Node.GlobalPosition.DistanceTo(xf.Origin) > 1f) misplaced++;
                    continue;
                }
                if (miss.Count < 40) miss.Add($"{e.Name} {e.Uid} (built, hidden, {xf.Origin.DistanceTo(c):F0} m)");
            }
            else if (miss.Count < 40) miss.Add($"{e.Name} {e.Uid} (not built, {xf.Origin.DistanceTo(c):F0} m)");
        }
        return (alive, drawn, empty, misplaced);
    }

    async Task DemPlayCheck(float speed, float seconds, float radius)
    {
        var s = _dem;
        try
        {
            if (s.Cam == DemCamFree) DemSetCam(DemCamFollow);
            s.Speed = speed; s.Playing = true; s.Loop = false;
            var w = s.D.Players[Math.Max(0, s.Watch)];
            var start = DemPlayerPos(w, Math.Max(w.Ent.FirstSeen, 0) + 100, out _);
            double t0 = Time.GetTicksMsec() / 1000.0, next = t0 + 0.5;
            int samples = 0, full = 0, hiddenBuilt = 0; long alive = 0, drawn = 0, empty = 0; float far = 0f, minRatio = 1f; double ms0 = s.Ms;
            var miss = new List<string>();
            while (_dem == s && Time.GetTicksMsec() / 1000.0 - t0 < seconds && s.Playing)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                double now = Time.GetTicksMsec() / 1000.0;
                if (now < next) continue;
                next = now + 0.5;
                var m = new List<string>();
                var c = DemCount(radius, m);
                hiddenBuilt += m.Count(q => q.Contains("built, hidden"));
                if (miss.Count < 20) miss.AddRange(m.Take(20 - miss.Count));
                samples++; alive += c.alive; drawn += c.drawn; empty += c.empty;
                float ratio = c.alive - c.empty > 0 ? c.drawn / (float)(c.alive - c.empty) : 1f;
                minRatio = Math.Min(minRatio, ratio);
                if (ratio >= 0.95f) full++;
                far = Math.Max(far, DemStreamCenter().DistanceTo(start));
            }
            if (_dem == s) s.Playing = false;
            bool ok = hiddenBuilt == 0 && samples > 0 && full >= samples * 0.8f;
            _dbgAsync = (ok ? "ok " : "FAIL ") + $"played {DemTime(ms0)}→{DemTime(s.Ms)} at {speed}×: {samples} samples, ≥95 % drawn in {full}, min {minRatio:P0}, alive in view {alive}, drawn {drawn}, nothing to draw {empty}, built-but-hidden {hiddenBuilt}, farthest {far:F0} m from the start, models {s.BuiltModels}"
                + (miss.Count > 0 ? " | not yet drawn e.g. " + string.Join(", ", miss.Take(10)) : "");
        }
        catch (Exception e) { _dbgAsync = "FAIL exception " + e.Message; }
    }
}
