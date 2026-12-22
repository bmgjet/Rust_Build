using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using NV = System.Numerics.Vector3;

namespace RustBuild;

// Tools ▸ Simulations ▸ Road Bradley: the server's road Bradley event on the map's roads (view only).
//   • Which roads (WorldSetup / RoadBradleys): every map path whose name contains "Road" (case-sensitive) is in
//     TerrainMeta.Path.Roads — main roads, side roads and trails alike. The event (event_roadbradley) keeps
//     ceil(map size / 1000) × 2 Bradleys: each one picks a random road and a random point on it; SpawnRoadDrivingBradley
//     then takes the road with the point closest to that spot. No road = no Bradleys. While any road Bradley lives the
//     Travelling Vendor event does not run (TravellingVendorEvent: StaticBradleyCount <= 0).
//   • The patrol path: one RuntimePathNode per road point, 1 m above it, linked to its neighbours. A road whose first and
//     last point are the same is a loop (the last point dropped, the ends linked); an open road gets interest nodes at
//     both ends. Plus ceil(length / 500) (1..3, +1 on a loop) interest nodes at random road points. The Bradley patrols
//     with the APC Test's server AI and vehicle model (SimApc.cs): every 20 s, when it has no path or is at its final
//     destination, a random interest node ≥ 10 m away, A* along the links — at an open road's end it stops, waits for
//     the next pick and drives back. A node counts as reached within 2 m (3D), so nodes far above or below the ground
//     are never reached. Speed: 15 m/s, slowing to 1 m/s before corners sharper than ~60° (node-to-node directions).
//   • Checks: road names, loops whose ends don't quite meet, sharp corners, nodes the Bradley can't reach, steep
//     stretches (the driving code adds climbing power up to 24°), the Bradley's hull swept along every road against
//     the terrain and every placed prefab's Vehicle World colliders (barricades and building blocks it crushes), and a
//     drive of each whole road (stuck, running wide off the road).
public partial class Main
{
    const float BrdUp = 1f, BrdReach = 2f, BrdSharp = 60f, BrdSteepWarn = 24f, BrdSteepBad = 35f, BrdSample = 2f, BrdSlopeBase = 8f;
    static readonly string[] BrdModeNames = { "Patrol like the server", "Drive the whole road" };

    sealed class BrdIssue { public int Sev; public string Text, Tip; public Vector3 At; public Inst Ins; public BrdRoad Road; }   // Sev 0 problem, 1 warning
    sealed class BrdRoad
    {
        public PathViz Pv; public string Name = ""; public bool Uses, Closed, Swept, Driven; public float Len, Width = 8f, MaxSlope, MaxTurn, MaxOff; public int Hier;
        public List<NV> Pts = new(); public float[] Cum; public readonly List<BrdIssue> Issues = new(); public string DriveNote = "";
        public int Worst => Issues.Count == 0 ? 9 : Issues.Min(i => i.Sev);
    }
    sealed class BrdJob { public int Ix; public ApcSim Drive; public bool Sync; }

    readonly List<BrdRoad> _brdRoads = new(); ChinookWorld _brdWorld; ApcSim _brd; BrdRoad _brdRoad; SimUi _brdUi; ulong _brdWorldId; BrdJob _brdJob;
    OptionButton _brdUiRoad, _brdUiMode; CheckBox _brdUiShow, _brdUiCol; Label _brdUiVerdict; ItemList _brdUiList; Button _brdUiCheck;
    readonly List<BrdIssue> _brdUiRows = new(), _brdLive = new(); readonly List<BrdRoad> _brdUiRoads = new();
    Node3D _brdViz; int _brdOptMode; bool _brdOptShow = true, _brdOptCol = true; double _brdUiT; Random _brdRng = new();

    // ---------------------------------------------------------------- window
    void ToggleRoadBradleyWindow()
    {
        if (_brdUi != null && GodotObject.IsInstanceValid(_brdUi.Panel) && _brdUi.Panel.Visible) { _brdUi.Panel.Visible = false; return; }
        BrdShowWindow();
    }

    void BrdShowWindow()
    {
        if (_brdUi == null || !GodotObject.IsInstanceValid(_brdUi.Panel))
            _brdUi = SimMakeUi("RoadBradleyPanel", "Road Bradley",
                "The server's road Bradley event: which roads it can use, and the Bradley APC driving them the way the server does. Check Roads lists what a map maker should fix. View only: nothing is saved.",
                () => { if (_brd != null) BrdStop("stopped"); else BrdStart(BrdUiPick(), _brdOptMode, true); },
                () => { if (_brd != null) BrdStop("window closed"); _brdJob = null; BrdVizFree(); },
                box => BrdUi(box));
        if (_brd == null && _brdJob == null && (BrdSig() != _brdSig || !_brdRoads.Any(r => r.Swept))) BrdScan();
        BrdFillRoads();
        _brdUi.Panel.Visible = true; _brdUi.Panel.MoveToFront();
        BrdViz();
        BrdUiRefresh();
    }

    void BrdUi(VBoxContainer box)
    {
        var r0 = new HBoxContainer(); r0.AddThemeConstantOverride("separation", 8);
        r0.AddChild(new Label { Text = "Road" });
        _brdUiRoad = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "The road to drive. Random: like the event, a random road and a random point on it" };
        r0.AddChild(_brdUiRoad); box.AddChild(r0);
        var r1 = new HBoxContainer(); r1.AddThemeConstantOverride("separation", 8);
        r1.AddChild(new Label { Text = "Drive" });
        _brdUiMode = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Patrol: the server's own patrol (random interest nodes, waits at road ends, keeps going until Stop). Whole road: from the first node to the last (once round a loop)" };
        foreach (var m in BrdModeNames) _brdUiMode.AddItem(m);
        _brdUiMode.Selected = _brdOptMode;
        _brdUiMode.ItemSelected += i => _brdOptMode = (int)i;
        r1.AddChild(_brdUiMode); box.AddChild(r1);
        var r2 = new HBoxContainer(); r2.AddThemeConstantOverride("separation", 8);
        _brdUiShow = new CheckBox { Text = "Show roads", ButtonPressed = _brdOptShow, FocusMode = Control.FocusModeEnum.None, TooltipText = "Colour the roads: green = the Bradley can use it, yellow = warnings, red = problems, grey = not used by the Bradley" };
        _brdUiShow.Toggled += on => { _brdOptShow = on; BrdViz(); };
        _brdUiCol = new CheckBox { Text = "Check collisions", ButtonPressed = _brdOptCol, FocusMode = Control.FocusModeEnum.None, TooltipText = "While it drives, test the Bradley's hull against the terrain and every placed prefab" };
        _brdUiCol.Toggled += on => _brdOptCol = on;
        r2.AddChild(_brdUiShow); r2.AddChild(_brdUiCol); box.AddChild(r2);
        var r3 = new HBoxContainer(); r3.AddThemeConstantOverride("separation", 8);
        _brdUiCheck = new Button { Text = "Check Roads", FocusMode = Control.FocusModeEnum.None, TooltipText = "Sweep the Bradley along every road it can use and drive each one: lists blocked spots, steep stretches, sharp corners, unreachable nodes and where it gets stuck" };
        _brdUiCheck.Pressed += () => { if (_brdJob != null) { _brdJob = null; BrdSay("Check cancelled.", null); BrdUiRefresh(); } else BrdCheckStart(false); };
        r3.AddChild(_brdUiCheck); box.AddChild(r3);
        _brdUiVerdict = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        box.AddChild(_brdUiVerdict);
        _brdUiList = new ItemList { AutoHeight = true, CustomMinimumSize = new Vector2(360, 0), FocusMode = Control.FocusModeEnum.None, Visible = false, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, MaxTextLines = 1 };
        _brdUiList.ItemSelected += i => BrdPick((int)i);
        var sc = new ScrollContainer { CustomMinimumSize = new Vector2(360, 0), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        sc.AddChild(_brdUiList); _brdUiList.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _brdUiScroll = sc;
        box.AddChild(sc);
    }
    ScrollContainer _brdUiScroll;

    int BrdUiPick() => _brdUiRoad == null || _brdUiRoad.Selected <= 0 ? -1 : _brdRoads.IndexOf(_brdUiRoads[Math.Min(_brdUiRoad.Selected - 1, _brdUiRoads.Count - 1)]);

    void BrdFillRoads()
    {
        if (_brdUiRoad == null || !GodotObject.IsInstanceValid(_brdUiRoad)) return;
        var keep = _brdUiRoad.Selected > 0 && _brdUiRoad.Selected - 1 < _brdUiRoads.Count ? _brdUiRoads[_brdUiRoad.Selected - 1].Pv : null;
        _brdUiRoad.Clear(); _brdUiRoads.Clear();
        _brdUiRoad.AddItem("Random road (like the event)");
        foreach (var r in _brdRoads.Where(x => x.Uses && x.Pts.Count >= 2))
        {
            string mark = r.Worst == 0 ? "  ✗" : r.Worst == 1 ? "  ⚠" : r.Swept ? "  ✓" : "";
            _brdUiRoad.AddItem($"{r.Name} · {r.Len:0} m · {(r.Closed ? "loop" : "open")}{mark}");
            _brdUiRoads.Add(r);
        }
        int sel = 0;
        if (_selPath != null && _brdUiRoads.FindIndex(x => x.Pv == _selPath) is int si && si >= 0) sel = si + 1;
        else if (keep != null && _brdUiRoads.FindIndex(x => x.Pv == keep) is int ki && ki >= 0) sel = ki + 1;
        _brdUiRoad.Selected = sel;
    }

    void BrdSay(string s, bool? ok)
    {
        if (_brdUiVerdict == null || !GodotObject.IsInstanceValid(_brdUiVerdict)) return;
        _brdUiVerdict.Text = s;
        _brdUiVerdict.AddThemeColorOverride("font_color", ok == true ? new Color(0.5f, 0.9f, 0.55f) : ok == false ? new Color(1f, 0.45f, 0.4f) : new Color(0.9f, 0.92f, 0.95f));
    }

    string BrdSummary()
    {
        int use = _brdRoads.Count(r => r.Uses && r.Pts.Count >= 2), all = _brdRoads.Count, bad = _brdRoads.Count(r => r.Uses && r.Worst == 0), warn = _brdRoads.Count(r => r.Uses && r.Worst == 1);
        int want = Mathf.CeilToInt(_heightSize / 1000f) * 2;
        if (use == 0) return all == 0 ? $"✗ No roads: the road Bradley event spawns nothing on this map. Add a road (Path Tools ▸ New ▸ Road)." : $"✗ None of the {all} road path(s) is named with \"Road\": the road Bradley event spawns nothing.";
        bool swept = _brdRoads.Where(r => r.Uses).All(r => r.Swept);
        string s = $"The event keeps up to {want} Bradleys on {use} road(s) (map {_heightSize:0} m, a random road each).";
        if (bad > 0) s += $"\n✗ {bad} road(s) with problems";
        if (warn > 0) s += $"{(bad > 0 ? ", " : "\n")}⚠ {warn} with warnings";
        if (bad == 0 && warn == 0) s += swept ? "\n✓ Every road checked: no problems found." : "\nNo problems in the road shapes. Check Roads drives them and tests prefabs in the way.";
        else if (!swept) s += " (Check Roads also drives them and tests prefabs in the way)";
        return s;
    }

    void BrdUiRefresh()
    {
        if (_brdUi == null || !GodotObject.IsInstanceValid(_brdUi.Panel)) return;
        _brdUi.Go.Text = _brd != null ? "Stop" : "Start";
        _brdUi.Go.Disabled = _brd == null && (_brdJob != null || !_brdRoads.Any(r => r.Uses && r.Pts.Count >= 2));
        if (_brdUiRoad != null) _brdUiRoad.Disabled = _brd != null || _brdJob != null;
        if (_brdUiMode != null) _brdUiMode.Disabled = _brd != null;
        if (_brdUiCheck != null) { _brdUiCheck.Text = _brdJob != null ? "Cancel Check" : "Check Roads"; _brdUiCheck.Disabled = _brd != null; }
        if (_brd != null) _brdUi.Status.Text = BrdStatus(_brd);
        else if (_brdJob == null) _brdUi.Status.Text = "";
        if (_brdJob == null) { bool bad = _brdRoads.Any(r => r.Uses && r.Worst == 0) || !_brdRoads.Any(r => r.Uses && r.Pts.Count >= 2); BrdSay(BrdSummary(), bad ? false : _brdRoads.Any(r => r.Uses && r.Worst == 1) ? null : true); }
        BrdUiList();
    }

    void BrdUiList()
    {
        if (_brdUiList == null || !GodotObject.IsInstanceValid(_brdUiList)) return;
        _brdUiList.Clear(); _brdUiRows.Clear();
        foreach (var it in _brdLive.Concat(_brdRoads.SelectMany(r => r.Issues)).OrderBy(x => x.Sev).ThenBy(x => x.Road?.Name))
        {
            int i = _brdUiList.AddItem($"{(it.Sev == 0 ? "✗" : "⚠")} {it.Road?.Name}: {it.Text}");
            _brdUiList.SetItemTooltip(i, $"{it.Road?.Name}: {it.Text}{(it.Tip != null ? "\n" + it.Tip : "")}\nat {it.At.X:0}, {it.At.Y:0}, {-it.At.Z:0}\nClick to look at it{(it.Ins != null ? " and select it" : "")}");
            _brdUiList.SetItemCustomFgColor(i, (it.Sev == 0 ? new Color(1f, 0.25f, 0.2f) : new Color(1f, 0.85f, 0.2f)).Lightened(0.25f));
            _brdUiRows.Add(it);
        }
        _brdUiList.Visible = _brdUiList.ItemCount > 0;
        if (_brdUiScroll != null) _brdUiScroll.CustomMinimumSize = new Vector2(360, Math.Min(_brdUiList.ItemCount, 10) * 24f + (_brdUiList.ItemCount > 0 ? 8f : 0f));
    }

    void BrdPick(int i)
    {
        if (i < 0 || i >= _brdUiRows.Count) return;
        var it = _brdUiRows[i];
        if (InstAlive(it.Ins) && !SelBlocked(it.Ins)) Select(it.Ins);
        FocusEntity(it.At, 30f);
    }

    // ---------------------------------------------------------------- roads + quick checks (shape, heights)
    static bool BrdQualifies(PathViz pv) => pv?.BlobKind == 0 && (pv.Data?.name ?? "").Contains("Road", StringComparison.Ordinal);

    // what the checks depend on: the paths, their nodes and the prefabs
    string BrdSig() => $"{world?.GetInstanceId()}|{_pathVizes.Count}|{_pathVizes.Sum(p => p.Data?.nodes?.Sum(n => n.x + n.y * 3f + n.z * 7f) ?? 0f):F2}|{string.Join(",", _pathVizes.Select(p => p.Data?.name))}|{instances.Count(InstAlive)}|{_undoTop}";
    string _brdSig = "";

    void BrdScan()
    {
        _brdRoads.Clear(); _brdLive.Clear(); _brdSig = BrdSig();
        if (_world == null) return;
        foreach (var pv in _pathVizes)
        {
            if (pv?.Data?.nodes == null || pv.BlobKind != 0 || !_world.paths.Contains(pv.Data) || PathTypeOf(pv) != "Road") continue;
            var r = new BrdRoad { Pv = pv, Name = string.IsNullOrWhiteSpace(pv.Data.name) ? "(unnamed path)" : pv.Data.name, Uses = BrdQualifies(pv), Hier = pv.Data.hierarchy, Width = pv.Data.width > 0.5f ? pv.Data.width : 8f };
            foreach (var n in pv.Data.nodes) r.Pts.Add(new NV(n.x, n.y, n.z));
            r.Closed = r.Pts.Count >= 2 && NV.DistanceSquared(r.Pts[0], r.Pts[^1]) < 1e-9f;   // Unity's Vector3 ==
            r.Cum = new float[r.Pts.Count];
            for (int i = 1; i < r.Pts.Count; i++) r.Cum[i] = r.Cum[i - 1] + NV.Distance(r.Pts[i], r.Pts[i - 1]);
            r.Len = r.Pts.Count > 0 ? r.Cum[^1] : 0f;
            _brdRoads.Add(r);
        }
        _brdWorld = null;
        BrdEnsureWorld();
        foreach (var r in _brdRoads) BrdAnalyse(r);
        GD.Print($"[rbrad] {_brdRoads.Count} road path(s), {_brdRoads.Count(r => r.Uses)} usable, {_brdRoads.Sum(r => r.Issues.Count)} issue(s), world {_brdWorld?.Cols.Count ?? 0} colliders");
    }

    void BrdEnsureWorld()
    {
        if (_brdWorld != null) return;
        Vector3 lo = new(1e9f, 1e9f, 1e9f), hi = -lo;
        foreach (var r in _brdRoads.Where(x => x.Uses)) foreach (var p in r.Pts) { lo = lo.Min(G(p)); hi = hi.Max(G(p)); }
        if (lo.X > hi.X) { lo = hi = Vector3.Zero; }
        const float m = 60f;
        _brdWorld = ApcColWorld(new Aabb(lo - new Vector3(m, 200f, m), hi - lo + new Vector3(2 * m, 400f, 2 * m)));
    }

    // What the Bradley stands on near a road point: the terrain or a collider top (bridge decks) up to 1 m above it.
    float BrdGround(NV p) => Math.Max(HeightAt(p.X, -p.Z), ApcColliderTop(_brdWorld, p.X, -p.Z, p.Y - 3f, p.Y + BrdUp));

    NV BrdAt(BrdRoad r, float d, out NV dir)
    {
        int i = Array.BinarySearch(r.Cum, d); if (i < 0) i = ~i - 1;
        i = Math.Clamp(i, 0, r.Pts.Count - 2);
        float seg = r.Cum[i + 1] - r.Cum[i], t = seg > 1e-4f ? Math.Clamp((d - r.Cum[i]) / seg, 0f, 1f) : 0f;
        dir = SimDir2D(r.Pts[i + 1], r.Pts[i]);
        return NV.Lerp(r.Pts[i], r.Pts[i + 1], t);
    }

    void BrdAdd(BrdRoad r, int sev, string text, NV at, string tip = null, Inst ins = null) => r.Issues.Add(new BrdIssue { Sev = sev, Text = text, Tip = tip, At = G(at) + Vector3.Up, Road = r, Ins = ins });

    void BrdAnalyse(BrdRoad r)
    {
        r.Issues.RemoveAll(i => true); r.Swept = r.Driven = false; r.DriveNote = ""; r.MaxSlope = r.MaxTurn = r.MaxOff = 0f;
        if (r.Pts.Count == 0) return;
        if (!r.Uses) { BrdAdd(r, 1, "not used: the name has no \"Road\" in it", r.Pts[0], $"The server only gives the Bradley paths whose name contains \"Road\" (capital R). Rename it, e.g. \"Road {_brdRoads.IndexOf(r)}\"."); return; }
        if (r.Pts.Count < 2) { BrdAdd(r, 0, "only one node: the road event fails on it", r.Pts[0], "A Bradley spawned near this road can't be given a path. Delete it or add nodes."); return; }
        int cnt = r.Closed ? r.Pts.Count - 1 : r.Pts.Count;
        if (r.Closed && cnt < 3) { BrdAdd(r, 0, "a loop with fewer than 3 nodes", r.Pts[0], "Add nodes or open the loop."); return; }
        if (!r.Closed && NV.Distance(r.Pts[0], r.Pts[^1]) < 8f && r.Pts.Count > 3)
            BrdAdd(r, 1, $"the ends almost meet ({NV.Distance(r.Pts[0], r.Pts[^1]):0.0} m) but don't join", r.Pts[0], "The server only makes a loop when the first and last node are exactly the same point. As it is, the Bradley drives to the end, stops and turns back.");
        // sharp corners as the server sees them: node-to-node directions (speed cap 15 m/s → 1 m/s below a dot of 0.5)
        var bad = new List<(int i, float a)>();
        for (int k = r.Closed ? 0 : 1; k < (r.Closed ? cnt : cnt - 1); k++)
        {
            NV a = r.Pts[(k - 1 + cnt) % cnt], b = r.Pts[k], c = r.Pts[(k + 1) % cnt];
            var d1 = SimDir2D(b, a); var d2 = SimDir2D(c, b);
            if (d1 == NV.Zero || d2 == NV.Zero) continue;
            float ang = Mathf.RadToDeg(MathF.Acos(Math.Clamp(NV.Dot(d1, d2), -1f, 1f)));
            r.MaxTurn = Math.Max(r.MaxTurn, ang);
            if (ang >= BrdSharp) bad.Add((k, ang));
        }
        foreach (var (k, ang) in bad)
            BrdAdd(r, 1, $"sharp corner ({ang:0}°) at node {k}", r.Pts[k], ang >= 120f ? "Nearly a U-turn: the Bradley stops and spins round on the spot. Make the bend wider." : "The Bradley slows to walking pace here and may swing wide. Make the bend wider (more nodes, gentler angles).");
        // nodes it can't reach: the patrol node is 1 m above the road point and counts as reached within 2 m
        int from = -1; float worstGap = 0f;
        void Flush(int to)
        {
            if (from < 0) return;
            var at = r.Pts[from];
            string where = to > from ? $"nodes {from}–{to}" : $"node {from}";
            BrdAdd(r, 0, $"{where} {Math.Abs(worstGap):0.0} m {(worstGap > 0 ? "above" : "below")} the ground: out of the Bradley's reach", at, "The server's Bradley must get within 2 m of each road node (1 m above it). It never gets there, circles and gets stuck. Snap the road nodes to the terrain (or fix the terrain under the road).");
            from = -1; worstGap = 0f;
        }
        for (int k = 0; k < cnt; k++)
        {
            float g = BrdGround(r.Pts[k]), gap = r.Pts[k].Y + BrdUp - (g - ApcRide);
            bool off = gap >= BrdReach || gap <= -BrdReach;
            if (off) { if (from < 0) from = k; if (Math.Abs(r.Pts[k].Y - g) > Math.Abs(worstGap)) worstGap = r.Pts[k].Y - g; }
            else Flush(k - 1);
        }
        Flush(cnt - 1);
        // steep stretches: ground height over 8 m along the road
        int n = Math.Max(2, (int)(r.Len / BrdSample) + 1);
        var hs = new float[n]; var ps = new NV[n];
        for (int k = 0; k < n; k++) { ps[k] = BrdAt(r, Math.Min(r.Len, k * BrdSample), out _); hs[k] = BrdGround(ps[k]); }
        int w = Math.Max(1, (int)(BrdSlopeBase / BrdSample));
        int s0 = -1; float worst = 0f;
        void Steep(int to)
        {
            if (s0 < 0) return;
            float len = Math.Max(BrdSlopeBase, (to - s0) * BrdSample + BrdSlopeBase);
            BrdAdd(r, worst >= BrdSteepBad ? 0 : 1, $"{worst:0}° slope over {len:0} m ({s0 * BrdSample:0} m along)", ps[s0],
                worst >= BrdSteepBad ? "Too steep for the tracks: the Bradley crawls, slides back or gets stuck here. Flatten the road." : "Steeper than the 24° the server's driving code gives extra power for: the Bradley slows right down. Flatten the road if you can.");
            s0 = -1; worst = 0f;
        }
        for (int k = 0; k + w < n; k++)
        {
            float ang = Mathf.RadToDeg(MathF.Atan2(Math.Abs(hs[k + w] - hs[k]), Math.Max(0.5f, SimDist2D(ps[k + w], ps[k]))));
            r.MaxSlope = Math.Max(r.MaxSlope, ang);
            if (ang >= BrdSteepWarn) { if (s0 < 0) s0 = k; worst = Math.Max(worst, ang); }
            else Steep(k - 1);
        }
        Steep(n - 1);
    }

    // ---------------------------------------------------------------- hull sweep along a road (every 2 m, the road's heading)
    void BrdSweep(BrdRoad r)
    {
        if (!r.Uses || r.Pts.Count < 2 || r.Swept) return;
        ApcParts(); BrdEnsureWorld();
        var run = new ApcRun { W = _brdWorld, Check = true, Margin = 0f, NoTerrain = true };
        int n = Math.Max(2, (int)(r.Len / BrdSample) + 1);
        for (int k = 0; k < n; k++)
        {
            float d = Math.Min(r.Len, k * BrdSample);
            var p = BrdAt(r, d, out var dir);
            var t = new ApcSim { Pos = p, Yaw = MathF.Atan2(dir.X, dir.Z), Col = run, Along = d };
            ApcSettle(t);
            ApcCollide(t);
        }
        foreach (var h in run.Hits.Where(x => x.Sev == 0))
        {
            string path = InstPath(h.Ins) ?? "";
            bool crush = path.Contains("/barricades/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("assets/prefabs/building core/", StringComparison.OrdinalIgnoreCase);
            if (h.Terrain && h.Ins == null)
                BrdAdd(r, 0, $"the ground is in the way at {h.Along:0} m", U(h.Point), "The Bradley's hull hits the terrain here (a sharp dip or crest, or the road runs into a hillside). Smooth the terrain along the road.");
            else if (crush)
                BrdAdd(r, 1, $"{h.Name} on the road at {h.Along:0} m (the Bradley crushes it)", U(h.Point), "The server's Bradley destroys barricades and building blocks it touches.", h.Ins);
            else
                BrdAdd(r, 0, $"blocked by {h.Name} at {h.Along:0} m", U(h.Point), $"The Bradley's {h.Part} runs into it. Move it off the road or move the road.", h.Ins);
        }
        r.Swept = true;
    }

    // ---------------------------------------------------------------- the Bradley on a road (SpawnRoadDrivingBradley)
    ApcSim BrdBuild(BrdRoad r, int mode, NV spawn, bool headless)
    {
        if (r == null || r.Pts.Count < 2) return null;
        int cnt = r.Closed ? r.Pts.Count - 1 : r.Pts.Count;
        if (cnt < 2) return null;
        var s = new ApcSim { Name = r.Name, Mode = mode == 0 ? 1 : 0, Headless = headless, Rng = new Random(_brdRng.Next()), Endless = !headless && mode == 0 };
        for (int i = 0; i < cnt; i++) s.Nodes.Add(new ApcRouteNode { P = r.Pts[i] + NV.UnitY * BrdUp });
        for (int i = 0; i + 1 < cnt; i++) { s.Nodes[i].Links.Add(i + 1); s.Nodes[i + 1].Links.Add(i); }
        s.Loop = r.Closed;
        if (r.Closed) { s.Nodes[0].Links.Add(cnt - 1); s.Nodes[cnt - 1].Links.Add(0); }
        else { s.Interest.Add(r.Pts[0] + NV.UnitY * BrdUp); s.Interest.Add(r.Pts[^1] + NV.UnitY * BrdUp); }
        int extra = Math.Clamp(Mathf.CeilToInt(r.Len / 500f), 1, 3) + (r.Closed ? 1 : 0);
        for (int k = 0; k < extra; k++) s.Interest.Add(r.Pts[s.Rng.Next(r.Pts.Count)] + NV.UnitY * BrdUp);
        if (s.Mode == 1) { s.Pos = spawn; s.Yaw = 0f; }   // Quaternion.identity
        else
        {
            s.Pos = s.Nodes[0].P; var d = s.Nodes[1].P - s.Nodes[0].P; s.Yaw = MathF.Atan2(d.X, d.Z);
            foreach (var nd in s.Nodes) s.Cur.Add(nd.P);
            if (s.Loop) s.Cur.Add(s.Nodes[0].P);
            s.CurIdx = -1; s.FinalDest = s.Cur[^1];
        }
        s.Pos.Y = BrdGround(s.Pos);
        s.Dest = s.Pos; if (s.Mode == 1) s.FinalDest = s.Pos;   // BradleyAPC.Initialize
        ApcParts(); BrdEnsureWorld();
        s.Col = new ApcRun { W = _brdWorld, Check = headless || _brdOptCol, Margin = 0f, NoTerrain = true };   // the tracks ride the ground: steepness is checked on its own
        ApcSettle(s);
        return s;
    }

    // Distance from the Bradley to the road's centre line (2D).
    static float BrdOffRoad(BrdRoad r, NV p)
    {
        float best = float.MaxValue;
        for (int i = 0; i + 1 < r.Pts.Count; i++)
        {
            var a = r.Pts[i]; var b = r.Pts[i + 1];
            float dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
            float t = l2 > 1e-6f ? Math.Clamp(((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2, 0f, 1f) : 0f;
            float ex = a.X + dx * t - p.X, ez = a.Z + dz * t - p.Z, d = ex * ex + ez * ez;
            if (d < best) best = d;
        }
        return MathF.Sqrt(best);
    }

    // The road and spawn point like RoadBradleys.RunEvent + SpawnRoadDrivingBradley: a random road, a random point on it,
    // then the road with the closest point to it.
    BrdRoad BrdEventPick(out NV spawn)
    {
        var use = _brdRoads.Where(r => r.Uses && r.Pts.Count >= 2 && (r.Closed ? r.Pts.Count - 1 : r.Pts.Count) >= 2).ToList();
        spawn = NV.Zero;
        if (use.Count == 0) return null;
        var pick = use[_brdRng.Next(use.Count)];
        spawn = pick.Pts[_brdRng.Next(pick.Pts.Count)];
        BrdRoad best = null; float bd = float.MaxValue;
        foreach (var r in use) foreach (var p in r.Pts) { float d = NV.Distance(p, spawn); if (d < bd) { bd = d; best = r; } }
        return best;
    }

    string BrdStart(int roadIx, int mode, bool models)
    {
        if (_brd != null) BrdStop("restarted");
        if (_world == null) return "no map";
        _brdJob = null;
        if (BrdSig() != _brdSig || _brdRoads.Count == 0) { BrdScan(); BrdFillRoads(); }
        BrdRoad r; NV spawn;
        if (roadIx < 0) r = BrdEventPick(out spawn);
        else { r = roadIx < _brdRoads.Count ? _brdRoads[roadIx] : null; spawn = r != null && r.Pts.Count > 0 ? r.Pts[_brdRng.Next(r.Pts.Count)] : NV.Zero; }
        if (r == null || !r.Uses) { BrdUiRefresh(); return "no road"; }
        var s = BrdBuild(r, mode, spawn, !models);
        if (s == null) { BrdUiRefresh(); return "no road"; }
        _brd = s; _brdRoad = r; _brdWorldId = world?.GetInstanceId() ?? 0; _brdLive.Clear();
        if (models)
        {
            s.Model = SimModel(ApcPrefab, ApcXf(s));
            if (_brdUi != null) { _brdUi.HasLast = false; _brdUi.Acc = 0f; if (_brdUi.Following && _cam != null) FocusEntity(G(s.Pos), 25f); }
        }
        BrdUiRefresh();
        string msg = $"{r.Name} ({r.Len:0} m, {(r.Closed ? "loop" : "open")}, {s.Interest.Count} interest nodes), {BrdModeNames[mode]}, spawned at {s.Pos.X:0}, {s.Pos.Y:0}, {s.Pos.Z:0}";
        GD.Print("[rbrad] start " + msg);
        return "ok " + msg;
    }

    void BrdStop(string why)
    {
        var s = _brd; if (s == null) return;
        _brd = null;
        SimFree(s.Model);
        GD.Print($"[rbrad] stopped ({why}) after {SimClock(s.Time)}, {s.Along:0} m, {s.Targets} target(s)");
        if (_brdUi != null && GodotObject.IsInstanceValid(_brdUi.Status)) { BrdUiRefresh(); _brdUi.Status.Text = $"Drive {why}: {s.Along:0} m in {SimClock(s.Time)}."; }
    }

    // One server step + what a map maker should know about it.
    void BrdStep(ApcSim s, BrdRoad r, List<BrdIssue> live)
    {
        int hitsBefore = s.Col.Hits.Count(h => h.Sev == 0);
        ApcStep(s);
        float off = BrdOffRoad(r, s.Pos);
        if (off > r.MaxOff) r.MaxOff = off;
        float lim = r.Width * 0.5f + 2f;
        if (off > lim && s.StuckRev > 8f && s.Time - s.ProgressAt < 5f && !live.Any(x => x.Road == r && x.Text.StartsWith("runs") && x.At.DistanceTo(G(s.Pos)) < 40f))
            live.Add(new BrdIssue { Sev = 1, Road = r, At = G(s.Pos) + Vector3.Up, Text = $"runs {off - r.Width * 0.5f:0} m off the road at {s.Along:0} m driven", Tip = "The corner is too tight for the Bradley's speed: it swings wide off the road (into whatever is beside it). Make the bend wider or add nodes so it slows down." });
        if (s.Col.Check && s.Col.Hits.Count(h => h.Sev == 0) > hitsBefore)
            foreach (var h in s.Col.Hits.Where(h => h.Sev == 0).Skip(hitsBefore))
                if (!live.Any(x => x.Road == r && x.Text.Contains(h.Name)))
                    live.Add(new BrdIssue { Sev = 0, Road = r, At = h.Point, Ins = h.Ins, Text = h.Terrain && h.Ins == null ? $"the hull hits the ground at {h.Along:0} m driven" : $"drives into {h.Name} at {h.Along:0} m driven", Tip = $"The Bradley's {h.Part} touches it. It stops, reverses and tries again like the server." });
        if (s.Done && s.End.StartsWith("stuck") && !live.Any(x => x.Road == r && x.Text.StartsWith("gets stuck")))
        {
            var last = s.Col.Hits.Where(x => x.Sev == 0).OrderByDescending(x => x.Time).FirstOrDefault();
            live.Add(new BrdIssue { Sev = 0, Road = r, At = G(s.Pos) + Vector3.Up, Ins = last?.Ins, Text = $"gets stuck after {s.Along:0} m{(last != null ? " at " + last.Name : "")}", Tip = "No progress for 60 s (it reverses and retries like the server): something in the way, too steep, or a road node it can't reach." });
        }
    }

    string BrdStatus(ApcSim s)
    {
        string what;
        if (s.Mode == 1) what = s.Cur.Count == 0 ? $"waiting, next patrol pick in {Math.Max(0f, s.NextPatrol - s.Time):0} s" : $"to patrol point {s.Targets}: {SimDist2D(s.Pos, s.FinalDest):0} m";
        else what = $"node {Math.Max(0, s.CurIdx)} of {s.Cur.Count}";
        return $"{_brdRoad?.Name}: {SimClock(s.Time)} · {s.V * 3.6f:0} km/h · {s.Along:0} m driven · {what}{(s.StuckRev < 3f ? " · reversing (stuck)" : "")}";
    }

    // ---------------------------------------------------------------- Check Roads (sliced over frames; sync for the verifier)
    void BrdCheckStart(bool sync)
    {
        if (_brd != null) BrdStop("replaced by Check Roads");
        BrdScan(); BrdFillRoads();
        _brdJob = new BrdJob { Sync = sync };
        if (sync) { while (_brdJob != null) BrdCheckRun(1e9); }
        else { BrdSay("Checking the roads…", null); BrdUiRefresh(); }
    }

    void BrdCheckRun(double budgetMs)
    {
        var j = _brdJob; if (j == null) return;
        var t0 = Time.GetTicksUsec();
        var list = _brdRoads.Where(r => r.Uses && r.Pts.Count >= 2).ToList();
        while ((Time.GetTicksUsec() - t0) / 1000.0 < budgetMs)
        {
            if (j.Ix >= list.Count)
            {
                _brdJob = null;
                foreach (var it in _brdLive) it.Road?.Issues.Add(it);
                _brdLive.Clear();
                GD.Print($"[rbrad] check done: {string.Join(" | ", list.Select(r => $"{r.Name}: {r.DriveNote}, {r.Issues.Count} issue(s)"))}");
                Notify("Road Bradley: " + BrdSummary().Replace("\n", " "), _brdRoads.Any(r => r.Uses && r.Worst == 0) ? LogWarn : LogNotice);
                BrdFillRoads(); BrdViz(); BrdUiRefresh();
                return;
            }
            var r = list[j.Ix];
            if (!r.Swept) { BrdSweep(r); continue; }
            if (j.Drive == null)
            {
                j.Drive = BrdBuild(r, 1, NV.Zero, true);
                if (j.Drive == null) { j.Ix++; continue; }
            }
            var s = j.Drive;
            for (int k = 0; k < 64 && !s.Done; k++) BrdStep(s, r, _brdLive);
            if (!s.Done) continue;
            r.Driven = true;
            r.DriveNote = s.End.StartsWith("finished") ? $"drove {s.Along:0} m in {SimClock(s.Time)} (avg {s.Along / Math.Max(1f, s.Time) * 3.6f:0} km/h, top {s.TopV * 3.6f:0})" : $"{s.End} after {s.Along:0} m";
            // the sweep already lists what is in the way; keep only the drive's own findings (stuck, off the road)
            _brdLive.RemoveAll(x => x.Road == r && x.Text.StartsWith("drives into"));
            _brdLive.RemoveAll(x => x.Road == r && x.Text.StartsWith("the hull hits"));
            j.Drive = null; j.Ix++;
        }
        if (!j.Sync && _brdUi != null && GodotObject.IsInstanceValid(_brdUi.Status))
        {
            var r = j.Ix < list.Count ? list[j.Ix] : null;
            _brdUi.Status.Text = $"Checking road {Math.Min(j.Ix + 1, list.Count)} of {list.Count}{(r != null ? $" ({r.Name}): {(j.Drive != null ? $"driving, {j.Drive.Along:0} of {r.Len:0} m" : "sweeping the hull along it")}" : "")}";
        }
    }

    // ---------------------------------------------------------------- per frame (SimTick hook)
    void BrdTick(float dt)
    {
        if (_brdJob != null)
        {
            if (world == null || !GodotObject.IsInstanceValid(world)) { _brdJob = null; return; }
            BrdCheckRun(40.0);
        }
        var s = _brd;
        if (s == null) return;
        if (world == null || !GodotObject.IsInstanceValid(world) || world.GetInstanceId() != _brdWorldId) { BrdStop("the map was closed"); BrdVizFree(); _brdRoads.Clear(); _brdLive.Clear(); _brdWorld = null; return; }
        if (_brdUi == null) return;
        int n = SimSteps(_brdUi, dt), liveBefore = _brdLive.Count;
        for (int i = 0; i < n && !s.Done; i++) BrdStep(s, _brdRoad, _brdLive);
        if (s.Model != null && GodotObject.IsInstanceValid(s.Model)) s.Model.GlobalTransform = ApcXf(s);
        SimFollow(_brdUi, G(s.Pos));
        if (s.Done) { BrdStop(s.End); BrdViz(); return; }
        if (_brdLive.Count != liveBefore) { BrdViz(); BrdUiList(); }
        if (Time.GetTicksMsec() / 1000.0 > _brdUiT) { _brdUiT = Time.GetTicksMsec() / 1000.0 + 0.25; if (GodotObject.IsInstanceValid(_brdUi.Status)) _brdUi.Status.Text = BrdStatus(s); }
    }

    // ---------------------------------------------------------------- road overlay + markers
    void BrdVizFree() { SimFree(_brdViz); _brdViz = null; }

    void BrdViz()
    {
        BrdVizFree();
        if (!_brdOptShow || _brdUi == null || !GodotObject.IsInstanceValid(_brdUi.Panel) || !_brdUi.Panel.Visible || _brdRoads.Count == 0) return;
        _brdViz = new Node3D { Name = "RoadBradleyRoads" };
        SimRoot().AddChild(_brdViz);
        var im = new ImmediateMesh();
        im.SurfaceBegin(Mesh.PrimitiveType.Triangles, SimOilRigClearanceMat(false, 0.7f));
        int tris = 0;
        foreach (var r in _brdRoads)
        {
            if (r.Pts.Count < 2) continue;
            var col = !r.Uses ? new Color(0.55f, 0.55f, 0.58f) : r.Worst == 0 ? new Color(1f, 0.22f, 0.18f) : r.Worst == 1 ? new Color(1f, 0.82f, 0.2f) : new Color(0.25f, 0.95f, 0.4f);
            float hw = 1.6f;
            int n = Math.Max(2, (int)(r.Len / 3f) + 1);
            Vector3 pl = default, pr = default;
            for (int k = 0; k < n; k++)
            {
                var p = BrdAt(r, r.Len * k / (n - 1), out var dir);
                float y = Math.Max(p.Y, HeightAt(p.X, -p.Z)) + 0.7f;
                var side = new NV(dir.Z, 0f, -dir.X) * hw;
                var l = G(new NV(p.X - side.X, y, p.Z - side.Z)); var rr = G(new NV(p.X + side.X, y, p.Z + side.Z));
                if (k > 0)
                {
                    foreach (var v in new[] { pl, pr, rr, pl, rr, l }) { im.SurfaceSetColor(col); im.SurfaceAddVertex(v); }
                    tris += 2;
                }
                pl = l; pr = rr;
            }
            if (r.Uses)
            {
                var mid = BrdAt(r, r.Len * 0.5f, out _);
                var lab = new Label3D { Text = $"{r.Name}{(r.Worst == 0 ? " ✗" : r.Worst == 1 ? " ⚠" : r.Swept ? " ✓" : "")}", Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = true, FixedSize = true, PixelSize = 0.0012f, FontSize = 26, OutlineSize = 6, Modulate = col.Lightened(0.3f), Position = G(new NV(mid.X, Math.Max(mid.Y, HeightAt(mid.X, -mid.Z)) + 6f, mid.Z)) };
                _brdViz.AddChild(lab);
            }
        }
        im.SurfaceEnd();
        if (tris > 0) _brdViz.AddChild(new MeshInstance3D { Mesh = im, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        foreach (var it in _brdLive.Concat(_brdRoads.SelectMany(r => r.Issues)))
        {
            if (it.Road != null && !it.Road.Uses) continue;
            var c = it.Sev == 0 ? new Color(1f, 0.2f, 0.15f) : new Color(1f, 0.85f, 0.2f);
            _brdViz.AddChild(new MeshInstance3D { Mesh = new SphereMesh { Radius = 1.2f, Height = 2.4f }, MaterialOverride = new StandardMaterial3D { AlbedoColor = c, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true }, Position = it.At + Vector3.Up, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        }
    }
}
