using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using Node = Godot.Node;

namespace RustBuild;

// Tools ▸ Simulations ▸ Train Test: the game's train driven over every rail of the map, its body checked against the
// colliders of every placed prefab and the terrain (the CH47 clearance collision world, SimOilRigClearance.cs). View only.
//   • Tracks = the game's TrainTrackSplines: each map Rail path (GenerateRailMeshes.AddTrackSpline: nodes + 0.41 m,
//     PathInterpolator tangents, LUT 0.25 m) and every active TrainTrackSpline inside placed prefabs (trainyard, stations,
//     train tunnels, track pieces; points / tangents / lutInterval from the prefab). Positions along a spline come from the
//     cubic Hermite LUT like WorldSplineData. CollateTrainTracks: a spline is split where another spline's end meets one of
//     its inner nodes (junction), ends < 0.1 m apart with tangents < 10° apart are linked.
//   • The train: TrainCar.SetTheRestFromFrontWheelData — the front bogie pivot sits on the spline, the rear pivot
//     distFrontToBackWheel further back along the linked tracks (end of line: the rear stops at the end and the front is
//     moved forward), the car looks from the rear pivot to the front pivot. Wagons follow front wheel to front wheel at
//     the coupling distances (DistFrontWheelToBackCoupling + DistFrontWheelToFrontCoupling). Every piece of track is driven
//     front-wheel start → end, so every branch of every junction gets driven.
//   • Body = the car's render meshes measured in 3 m slices along its length (bogies / wheels below the pivot + 0.25 m
//     are left out: they ride on the rails). Contact with a solid collider = collision; within the clearance margin
//     (sideways / above) = near miss. Rail meshes ("Railway") and triggers are skipped like TriggerTrainCollisions does.
//     Terrain: the body's underside / sides below the height map, on map rails and above-ground prefab rails (rails in
//     tunnels are below the terrain by design; terrain holes are skipped).
public partial class Main
{
    static readonly (string label, string path)[] TrEngines =
    {
        ("Locomotive", "assets/content/vehicles/trains/locomotive/locomotive.entity.prefab"),
        ("Workcart (above ground)", "assets/content/vehicles/trains/workcart/workcart_aboveground.entity.prefab"),
        ("Workcart", "assets/content/vehicles/trains/workcart/workcart.entity.prefab"),
    };
    static readonly (string label, string path)[] TrWagons =
    {
        ("Wagon A", "assets/content/vehicles/trains/wagons/trainwagona.entity.prefab"),
        ("Wagon B", "assets/content/vehicles/trains/wagons/trainwagonb.entity.prefab"),
        ("Wagon C", "assets/content/vehicles/trains/wagons/trainwagonc.entity.prefab"),
        ("Ore wagon", "assets/content/vehicles/trains/wagons/trainwagonunloadable.entity.prefab"),
        ("Fuel wagon", "assets/content/vehicles/trains/wagons/trainwagonunloadablefuel.entity.prefab"),
        ("Loot wagon", "assets/content/vehicles/trains/wagons/trainwagonunloadableloot.entity.prefab"),
        ("Caboose", "assets/content/vehicles/trains/caboose/traincaboose.entity.prefab"),
    };
    const float TrRailLift = 0.41f, TrLinkDist = 0.1f, TrLinkDeg = 10f, TrUnder = 0.25f, TrStep = 0.5f, TrBaseSpeed = 12f, TrSlice = 3f;
    // layers a train meets: Default, Deployed, World, Construction, Terrain (prefab rocks / cliffs), Tree, Vehicle_Large, Vehicle_World
    const uint TrMaskBase = (1u << 0) | (1u << 8) | (1u << 16) | (1u << 21) | (1u << 23) | (1u << 30) | (1u << 27) | (1u << 15);

    sealed class TrSpline
    {
        public Vector3[] P, T; public float Lut = 0.25f; public string Name = ""; public int Group; public float GroupOff; public bool MapRail;
        public Vector3[] S; public float[] D; public float Len;
        public readonly List<(int s, int end)>[] Links = { new(), new() };
    }
    sealed class TrGroup { public string Name; public PathViz Path; public Inst Ins; public readonly List<int> Pieces = new(); public float Len; public bool Joined, Decor; }
    sealed class TrCarSpec { public string Path, Label; public Vector3 FrontPivot; public float WB, FWtoFC, FWtoBC, Reach; public readonly List<ChinookPart> Parts = new(); public ChinookPart Env; public Vector3 Size; public string Info = ""; }
    struct TrPos { public int S; public float D; public bool Fwd; }
    sealed class TrHit
    {
        public Inst Ins; public Node3D Host; public string Name, Rail = "", Car = "", Bit; public bool Terrain; public int Sev = 9, Samples, Group; public float Along, AlongEnd;
        public Vector3 Point, Local; public readonly List<Aabb> Boxes = new();
    }
    sealed class TrRun
    {
        public List<TrSpline> Sp; public List<TrGroup> Groups; public List<int> Order = new(); public List<TrCarSpec> Cars; public ChinookWorld W;
        public float Margin; public bool Terrain, Animate, Finished, Cancelled, Dirty; public int Oi; public float D, Driven, Total; public int Steps; public double Ms, BuildMs;
        public readonly List<TrHit> Hits = new(); public readonly Dictionary<object, TrHit> ByKey = new(); public TrHit TerrRun; public int TerrGroup = -1;
        public readonly List<(Vector3 p, int sev, bool brk)> Trail = new(); public float NextTrail; public string Verdict = "", What = ""; public bool Clear;
        public readonly List<Node3D> Models = new(); public readonly List<Transform3D> Poses = new(); public int DeadEnds, Skipped;
        public List<TrCarSpec> Above, Below, ModelSet; public readonly Dictionary<int, bool> Under = new();
        public readonly List<int[]> PoseGroups = new(); public bool Instant; public int OwnSkipped;   // rail36 (TrainTestInstant.cs)
    }

    SimUi _trUi; TrRun _tr, _trLast; Node3D _trViz; double _trVizT;
    OptionButton _trUiRail, _trUiEngine, _trUiWagon; SpinBox _trUiWagons, _trUiMargin; CheckBox _trUiTerrain, _trUiAnim; Button _trUiAll, _trUiSel, _trUiSelB, _trUiClr;
    Label _trUiVerdict, _trUiProg; ProgressBar _trUiBar; ItemList _trUiList; readonly List<TrHit> _trUiRows = new();
    int _trOptEngine, _trOptWagon, _trOptWagons; float _trOptMargin = 0.3f; bool _trOptTerrain = true, _trOptAnim = true;
    List<TrSpline> _trSp; List<TrGroup> _trGroups; string _trSig;
    readonly Dictionary<string, TrCarSpec> _trCarCache = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<(Transform3D gx, Vector3[] p, Vector3[] t, float lut, string name)>> _trPrefabSp = new(StringComparer.OrdinalIgnoreCase);
    readonly List<int> _trCand = new();

    // ---------------------------------------------------------------- window
    void ToggleTrainSimWindow()
    {
        if (_trUi != null && GodotObject.IsInstanceValid(_trUi.Panel) && _trUi.Panel.Visible) { _trUi.Panel.Visible = false; return; }
        TrShowWindow();
    }

    void TrShowWindow()
    {
        if (_trUi == null || !GodotObject.IsInstanceValid(_trUi.Panel))
        {
            _trUi = SimMakeUi("TrainSimPanel", "Train Test",
                "Drives the game's train over the rails of the map and checks that it doesn't run into anything: power poles, rocks, trees, buildings, monuments or terrain over the track. View only: nothing on the map is changed.",
                () => { if (_tr != null) TrStop("cancelled"); else TrStart(-1); },
                () => { if (_tr != null) TrStop("window closed"); },
                box => TrUi(box));
            _trUi.Go.Text = "Run all rails";
            _trUi.Go.TooltipText = "Drive every rail of the map: map rails, trainyard and station tracks, train tunnels and track pieces (every branch of every junction)";
            _trUiAll = _trUi.Go;
            SimSetSpeed(_trUi, 8);
            // speed / follow above the rail choice, both run buttons side by side
            var speedRow = _trUi.Speed.GetParent<Control>(); var vb = speedRow.GetParent<VBoxContainer>();
            vb.MoveChild(speedRow, _trUiRailRow.GetIndex());
            _trUiAll.GetParent().RemoveChild(_trUiAll);
            _trUiAll.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; _trUiSel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            _trUiRunRow.AddChild(_trUiAll); _trUiRunRow.MoveChild(_trUiAll, 0);
        }
        TrFillRails();
        _trUi.Panel.Visible = true; _trUi.Panel.MoveToFront();
        TrUiRefresh();
    }

    void TrUi(VBoxContainer box)
    {
        HBoxContainer Row() { var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 8); box.AddChild(r); return r; }
        var r0 = Row();
        r0.AddChild(new Label { Text = "Train" });
        _trUiEngine = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "The engine at the front of the train. The game runs locomotives on the rails above ground and workcarts in the train tunnels" };
        _trUiEngine.AddItem("Like the game (locomotive above ground, workcart in tunnels)");
        foreach (var e in TrEngines) _trUiEngine.AddItem(e.label);
        _trUiEngine.Selected = _trOptEngine; _trUiEngine.ItemSelected += i => _trOptEngine = (int)i;
        r0.AddChild(_trUiEngine);
        var r1 = Row();
        r1.AddChild(new Label { Text = "Wagons" });
        _trUiWagons = new SpinBox { MinValue = 0, MaxValue = 6, Step = 1, Value = _trOptWagons, CustomMinimumSize = new Vector2(80, 0), TooltipText = "Wagons coupled behind the engine (longer trains swing wider on curves)" };
        _trUiWagons.ValueChanged += v => _trOptWagons = (int)v;
        r1.AddChild(_trUiWagons);
        _trUiWagon = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Which wagon to couple" };
        foreach (var w in TrWagons) _trUiWagon.AddItem(w.label);
        _trUiWagon.Selected = _trOptWagon; _trUiWagon.ItemSelected += i => _trOptWagon = (int)i;
        r1.AddChild(_trUiWagon);
        var r2 = Row();
        r2.AddChild(new Label { Text = "Clearance" });
        _trUiMargin = new SpinBox { MinValue = 0, MaxValue = 3, Step = 0.05, Value = _trOptMargin, Suffix = "m", CustomMinimumSize = new Vector2(96, 0), TooltipText = "Extra space the train should keep to the sides and above (0 = only real contact counts). Anything inside it is listed as a near miss" };
        _trUiMargin.ValueChanged += v => _trOptMargin = (float)v;
        r2.AddChild(_trUiMargin);
        _trUiTerrain = new CheckBox { Text = "Terrain", ButtonPressed = _trOptTerrain, FocusMode = Control.FocusModeEnum.None, TooltipText = "Also check for terrain over the track (rails buried in a hillside or under raised ground)" };
        _trUiTerrain.Toggled += on => _trOptTerrain = on;
        r2.AddChild(_trUiTerrain);
        _trUiAnim = new CheckBox { Text = "Show the train", ButtonPressed = _trOptAnim, FocusMode = Control.FocusModeEnum.None, TooltipText = "Watch the train drive at the chosen speed. Off: check every rail as fast as possible without the animation" };
        _trUiAnim.Toggled += on => _trOptAnim = on;
        r2.AddChild(_trUiAnim);
        var r3 = Row();
        r3.AddChild(new Label { Text = "Rail" });
        _trUiRail = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(220, 0), TooltipText = "The rail for Run selected rail (the rail selected in Path Tools, or a selected prefab with tracks, is picked when the window opens)" };
        _trUiRail.FitToLongestItem = false;
        r3.AddChild(_trUiRail);
        _trUiRailRow = r3;
        var r3b = Row(); _trUiRunRow = r3b;
        _trUiSel = new Button { Text = "Run selected rail", FocusMode = Control.FocusModeEnum.None, TooltipText = "Drive only the chosen rail" };
        _trUiSel.Pressed += () => { if (_tr != null) TrStop("cancelled"); else TrStart(Math.Max(0, _trUiRail.Selected)); };
        r3b.AddChild(_trUiSel);
        TrainTestInstantUi(r3b);   // TrainTestInstant.cs
        _trUiBar = new ProgressBar { MinValue = 0, MaxValue = 1, Step = 0.001, ShowPercentage = true, CustomMinimumSize = new Vector2(360, 14), Visible = false };
        box.AddChild(_trUiBar);
        _trUiProg = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        box.AddChild(_trUiProg);
        var r4 = Row();
        _trUiSelB = new Button { Text = "Select hit prefabs", FocusMode = Control.FocusModeEnum.None, Disabled = true, TooltipText = "Select every prefab the train runs into, to move or delete them" };
        _trUiSelB.Pressed += () => TrSelectHits();
        _trUiClr = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None, TooltipText = "Remove the driven track line and the markers" };
        _trUiClr.Pressed += TrClear;
        r4.AddChild(_trUiSelB); r4.AddChild(_trUiClr);
        _trUiVerdict = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        _trUiVerdict.AddThemeFontSizeOverride("font_size", 15);
        box.AddChild(_trUiVerdict);
        _trUiList = new ItemList { AutoHeight = true, CustomMinimumSize = new Vector2(360, 0), FocusMode = Control.FocusModeEnum.None, Visible = false, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, MaxTextLines = 1 };
        _trUiList.ItemSelected += i => TrPick((int)i);
        var sc = new ScrollContainer { CustomMinimumSize = new Vector2(360, 0), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        sc.AddChild(_trUiList); _trUiList.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        box.AddChild(sc);
        _trUiScroll = sc;
        TrainTestAutoFixTrainUi(box, r4);   // TrainTestAutoFix.cs: Auto fix
    }
    ScrollContainer _trUiScroll; HBoxContainer _trUiRailRow, _trUiRunRow;

    void TrFillRails()
    {
        if (_trUiRail == null || !GodotObject.IsInstanceValid(_trUiRail)) return;
        TrTracks();
        int keep = Math.Max(0, _trUiRail.Selected);
        _trUiRail.Clear();
        foreach (var g in _trGroups) _trUiRail.AddItem($"{g.Name} ({g.Len:0} m)");
        if (_trGroups.Count == 0) _trUiRail.AddItem("(no rails on this map)");
        int pick = Math.Min(keep, _trUiRail.ItemCount - 1);
        if (_selPath != null && PathTypeOf(_selPath) == "Rail") { int i = _trGroups.FindIndex(g => g.Path == _selPath); if (i >= 0) pick = i; }
        else if (_selection.Count > 0) { int i = _trGroups.FindIndex(g => g.Ins != null && _selection.Contains(g.Ins)); if (i >= 0) pick = i; }
        _trUiRail.Selected = pick;
    }

    void TrUiRefresh()
    {
        if (_trUi == null || !GodotObject.IsInstanceValid(_trUi.Panel)) return;
        bool run = _tr != null;
        _trUiAll.Text = run ? "Cancel" : "Run all rails";
        _trUiAll.Disabled = !run && (_trGroups == null || _trGroups.Count == 0);
        _trUiSel.Visible = !run; TrainTestInstantSync(run);   // TrainTestInstant.cs
        _trUiSel.Disabled = !run && (_trGroups == null || _trGroups.Count == 0);
        foreach (var c in new Control[] { _trUiEngine, _trUiWagon, _trUiWagons, _trUiMargin, _trUiTerrain, _trUiAnim, _trUiRail })
            if (c is BaseButton b) b.Disabled = run; else if (c is SpinBox s) s.Editable = !run; else if (c is OptionButton o) o.Disabled = run;
        _trUiBar.Visible = run;
        var r = _tr ?? _trLast;
        if (run) { _trUiBar.Value = r.Total > 0 ? r.Driven / r.Total : 0; _trUi.Status.Text = ""; }
        _trUiProg.Text = r == null ? (_trGroups == null ? "" : $"{_trGroups.Count} rail(s), {_trGroups.Sum(g => g.Len) / 1000f:0.0} km of track on this map.")
            : run ? $"{r.What}: {r.Driven / 1000f:0.00} / {r.Total / 1000f:0.00} km · {r.Hits.Count(h => h.Sev == 0)} collision(s), {r.Hits.Count(h => h.Sev == 3)} near miss(es)"
            : $"{r.Driven / 1000f:0.00} km driven ({r.What}), {r.Steps} positions checked in {r.Ms / 1000.0:0.0} s.";
        TrUiList();
    }

    void TrSay(string s, bool? ok)
    {
        if (_trUiVerdict == null || !GodotObject.IsInstanceValid(_trUiVerdict)) return;
        _trUiVerdict.Text = s;
        _trUiVerdict.AddThemeColorOverride("font_color", ok == true ? new Color(0.5f, 0.9f, 0.55f) : ok == false ? new Color(1f, 0.45f, 0.4f) : new Color(0.9f, 0.92f, 0.95f));
    }

    void TrUiList()
    {
        if (_trUiList == null || !GodotObject.IsInstanceValid(_trUiList)) return;
        var run = _tr ?? _trLast;
        _trUiList.Clear(); _trUiRows.Clear();
        if (run == null) { TrSay("", null); _trUiList.Visible = false; _trUiSelB.Disabled = true; TrainTestAutoFixTrainSync(); return; }
        int cols = run.Hits.Count(x => x.Sev == 0);
        if (run.Finished) TrSay(run.Verdict, run.Clear);
        else TrSay(cols > 0 ? $"✗ {cols} collision(s) so far" : run.Hits.Count > 0 ? $"⚠ {run.Hits.Count} near miss(es) so far" : "Checking while the train drives…", cols > 0 ? false : null);
        foreach (var h in run.Hits.OrderBy(x => x.Sev).ThenBy(x => x.Group).ThenBy(x => x.Along))
        {
            string where = h.Terrain && h.AlongEnd > h.Along + 1f ? $"{h.Along:0}–{h.AlongEnd:0} m" : $"{h.Along:0} m";
            int i = _trUiList.AddItem($"{(h.Sev == 0 ? "✗" : "⚠ near:")} {h.Name}{(h.Bit != null ? $" ({h.Bit})" : "")} · {h.Rail} · {where}");
            _trUiList.SetItemTooltip(i, $"{h.Name}{(h.Bit != null ? $" ({h.Bit})" : "")}\n{(h.Sev == 0 ? (h.Terrain ? $"The terrain is over the track: the {h.Car} would dig into it" : $"The {h.Car} runs into it") : $"Within {run.Margin:0.##} m of the {h.Car} (inside the clearance, no contact)")}\n{h.Rail}, {where} along the rail\nat {h.Point.X:0}, {h.Point.Y:0}, {-h.Point.Z:0}\nClick to fly there{(h.Ins != null ? " and select it" : "")}");
            _trUiList.SetItemCustomFgColor(i, (h.Sev == 0 ? new Color(1f, 0.25f, 0.2f) : new Color(1f, 0.85f, 0.2f)).Lightened(0.25f));
            _trUiRows.Add(h);
        }
        _trUiList.Visible = _trUiList.ItemCount > 0;
        if (_trUiScroll != null) _trUiScroll.CustomMinimumSize = new Vector2(360, Mathf.Min(280, 14 + 28 * _trUiList.ItemCount));
        _trUiSelB.Disabled = !run.Hits.Any(r => r.Sev == 0 && InstAlive(r.Ins));
        TrainTestAutoFixTrainSync();   // TrainTestAutoFix.cs
    }

    void TrPick(int i)
    {
        if (i < 0 || i >= _trUiRows.Count) return;
        var h = _trUiRows[i];
        if (InstAlive(h.Ins) && !SelBlocked(h.Ins)) Select(h.Ins);
        if (_trUi != null) _trUi.Follow.ButtonPressed = false;
        FocusEntity(h.Point, 25f);
    }

    int TrSelectHits()
    {
        var list = (_tr ?? _trLast)?.Hits.Where(r => r.Sev == 0 && InstAlive(r.Ins) && r.Ins.Node.IsInsideTree() && !SelBlocked(r.Ins) && !EntProxySet.Contains(r.Ins)).Select(r => r.Ins).Distinct().ToList() ?? new List<Inst>();
        if (list.Count == 0) return 0;
        _selection.Clear(); _selection.AddRange(list); SetPrimaryBox(list[0]);
        return list.Count;
    }

    // ---------------------------------------------------------------- tracks (TrainTrackSplines)
    // A prefab's active TrainTrackSplines in prefab-root Godot space (cached per prefab path).
    List<(Transform3D gx, Vector3[] p, Vector3[] t, float lut, string name)> TrPrefabSplines(string path)
    {
        if (string.IsNullOrEmpty(path)) return new();
        if (_trPrefabSp.TryGetValue(path, out var l)) return l;
        l = new(); _trPrefabSp[path] = l;
        string lp = path.ToLowerInvariant();
        if (RailScanSkip.Any(lp.Contains)) return l;
        var root = ResolveDataGo(path);
        if (root == null) return l;
        var stack = new Stack<GameObject>(); stack.Push(root); var seen = new HashSet<long>();
        while (stack.Count > 0)
        {
            var g = stack.Pop();
            if (g == null || !seen.Add(g.m_PathID)) continue;
            g.EnsureLinks();
            if (!g.m_IsActive && g != root) continue;
            foreach (var cp in g.m_Components)
            {
                if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms) || ms.m_ClassName != "TrainTrackSpline") continue;
                var f = SimFields(mb);
                if (f == null || f["points"] is not System.Collections.IList pts || pts.Count < 2) continue;
                var tg = f["tangents"] as System.Collections.IList;
                var p = new Vector3[pts.Count]; var t = new Vector3[pts.Count];
                for (int i = 0; i < pts.Count; i++) { var u = VolVec3(pts[i]); p[i] = new Vector3(u.X, u.Y, -u.Z); }
                for (int i = 0; i < pts.Count; i++)
                {
                    var u = tg != null && i < tg.Count ? VolVec3(tg[i]) : Vector3.Zero; t[i] = new Vector3(u.X, u.Y, -u.Z);
                    if (t[i].LengthSquared() < 1e-10f) t[i] = (p[Math.Min(i + 1, p.Length - 1)] - p[Math.Max(i - 1, 0)]).Normalized();
                }
                l.Add((SimRootXf(g), p, t, Math.Clamp(IOF(f, "lutInterval", 0.25f), 0.05f, 100f), g.m_Name));
            }
            foreach (var ch in GoChildren(g)) stack.Push(ch);
        }
        return l;
    }

    // PathInterpolator.RecalculateTangents
    static Vector3[] TrTangents(Vector3[] p)
    {
        bool circ = p[0].DistanceTo(p[^1]) < 0.1f; var t = new Vector3[p.Length];
        for (int i = 0; i < p.Length; i++)
        {
            int a = i - 1, b = i + 1;
            if (a < 0) a = circ ? p.Length - 2 : 0;
            if (b > p.Length - 1) b = circ ? 1 : p.Length - 1;
            t[i] = (p[b] - p[a]).Normalized();
        }
        return t;
    }

    // WorldSplineData LUT: PathInterpolator.GetPointCubicHermite every lutInterval, arc length accumulated.
    static void TrLut(TrSpline s)
    {
        var p = s.P; int n = p.Length; float chord = 0f;
        for (int i = 0; i + 1 < n; i++) chord += p[i].DistanceTo(p[i + 1]);
        float step = chord / n;
        Vector3 H(float dist)
        {
            if (chord <= 0f) return p[0];
            float x = dist / chord * (n - 1); int i = (int)x;
            if (x <= 0f) return p[0];
            if (x >= n - 1) return p[^1];
            float u = x - i, u2 = u * u, u3 = u2 * u;
            return (2 * u3 - 3 * u2 + 1) * p[i] + (u3 - 2 * u2 + u) * (s.T[i] * step) + (-2 * u3 + 3 * u2) * p[i + 1] + (u3 - u2) * (s.T[i + 1] * step);
        }
        var pts = new List<Vector3> { p[0] }; var ds = new List<float> { 0f };
        float len = 0f; var last = p[0];
        for (float d = s.Lut; d < chord; d += s.Lut) { var q = H(d); len += q.DistanceTo(last); pts.Add(q); ds.Add(len); last = q; }
        len += p[^1].DistanceTo(last); pts.Add(p[^1]); ds.Add(len);
        s.S = pts.ToArray(); s.D = ds.ToArray(); s.Len = len;
    }

    static Vector3 TrAt(TrSpline s, float d)
    {
        if (d <= 0f) return s.S[0];
        if (d >= s.Len) return s.S[^1];
        int lo = 0, hi = s.D.Length - 1;
        while (hi - lo > 1) { int m = (lo + hi) >> 1; if (s.D[m] <= d) lo = m; else hi = m; }
        float seg = s.D[hi] - s.D[lo];
        return seg > 1e-6f ? s.S[lo].Lerp(s.S[hi], (d - s.D[lo]) / seg) : s.S[lo];
    }

    static Vector3 TrEndDir(TrSpline s, int end) => end == 0 ? (s.S[0] - s.S[Math.Min(1, s.S.Length - 1)]).Normalized() : (s.S[^1] - s.S[Math.Max(0, s.S.Length - 2)]).Normalized();   // outward

    // All tracks of the open map (rebuilt when paths / prefabs change).
    void TrTracks()
    {
        string sig = $"{_pathVizes.Count}|{instances.Count}|{_pathVizes.Sum(p => p.Data?.nodes?.Length ?? 0)}|{(_pathVizes.Count > 0 ? _pathVizes.Select(p => p.Data?.nodes is { Length: > 0 } n ? n[0].x + n[^1].z : 0f).Sum() : 0f):F2}|{world?.GetInstanceId()}|{instances.Count(InstAlive)}";
        if (_trSp != null && sig == _trSig) return;
        _trSig = sig;
        var raw = new List<TrSpline>(); var groups = new List<TrGroup>();
        foreach (var pv in _pathVizes)
        {
            if (pv.BlobKind != 0 || PathTypeOf(pv) != "Rail" || pv.Data?.nodes == null || pv.Data.nodes.Length < 2) continue;
            bool ny = PathUsesNodeY(pv.Data);
            var p = pv.Data.nodes.Select(n => new Vector3(n.x, (ny ? n.y : SampleTerrain(n.x, -n.z)) + TrRailLift, -n.z)).ToArray();
            groups.Add(new TrGroup { Name = pv.Data.name ?? "Rail", Path = pv });
            raw.Add(new TrSpline { P = p, T = TrTangents(p), Lut = 0.25f, Name = pv.Data.name ?? "Rail", Group = groups.Count - 1, MapRail = true });
        }
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !ins.Node.IsVisibleInTree()) continue;
            var sl = TrPrefabSplines(InstPath(ins));
            if (sl.Count == 0) continue;
            var xf = ins.Node.GlobalTransform;
            string nm = System.IO.Path.GetFileNameWithoutExtension(InstPath(ins));
            groups.Add(new TrGroup { Name = $"{nm}{(sl.Count > 1 ? $" ({sl.Count} tracks)" : "")}", Ins = ins });
            int k = 0;
            foreach (var (gx, lp, lt, lut, gn) in sl)
            {
                var w = xf * gx;
                raw.Add(new TrSpline { P = lp.Select(q => w * q).ToArray(), T = lt.Select(q => w.Basis * q).ToArray(), Lut = lut, Name = sl.Count > 1 ? $"{nm} track {++k}" : nm, Group = groups.Count - 1 });
            }
        }
        // CollateTrainTracks: split at junctions (another spline's end on an inner node, tangents parallel either way)
        var ends = new List<(Vector3 p, Vector3 t, int s)>();
        for (int i = 0; i < raw.Count; i++)
        {
            var s = raw[i];
            ends.Add((s.P[0], s.T[0].Normalized(), i)); ends.Add((s.P[^1], s.T[^1].Normalized(), i));
        }
        var grid = new Dictionary<(int, int, int), List<int>>();
        for (int e = 0; e < ends.Count; e++) { var k = TrCell(ends[e].p); if (!grid.TryGetValue(k, out var l)) grid[k] = l = new(); l.Add(e); }
        var sp = new List<TrSpline>();
        float cosMax = Mathf.Cos(Mathf.DegToRad(TrLinkDeg));
        for (int i = 0; i < raw.Count; i++)
        {
            var s = raw[i]; var cuts = new List<int>();
            if (s.P.Length > 3)
                for (int ni = 1; ni < s.P.Length - 1; ni++)
                {
                    var tn = s.T[ni].Normalized(); bool cut = false;
                    foreach (var e in TrNear(grid, s.P[ni]))
                    {
                        var en = ends[e];
                        if (en.s == i || en.p.DistanceSquaredTo(s.P[ni]) >= TrLinkDist * TrLinkDist) continue;
                        if (Mathf.Abs(en.t.Dot(tn)) > cosMax) { cut = true; break; }
                    }
                    if (cut) cuts.Add(ni);
                }
            if (cuts.Count == 0) { sp.Add(s); continue; }
            int a = 0;
            foreach (int c in cuts.Append(s.P.Length - 1))
            {
                sp.Add(new TrSpline { P = s.P[a..(c + 1)], T = s.T[a..(c + 1)], Lut = s.Lut, Name = s.Name, Group = s.Group, MapRail = s.MapRail });
                a = c;
            }
        }
        foreach (var s in sp) TrLut(s);
        // links between ends
        var eg = new Dictionary<(int, int, int), List<(int s, int end)>>();
        for (int i = 0; i < sp.Count; i++) for (int e = 0; e < 2; e++) { var k = TrCell(e == 0 ? sp[i].S[0] : sp[i].S[^1]); if (!eg.TryGetValue(k, out var l)) eg[k] = l = new(); l.Add((i, e)); }
        for (int i = 0; i < sp.Count; i++)
            for (int e = 0; e < 2; e++)
            {
                var pa = e == 0 ? sp[i].S[0] : sp[i].S[^1]; var oa = TrEndDir(sp[i], e);
                for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
                {
                    var k = TrCell(pa); if (!eg.TryGetValue((k.Item1 + dx, k.Item2 + dy, k.Item3 + dz), out var l)) continue;
                    foreach (var (j, f) in l)
                    {
                        if (j == i && f == e) continue;
                        var pb = f == 0 ? sp[j].S[0] : sp[j].S[^1];
                        if (pa.DistanceSquaredTo(pb) >= TrLinkDist * TrLinkDist || oa.Dot(-TrEndDir(sp[j], f)) <= cosMax) continue;
                        if (!sp[i].Links[e].Contains((j, f))) sp[i].Links[e].Add((j, f));
                    }
                }
            }
        foreach (var g in groups) g.Pieces.Clear();
        for (int i = 0; i < sp.Count; i++) { var g = groups[sp[i].Group]; sp[i].GroupOff = g.Len; g.Len += sp[i].Len; g.Pieces.Add(i); }
        // monument tracks not joined to any other track (harbor sidings with parked wagons, …): no train ever gets there
        foreach (var g in groups)
        {
            g.Joined = g.Pieces.Any(i => sp[i].Links.Any(l => l.Any(x => sp[x.s].Group != sp[i].Group)));
            g.Decor = g.Ins != null && !g.Joined && (InstPath(g.Ins) ?? "").Contains("/monument/", StringComparison.OrdinalIgnoreCase);
            if (g.Decor) g.Name += " (not joined)";
        }
        _trSp = sp; _trGroups = groups;
        GD.Print($"[trainsim] tracks: {groups.Count} rail(s), {raw.Count} spline(s) → {sp.Count} piece(s) after junction splits, {sp.Sum(s => s.Len) / 1000f:F2} km, {sp.Sum(s => s.Links[0].Count + s.Links[1].Count) / 2} link(s), {sp.Sum(s => (s.Links[0].Count == 0 ? 1 : 0) + (s.Links[1].Count == 0 ? 1 : 0))} dead end(s)");
    }
    static (int, int, int) TrCell(Vector3 p) => (Mathf.FloorToInt(p.X), Mathf.FloorToInt(p.Y), Mathf.FloorToInt(p.Z));
    static IEnumerable<int> TrNear(Dictionary<(int, int, int), List<int>> g, Vector3 p)
    {
        var k = TrCell(p);
        for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
            if (g.TryGetValue((k.Item1 + dx, k.Item2 + dy, k.Item3 + dz), out var l)) foreach (int e in l) yield return e;
    }

    // TrainTrackSpline.MoveAlongSpline over the linked tracks: m > 0 = towards the train's front. False = end of the line (clamped).
    static bool TrMove(List<TrSpline> sp, ref TrPos p, float m)
    {
        for (int guard = 0; guard < 256; guard++)
        {
            var s = sp[p.S];
            float nd = p.D + (p.Fwd ? m : -m);
            if (nd >= 0f && nd <= s.Len) { p.D = nd; return true; }
            int end = nd > s.Len ? 1 : 0;
            float rem = end == 1 ? nd - s.Len : -nd;
            if (s.Links[end].Count == 0) { p.D = end == 1 ? s.Len : 0f; return false; }
            var (t, tend) = s.Links[end][0];
            p.S = t; p.D = tend == 0 ? 0f : sp[t].Len; p.Fwd = (m > 0f) == (tend == 0);
            m = Math.Sign(m) * rem;
            if (rem <= 0f) return true;
        }
        return true;
    }

    // ---------------------------------------------------------------- the train (TrainCar bogies, couplings, measured body)
    TrCarSpec TrCar(string path, string label)
    {
        if (_trCarCache.TryGetValue(path, out var cs)) return cs;
        var root = ResolveDataGo(path);
        if (root == null) return null;
        cs = new TrCarSpec { Path = path, Label = label };
        root.EnsureLinks();
        System.Collections.Specialized.OrderedDictionary f = null; MonoBehaviour tmb = null;
        foreach (var cp in root.m_Components)
            if (cp.TryGet<AssetStudio.Object>(out var c) && c is MonoBehaviour mb && SimFields(mb) is { } d && d.Contains("frontBogiePivot")) { f = d; tmb = mb; break; }
        Vector3? Piv(string k)
        {
            if (f == null || f[k] is not System.Collections.Specialized.OrderedDictionary pp) return null;
            var ptr = new PPtr<AssetStudio.Transform>(Convert.ToInt32(pp["m_FileID"]), Convert.ToInt64(pp["m_PathID"]), tmb.assetsFile);
            return ptr.TryGet(out var t) && t != null ? SimXfOf(t).Origin : null;
        }
        var fp = Piv("frontBogiePivot"); var rp = Piv("rearBogiePivot"); var fc = Piv("frontCoupling"); var rc = Piv("rearCoupling");
        Vector3 bc = Vector3.Zero, be = new(1.5f, 2f, 7f);
        if (f?["bounds"] is System.Collections.Specialized.OrderedDictionary bd) { var c0 = VolVec3(bd["m_Center"]); var e0 = VolVec3(bd["m_Extent"]); bc = new Vector3(c0.X, c0.Y, -c0.Z); be = e0; }
        // measured render meshes (nearest LOD), root-local Godot space
        var verts = new List<Vector3>();
        var model = PiBuildModel(path, Transform3D.Identity);
        if (model != null)
        {
            foreach (var mi in model.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>())
            {
                if (mi.Mesh == null || mi.VisibilityRangeBegin > 0f || mi.Name == "Gizmo") continue;
                var x = Transform3D.Identity; bool vis = true;
                for (Node n = mi; n != null && n != model; n = n.GetParent()) if (n is Node3D n3) { x = n3.Transform * x; if (!n3.Visible) vis = false; }
                if (!vis) continue;
                foreach (var v in mi.Mesh.GetFaces()) verts.Add(x * v);
            }
            model.Free();
        }
        if (verts.Count == 0) { for (int i = 0; i < 8; i++) verts.Add(bc + new Vector3(be.X * ((i & 1) != 0 ? 1 : -1), be.Y * ((i & 2) != 0 ? 1 : -1), be.Z * ((i & 4) != 0 ? 1 : -1))); }
        Vector3 lo = new(1e9f, 1e9f, 1e9f), hi = -lo;
        foreach (var v in verts) { lo = lo.Min(v); hi = hi.Max(v); }
        // pivots: fall back to the bounds ends
        var fpv = fp ?? new Vector3(0f, lo.Y, lo.Z + (hi.Z - lo.Z) * 0.2f);
        var rpv = rp ?? new Vector3(0f, lo.Y, hi.Z - (hi.Z - lo.Z) * 0.2f);
        cs.FrontPivot = fpv; cs.WB = fpv.DistanceTo(rpv);
        float fpU = -fpv.Z, fcU = fc.HasValue ? -fc.Value.Z : -lo.Z, rcU = rc.HasValue ? -rc.Value.Z : -hi.Z;
        cs.FWtoFC = fcU - fpU; cs.FWtoBC = -rcU + fpU;
        float floor = Mathf.Max(fpv.Y, rpv.Y) + TrUnder;
        // 3 m slices along the car, each cut into 0.5 m layers merged while their width stays within 0.15 m (the narrow
        // frame low down, the wide body above); big triangles are sampled so a slice never misses a flat side panel
        var cloud = new List<Vector3>(verts.Count);
        for (int i = 0; i + 2 < verts.Count; i += 3)
        {
            Vector3 v0 = verts[i], v1 = verts[i + 1], v2 = verts[i + 2];
            float e = Mathf.Max(v0.DistanceTo(v1), Mathf.Max(v1.DistanceTo(v2), v2.DistanceTo(v0)));
            int n = Math.Clamp(Mathf.CeilToInt(e / 0.4f), 1, 40);
            for (int a = 0; a <= n; a++) for (int b = 0; a + b <= n; b++) cloud.Add(v0 + (v1 - v0) * (a / (float)n) + (v2 - v0) * (b / (float)n));
        }
        const float Band = 0.5f;
        for (float z0 = lo.Z; z0 < hi.Z - 0.01f; z0 += TrSlice)
        {
            float z1 = Mathf.Min(hi.Z, z0 + TrSlice);
            if (hi.Z - z1 < 0.75f) z1 = hi.Z;
            int nb = Math.Max(1, Mathf.CeilToInt((hi.Y - floor) / Band));
            var bx0 = new float[nb]; var bx1 = new float[nb]; var by1 = new float[nb];
            Array.Fill(bx0, 1e9f); Array.Fill(bx1, -1e9f); Array.Fill(by1, -1e9f);
            foreach (var v in cloud)
            {
                if (v.Z < z0 - 1e-3f || v.Z > z1 + 1e-3f || v.Y <= floor) continue;
                int k = Math.Min(nb - 1, (int)((v.Y - floor) / Band));
                bx0[k] = Mathf.Min(bx0[k], v.X); bx1[k] = Mathf.Max(bx1[k], v.X); by1[k] = Mathf.Max(by1[k], v.Y);
            }
            int start = -1, lastK = -9; float m0 = 0, m1 = 0, top = 0, lastTop = floor;
            void Emit(int from, int to)
            {
                var a = new Vector3(m0, from == 0 ? floor : lastK == from - 1 ? lastTop : floor + from * Band, z0); var b = new Vector3(m1, top, z1);
                lastK = to; lastTop = top;
                cs.Parts.Add(new ChinookPart { Name = label, B = Basis.Identity, O = (a + b) * 0.5f, Half = (b - a) * 0.5f, Layer = 27 });
            }
            for (int k = 0; k < nb; k++)
            {
                if (bx0[k] > bx1[k]) { if (start >= 0) { Emit(start, k - 1); start = -1; } continue; }
                if (start >= 0 && (Mathf.Abs(bx0[k] - m0) > 0.15f || Mathf.Abs(bx1[k] - m1) > 0.15f)) { Emit(start, k - 1); start = -1; }
                if (start < 0) { start = k; m0 = bx0[k]; m1 = bx1[k]; }
                else { m0 = Mathf.Min(m0, bx0[k]); m1 = Mathf.Max(m1, bx1[k]); }
                top = by1[k];
            }
            if (start >= 0) Emit(start, nb - 1);
            if (z1 >= hi.Z) break;
        }
        foreach (var p in cs.Parts) p.Rad = p.Half.Length();
        if (cs.Parts.Count > 0)
        {
            Vector3 ea = cs.Parts.Select(p => p.O - p.Half).Aggregate((x, y) => x.Min(y)), eb = cs.Parts.Select(p => p.O + p.Half).Aggregate((x, y) => x.Max(y));
            cs.Env = new ChinookPart { Name = label, B = Basis.Identity, O = (ea + eb) * 0.5f, Half = (eb - ea) * 0.5f, Layer = 27 }; cs.Env.Rad = cs.Env.Half.Length();
        }
        cs.Reach = cs.Parts.Count > 0 ? cs.Parts.Max(p => p.O.Length() + p.Rad) : 10f;
        cs.Size = hi - lo;
        cs.Info = $"{label} {cs.Size.X:F2}x{cs.Size.Y:F2}x{cs.Size.Z:F2} m (bounds {be.X * 2:F2}x{be.Y * 2:F2}x{be.Z * 2:F2}), wheelbase {cs.WB:F2} m, front wheel→couplings {cs.FWtoFC:F2}/{cs.FWtoBC:F2} m, {cs.Parts.Count} body slices{(fp == null ? " (no bogie data)" : "")}";
        GD.Print($"[trainsim] {cs.Info}");
        _trCarCache[path] = cs;
        return cs;
    }

    // Godot transform of a car from its front / rear bogie positions (TrainCar.SetTheRestFromFrontWheelData).
    static Transform3D TrCarXf(TrCarSpec c, Vector3 front, Vector3 rear)
    {
        var fw = front - rear; if (fw.LengthSquared() < 1e-8f) fw = Vector3.Forward;
        var z = -fw.Normalized(); var x = Vector3.Up.Cross(z);
        if (x.LengthSquared() < 1e-8f) x = Vector3.Right;
        x = x.Normalized(); var y = z.Cross(x);
        var b = new Basis(x, y, z);
        return new Transform3D(b, front - b * c.FrontPivot);
    }

    // Poses of all cars for the front wheel of the engine at piece p, distance d (train forward = increasing distance).
    void TrPoses(TrRun run, int piece, float d)
    {
        run.Poses.Clear(); run.PoseGroups.Clear();
        var front = new TrPos { S = piece, D = d, Fwd = true };
        for (int ci = 0; ci < run.Cars.Count; ci++)
        {
            var c = run.Cars[ci];
            bool onTrack = ci == 0 || TrMove(run.Sp, ref front, -(run.Cars[ci - 1].FWtoBC + c.FWtoFC));   // rail54: a car past a dead end is not on the track
            var rear = front;
            if (!TrMove(run.Sp, ref rear, -c.WB)) { if (ci == 0) { front = rear; TrMove(run.Sp, ref front, c.WB); } else onTrack = false; }
            run.Poses.Add(TrCarXf(c, TrAt(run.Sp[front.S], front.D), TrAt(run.Sp[rear.S], rear.D)));
            var mid = front; TrMove(run.Sp, ref mid, -c.WB * 0.5f);
            run.PoseGroups.Add(new[] { run.Sp[front.S].Group, run.Sp[mid.S].Group, run.Sp[rear.S].Group });   // TrainTestInstant.cs: the prefabs whose tracks this car is on
            RailBigMapsPose(run, ci, onTrack, front.S, mid.S, rear.S);   // rail54 (RailBigMaps.cs)
        }
    }

    // ---------------------------------------------------------------- collision world
    uint TrMask(List<TrCarSpec> cars)
    {
        uint m = TrainTestInstantGameMask(cars);   // TrainTestInstant.cs: the trains' own collision layers
        if (m != 0) return m & ~(1u << 18) & ~(1u << 4);
        m = TrMaskBase;
        foreach (var c in cars)
            foreach (var (g, mb, cls) in TrScan(c.Path))
                if (cls == "TriggerTrainCollisions" && SimFields(mb)?["interestLayers"] is System.Collections.Specialized.OrderedDictionary il && il.Contains("m_Bits")) m |= Convert.ToUInt32(il["m_Bits"]);
        return m & ~(1u << 18) & ~(1u << 4);   // never triggers / water
    }

    List<(GameObject g, MonoBehaviour mb, string cls)> TrScan(string path)
    {
        var l = new List<(GameObject, MonoBehaviour, string)>();
        var root = ResolveDataGo(path);
        if (root == null) return l;
        var st = new Stack<GameObject>(); st.Push(root);
        while (st.Count > 0)
        {
            var g = st.Pop(); g.EnsureLinks();
            foreach (var cp in g.m_Components) if (cp.TryGet<AssetStudio.Object>(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == "TriggerTrainCollisions") l.Add((g, mb, ms.m_ClassName));
            foreach (var ch in GoChildren(g)) st.Push(ch);
        }
        return l;
    }

    // Rail meshes inside prefabs (the game's "Railway" objects) and buffer stops: never obstacles for the train.
    static bool TrRailwayHost(Node3D host, Inst ins)
    {
        for (Node n = host; n != null && (ins == null || n != ins.Node.GetParent()); n = n.GetParent())
        {
            string s = n.Name.ToString().ToLowerInvariant();
            if (s.Contains("guardrail") || s.Contains("handrail") || s.Contains("railing")) return false;
            if (s.StartsWith("rail") || s.Contains("_rail") || s.Contains("rail_") || s.Contains("railway") || s.Contains("track")) return true;
            if (s.Contains("train_barrier") || s.Contains("buffer_stop") || s.Contains("bumper")) return true;   // buffer stops at the end of a line: the train stops at them
            if (ins != null && n == ins.Node) break;
        }
        return false;
    }

    ChinookWorld TrColWorld(Aabb region, uint mask)
    {
        var w = new ChinookWorld { Rig = null, Lz = new Vector3(1e9f, -1e9f, 1e9f), Half = _heightSize * 0.5f, MaxTerrain = -1000f };
        if (_terrH != null) foreach (var t in _terrH) if (t > w.MaxTerrain) w.MaxTerrain = t;
        var instOf = new Dictionary<ulong, Inst>(); var hostOf = new Dictionary<ulong, Inst>();
        foreach (var ins in instances) if (InstAlive(ins)) instOf[ins.Node.GetInstanceId()] = ins;
        int skipped = 0;
        foreach (var s in _volSpecs)
        {
            if (!s.Enabled || s.Trigger || s.Host == null || ((mask >> s.Layer) & 1) == 0 || !GodotObject.IsInstanceValid(s.Host) || _noMeshCols.Contains(s)) continue;
            if (!s.Host.IsInsideTree() || !s.Host.IsVisibleInTree() || (_simRoot != null && GodotObject.IsInstanceValid(_simRoot) && _simRoot.IsAncestorOf(s.Host))) continue;
            var ins = SimOilRigClearanceInstOf(s.Host, instOf, hostOf);
            var c = new ChinookClearance { Ins = ins, Host = s.Host, Spec = s, Kind = s.Kind, Layer = s.Layer, Gt = s.Host.GlobalTransform };
            if (!SimOilRigClearanceShape(c) || !c.Box.Intersects(region)) continue;
            if (TrRailwayHost(s.Host, ins)) { skipped++; continue; }
            int ci = w.Cols.Count; w.Cols.Add(c); SimOilRigClearanceGridAdd(w, ci);
        }
        w.ColStamp = new int[w.Cols.Count];
        GD.Print($"[trainsim] collision world: {w.Cols.Count} colliders (mask 0x{mask:X8}), {skipped} rail mesh collider(s) skipped");
        return w;
    }

    float TrTerrainBilinear(float x, float z)
    {
        if (_terrH == null) return -1000f;
        if (RailTrackBedFine && _heightRaw != null) return HeightAt(x, z);   // track52 (RailTrackBed.cs): every height texel, like the game's terrain collider
        float fx = (x + _terrHalf) / _terrScale, fz = (z + _terrHalf) / _terrScale;
        int x0 = Math.Clamp((int)Mathf.Floor(fx), 0, _terrSamples - 1), z0 = Math.Clamp((int)Mathf.Floor(fz), 0, _terrSamples - 1);
        int x1 = Math.Min(x0 + 1, _terrSamples - 1), z1 = Math.Min(z0 + 1, _terrSamples - 1);
        float tx = Math.Clamp(fx - x0, 0f, 1f), tz = Math.Clamp(fz - z0, 0f, 1f);
        float a = Mathf.Lerp(_terrH[z0 * _terrSamples + x0], _terrH[z0 * _terrSamples + x1], tx), b = Mathf.Lerp(_terrH[z1 * _terrSamples + x0], _terrH[z1 * _terrSamples + x1], tx);
        return Mathf.Lerp(a, b, tz);
    }

    bool TrHole(float x, float z)
    {
        if (_alphaMap?.data == null || _alphaRes < 2) return false;
        float half = _heightSize * 0.5f, mps = _heightSize / (float)_alphaRes;
        int c = (int)((x + half) / mps), r = (int)((z + half) / mps);
        if (c < 0 || r < 0 || c >= _alphaRes || r >= _alphaRes) return false;
        return _alphaMap.data[r * _alphaRes + c] < 128;
    }

    // ---------------------------------------------------------------- run
    string TrStart(int group)
    {
        if (_tr != null) TrStop("restarted");
        TrTracks();
        if (_trGroups.Count == 0 || (group < 0 && _trGroups.All(g => g.Decor))) { TrSay("This map has no rails (Path Tools ▸ Rail, or trainyard / station / tunnel prefabs).", false); return "no rails"; }
        var wg = TrWagons[Math.Clamp(_trOptWagon, 0, TrWagons.Length - 1)];
        List<TrCarSpec> Train(int e)
        {
            var eng = TrEngines[e]; var ec = TrCar(eng.path, eng.label);
            if (ec == null) return null;
            var l = new List<TrCarSpec> { ec };
            for (int i = 0; i < _trOptWagons; i++) { var wc = TrCar(wg.path, wg.label.ToLowerInvariant()); if (wc != null) l.Add(wc); }
            return l;
        }
        // engine 0 = like the game: locomotive on the rails above ground, workcart in the train tunnels
        var above = Train(_trOptEngine <= 0 ? 0 : Math.Clamp(_trOptEngine - 1, 0, TrEngines.Length - 1));
        var below = _trOptEngine <= 0 ? Train(2) : above;
        if (above == null || below == null) { TrSay("The train couldn't be loaded from the game files.", false); return "no train"; }
        var cars = above;
        var run = new TrRun { Sp = _trSp, Groups = _trGroups, Cars = cars, Above = above, Below = below, Margin = _trOptMargin, Terrain = _trOptTerrain, Animate = _trOptAnim };
        if (group >= 0 && group < _trGroups.Count) { run.Order.AddRange(_trGroups[group].Pieces); run.What = _trGroups[group].Name; }
        else { foreach (var g in _trGroups) if (!g.Decor) run.Order.AddRange(g.Pieces); else run.Skipped++; run.What = "all rails"; }
        run.Total = run.Order.Sum(i => _trSp[i].Len);
        run.DeadEnds = run.Order.Sum(i => (_trSp[i].Links[0].Count == 0 ? 1 : 0) + (_trSp[i].Links[1].Count == 0 ? 1 : 0));
        var t0 = Time.GetTicksUsec();
        Vector3 lo = new(1e9f, 1e9f, 1e9f), hi = -lo;
        foreach (int i in run.Order) foreach (var q in _trSp[i].P) { lo = lo.Min(q); hi = hi.Max(q); }
        float m = 40f;
        run.W = TrColWorld(new Aabb(lo - new Vector3(m, m, m), hi - lo + new Vector3(2 * m, 2 * m, 2 * m)), TrMask(above.Concat(below).Distinct().ToList()));
        run.BuildMs = (Time.GetTicksUsec() - t0) / 1000.0;
        run.Oi = 0; run.D = 0f;
        _tr = run; _trLast = run;
        RailBends(run);   // rail51 (RailBends.cs): bends below the limit
        RailTrackBedKinks(run);   // track52 (RailTrackBed.cs): vertical kinks below the limit
        TrVizFree();
        run.Cars = TrCarsFor(run, run.Order[0]);
        if (run.Animate)
        {
            TrPoses(run, run.Order[0], 0f);
            TrModels(run);
            if (_trUi != null) { _trUi.HasLast = false; _trUi.Acc = 0f; if (_trUi.Following && _cam != null) FocusEntity(run.Poses[0].Origin, 30f); }
        }
        GD.Print($"[trainsim] start '{run.What}': {run.Order.Count} piece(s), {run.Total:F0} m, {cars.Count} car(s), margin {run.Margin:F2}, terrain {run.Terrain}, world {run.W.Cols.Count} colliders in {run.BuildMs:F0} ms");
        TrUiRefresh();
        return "ok";
    }

    // the train for a piece of track: tunnel tracks (more than 3 m below the terrain) get the tunnel train
    List<TrCarSpec> TrCarsFor(TrRun run, int pi)
    {
        if (run.Above == run.Below) return run.Above;
        if (!run.Under.TryGetValue(pi, out bool u))
        {
            var s = run.Sp[pi]; var c = TrAt(s, s.Len * 0.5f);
            run.Under[pi] = u = !s.MapRail && c.Y < TrTerrainBilinear(c.X, c.Z) - 3f;
        }
        return u ? run.Below : run.Above;
    }

    void TrModels(TrRun run)
    {
        foreach (var n in run.Models) SimFree(n);
        run.Models.Clear();
        for (int i = 0; i < run.Cars.Count && i < run.Poses.Count; i++) { var n = SimModel(run.Cars[i].Path, run.Poses[i]); if (n != null) run.Models.Add(n); }
        run.ModelSet = run.Cars;
    }

    void TrStop(string why)
    {
        var r = _tr; if (r == null) return;
        _tr = null;
        foreach (var n in r.Models) SimFree(n);
        r.Models.Clear();
        if (!r.Finished) TrFinish(r, why);
        TrUiRefresh();
    }

    void TrClear()
    {
        if (_tr != null) TrStop("cleared");
        _trLast = null; TrVizFree(); TrUiRefresh();
    }

    // Advance the engine's front wheel by up to `dist` metres in ≤ 0.5 m steps, testing every position. True = all driven.
    bool TrAdvance(TrRun run, float dist, double budgetMs)
    {
        var t0 = Time.GetTicksUsec();
        while (dist > 0f && run.Oi < run.Order.Count)
        {
            int pi = run.Order[run.Oi]; var s = run.Sp[pi];
            run.Cars = TrCarsFor(run, pi);
            float step = Mathf.Min(TrStep, dist);
            float nd = Mathf.Min(s.Len, run.D + step);
            float moved = nd - run.D;
            run.D = nd; run.Driven += moved; dist -= Mathf.Max(moved, 1e-3f);
            TrPoses(run, pi, run.D);
            TrTest(run, pi);
            if (run.D >= s.Len - 1e-4f) { run.Oi++; run.D = 0f; run.TerrRun = null; if (run.Trail.Count > 0) run.Trail.Add((run.Trail[^1].p, 9, true)); }
            if (budgetMs > 0 && (Time.GetTicksUsec() - t0) / 1000.0 > budgetMs) break;
        }
        run.Ms += (Time.GetTicksUsec() - t0) / 1000.0;
        return run.Oi >= run.Order.Count;
    }

    void TrTest(TrRun run, int pi)
    {
        run.Steps++;
        var s = run.Sp[pi];
        float along = s.GroupOff + run.D;
        int worst = 9;
        bool terr = run.Terrain && _terrH != null;
        if (terr && !s.MapRail) { var c0 = TrAt(s, run.D); terr = c0.Y >= TrTerrainBilinear(c0.X, c0.Z) - 1f; }
        for (int ci = 0; ci < run.Cars.Count; ci++)
        {
            if (!RailBigMapsFits(run, ci)) continue;   // rail54: cars that ran off a dead end (no train can be there)
            var car = run.Cars[ci]; var xf = run.Poses[ci]; var cc = xf.Origin;
            float reach = car.Reach + run.Margin * 1.7321f + 1f;
            SimOilRigClearanceCands(run.W, new Aabb(cc - Vector3.One * reach, Vector3.One * 2f * reach), _trCand);
            var pb = xf.Basis;
            ChinookPart Grow(ChinookPart p) => run.Margin <= 0f ? null : new ChinookPart { Name = p.Name, B = p.B, Half = p.Half + new Vector3(run.Margin, run.Margin * 0.5f, run.Margin), O = p.O + new Vector3(0f, run.Margin * 0.5f, 0f), Layer = p.Layer, Rad = (p.Half + new Vector3(run.Margin, run.Margin * 0.5f, run.Margin)).Length() };
            var env = Grow(car.Env) ?? car.Env;
            foreach (int k in _trCand)
            {
                var col = run.W.Cols[k];
                if (TrainTestInstantOwnPrefab(run, ci, col.Ins)) { run.OwnSkipped++; continue; }   // TrainTestInstant.cs: a game monument / tunnel piece's own parts on its own tracks
                if (env != null && !SimOilRigClearancePartHitsCol(run.W, col, env, pb, xf * env.O, 0f, out _)) continue;   // the whole car (+ clearance) misses it
                int sev = 9; Vector3 at = default;
                foreach (var p in car.Parts)
                {
                    if (SimOilRigClearancePartHitsCol(run.W, col, p, pb, xf * p.O, 0f, out var cp)) { sev = 0; at = cp; break; }
                    var pm = sev > 3 ? Grow(p) : null;
                    if (pm != null && SimOilRigClearancePartHitsCol(run.W, col, pm, pb, xf * pm.O, 0f, out cp)) { sev = 3; at = cp; }
                }
                if (sev < 9) { TrRecord(run, col.Ins, col.Host, SimOilRigClearanceColName(col), at, car.Label, col.Box, sev, s, along, xf); worst = Math.Min(worst, sev); }
            }
            if (terr && TrainTestInstantTerrain(run, ci, pi, car, xf, out var tp)) { TrTerrainHit(run, tp, car.Label, s, along); worst = 0; }   // TrainTestInstant.cs
        }
        RailBendsJam(run, pi);   // rail51 (RailBends.cs): a wagon that turns back on a tight bend jams the train
        if (run.Trail.Count == 0 || run.Driven >= run.NextTrail || worst < 9)
        {
            run.NextTrail = run.Driven + 2f;
            run.Trail.Add((TrAt(s, run.D), worst, false));
        }
    }

    // Terrain over the body: the underside and the lower edge of the sides (+ clearance sideways) below the height map.
    bool TrPartTerrain(ChinookPart p, Transform3D xf, float margin, out Vector3 at)
    {
        at = default;
        float hx = p.Half.X + margin;
        int nz = Math.Max(1, Mathf.CeilToInt(p.Half.Z * 2f));
        for (int iz = 0; iz <= nz; iz++)
        {
            float lz = p.O.Z - p.Half.Z + p.Half.Z * 2f * iz / nz;
            for (int ix = -2; ix <= 2; ix++)
            {
                var q = xf * new Vector3(p.O.X + hx * ix * 0.5f, p.O.Y - p.Half.Y, lz);
                if (Mathf.Abs(q.X) > _heightSize * 0.5f || Mathf.Abs(q.Z) > _heightSize * 0.5f) continue;
                float th = TrTerrainBilinear(q.X, q.Z);
                if (th <= q.Y + 0.05f || TrHole(q.X, q.Z)) continue;
                at = new Vector3(q.X, th, q.Z);
                return true;
            }
        }
        return false;
    }

    void TrRecord(TrRun run, Inst ins, Node3D host, string name, Vector3 cp, string car, Aabb box, int sev, TrSpline s, float along, Transform3D xf)
    {
        // one row per object: the nearest named part of the prefab (a junk pile and a platform of the same station are two rows)
        string bit = SimOilRigClearanceHostName(host, ins);
        object key = ins != null ? (ins, bit) : host != null ? host : name;
        if (!run.ByKey.TryGetValue(key, out var h)) { h = new TrHit { Ins = ins, Host = host, Name = name, Group = s.Group, Bit = bit }; run.ByKey[key] = h; run.Hits.Add(h); run.Dirty = true; }
        if (sev < h.Sev)
        {
            h.Sev = sev; h.Point = cp; h.Along = along; h.AlongEnd = along; h.Rail = run.Groups[s.Group].Name; h.Car = car; h.Group = s.Group; h.Local = xf.AffineInverse() * cp; run.Dirty = true;
            if (sev == 0) GD.Print($"[trainsim] HIT {name} by the {car} at {cp.X:F1},{cp.Y:F1},{-cp.Z:F1} — {h.Rail} {along:F0} m");
        }
        h.Samples++;
        if (h.Boxes.Count < 6 && !h.Boxes.Contains(box)) h.Boxes.Add(box);
    }

    void TrTerrainHit(TrRun run, Vector3 at, string car, TrSpline s, float along)
    {
        var h = run.TerrRun;
        if (h == null || run.TerrGroup != s.Group || along - h.AlongEnd > 15f)
        {
            h = new TrHit { Name = "Terrain over the track", Terrain = true, Sev = 0, Point = at, Along = along, AlongEnd = along, Rail = run.Groups[s.Group].Name, Car = car, Group = s.Group };
            run.Hits.Add(h); run.TerrRun = h; run.TerrGroup = s.Group; run.Dirty = true;
            GD.Print($"[trainsim] TERRAIN over the track at {at.X:F1},{at.Y:F1},{-at.Z:F1} — {h.Rail} {along:F0} m");
        }
        h.AlongEnd = along; h.Samples++;
    }

    void TrFinish(TrRun run, string why)
    {
        if (run.Finished) return;
        run.Finished = true;
        bool all = why.StartsWith("finished");
        run.Cancelled = !all;
        int cols = run.Hits.Count(x => x.Sev == 0), near = run.Hits.Count(x => x.Sev == 3), terr = run.Hits.Count(x => x.Sev == 0 && x.Terrain);
        string km = $"{run.Driven / 1000f:0.00} km";
        if (cols > 0)
        {
            run.Clear = false;
            var names = run.Hits.Where(x => x.Sev == 0).Select(x => x.Terrain ? "terrain" : x.Name).Distinct().Take(3);
            run.Verdict = $"✗ {cols} collision(s) on {km} of track{(terr > 0 ? $" ({terr} with terrain)" : "")} — {string.Join(", ", names)}{(near > 0 ? $" · {near} near miss(es)" : "")}";
        }
        else if (all) { run.Clear = true; run.Verdict = $"✓ Clear: {km} of track driven, the train touches nothing" + (near > 0 ? $" ({near} near miss(es) inside {run.Margin:0.##} m)" : ""); }
        else { run.Clear = false; run.Verdict = $"Stopped ({why}) after {km}: no collision so far" + (near > 0 ? $" ({near} near miss(es))" : ""); }
        if (!all) run.Verdict += $" · {why}";
        if (run.Skipped > 0) run.Verdict += $" · {run.Skipped} monument track(s) not joined to the rail network skipped";
        if (run.DeadEnds > 0) run.Verdict += $" · {run.DeadEnds} track end(s) not joined to another track";
        GD.Print($"[trainsim] {run.Verdict} | {run.Steps} positions, {run.Ms:F0} ms");
        Notify($"Train test ({run.What}): {run.Verdict}", run.Clear ? LogNotice : LogWarn, run.Clear ? new Color(0.45f, 0.85f, 0.5f) : new Color(0.95f, 0.38f, 0.32f));
        TrViz(run);
        TrUiRefresh();
    }

    // SimTick hook
    void TrainTick(float dt)
    {
        var run = _tr;
        if (run == null) return;
        bool done;
        if (run.Animate)
        {
            int n = _trUi != null ? SimSteps(_trUi, dt) : 1;
            done = TrAdvance(run, n * SimStep * TrBaseSpeed, 0);
            if (!done && run.Oi < run.Order.Count) { run.Cars = TrCarsFor(run, run.Order[run.Oi]); TrPoses(run, run.Order[run.Oi], run.D); }
            if (run.ModelSet != run.Cars) TrModels(run);
            for (int i = 0; i < run.Models.Count && i < run.Poses.Count; i++) if (GodotObject.IsInstanceValid(run.Models[i])) run.Models[i].GlobalTransform = run.Poses[i];
            if (_trUi != null && run.Poses.Count > 0)
            {
                // jumps to the next piece of track: move the camera along (no smooth follow over a teleport)
                var p = run.Poses[0].Origin;
                if (_trUi.HasLast && p.DistanceTo(_trUi.Last) > 60f && _trUi.Following && _cam != null) { _trUi.HasLast = false; FocusEntity(p, 30f); }
                SimFollow(_trUi, p);
            }
        }
        else done = TrAdvance(run, float.MaxValue, run.Instant ? 150.0 : 40.0);
        if (done) { TrFinish(run, "finished"); TrStop("finished"); return; }
        if (run.Dirty || Time.GetTicksMsec() / 1000.0 > _trVizT)
        {
            _trVizT = Time.GetTicksMsec() / 1000.0 + 0.5;
            run.Dirty = false;
            TrViz(run);
            TrUiRefresh();
        }
    }

    // map closed / another map opened (SimTick)
    void TrMapGone(string why)
    {
        if (_tr != null) TrStop(why);
        _trLast = null; TrVizFree(); _trSp = null; _trGroups = null; _trSig = null;
        TrUiRefresh();
    }

    // ---------------------------------------------------------------- visuals
    void TrVizFree() { SimFree(_trViz); _trViz = null; }

    void TrViz(TrRun run)
    {
        TrVizFree();
        if (run == null) return;
        _trViz = new Node3D { Name = "TrainClearance" };
        SimRoot().AddChild(_trViz);
        if (run.Trail.Count > 1)
        {
            var im = new ImmediateMesh();
            im.SurfaceBegin(Mesh.PrimitiveType.Lines, SimOilRigClearanceMat(false));
            for (int i = 0; i + 1 < run.Trail.Count; i++)
            {
                var (a, ha, _) = run.Trail[i]; var (b, hb, brk) = run.Trail[i + 1];
                if (brk) continue;
                var col = Math.Min(ha, hb) == 0 ? new Color(1f, 0.15f, 0.12f) : Math.Min(ha, hb) == 3 ? new Color(1f, 0.85f, 0.2f) : new Color(0.25f, 0.95f, 0.4f);
                im.SurfaceSetColor(col); im.SurfaceAddVertex(a + Vector3.Up * 0.8f); im.SurfaceSetColor(col); im.SurfaceAddVertex(b + Vector3.Up * 0.8f);
            }
            im.SurfaceEnd();
            if (im.GetSurfaceCount() > 0) _trViz.AddChild(new MeshInstance3D { Mesh = im, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        }
        var lines = new List<(Vector3 p, Color c)>();
        int[] e = { 0, 1, 1, 3, 3, 2, 2, 0, 4, 5, 5, 7, 7, 6, 6, 4, 0, 4, 1, 5, 2, 6, 3, 7 };
        var red = new Color(1f, 0.15f, 0.12f); var yel = new Color(1f, 0.85f, 0.2f);
        var redMat = new StandardMaterial3D { AlbedoColor = red, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true, RenderPriority = 3 };
        var yelMat = new StandardMaterial3D { AlbedoColor = yel, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true, RenderPriority = 3 };
        foreach (var h in run.Hits)
        {
            var col = h.Sev == 0 ? red : yel;
            foreach (var b in h.Boxes) foreach (int i in e) lines.Add((b.Position + new Vector3((i & 1) != 0 ? b.Size.X : 0, (i & 2) != 0 ? b.Size.Y : 0, (i & 4) != 0 ? b.Size.Z : 0), col));
            _trViz.AddChild(new MeshInstance3D { Mesh = new SphereMesh { Radius = h.Sev == 0 ? 0.9f : 0.6f, Height = h.Sev == 0 ? 1.8f : 1.2f }, MaterialOverride = h.Sev == 0 ? redMat : yelMat, Position = h.Point, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            lines.Add((h.Point, col)); lines.Add((h.Point + Vector3.Up * 40f, col));
            if (h.Sev == 0)
                _trViz.AddChild(new Label3D { Text = h.Terrain ? "Terrain over the track" : h.Bit != null ? $"{h.Name}\n{h.Bit}" : h.Name, Position = h.Point + Vector3.Up * 41.5f, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = true, FixedSize = true, PixelSize = 0.0012f, FontSize = 28, OutlineSize = 8, Modulate = new Color(1f, 0.55f, 0.5f), RenderPriority = 110 });
        }
        if (lines.Count > 0)
        {
            var box = new ImmediateMesh();
            box.SurfaceBegin(Mesh.PrimitiveType.Lines, SimOilRigClearanceMat(true));
            foreach (var (p, c) in lines) { box.SurfaceSetColor(c); box.SurfaceAddVertex(p); }
            box.SurfaceEnd();
            _trViz.AddChild(new MeshInstance3D { Mesh = box, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        }
    }


    // Procedural map of `size` m with seed, rails on (generator settings restored afterwards).
    async System.Threading.Tasks.Task TrDbgGen(int size, int seed)
    {
        try
        {
            if (_genValues.Count == 0) LoadGenSettings();
            var keys = new[] { "map.size", "map.seed", "wc.aboverails", "wc.belowrails" };
            var old = keys.ToDictionary(k => k, k => _genValues.TryGetValue(k, out var v) ? v : null);
            _genValues["map.size"] = size.ToString(); _genValues["map.seed"] = seed.ToString(); _genValues["wc.aboverails"] = "true"; _genValues["wc.belowrails"] = "true";
            await RunProcGen();
            for (int k = 0; k < 5; k++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            for (int k = 0; k < 20000 && MapLoading; k++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            foreach (var kv in old) if (kv.Value != null) _genValues[kv.Key] = kv.Value; else _genValues.Remove(kv.Key);
            _dbgAsync = $"ok {instances.Count} prefabs, {_pathVizes.Count(p => PathTypeOf(p) == "Rail")} rail paths ({_genLastStatus.Split('.')[0]})";
        }
        catch (Exception e) { _dbgAsync = "fail: " + e.Message; }
    }
}
