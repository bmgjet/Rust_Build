using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Node = Godot.Node;
using NV = System.Numerics.Vector3;
using NQ = System.Numerics.Quaternion;

namespace RustBuild;

// Tools ▸ Simulations: view-only previews of server events (cargo ship patrol + harbor docking, CH47 assault on the oil
// rigs). The game logic is run in Unity space with the server's own numbers at the server's fixed step (Bootstrap sets
// Time.fixedDeltaTime = 1/16 s), N steps per frame for the chosen speed. Models are built without colliders / IO / triggers
// under a "Simulations" node that is not part of the map: nothing is selectable, nothing is saved, everything is freed
// when a simulation stops, its window closes or another map is opened.
public partial class Main
{
    const float SimStep = 0.0625f;
    static readonly int[] SimSpeeds = { 1, 2, 4, 8, 16, 32 };
    Node3D _simRoot; ulong _simWorldId;

    sealed class SimUi
    {
        public PanelContainer Panel; public Label Status; public OptionButton Speed; public CheckBox Follow; public Button Go;
        public int Mult = 1; public float Acc; public bool Paused = false; public Vector3 Last; public bool HasLast;
        public bool Following => Follow != null && Follow.ButtonPressed;
    }

    static NV U(Vector3 g) => new(g.X, g.Y, -g.Z);
    static Vector3 G(NV u) => new(u.X, u.Y, -u.Z);
    static Godot.Quaternion G(NQ q) => new Godot.Quaternion(-q.X, -q.Y, q.Z, q.W).Normalized();
    static float SimLerp(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);
    static float SimInvLerp(float a, float b, float v) => a == b ? 0f : Math.Clamp((v - a) / (b - a), 0f, 1f);
    static float SimMoveTowards(float v, float to, float d) => Math.Abs(to - v) <= d ? to : v + Math.Sign(to - v) * d;
    static NV SimNorm(NV v) { float l = v.Length(); return l > 1e-5f ? v / l : NV.Zero; }
    static NV SimDir2D(NV aimAt, NV from) => SimNorm(new NV(aimAt.X - from.X, 0f, aimAt.Z - from.Z));
    static float SimDist2D(NV a, NV b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    static string SimClock(float s) { s = Math.Max(0f, s); int m = (int)(s / 60f); return $"{m}:{(int)(s - m * 60f):00}"; }

    // Terrain height at Unity (x, z); beyond the terrain is open ocean (the height map would clamp to its edge).
    float SimTerrainU(float ux, float uz) => Math.Abs(ux) > _heightSize * 0.5f || Math.Abs(uz) > _heightSize * 0.5f ? -100f : SampleTerrain(ux, -uz);

    Node3D SimRoot()
    {
        if (_simRoot == null || !GodotObject.IsInstanceValid(_simRoot)) { _simRoot = new Node3D { Name = "Simulations" }; AddChild(_simRoot); }
        return _simRoot;
    }

    // A prefab's model without colliders / triggers / IO / animators (PlayItems.cs), parented under the simulation root.
    Node3D SimModel(string path, Transform3D xf)
    {
        var n = PiBuildModel(path, xf);
        if (n == null) return null;
        foreach (var gi in n.FindChildren("*", "GeometryInstance3D", true, false).OfType<GeometryInstance3D>()) { gi.VisibilityRangeBegin = 0; gi.VisibilityRangeEnd = 0; }
        SimRoot().AddChild(n);
        return n;
    }

    static void SimFree(Node n) { if (n != null && GodotObject.IsInstanceValid(n)) n.QueueFree(); }

    // Godot transform of a GameObject relative to its prefab root (the root's own transform is not applied when placed).
    static Transform3D SimRootXf(GameObject g)
    {
        var x = Transform3D.Identity;
        for (var cur = g; cur != null;)
        {
            cur.EnsureLinks();
            var f = GoFather(cur);
            if (f == null || cur.m_Transform == null) break;
            x = LocalTransform(cur.m_Transform) * x;
            cur = f;
        }
        return x;
    }

    static Transform3D SimXfOf(AssetStudio.Transform t)
    {
        if (t == null || !t.m_GameObject.TryGet<GameObject>(out var g)) return Transform3D.Identity;
        return SimRootXf(g);
    }

    // Every MonoBehaviour of the given classes in a prefab tree (cached per prefab path).
    readonly Dictionary<string, List<(GameObject go, MonoBehaviour mb, string cls)>> _simScanCache = new(StringComparer.OrdinalIgnoreCase);
    List<(GameObject go, MonoBehaviour mb, string cls)> SimScan(string path)
    {
        if (path == null) return new();
        if (_simScanCache.TryGetValue(path, out var l)) return l;
        l = new();
        _simScanCache[path] = l;
        var root = ResolveDataGo(path);
        if (root == null) return l;
        var stack = new Stack<GameObject>(); stack.Push(root);
        var seen = new HashSet<long>();
        while (stack.Count > 0)
        {
            var g = stack.Pop();
            if (g == null || !seen.Add(g.m_PathID)) continue;
            g.EnsureLinks();
            foreach (var cp in g.m_Components)
                if (cp.TryGet<AssetStudio.Object>(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && SimScanClasses.Contains(ms.m_ClassName))
                    l.Add((g, mb, ms.m_ClassName));
            foreach (var ch in GoChildren(g)) stack.Push(ch);
        }
        return l;
    }
    static readonly HashSet<string> SimScanClasses = new() { "BasePath", "CH47LandingZone", "CH47ReinforcementListener", "ComputerStation", "CCTV_RC", "HarborProximityEntity" };

    static System.Collections.Specialized.OrderedDictionary SimFields(MonoBehaviour mb) { try { return mb.ToType(); } catch { return null; } }

    // ---------------------------------------------------------------- built entities (PlayTagGo hook)
    // Computer stations, CCTV cameras and harbor proximity entities (swing bridge, container block) as they are built,
    // nested in monuments or placed: the node built for the GameObject plus its MonoBehaviour.
    const int SimKStation = 1, SimKCctv = 2, SimKHarborEnt = 3;
    sealed class SimTagged { public Node3D Host; public GameObject Go; public MonoBehaviour Mb; public int Kind; }
    readonly List<SimTagged> _simTagged = new();
    readonly Dictionary<(SerializedFile, long), (int kind, MonoBehaviour mb)> _simTagCache = new();

    void SimTagGo(GameObject go, Node3D host)
    {
        if (host == null || go?.m_Components == null) return;
        var key = (go.assetsFile, go.m_PathID);
        if (!_simTagCache.TryGetValue(key, out var e))
        {
            e = (0, null);
            foreach (var cp in go.m_Components)
            {
                if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour m || !m.m_Script.TryGet(out var ms)) continue;
                int k = ms.m_ClassName switch { "ComputerStation" => SimKStation, "CCTV_RC" => SimKCctv, "HarborProximityEntity" => SimKHarborEnt, _ => PlayModeDoorsBarricadesKind(ms.m_ClassName) };   // PlayModeDoorsBarricades.cs: doors, barricades, monument blockers
                if (k != 0) { e = (k, m); break; }
            }
            _simTagCache[key] = e;
        }
        if (e.kind != 0) _simTagged.Add(new SimTagged { Host = host, Go = go, Mb = e.mb, Kind = e.kind });
    }

    List<SimTagged> SimTaggedLive(int kind)
    {
        _simTagged.RemoveAll(t => !GodotObject.IsInstanceValid(t.Host));
        return _simTagged.Where(t => t.Kind == kind && t.Host.IsInsideTree() && t.Host.IsVisibleInTree() && (_simRoot == null || !_simRoot.IsAncestorOf(t.Host))).ToList();
    }

    // ---------------------------------------------------------------- window
    SimUi SimMakeUi(string name, string title, string intro, Action go, Action closed, Action<VBoxContainer> extra)
    {
        var ui = new SimUi();
        var vs = GetViewport().GetVisibleRect().Size;
        ui.Panel = new PanelContainer { Name = name, Position = new Vector2(Mathf.Max(20f, vs.X - 440f), 140) };
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        box.AddChild(new Label { Text = intro, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) });
        extra?.Invoke(box);
        CoopSimUiRow(box);   // CoopSimSync.cs: who runs simulations in a co-op session
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        row.AddChild(new Label { Text = "Speed" });
        ui.Speed = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "How fast the simulation runs compared to the server" };
        foreach (var s in SimSpeeds) ui.Speed.AddItem($"×{s}");
        ui.Speed.ItemSelected += i => ui.Mult = SimSpeeds[Math.Clamp((int)i, 0, SimSpeeds.Length - 1)];
        row.AddChild(ui.Speed);
        ui.Follow = new CheckBox { Text = "Follow camera", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "The camera moves along with the simulated vehicle (you can still fly and look around)" };
        row.AddChild(ui.Follow);
        box.AddChild(row);
        ui.Go = new Button { Text = "Start", FocusMode = Control.FocusModeEnum.None };
        ui.Go.Pressed += go;
        box.AddChild(ui.Go);
        ui.Status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        box.AddChild(ui.Status);
        ui.Panel.AddChild(box);
        MakeFloating(ui.Panel, title, 380, 240);
        ui.Panel.VisibilityChanged += () => { if (GodotObject.IsInstanceValid(ui.Panel) && !ui.Panel.Visible) closed(); };
        return ui;
    }

    static void SimSetSpeed(SimUi ui, int mult)
    {
        int i = Array.IndexOf(SimSpeeds, mult); if (i < 0) i = 0;
        ui.Mult = SimSpeeds[i];
        if (ui.Speed != null) ui.Speed.Selected = i;
    }

    // Fixed server steps for this frame at the chosen speed (capped so a slow frame never stalls the editor).
    static int SimSteps(SimUi ui, float dt)
    {
        if (ui.Paused) return 0;
        ui.Acc += Math.Clamp(dt, 0f, 0.25f) * ui.Mult;
        int n = (int)(ui.Acc / SimStep);
        ui.Acc -= n * SimStep;
        return Math.Min(n, 1200);
    }

    // Follow camera: keep the camera's offset to the moving object (the user can still fly and look around).
    void SimFollow(SimUi ui, Vector3 pos)
    {
        if (ui.HasLast && ui.Following && !_playMode && _cam != null) _cam.GlobalPosition += pos - ui.Last;
        ui.Last = pos; ui.HasLast = true;
    }

    // _Process hook: runs in the editor and in play mode.
    void SimTick(float dt)
    {
        CoopSyncCoopSyncTick(dt);   // CoopSimSync.cs / CoopSpawnSync.cs: co-op simulations + world state
        if (world == null || !GodotObject.IsInstanceValid(world))
        {
            if (_cargo != null) CargoStop("the map was closed");
            if (_ch47 != null) Ch47Stop("the map was closed");
            if (_simOilRigClearanceLast != null || _simOilRigClearanceCheck != null) Ch47ColClear();
            if (_apc != null || _apcCheck != null || _apcLast != null) ApcClear();   // SimApc.cs
            if (_tr != null || _trLast != null) TrMapGone("the map was closed");   // TrainTest.cs
            return;
        }
        ulong wid = world.GetInstanceId();
        if (wid != _simWorldId)
        {
            _simWorldId = wid;
            if (_cargo != null) CargoStop("another map was opened");
            if (_ch47 != null) Ch47Stop("another map was opened");
            RigCratesClear();
            _simScanCache.Clear();
            Ch47ColClear(); _simOilRigClearanceFaces.Clear();
            ApcClear(); _apcParts = null;
            TrMapGone("another map was opened");   // TrainTest.cs
        }
        CargoTick(dt);
        Ch47Tick(dt);
        Ch47ColTick(dt);
        ApcTick(dt);
        RigCratesTick(dt);
        RsTick(dt);   // SimRouteRuns.cs: CH47 route / crate event runs
        TrainTick(dt);   // TrainTest.cs: train test
        BrdTick(dt);   // SimRoadBradley.cs: road Bradley
    }
}
