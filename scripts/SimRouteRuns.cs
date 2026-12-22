using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using NV = System.Numerics.Vector3;
using NQ = System.Numerics.Quaternion;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Tools ▸ Simulations ▸ CH47 Route Run / Crate Event Run (view only, like the oil rig CH47 assault): the map's CH47 route
// (Ch47Route.cs) and a crate event (CrateEvent.cs) played the way the RustBuildHelper plugin runs them on a server, with the
// CH47 flight model of SimOilRigAssault.cs (CH47HelicopterAIController inputs, altitude hold, BaseHelicopter forces at 16 Hz).
//   Route: the CH47 comes in 300 m out from node 0, flies one lap of the loop (the server patrols for the Patrol time), flies
//     to the drop points the plugin would pick, hovers 30 m above each and drops a locked crate that floats down on its
//     parachute, circles the last drop point for 30 s (the server: Leave minutes) or keeps flying the route, then leaves
//     like the game's egress.
//   Crate event: the CH47 spawns at node 0 of the event's flight path with the event's heavy scientists, follows the path
//     (the plugin's open-path follower), then the game's LandState lands it on the landing point, the scientists get out one
//     by one (TryDismountOne), run to the crate and stand guard around it facing out, and the CH47 takes off and leaves.
//     The scientists run straight to the crate (the server uses the navmesh, so they may walk round things there).
// Speed ×1..×32, Follow camera, Stop; nothing is selectable or saved; everything goes when it stops or another map opens.
public partial class Main
{
    const string RsCratePrefab = "assets/prefabs/deployable/chinooklockedcrate/codelockedhackablecrate.prefab";
    const float RsFall = 6f, RsRun = 5.5f, RsCircle = 30f;

    sealed class RsCrate { public Node3D Node, Chute; public NV P; public bool Landed; public float At; public NV Want; }
    sealed class RsGuard { public Ch47Heavy Hv; public NV Target; public bool There; public float OutYaw; }
    sealed class RsSim
    {
        public int Mode;   // 0 CH47 route, 1 crate event
        public Ch47Sim H; public CrateEv Ev; public string Name = "";
        public List<NV> Pts = new(); public float[] Cum; public float Len; public bool Loop; public float S = -1f, LapFrom = -1f, Lapped;
        public int Phase; public float PhaseT, DoneT = -1f;
        public List<NV> Drops = new(); public List<int> Order = new(); public int DropIx, Want;
        public readonly List<RsCrate> Crates = new(); public readonly List<RsGuard> Guards = new();
        public NV Crate, Orbit; public bool AfterRoute; public float HandoverD = -1f;
        public readonly List<string> Log = new();
        public bool WasOverMap;   // flew over the map: the camera stays there when the CH47 leaves
    }
    RsSim _rs; SimUi _rsUi; OptionButton _rsWhat; ulong _rsWorldId;

    // ---------------------------------------------------------------- window
    void RsShowWindow(int mode)
    {
        if (_rsUi == null || !GodotObject.IsInstanceValid(_rsUi.Panel))
            _rsUi = SimMakeUi("RouteSimPanel", "CH47 Route / Crate Event",
                "Watch the map's CH47 route (crate drops) or a crate event (the CH47 lands and heavy scientists guard the crate) the way the RustBuildHelper server plugin runs them. Crate event: the selected crate, else the nearest one with an event. View only.",
                () => { if (_rs != null) RsStop("stopped"); else RsStart(_rsWhat?.Selected ?? 0, true); },
                () => { if (_rs != null) RsStop("window closed"); },
                box =>
                {
                    var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 8);
                    row.AddChild(new Label { Text = "Run" });
                    _rsWhat = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                    _rsWhat.AddItem("CH47 route (crate drops)"); _rsWhat.AddItem("Crate event (CH47 + heavy scientists)");
                    row.AddChild(_rsWhat); box.AddChild(row);
                });
        if (_rsWhat != null && _rs == null) _rsWhat.Selected = mode;
        _rsUi.Panel.Visible = true; _rsUi.Panel.MoveToFront();
        RsUiRefresh();
    }
    void RsUiRefresh() { if (_rsUi != null && GodotObject.IsInstanceValid(_rsUi.Go)) _rsUi.Go.Text = _rs != null ? "Stop" : "Start"; }
    string RsSay(string s) { if (_rsUi != null && GodotObject.IsInstanceValid(_rsUi.Status)) _rsUi.Status.Text = s; return s; }

    // ---------------------------------------------------------------- start / stop
    string RsStart(int mode, bool models)
    {
        if (_rs != null) RsStop("restarted");
        if (_world == null) return RsSay("No map open.");
        Ch47ReadPrefab();
        var s = new RsSim { Mode = mode };
        var h = new Ch47Sim { State = -1, Seats = _simOilRigAssaultSeats, Dismounts = _chinookDismounts };
        h.Seated = new bool[h.Seats.Length]; h.DismountUsed = new bool[h.Dismounts.Length];
        s.H = h;
        NV start, first;
        if (mode == 0)
        {
            var pv = Ch47Route;
            if (pv?.Data?.nodes == null || pv.Data.nodes.Length < 2) return RsSay("This map has no CH47 route (Path Tools ▸ CH47).");
            s.Name = pv.Data.name ?? "CH47 route";
            s.Pts = pv.Data.nodes.Select(n => new NV(n.x, n.y, n.z)).ToList();
            s.Loop = s.Pts.Count >= 3;
            s.Drops = PedInterest(pv).Select(d => new NV(d.x, d.y, d.z)).ToList();
            s.Want = Math.Max(1, _ch47Cfg.Crates); s.AfterRoute = _ch47Cfg.AfterRoute;
            s.Order = RustBuildPickDrops(s.Drops.Count, s.Want, new System.Random(1));
            var out0 = SimDir2D(s.Pts[0], NV.Zero); if (out0 == NV.Zero) out0 = NV.UnitX;
            start = s.Pts[0] + out0 * 300f; start.Y = Math.Max(s.Pts[0].Y, Ch47Ground(start) + 30f);
            first = s.Pts[0];
            h.Passengers = 0; h.Spawned = true;   // the route CH47's own scientists stay seated (DropCrate state)
            h.Lz = new NV(1e6f, 0f, 1e6f);
        }
        else
        {
            var e = (InstAlive(_selected) ? CevOf(_selected) : null) ?? CevLive.Where(q => InstAlive(q.Crate)).OrderBy(q => _cam != null ? q.Crate.Node.GlobalPosition.DistanceTo(_cam.GlobalPosition) : 0f).FirstOrDefault();
            if (e == null || CevLand(e) == null || e.Pv.Data.nodes.Length < 1) return RsSay("No crate with a crate event on this map (select a hackable crate ▸ Inspector ▸ Add Crate Event).");
            s.Ev = e; s.Name = System.IO.Path.GetFileNameWithoutExtension(InstPath(e.Crate) ?? "crate");
            s.Pts = e.Pv.Data.nodes.Select(n => new NV(n.x, n.y, n.z)).ToList();
            s.Crate = U(e.Crate.Node.GlobalPosition);
            var l = CevLand(e);
            h.Lz = new NV(l.x, l.y, l.z);
            h.LzFwd = SimDir2D(h.Lz, s.Crate); if (h.LzFwd == NV.Zero) h.LzFwd = NV.UnitZ;   // nose away from the crate, ramp towards it
            h.Passengers = Math.Clamp(e.Cfg.Npcs, 1, Math.Max(1, h.Seats.Length - 1));
            start = s.Pts[0]; start.Y = Math.Max(start.Y, Ch47Ground(start) + 30f);
            first = s.Pts.Count > 1 ? s.Pts[1] : h.Lz;
        }
        s.Cum = new float[s.Pts.Count + (s.Loop ? 1 : 0)];
        for (int i = 1; i < s.Cum.Length; i++) s.Cum[i] = s.Cum[i - 1] + SimDist2D(s.Pts[i % s.Pts.Count], s.Pts[i - 1]);
        s.Len = s.Cum[^1];
        var dir = SimDir2D(first, start); if (dir == NV.Zero) dir = NV.UnitZ;
        h.Q = NQ.CreateFromAxisAngle(NV.UnitY, MathF.Atan2(dir.X, dir.Z));
        h.P = start + NV.Transform(Ch47Com, h.Q);
        h.MoveTarget = first; h.DesiredAlt = start.Y;
        s.Log.Add(mode == 0 ? $"CH47 route '{s.Name}': {s.Pts.Count} nodes, {s.Len:0} m, {s.Drops.Count} drop point(s), {s.Want} crate(s)" : $"hacking started on {s.Name}: CH47 with {h.Passengers} heavy scientists at the start of the flight path");
        _rs = s; _rsWorldId = world?.GetInstanceId() ?? 0;
        if (models)
        {
            h.Heli = SimModel(Ch47Prefab, Ch47Xf(h));
            if (h.Heli != null) Ch47Rotors(h);
            if (_rsUi != null) { _rsUi.HasLast = false; _rsUi.Acc = 0; if (_rsUi.Following) FocusEntity(G(h.Root) + new Vector3(0, 10, 0), 90f); }
        }
        RsUiRefresh();
        GD.Print($"[rsim] start mode={mode} {s.Log[0]}");
        return "ok " + s.Log[0];
    }

    // the plugin's drop point pick (RustBuildHelper.PickDrops)
    static List<int> RustBuildPickDrops(int points, int crates, System.Random rnd)
    {
        var res = new List<int>();
        if (points <= 0 || crates <= 0) return res;
        while (res.Count < crates)
        {
            var order = Enumerable.Range(0, points).ToList();
            for (int i = order.Count - 1; i > 0; i--) { int j = rnd.Next(i + 1); (order[i], order[j]) = (order[j], order[i]); }
            foreach (int i in order) { if (res.Count >= crates) break; res.Add(i); }
        }
        return res;
    }

    void RsStop(string why)
    {
        var s = _rs; _rs = null;
        if (s == null) return;
        SimFree(s.H.Heli);
        foreach (var hv in s.H.Heavies) SimFree(hv.Av?.Root);
        s.H.Heavies.Clear();
        foreach (var c in s.Crates) SimFree(c.Node);
        GD.Print($"[rsim] stopped ({why}) after {SimClock(s.H.Time)}");
        RsSay(s.Log.Count > 0 && !why.EndsWith(s.Log[^1]) ? $"Simulation {why}. {s.Log[^1]}" : $"Simulation {why}");
        RsUiRefresh();
    }

    // ---------------------------------------------------------------- path following
    NV RsAt(RsSim s, float d)
    {
        if (s.Pts.Count == 1 || s.Len <= 0f) return s.Pts[0];
        if (s.Loop) { d %= s.Len; if (d < 0f) d += s.Len; } else d = Math.Clamp(d, 0f, s.Len);
        int i = Array.BinarySearch(s.Cum, d); if (i < 0) i = ~i - 1;
        i = Math.Clamp(i, 0, s.Cum.Length - 2);
        float seg = s.Cum[i + 1] - s.Cum[i], t = seg > 1e-4f ? (d - s.Cum[i]) / seg : 0f;
        return NV.Lerp(s.Pts[i], s.Pts[(i + 1) % s.Pts.Count], t);
    }

    float RsProject(RsSim s, NV p, float hint, float back, float ahead)
    {
        float best = float.MaxValue, bestS = Math.Max(0f, hint);
        for (int i = 0; i + 1 < s.Cum.Length; i++)
        {
            var a = s.Pts[i]; var b = s.Pts[(i + 1) % s.Pts.Count];
            float dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
            float t = l2 > 1e-6f ? Math.Clamp(((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2, 0f, 1f) : 0f;
            float d = s.Cum[i] + (s.Cum[i + 1] - s.Cum[i]) * t;
            if (hint >= 0f)
            {
                float rel = d - hint;
                if (s.Loop && s.Len > 0f) { rel %= s.Len; if (rel > s.Len * 0.5f) rel -= s.Len; if (rel < -s.Len * 0.5f) rel += s.Len; }
                if (rel < -back || rel > ahead) continue;
                d = hint + rel;
            }
            float px = a.X + dx * t - p.X, pz = a.Z + dz * t - p.Z, dd = px * px + pz * pz;
            if (dd < best) { best = dd; bestS = d; }
        }
        return bestS;
    }

    // ---------------------------------------------------------------- per step
    void RsStep(RsSim s, float dt, bool models)
    {
        var h = s.H; var root = h.Root;
        s.PhaseT += dt;
        if (h.State == -1)
        {
            if (s.Mode == 0) RsRouteThink(s, root, models);
            else
            {
                s.S = RsProject(s, root, s.S < 0f ? -1f : s.S, 60f, 250f);
                float dl = SimDist2D(root, h.Lz);
                if (s.S >= s.Len - 25f || (s.S >= s.Len * 0.5f && dl < 120f) || s.PhaseT > 600f)
                {
                    h.State = 0; h.StateTime = 0f; h.LandingHeight = 15f; s.HandoverD = dl; s.Phase = 1; s.PhaseT = 0f;   // LandState
                    s.Log.Add($"{SimClock(h.Time)} end of the flight path {dl:0} m from the landing point: landing");
                }
                else h.MoveTarget = RsAt(s, s.S + 70f);
            }
        }
        if (s.Mode == 1 && h.State == 0 && SimDist2D(root, h.Lz) < 120f) h.HoverHeight = 0f;   // the plugin lets it come down on land
        if (h.State < 3) Ch47Step(h, dt, models);
        // falling crates
        foreach (var c in s.Crates)
        {
            if (c.Landed) continue;
            c.P.Y -= RsFall * dt;
            float g = Math.Max(Math.Abs(c.P.X) > _heightSize * 0.5f || Math.Abs(c.P.Z) > _heightSize * 0.5f ? -100f : HeightAt(c.P.X, -c.P.Z), 0f);
            if (c.P.Y <= g) { c.P.Y = g; c.Landed = true; c.At = h.Time; s.Log.Add($"{SimClock(h.Time)} crate {s.Crates.IndexOf(c) + 1} landed {SimDist2D(c.P, c.Want):0.0} m from its drop point"); }
        }
        // heavy scientists: run to the crate, stand guard around it facing out
        if (s.Mode == 1)
        {
            foreach (var hv in h.Heavies)
            {
                hv.Until = float.MaxValue;
                if (s.Guards.Any(g => g.Hv == hv)) continue;
                int k = s.Guards.Count; float a = MathF.Tau * k / Math.Max(1, h.Passengers);
                float r = 5f + (k % 2) * 2.5f;
                var tgt = s.Crate + new NV(MathF.Cos(a) * r, 0f, MathF.Sin(a) * r);
                s.Guards.Add(new RsGuard { Hv = hv, Target = tgt, OutYaw = Mathf.Atan2(-(tgt.X - s.Crate.X), (tgt.Z - s.Crate.Z)) });
            }
            foreach (var g in s.Guards)
            {
                if (g.There) continue;
                var p = U(g.Hv.Pos); var d = new NV(g.Target.X - p.X, 0f, g.Target.Z - p.Z); float l = d.Length();
                if (l <= RsRun * dt) { p = g.Target; g.There = true; if (s.Guards.All(q => q.There)) s.Log.Add($"{SimClock(h.Time)} {s.Guards.Count} heavy scientists guard the crate"); }
                else p += d / l * RsRun * dt;
                p.Y = HeightAt(p.X, -p.Z);   // the full-resolution height (SampleTerrain is the coarser render grid)
                g.Hv.Pos = G(p);
                var gd = G(d); g.Hv.Yaw = g.There ? g.OutYaw : Mathf.Atan2(-gd.X, -gd.Z);
            }
        }
        if (h.State == 2 && s.DoneT < 0f) { s.DoneT = h.Time; }
        // headless runs end here; a watched run stays (crates on the ground, scientists on guard) until Stop
        if (!models && s.DoneT >= 0f && h.Time - s.DoneT > 20f && s.Crates.All(c => c.Landed) && (s.Mode == 0 || s.Guards.All(g => g.There))) h.State = 3;
    }

    void RsRouteThink(RsSim s, NV root, bool models)
    {
        var h = s.H;
        switch (s.Phase)
        {
            case 0:   // to the route
            {
                float d = RsProject(s, root, -1f, 0f, 0f); var p = RsAt(s, d);
                h.MoveTarget = p;
                if (SimDist2D(root, p) < 120f) { s.S = d; s.LapFrom = d; s.Phase = 1; s.PhaseT = 0f; s.Log.Add($"{SimClock(h.Time)} on the route, one lap (the server patrols {_ch47Cfg.Patrol:0} min)"); }
                break;
            }
            case 1:   // one lap
            {
                float before = s.S;
                s.S = RsProject(s, root, s.S, 60f, 250f);
                s.Lapped += Math.Max(0f, s.S - before);
                h.MoveTarget = RsAt(s, s.S + 90f);
                if (s.Lapped >= s.Len || !s.Loop && s.S >= s.Len - 30f || s.PhaseT > 900f) { s.Phase = 2; s.PhaseT = 0f; s.Log.Add($"{SimClock(h.Time)} lap done, flying to {(s.Order.Count == 0 ? "drop where it is" : "drop point(s) " + string.Join(", ", s.Order))}"); }
                break;
            }
            case 2:   // drop points: hover 30 m above, drop
            {
                if (s.Crates.Count >= s.Want) { s.Orbit = s.Order.Count > 0 ? s.Drops[s.Order[^1]] : new NV(root.X, Ch47Ground(root), root.Z); s.Phase = 3; s.PhaseT = 0f; break; }
                if (s.Order.Count == 0) { if (s.PhaseT > 1.5f * (s.Crates.Count + 1)) RsDrop(s, root, root, models); h.MoveTarget = root; break; }
                var dp = s.Drops[s.Order[s.DropIx]];
                h.MoveTarget = dp;
                float dd = SimDist2D(root, dp), sp = h.V.Length();
                if ((dd < 5f && sp < 5f && (s.DropIx == 0 || s.PhaseT > 2f)) || (s.PhaseT > 90f && dd < 25f) || s.PhaseT > 240f) { RsDrop(s, root, dp, models); s.DropIx++; s.PhaseT = 0f; }
                break;
            }
            case 3:   // after the drop: circle (or keep flying the route), then leave
                if (s.PhaseT >= RsCircle) { Ch47Egress(h, root); s.Phase = 4; break; }
                if (s.AfterRoute && s.Loop) { s.S = RsProject(s, root, s.S, 60f, 250f); h.MoveTarget = RsAt(s, s.S + 90f); }
                else
                {
                    var c = s.Orbit; var toC = SimDir2D(c, root); if (toC == NV.Zero) toC = Rot(h.Q, NV.UnitZ);
                    var side = NV.Cross(NV.UnitY, toC);
                    h.MoveTarget = c + SimNorm(-toC + side * 0.6f) * 75f; h.MoveTarget.Y = c.Y + Math.Max(30f, _ch47Cfg.Height);
                }
                break;
        }
    }

    void RsDrop(RsSim s, NV root, NV want, bool models)
    {
        var p = root + new NV(0f, -5f, 0f);   // DropCrate: 5 m under the CH47
        var c = new RsCrate { P = p, Want = want };
        if (models)
        {
            c.Node = SimModel(RsCratePrefab, new Transform3D(Basis.Identity, G(p)));
            if (c.Node != null)
            {
                c.Chute = new Node3D { Name = "Parachute" };
                var canopy = new MeshInstance3D { Mesh = new SphereMesh { Radius = 2.6f, Height = 2.4f, IsHemisphere = true, RadialSegments = 16, Rings = 6 }, Position = new Vector3(0, 5.5f, 0), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.85f, 0.35f, 0.15f), CullMode = BaseMaterial3D.CullModeEnum.Disabled } };
                c.Chute.AddChild(canopy);
                var lines = new ImmediateMesh(); lines.SurfaceBegin(Mesh.PrimitiveType.Lines);
                for (int i = 0; i < 6; i++) { float a = Mathf.Tau * i / 6; lines.SurfaceAddVertex(new Vector3(0, 0.8f, 0)); lines.SurfaceAddVertex(new Vector3(Mathf.Cos(a) * 2.5f, 5.5f, Mathf.Sin(a) * 2.5f)); }
                lines.SurfaceEnd();
                c.Chute.AddChild(new MeshInstance3D { Mesh = lines, MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.9f, 0.9f, 0.85f), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded } });
                c.Node.AddChild(c.Chute);
            }
        }
        s.Crates.Add(c);
        s.Log.Add($"{SimClock(s.H.Time)} crate {s.Crates.Count} of {s.Want} dropped {SimDist2D(root, want):0} m from {(s.Order.Count > 0 ? "its drop point" : "the CH47")}");
    }

    // ---------------------------------------------------------------- per frame (SimTick hook)
    void RsTick(float dt)
    {
        var s = _rs;
        if (s == null) return;
        if (world == null || !GodotObject.IsInstanceValid(world) || world.GetInstanceId() != _rsWorldId) { RsStop("the map was closed"); return; }
        if (_rsUi == null) return;
        int n = SimSteps(_rsUi, dt);
        for (int i = 0; i < n && s.H.State < 3; i++) RsStep(s, SimStep, true);
        var h = s.H;
        if (h.State == 3) { RsStop("finished: " + s.Log[^1]); return; }
        if (h.Heli != null && GodotObject.IsInstanceValid(h.Heli))
        {
            if (h.State == 2) { SimFree(h.Heli); h.Heli = null; }
            else
            {
                h.Heli.GlobalTransform = Ch47Xf(h);
                foreach (var (mi, bx, front) in h.Rotors)
                {
                    var piv = front ? h.FrontPivot : h.RearPivot;
                    float a = Mathf.DegToRad(front ? -h.Rotor : h.Rotor);
                    mi.Transform = piv * new Transform3D(new Basis(Vector3.Up, a), Vector3.Zero) * piv.AffineInverse() * bx;
                }
            }
        }
        foreach (var c in s.Crates)
            if (c.Node != null && GodotObject.IsInstanceValid(c.Node))
            {
                c.Node.GlobalPosition = G(c.P);
                if (c.Chute != null && GodotObject.IsInstanceValid(c.Chute)) c.Chute.Visible = !c.Landed;
            }
        float adt = Math.Clamp(dt, 0f, 0.1f);
        foreach (var hv in h.Heavies)
            if (hv.Av?.Root != null && GodotObject.IsInstanceValid(hv.Av.Root))
            {
                var g = s.Guards.FirstOrDefault(q => q.Hv == hv);
                var vel = g != null && !g.There ? new Vector3(-Mathf.Sin(hv.Yaw), 0f, -Mathf.Cos(hv.Yaw)) * RsRun : Vector3.Zero;
                AnimAvatarTick(hv.Av, new AnimIn { Vel = vel, Yaw = hv.Yaw, Grounded = true }, adt);
                hv.Av.Root.GlobalTransform = new Transform3D(new Basis(Vector3.Up, hv.Av.BodyYaw), hv.Pos);
            }
        float off = Mathf.Max(Mathf.Abs(h.Root.X), Mathf.Abs(h.Root.Z)) - _heightSize * 0.5f;
        if (off < 0f) s.WasOverMap = true;
        if (h.State < 2 && !(s.WasOverMap && off > 150f)) SimFollow(_rsUi, G(h.Root));
        RsSay(RsStatus(s));
    }

    string RsStatus(RsSim s)
    {
        var h = s.H; var r = h.Root;
        string what;
        if (h.State >= 2) what = s.Mode == 0 ? "CH47 gone: the crates wait for players (Stop clears them)" : "CH47 gone: the heavy scientists guard the crate (Stop clears them)";
        else if (h.State == 1) what = "Leaving the map";
        else if (s.Mode == 0) what = s.Phase switch { 0 => "Flying to the route", 1 => $"Patrolling: {Math.Min(100f, s.Lapped / Math.Max(1f, s.Len) * 100f):0}% of a lap", 2 => $"Dropping: crate {Math.Min(s.Crates.Count + 1, s.Want)} of {s.Want}", 3 => $"After the drop ({SimClock(RsCircle - s.PhaseT)} left)", _ => "" };
        else what = h.State == -1 ? $"Flying the path: {Math.Max(0f, s.Len - s.S):0} m to go" : h.LandedFor > 0f ? $"Landed: {h.Out}/{h.Passengers} heavy scientists out" : $"Landing: {SimDist2D(r, h.Lz):0} m to the landing point";
        string extra = s.Mode == 0 ? $"\nCrates dropped {s.Crates.Count}, landed {s.Crates.Count(c => c.Landed)}" : s.Guards.Count > 0 ? $"\nHeavy scientists: {s.Guards.Count(g => g.There)} of {s.Guards.Count} at the crate" : "";
        return $"{what}\nSpeed {h.V.Length():0} m/s · altitude {r.Y:0} m · time {SimClock(h.Time)} (×{_rsUi?.Mult ?? 1}){extra}";
    }

    // ---------------------------------------------------------------- verifier: DebugCrateEvent("simroute" / "simcrate" / "simstart" / "simskip" / "simstop")
    string RsDebug(string cmd, string arg)
    {
        if (cmd == "simstart")
        {
            var a = (arg ?? "").Split(',');
            int mode = a[0] == "crate" ? 1 : 0;
            RsShowWindow(mode);
            if (a.Length > 1 && int.TryParse(a[1], out int sp)) SimSetSpeed(_rsUi, sp);
            if (a.Length > 2) _rsUi.Follow.ButtonPressed = a[2] == "1";
            return RsStart(mode, true);
        }
        if (cmd == "simskip")
        {
            if (_rs == null) return "not running";
            float secs = float.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : 10f;
            for (float t = 0; t < secs && _rs.H.State < 3; t += SimStep) RsStep(_rs, SimStep, true);
            RsTick(0f);
            return _rs == null ? "finished" : RsStatus(_rs);
        }
        if (cmd == "simstop") { RsStop("stopped"); return $"ok stopped, sim nodes left {(_simRoot != null ? _simRoot.GetChildren().Count(n => !n.IsQueuedForDeletion() && !n.Name.ToString().StartsWith("RigCrate") && n != _simOilRigClearanceViz) : 0)}"; }
        if (cmd == "simlive")
        {   // watched runs with models: crate event (heli + rotors, avatars, all at the crate) and route (crate + parachute), then Stop leaves nothing
            var fl = new List<string>(); var nl = new List<string>();
            RsShowWindow(1); SimSetSpeed(_rsUi, 32); _rsUi.Follow.ButtonPressed = false;
            string r1 = RsStart(1, true);
            if (r1.StartsWith("ok"))
            {
                var s1 = _rs; bool rotors = s1.H.Heli != null && s1.H.Rotors.Count >= 2;
                while (_rs == s1 && !(s1.Guards.Count == s1.H.Passengers && s1.Guards.All(g => g.There)) && s1.H.Time < 900f) RsStep(s1, SimStep, true);
                RsTick(0f);
                int av = s1.H.Heavies.Count(x => x.Av?.Skel != null && GodotObject.IsInstanceValid(x.Av.Root));
                if (!rotors) fl.Add("no CH47 rotors"); if (av < s1.H.Passengers) fl.Add($"avatars {av}/{s1.H.Passengers}");
                if (_rs != s1) fl.Add("the watched crate run ended by itself");
                nl.Add($"crate event live: {av} avatars at the crate after {SimClock(s1.H.Time)}");
                RsStop("check");
            }
            else nl.Add("(no crate event: " + r1 + ")");
            string r2 = RsStart(0, true);
            if (r2.StartsWith("ok"))
            {
                var s2 = _rs;
                while (_rs == s2 && s2.Crates.Count == 0 && s2.H.Time < 900f) RsStep(s2, SimStep, true);
                RsTick(0f);
                var c = s2.Crates.FirstOrDefault();
                if (c?.Node == null || c.Chute == null || !c.Chute.Visible) fl.Add("dropped crate / parachute not shown");
                while (_rs == s2 && s2.Crates.Any(q => !q.Landed) && s2.H.Time < 900f) RsStep(s2, SimStep, true);
                RsTick(0f);
                if (c?.Chute != null && c.Chute.Visible) fl.Add("parachute still shown after landing");
                nl.Add($"route live: {s2.Crates.Count} crate(s) at {SimClock(s2.H.Time)}");
                RsStop("check");
            }
            else nl.Add("(no CH47 route: " + r2 + ")");
            int left = _simRoot != null ? _simRoot.GetChildren().Count(n => !n.IsQueuedForDeletion() && !n.Name.ToString().StartsWith("RigCrate") && n != _simOilRigClearanceViz) : 0;
            if (left > 0) fl.Add($"{left} node(s) left after Stop");
            return (fl.Count == 0 ? "ok " : "FAIL " + string.Join("; ", fl) + " || ") + string.Join(" | ", nl);
        }
        // headless full run
        int m = cmd == "simcrate" ? 1 : 0;
        string r = RsStart(m, false);
        if (!r.StartsWith("ok")) return "FAIL " + r;
        var s = _rs; var h = s.H; var f2 = new List<string>();
        float landedAt = -1f, guardAt = -1f;
        while (h.State < 3 && h.Time < 2400f)
        {
            RsStep(s, SimStep, false);
            if (h.FirstLanded >= 0f && landedAt < 0f) landedAt = h.Time;
            if (s.Guards.Count > 0 && s.Guards.All(g => g.There) && guardAt < 0f) guardAt = h.Time;
        }
        _rs = null;
        if (h.Bad) f2.Add("unstable");
        if (h.State < 3) f2.Add($"did not finish in {SimClock(h.Time)} ({s.Log[^1]})");
        if (m == 0)
        {
            if (s.Crates.Count != s.Want) f2.Add($"{s.Crates.Count}/{s.Want} crates");
            if (s.Crates.Any(c => !c.Landed)) f2.Add("a crate never landed");
            if (s.Order.Count > 0 && s.Crates.Any(c => SimDist2D(c.P, c.Want) > 15f)) f2.Add("crate far from its drop point: " + string.Join(",", s.Crates.Select(c => SimDist2D(c.P, c.Want).ToString("0"))));
            if (h.TookOffAt < 0f) f2.Add("never left");
        }
        else
        {
            if (h.FirstLanded < 0f) f2.Add("never landed: " + s.Log[^1]);
            else if (h.LandErr > 5f) f2.Add($"landed {h.LandErr:0.0} m from the landing point");
            if (h.HeavyLog.Count != h.Passengers || h.Passengers != Math.Clamp(s.Ev.Cfg.Npcs, 1, 11)) f2.Add($"{h.HeavyLog.Count}/{h.Passengers} heavies (event {s.Ev.Cfg.Npcs})");
            if (guardAt < 0f || s.Guards.Any(g => SimDist2D(U(g.Hv.Pos), s.Crate) > 9f)) f2.Add("heavies did not reach the crate");
            if (h.TookOffAt < 0f || h.TookOffAt - h.FirstLanded < 7.9f) f2.Add($"take-off at {h.TookOffAt:0.0}");
        }
        return (f2.Count == 0 ? "ok " : "FAIL " + string.Join("; ", f2) + " || ") + string.Join(" | ", s.Log) + $" | max tilt {h.MaxTilt:0}°";
    }
}
