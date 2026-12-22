using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using NV = System.Numerics.Vector3;

namespace RustBuild;

// Cargo ship test (Tools ▸ Simulations ▸ Cargo Ship): the server's CargoShip event on the open map.
//   • Spawn: TriggeredEventSpawn (TerrainMeta.RandomPointOffshore, avoidDeepSea: north / east / south side, size − 100 m
//     out from the centre) or the docking test spawn (TriggeredEventSpawnDockingTest: ocean path node approach + 5,
//     facing the harbor's first docking node). The ship floats at the water line (WaterLine 0.35 m above the root).
//   • Patrol: FindInitialNode 2 s after spawn, then the nodes of the map's cargo path (oceanpathpoints, or the path the
//     server would generate when the map has none: BaseBoat.GenerateOceanPatrolPath(200), PathCargo.cs) in decreasing
//     index order, 80 m arrival radius; UpdateShip turning (2.5°/s × turnScale) and throttle (8 m/s × throttle) as on the
//     server.
//   • Harbors: every monument with a "CargoShip" BasePath (the harbor's CargoNotifier path). Approach node = the patrol
//     node closest to the docking path's first node (×20 when the line between them crosses land). On reaching it:
//     approach the docking nodes at their maxVelocityOnApproach (8 m arrival, 6.5°/s, 5 m/s × throttle), dock at the
//     node with speed 0 for dock_time (480 s, horn 60 s before), leave along the rest of the path, resume the patrol.
//     The harbor's HarborProximityManager moves (swing bridge, container block) follow the docking progress.
//   • After all harbors: egress after max(event time left of 50 min, 1170 s while a locked crate is aboard), heading
//     straight out from the map centre, despawned after egress_duration (10 min) or 10 km out.
public partial class Main
{
    const float CargoDockTime = 480f, CargoEventSeconds = 50f * 60f, CargoEgressSeconds = 600f, CargoWaterLine = 0.35f, CargoCrateWait = 900f * 1.3f;
    const string CargoShipPath = "assets/content/vehicles/boats/cargoship/cargoshiptest.prefab";

    sealed class CargoHarbor
    {
        public string Name = ""; public NV[] Nodes; public string[] NodeNames; public float[] MaxVel; public int Approach = -1; public float Length;
        public List<HarborMove> Moves = new();
    }
    sealed class HarborMove
    {
        public Node3D Host; public Transform3D Orig, Min, Max; public float[] T, V; public bool[] Step; public bool Toggle; public float Speed, State;
    }
    sealed class CargoSim
    {
        public Node3D Ship, PathViz; public List<NV> Path = new(); public List<CargoHarbor> Harbors = new(); public bool TempPath;
        public NV Pos, Vel; public float Yaw, Throttle, TurnScale, TurnSpeed, LastSpeed = 0.3f, Life, Time;
        public int Target = -1, HarborIx, ApproachNode, DockCount; public bool Approach, LookAhead, Docked, Egress, Dead, Started;
        public float EgressAt = -1f, DespawnAt = -1f, LeaveAt = -1f;
        public readonly List<(float at, string what)> Timers = new();
        public readonly List<string> Log = new();
        public int Arrivals, BadArrivals; public float MaxOffPath;
        public bool Finished => DockCount == Harbors.Count;
    }
    CargoSim _cargo; SimUi _cargoUi; OptionButton _cargoStartOpt; bool _cargoGenerating;

    // ---------------------------------------------------------------- window
    void ToggleCargoSimWindow()
    {
        if (_cargoUi != null && GodotObject.IsInstanceValid(_cargoUi.Panel) && _cargoUi.Panel.Visible) { _cargoUi.Panel.Visible = false; return; }
        CargoShowWindow();
    }

    void CargoShowWindow()
    {
        if (_cargoUi == null || !GodotObject.IsInstanceValid(_cargoUi.Panel))
        {
            _cargoUi = SimMakeUi("CargoSimPanel", "Cargo Ship Test",
                "Spawns a cargo ship that drives the map's cargo path and docks at the harbors the way the server runs the event. View only: nothing is saved.",
                () => { if (_cargo != null) CargoStop("stopped"); else _ = CargoStart(-2, true); },
                () => { if (_cargo != null) CargoStop("window closed"); },
                box =>
                {
                    var row = new HBoxContainer();
                    row.AddChild(new Label { Text = "Start" });
                    _cargoStartOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Where the ship appears" };
                    row.AddChild(_cargoStartOpt);
                    box.AddChild(row);
                });
        }
        CargoFillStartOptions();
        _cargoUi.Panel.Visible = true; _cargoUi.Panel.MoveToFront();
        CargoUiRefresh();
    }

    void CargoFillStartOptions()
    {
        if (_cargoStartOpt == null) return;
        int keep = Math.Max(0, _cargoStartOpt.Selected);
        _cargoStartOpt.Clear();
        _cargoStartOpt.AddItem("Offshore, like the server event");
        foreach (var h in CargoFindHarbors()) _cargoStartOpt.AddItem($"Near {h.Name} (docking test)");
        _cargoStartOpt.Selected = Math.Min(keep, _cargoStartOpt.ItemCount - 1);
    }

    void CargoUiRefresh()
    {
        if (_cargoUi == null || !GodotObject.IsInstanceValid(_cargoUi.Panel)) return;
        _cargoUi.Go.Text = _cargo != null ? "Stop" : "Start";
        _cargoUi.Go.Disabled = _cargoGenerating;
        if (_cargoStartOpt != null) _cargoStartOpt.Disabled = _cargo != null;
    }

    // ---------------------------------------------------------------- harbors
    readonly Dictionary<string, (NV[] nodes, string[] names, float[] vel)> _cargoHarborInfo = new(StringComparer.OrdinalIgnoreCase);

    // Docking path of a harbor prefab (prefab-root Unity space): the BasePath on the "CargoShip" object (CargoNotifier.cargoPath).
    (NV[] nodes, string[] names, float[] vel) CargoHarborInfo(string path)
    {
        if (_cargoHarborInfo.TryGetValue(path, out var r)) return r;
        r = default;
        foreach (var (go, mb, cls) in SimScan(path))
        {
            if (cls != "BasePath" || go.m_Name != "CargoShip") continue;
            var f = SimFields(mb);
            if (f?["nodes"] is not System.Collections.IList list) continue;
            var nodes = new List<NV>(); var names = new List<string>(); var vel = new List<float>();
            foreach (var e in list)
            {
                if (PPtrOf<MonoBehaviour>(e, mb.assetsFile) is not { } pp || !pp.TryGet(out var nmb) || !nmb.m_GameObject.TryGet<GameObject>(out var ngo)) continue;
                nodes.Add(U(SimRootXf(ngo).Origin)); names.Add(ngo.m_Name);
                vel.Add(IOF(SimFields(nmb), "maxVelocityOnApproach", -1f));
            }
            if (nodes.Count >= 2) { r = (nodes.ToArray(), names.ToArray(), vel.ToArray()); break; }
        }
        _cargoHarborInfo[path] = r;
        return r;
    }

    List<CargoHarbor> CargoFindHarbors()
    {
        var l = new List<CargoHarbor>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins);
            if (p == null || !p.Contains("/monument/", StringComparison.OrdinalIgnoreCase)) continue;
            var info = CargoHarborInfo(p);
            if (info.nodes == null) continue;
            var xf = ins.Node.GlobalTransform;
            var h = new CargoHarbor { Name = System.IO.Path.GetFileNameWithoutExtension(p), NodeNames = info.names, MaxVel = info.vel };
            h.Nodes = info.nodes.Select(n => U(xf * G(n))).ToArray();
            for (int i = 0; i < h.Nodes.Length - 1; i++) h.Length += NV.Distance(h.Nodes[i], h.Nodes[i + 1]);
            h.Moves = HarborMovesFor(ins, p);
            l.Add(h);
        }
        return l;
    }

    // HarborProximityManager.Moves of the harbor prefabs. Server-only component (stripped from the client files): the
    // reference points, minimum / maximum transforms and animation curves below are read from the server's harbor_1 /
    // harbor_2 prefabs. Curve segments with an infinite tangent are stepped (Unity AnimationCurve).
    static readonly (string prefab, NV at, NV minP, float minYaw, NV maxP, float maxYaw, float[] t, float[] v, bool[] step, bool toggle, float speed)[] HarborMoveTable =
    {
        ("harbor_1", new(85.5f, 2f, 42.75f), new(85.5f, 2f, 42.75f), 0f, new(85.5f, 2f, 42.75f), 90f, new[] { 0f, 0.16f, 0.51f, 1f }, new[] { 0f, 0.998f, 0f, 0f }, new[] { true, true, false }, true, 0.05f),
        ("harbor_2", new(45.7f, 1.75f, -85.55f), new(45.7f, 1.75f, -85.55f), 90f, new(45.7f, 1.75f, -85.55f), 180f, new[] { 0f, 0.1f, 0.51f, 1f }, new[] { 0f, 1f, 0f, 0f }, new[] { true, true, false }, true, 0.05f),
        ("harbor_2", new(67.21f, -2.21f, 81.03f), new(67.21f, -2.21f, 81.03f), 0f, new(67.21f, -6.5f, 81.03f), 0f, new[] { 0f, 0.49f, 0.522f, 0.655f, 1f }, new[] { 0f, 0f, 1f, 1f, 0f }, new[] { false, false, false, false }, false, 1f),
    };

    List<HarborMove> HarborMovesFor(Inst ins, string path)
    {
        var l = new List<HarborMove>();
        string nm = System.IO.Path.GetFileNameWithoutExtension(path);
        var ents = SimTaggedLive(SimKHarborEnt).Where(t => ins.Node.IsAncestorOf(t.Host)).ToList();
        var xf = ins.Node.GlobalTransform;
        foreach (var m in HarborMoveTable)
        {
            if (!nm.Equals(m.prefab, StringComparison.OrdinalIgnoreCase)) continue;
            var at = xf * G(m.at);
            var host = ents.Select(t => t.Host).Where(h => new Vector2(h.GlobalPosition.X - at.X, h.GlobalPosition.Z - at.Z).Length() < 3f).FirstOrDefault();   // HarborProximityEntity.GetEntity
            if (host == null) continue;
            Transform3D Local(NV p, float yaw) => new(new Basis(Vector3.Up, -Mathf.DegToRad(yaw)), G(p));
            l.Add(new HarborMove { Host = host, Orig = host.Transform, Min = xf * Local(m.minP, m.minYaw), Max = xf * Local(m.maxP, m.maxYaw), T = m.t, V = m.v, Step = m.step, Toggle = m.toggle, Speed = m.speed });
        }
        return l;
    }

    static float HarborCurve(HarborMove m, float t)
    {
        if (t <= m.T[0]) return m.V[0];
        for (int i = 0; i < m.T.Length - 1; i++)
        {
            if (t > m.T[i + 1]) continue;
            if (m.Step[i]) return m.V[i];
            float s = (t - m.T[i]) / Math.Max(1e-6f, m.T[i + 1] - m.T[i]);
            return m.V[i] + (m.V[i + 1] - m.V[i]) * (s * s * (3f - 2f * s));   // zero tangents
        }
        return m.V[^1];
    }

    static void HarborApply(HarborMove m, float f, float dt)
    {
        float v = HarborCurve(m, f);
        m.State = m.Toggle ? SimMoveTowards(m.State, v, dt * m.Speed) : v;
        if (!GodotObject.IsInstanceValid(m.Host)) return;
        var q = m.Min.Basis.GetRotationQuaternion().Slerp(m.Max.Basis.GetRotationQuaternion(), m.State);
        m.Host.GlobalTransform = new Transform3D(new Basis(q), m.Min.Origin.Lerp(m.Max.Origin, m.State));
    }

    // BasePath.GetPathProgress
    static float CargoPathProgress(NV[] n, NV p)
    {
        float acc = 0f;
        for (int i = 0; i < n.Length - 1; i++)
        {
            var a = n[i]; var b = n[i + 1];
            var d = SimNorm(a - b); var d2 = SimNorm(a - p); var d3 = SimNorm(b - p);
            float t1 = NV.Dot(d, d2), t2 = NV.Dot(-d, d3);
            if (i == 0 && t1 < 0f) return 0f;
            if (t1 > -0.1f && t2 > -0.1f) return acc + NV.Distance(a, p);
            acc += NV.Distance(a, b);
        }
        return acc;
    }

    // CalculateHarborApproachNodes: line of sight approximated on the height map (a 3 m sphere 3 m above the water line).
    void CargoApproachNodes(CargoSim s)
    {
        foreach (var h in s.Harbors)
        {
            float best = float.MaxValue; int bi = -1;
            var p0 = h.Nodes[0];
            for (int j = 0; j < s.Path.Count; j++)
            {
                float d = NV.Distance(s.Path[j], p0);
                if (!CargoLineClear(s.Path[j], p0)) d *= 20f;
                if (d < best) { best = d; bi = j; }
            }
            h.Approach = bi;
        }
    }

    bool CargoLineClear(NV a, NV b)
    {
        float len = SimDist2D(a, b); int n = Math.Max(2, (int)(len / 4f));
        for (int i = 1; i < n; i++)
        {
            var p = NV.Lerp(a, b, i / (float)n);
            if (SimTerrainU(p.X, p.Z) > p.Y) return false;
        }
        return true;
    }

    // ---------------------------------------------------------------- start / stop
    // startIx: -2 = from the window, -1 = offshore event spawn, k = docking test at harbor k.
    async System.Threading.Tasks.Task<string> CargoStart(int startIx, bool withModel, List<NV> givenPath = null)
    {
        if (withModel && givenPath == null && CsCargoStartGate(startIx)) return "sent to the host";   // CoopSimSync.cs: runs on the co-op host
        if (_cargo != null) CargoStop("restarted");
        if (_world == null || world == null) return CargoSay("Open a map first.");
        if (startIx == -2) startIx = (_cargoStartOpt?.Selected ?? 0) - 1;
        var s = new CargoSim { Harbors = CargoFindHarbors() };
        if (givenPath != null) { s.Path = givenPath; s.TempPath = _oceanViz == null; }
        else if (_oceanViz?.Data?.nodes != null && _oceanViz.Data.nodes.Length >= 3)
            s.Path = _oceanViz.Data.nodes.Select(n => new NV(n.x, n.y, n.z)).ToList();
        else
        {
            if (_cargoGenerating) return "busy";
            _cargoGenerating = true; CargoUiRefresh();
            try { s.Path = await CargoTempPath(); }
            finally { _cargoGenerating = false; CargoUiRefresh(); }
            if (s.Path == null || s.Path.Count < 3) return CargoSay("The map has no cargo ship path and none could be generated (Path Tools ▸ Cargo).");
            s.TempPath = true;
        }
        CargoApproachNodes(s);
        var rng = new System.Random();
        if (startIx >= 0 && startIx < s.Harbors.Count && s.Harbors[startIx].Approach >= 0)
        {
            var h = s.Harbors[startIx];
            var v = s.Path[(h.Approach + 5) % s.Path.Count];   // the server indexes approachNode + 5 directly
            s.Pos = new NV(v.X, -CargoWaterLine, v.Z);
            s.Yaw = Mathf.RadToDeg(MathF.Atan2(h.Nodes[0].X - s.Pos.X, h.Nodes[0].Z - s.Pos.Z));
            s.Log.Add($"docking test spawn near {h.Name}");
        }
        else
        {
            float size = Math.Min(_heightSize, 4000f) - 100f, k = (float)(rng.NextDouble() * 2 - 1);
            int side = rng.Next(3);   // north / east / south (avoidDeepSea removes west)
            var p = side == 0 ? new NV(k * size, 0, size) : side == 1 ? new NV(size, 0, k * size) : new NV(k * size, 0, -size);
            s.Pos = new NV(p.X, -CargoWaterLine, p.Z);
            s.Log.Add($"event spawn {(side == 0 ? "north" : side == 1 ? "east" : "south")} at {p.X:F0}, {p.Z:F0}");
        }
        s.Timers.Add((2f, "find"));
        if (s.Finished) s.Timers.Add((Math.Max(CargoEventSeconds, 120f), "egress"));   // no harbors: ServerInit
        _cargo = s;
        if (withModel)
        {
            s.Ship = SimModel(CargoShipPath, CargoXf(s));
            if (s.Ship == null) { _cargo = null; return CargoSay("The cargo ship model was not found in the game files."); }
            if (s.TempPath)
            {
                var pts = s.Path.Select(G).ToList(); pts.Add(pts[0]);
                var am = BuildBlobRibbon(pts, 4f, false, 0.5f, out _);
                if (am != null)
                {
                    s.PathViz = new MeshInstance3D { Name = "CargoTempPath", Mesh = am, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                        MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(0.3f, 0.9f, 1f, 0.45f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled } };
                    SimRoot().AddChild(s.PathViz);
                }
            }
            if (_cargoUi != null && _cargoUi.Following) FocusEntity(G(s.Pos) + new Vector3(0, 20, 0), 260f);
            if (_cargoUi != null) { _cargoUi.HasLast = false; _cargoUi.Acc = 0; }
        }
        s.Started = true;
        CargoUiRefresh();
        string msg = $"cargo ship spawned; {s.Path.Count} path nodes{(s.TempPath ? " (generated, not saved)" : "")}, {s.Harbors.Count} harbor(s): {string.Join(", ", s.Harbors.Select(h => $"{h.Name} at node {h.Approach}"))}";
        GD.Print("[cargosim] " + msg);
        CargoSay(msg);
        return "ok " + msg;
    }

    string CargoSay(string s) { if (_cargoUi != null && GodotObject.IsInstanceValid(_cargoUi.Status)) _cargoUi.Status.Text = s; return s; }

    // The path the server generates for a map without one (WorldSetup: BaseBoat.GenerateOceanPatrolPath(200)), view only.
    async System.Threading.Tasks.Task<List<NV>> CargoTempPath()
    {
        var b = BusyBegin("Cargo ship path (the server generates one for this map)", true);
        try
        {
            BusyReport(b, 0f, "sampling terrain heights…");
            await BusyFrames(1);
            var st = await BusyWorker(b, _ => CargoGridBegin());
            foreach (var done in CargoGridColliders(st))
            {
                BusyReport(b, 0.05f + 0.15f * done / Math.Max(1, st.Total), $"colliders {done} / {st.Total}");
                await BusyYield(b);
                if (b.Cancelled) return null;
            }
            var g = await BusyWorker(b, _ => { CargoMarkColliders(st); return CargoGridEnd(st, out int _); });
            var pts = await BusyWorker(b, ct => CargoPasses(g, 200f, 100000, out _, out _, (f, p) => BusyReport(b, 0.25f + 0.75f * f, $"pass {p:N0}"), ct));
            if (b.Cancelled || pts == null) return null;
            return pts.Select(p => new NV(p.X, 0f, p.Y)).ToList();
        }
        finally { BusyEnd(b); }
    }

    void CargoStop(string why)
    {
        if (CsStopHook(CsCargo, why)) return;   // CoopSimSync.cs
        var s = _cargo;
        _cargo = null;
        if (s == null) return;
        foreach (var h in s.Harbors) foreach (var m in h.Moves) if (GodotObject.IsInstanceValid(m.Host)) m.Host.Transform = m.Orig;
        SimFree(s.Ship); SimFree(s.PathViz);
        GD.Print($"[cargosim] stopped ({why}) after {SimClock(s.Time)}");
        CargoSay($"Simulation {why}. {(s.Log.Count > 0 ? "Last: " + s.Log[^1] : "")}");
        CargoUiRefresh();
    }

    static Transform3D CargoXf(CargoSim s) => new(new Basis(Vector3.Up, -Mathf.DegToRad(s.Yaw)), G(s.Pos));

    // ---------------------------------------------------------------- per frame
    void CargoTick(float dt)
    {
        if (CsMirrorTick(CsCargo, dt)) return;   // CoopSimSync.cs: the co-op host's run
        var s = _cargo;
        if (s == null || !s.Started || _cargoUi == null) return;
        int n = SimSteps(_cargoUi, dt);
        for (int i = 0; i < n && !s.Dead; i++) CargoStep(s, SimStep);
        if (s.Dead) { CargoStop("finished: " + s.Log[^1]); return; }
        if (s.Ship != null && GodotObject.IsInstanceValid(s.Ship)) s.Ship.GlobalTransform = CargoXf(s);
        SimFollow(_cargoUi, G(s.Pos));
        CargoSay(CargoStatus(s));
    }

    string CargoStatus(CargoSim s)
    {
        string what;
        if (s.Target < 0) what = "Spawned, looking for the nearest path node…";
        else if (s.Egress) what = $"Egress: leaving the map, despawns in {SimClock(s.DespawnAt - s.Time)}";
        else if (s.Docked) what = $"Docked at {s.Harbors[s.HarborIx].Name}, leaves in {SimClock(s.LeaveAt - s.Time)}";
        else if (s.Approach) { var h = s.Harbors[s.HarborIx]; what = $"Harbor {h.Name}: heading to {h.NodeNames[s.ApproachNode]} ({s.ApproachNode + 1}/{h.Nodes.Length})"; }
        else what = $"Patrol: heading to path node {s.Target}/{s.Path.Count}{(s.Finished && s.EgressAt > 0 ? $", egress in {SimClock(s.EgressAt - s.Time)}" : "")}";
        return $"{what}\nSpeed {s.Vel.Length():0.0} m/s · throttle {s.Throttle:0.00} · harbors {s.DockCount}/{s.Harbors.Count} · event time {SimClock(s.Life)} (×{_cargoUi?.Mult ?? 1})" +
               (s.TempPath ? "\nThis map has no cargo path: using the one the server would generate (not saved)." : "");
    }

    // ---------------------------------------------------------------- CargoShip.FixedUpdate
    void CargoStep(CargoSim s, float dt)
    {
        s.Time += dt;
        for (int i = 0; i < s.Timers.Count; i++)
            if (s.Timers[i].at <= s.Time) { var w = s.Timers[i].what; s.Timers.RemoveAt(i--); CargoTimer(s, w); if (s.Dead) return; }
        if (s.Target >= 0 && s.Path.Count > 0)
        {
            CargoDesired(s, out var desired, out var rotNode);
            if (s.Dead) return;
            float thr = CargoThrottle(s, desired);
            CargoUpdateShip(s, thr, desired, rotNode, dt);
            if (NV.Distance(s.Pos, desired) < (s.Approach ? 8f : 80f)) CargoArrive(s, desired);
            if (s.Approach) { var h = s.Harbors[s.HarborIx]; float f = Math.Clamp(CargoPathProgress(h.Nodes, s.Pos) / Math.Max(1f, h.Length), 0f, 1f); foreach (var m in h.Moves) HarborApply(m, f, dt); }
            else if (!s.Egress) s.MaxOffPath = Math.Max(s.MaxOffPath, CargoOffPath(s));
        }
        s.Life += dt;
    }

    float CargoOffPath(CargoSim s)
    {
        if (s.Life < 900f) return 0f;   // the ship spawns off the map and has to reach the loop first
        float best = float.MaxValue; int n = s.Path.Count;
        for (int i = 0; i < n; i++)
        {
            var a = s.Path[i]; var b = s.Path[(i + 1) % n];
            var ab = new NV(b.X - a.X, 0, b.Z - a.Z); var ap = new NV(s.Pos.X - a.X, 0, s.Pos.Z - a.Z);
            float t = Math.Clamp(NV.Dot(ap, ab) / Math.Max(1e-4f, ab.LengthSquared()), 0f, 1f);
            best = Math.Min(best, (ap - ab * t).Length());
        }
        return best;
    }

    void CargoTimer(CargoSim s, string what)
    {
        switch (what)
        {
            case "find": s.Target = CargoClosestNode(s); s.Log.Add($"{SimClock(s.Time)} heading for path node {s.Target}"); break;
            case "horn": s.Log.Add($"{SimClock(s.Time)} horn (leaving in 60 s)"); break;
            case "leave":   // LeaveHarbor
                s.Docked = false; s.ApproachNode++; s.LeaveAt = -1f;
                s.Log.Add($"{SimClock(s.Time)} horn, leaving {s.Harbors[s.HarborIx].Name}");
                break;
            case "egress":   // StartEgress
                if (!s.Approach && !s.Egress) { s.Egress = true; s.DespawnAt = s.Time + CargoEgressSeconds; s.Timers.Add((s.DespawnAt, "destroy")); s.Log.Add($"{SimClock(s.Time)} egress started"); }
                break;
            case "destroy": s.Dead = true; s.Log.Add($"{SimClock(s.Time)} despawned (egress time over)"); break;
        }
    }

    int CargoClosestNode(CargoSim s)
    {
        int bi = 0; float best = float.MaxValue;
        for (int i = 0; i < s.Path.Count; i++) { float d = (s.Path[i] - s.Pos).LengthSquared(); if (d < best) { best = d; bi = i; } }
        return bi;
    }

    void CargoDesired(CargoSim s, out NV desired, out NV rotNode)
    {
        if (s.Approach)
        {
            var h = s.Harbors[s.HarborIx];
            int ix = s.LookAhead ? Math.Min(s.ApproachNode + 1, h.Nodes.Length - 1) : s.ApproachNode;
            rotNode = h.Nodes[ix];
            desired = h.Nodes[Math.Min(s.ApproachNode, h.Nodes.Length - 1)];
            return;
        }
        desired = s.Path[s.Target];
        rotNode = NV.Zero;
        if (s.Egress)
        {
            var o = SimNorm(new NV(s.Pos.X, 0, s.Pos.Z));
            desired = s.Pos + o * 10000f;
            if (s.Pos.LengthSquared() > 1e8f) { s.Dead = true; s.Log.Add($"{SimClock(s.Time)} despawned (10 km out)"); }
        }
    }

    float CargoThrottle(CargoSim s, NV desired)
    {
        float yr = Mathf.DegToRad(s.Yaw);
        var fwd = new NV(MathF.Sin(yr), 0, MathF.Cos(yr));
        float num = SimInvLerp(0f, 1f, NV.Dot(fwd, SimNorm(desired - s.Pos)));
        if (s.Approach)
        {
            var h = s.Harbors[s.HarborIx];
            float mv = h.MaxVel[Math.Min(s.ApproachNode, h.Nodes.Length - 1)];
            if (mv > 0f) s.LastSpeed = mv;
            num = num < 0.1f ? 0.1f : num > s.LastSpeed ? s.LastSpeed : num;
        }
        return num;
    }

    void CargoUpdateShip(CargoSim s, float desiredThrottle, NV desired, NV rotNode, float dt)
    {
        var dir = SimNorm(desired - s.Pos); dir.Y = 0f;
        float yr = Mathf.DegToRad(s.Yaw);
        var fwd = new NV(MathF.Sin(yr), 0, MathF.Cos(yr)); var right = new NV(MathF.Cos(yr), 0, -MathF.Sin(yr));
        float num = NV.Dot(right, dir);
        float rate = s.Approach ? 6.5f : 2.5f;
        float n3 = SimInvLerp(0.05f, 0.5f, Math.Abs(num));
        if (n3 == 0f && NV.Dot(dir, -fwd) >= 0.95f) n3 = 1f;
        s.TurnScale = SimLerp(s.TurnScale, n3, dt * 0.2f);
        s.TurnSpeed = rate * s.TurnScale * (num < 0f ? -1f : 1f);
        if (!s.Approach) s.Yaw += dt * s.TurnSpeed;
        s.Throttle = SimLerp(s.Throttle, desiredThrottle, dt * 0.2f);
        var vel = fwd * (8f * s.Throttle);
        if (s.Approach)
        {
            vel = dir * s.Throttle * 5f;
            var r2 = SimNorm(rotNode - s.Pos); r2.Y = 0f;
            if (r2 != NV.Zero) s.Yaw += Mathf.Wrap(Mathf.RadToDeg(MathF.Atan2(r2.X, r2.Z)) - s.Yaw, -180f, 180f) * Math.Clamp(dt * 0.1f, 0f, 1f);
        }
        if (s.Docked) vel = NV.Zero;
        s.Vel = vel;
        s.Pos += vel * dt;
        s.Yaw = Mathf.Wrap(s.Yaw, -180f, 180f);
    }

    void CargoArrive(CargoSim s, NV at)
    {
        if (s.Approach)
        {
            var h = s.Harbors[s.HarborIx];
            if (s.ApproachNode >= h.Nodes.Length - 1)
            {
                // EndHarborApproach
                s.Approach = false; s.ApproachNode = 0;
                s.Target = CargoClosestNode(s);
                foreach (var m in h.Moves) HarborApply(m, 0f, SimStep);
                s.Log.Add($"{SimClock(s.Time)} horn, left {h.Name} at {h.NodeNames[^1]}, back on the path at node {s.Target}");
                if (s.Finished)
                {
                    float wait = Math.Max(CargoEventSeconds - s.Life, CargoCrateWait);
                    s.EgressAt = s.Time + wait; s.Timers.Add((s.EgressAt, "egress"));
                    s.Log.Add($"{SimClock(s.Time)} all harbors visited, egress in {SimClock(wait)}");
                }
                return;
            }
            // AdvanceHarborApproach
            s.ApproachNode++;
            s.LookAhead = true;
            if (h.MaxVel[s.ApproachNode] == 0f)
            {
                s.Docked = true; s.LeaveAt = s.Time + CargoDockTime;
                s.Timers.Add((s.Time + CargoDockTime - 60f, "horn")); s.Timers.Add((s.LeaveAt, "leave"));
                s.Log.Add($"{SimClock(s.Time)} docked at {h.Name} ({h.NodeNames[s.ApproachNode - 1]})");
            }
            return;
        }
        s.Arrivals++;
        int prev = s.Target;
        s.Target = (s.Target - 1 + s.Path.Count) % s.Path.Count;
        if (NV.Distance(at, s.Path[prev]) > 0.01f) s.BadArrivals++;
        if (s.Finished) return;
        for (int i = 0; i < s.Harbors.Count; i++)
        {
            if (s.Harbors[i].Approach != s.Target) continue;
            // StartHarborApproach
            s.HarborIx = i; s.Approach = true; s.DockCount++; s.LookAhead = false;
            foreach (var m in s.Harbors[i].Moves) { m.State = 0f; HarborApply(m, 0f, 0f); }
            s.Log.Add($"{SimClock(s.Time)} horn, approaching {s.Harbors[i].Name} from path node {s.Target}");
            break;
        }
    }


    string CargoCheck()
    {
        if (_cargo != null) CargoStop("check");
        var harbors = CargoFindHarbors();
        var fails = new List<string>(); var notes = new List<string>();
        if (harbors.Count == 0) return "FAIL no harbors on this map";
        List<NV> path = _oceanViz?.Data?.nodes?.Length >= 3 ? _oceanViz.Data.nodes.Select(n => new NV(n.x, n.y, n.z)).ToList() : null;
        if (path == null) { var g = BuildCargoGrid(out _); var pts = CargoPasses(g, 200f, 100000, out _, out _, null, default); path = pts?.Select(p => new NV(p.X, 0f, p.Y)).ToList(); notes.Add("path generated"); }
        if (path == null || path.Count < 3) return "FAIL no cargo path";
        for (int run = -1; run < harbors.Count; run++)
        {
            var s = new CargoSim { Harbors = CargoFindHarbors(), Path = path };
            CargoApproachNodes(s);
            if (s.Harbors.Any(h => h.Approach < 0)) { fails.Add("approach node missing"); break; }
            if (run >= 0)
            {
                var h0 = s.Harbors[run]; var v = s.Path[(h0.Approach + 5) % s.Path.Count];
                s.Pos = new NV(v.X, -CargoWaterLine, v.Z); s.Yaw = Mathf.RadToDeg(MathF.Atan2(h0.Nodes[0].X - s.Pos.X, h0.Nodes[0].Z - s.Pos.Z));
            }
            else { float size = Math.Min(_heightSize, 4000f) - 100f; s.Pos = new NV(0.3f * size, -CargoWaterLine, size); }
            s.Timers.Add((2f, "find"));
            var docks = new List<(string h, float dockAt, float leaveAt, int lastNode)>();
            bool wasDocked = false, wasApproach = false; float dockedAt = 0; int decreasing = 0, wrongDir = 0, lastTarget = -1; float egressAt = -1;
            while (!s.Dead && s.Time < 4f * 3600f)
            {
                CargoStep(s, SimStep);
                if (!s.Approach && !wasApproach && lastTarget >= 0 && s.Target != lastTarget) { if (s.Target == (lastTarget - 1 + s.Path.Count) % s.Path.Count) decreasing++; else wrongDir++; }
                if (!s.Approach) lastTarget = s.Target;
                wasApproach = s.Approach;
                if (s.Docked && !wasDocked) dockedAt = s.Time;
                if (!s.Docked && wasDocked) docks.Add((s.Harbors[s.HarborIx].Name, dockedAt, s.Time, s.ApproachNode));
                wasDocked = s.Docked;
                if (s.Egress && egressAt < 0) egressAt = s.Time;
            }
            string tag = run < 0 ? "offshore" : $"test@{harbors[run].Name}";
            if (!s.Dead) fails.Add($"{tag}: not despawned after 4 h ({CargoStatus(s).Replace('\n', ' ')})");
            if (s.DockCount != s.Harbors.Count) fails.Add($"{tag}: docked {s.DockCount}/{s.Harbors.Count}");
            if (docks.Count != s.Harbors.Count) fails.Add($"{tag}: dock/leave cycles {docks.Count}");
            foreach (var d in docks) if (Math.Abs(d.leaveAt - d.dockAt - CargoDockTime) > SimStep * 1.5f) fails.Add($"{tag}: dock time {d.leaveAt - d.dockAt:F1}s at {d.h}");
            if (s.BadArrivals > 0) fails.Add($"{tag}: {s.BadArrivals} arrivals not at the target node");
            if (wrongDir > 0) fails.Add($"{tag}: {wrongDir} target changes against the path order");
            if (egressAt < 0) fails.Add($"{tag}: no egress");
            else if (s.Dead && Math.Abs(s.Time - egressAt - CargoEgressSeconds) > 1f && s.Pos.LengthSquared() < 1e8f) fails.Add($"{tag}: despawned {s.Time - egressAt:F0}s after egress");
            if (s.MaxOffPath > 120f) fails.Add($"{tag}: {s.MaxOffPath:F0} m off the path while patrolling");
            notes.Add($"{tag}: {string.Join(",", docks.Select(d => $"{d.h} dock {SimClock(d.dockAt)}"))} egress {SimClock(egressAt)} end {SimClock(s.Time)} arrivals {s.Arrivals} maxOff {s.MaxOffPath:F0}m");
        }
        // live run with the model: start, a few seconds, stop → no leftovers, bridge restored
        var moves = harbors.SelectMany(h => h.Moves).ToList();
        var orig = moves.Select(m => m.Host.Transform).ToList();
        var t0 = CargoStart(0, true, path);
        if (!t0.IsCompleted || _cargo == null) fails.Add("live start failed: " + (t0.IsCompleted ? t0.Result : "pending"));
        else
        {
            for (float t = 0; t < 900f && !_cargo.Docked; t += SimStep) CargoStep(_cargo, SimStep);
            foreach (var h in _cargo.Harbors) foreach (var m in h.Moves) HarborApply(m, 0.3f, 100f);
            int nodes = _simRoot?.GetChildCount() ?? 0;
            CargoStop("check");
            for (int i = 0; i < moves.Count; i++) if (!moves[i].Host.Transform.IsEqualApprox(orig[i])) fails.Add("harbor part not restored: " + moves[i].Host.Name);
            notes.Add($"live: {nodes} sim node(s), {moves.Count} harbor move(s)");
        }
        return (fails.Count == 0 ? "ok " : "FAIL " + string.Join("; ", fails) + " || ") + string.Join(" | ", notes);
    }
}
