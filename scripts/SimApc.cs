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
using NV = System.Numerics.Vector3;

namespace RustBuild;

// Tools ▸ Simulations ▸ APC (Bradley) Test: the server's BradleyAPC driving a map APC route, checked against the real
// colliders of every placed prefab and the terrain (the CH47 clearance collision world, SimOilRigClearance.cs).
//   • Route = a RuntimePath like the server builds for a road Bradley (BradleyAPC.SpawnRoadDrivingBradley): nodes linked
//     to their neighbours, the ends linked when the route is closed; interest nodes from the route. Patrol =
//     UpdateMovement_Patrol every 20 s: a random interest node ≥ 10 m away (GetRandomInterestNodeAwayFrom), the route node
//     closest to it, GetEngagementPath + A* along the links; "Drive the whole route" feeds every node in order instead (one
//     lap of a closed route), so every metre gets tested. Spawn: BradleySpawner — at an interest node, identity rotation.
//   • Following (DoSimpleAI every FixedUpdate, 1/16 s): AdvancePathMovement (stoppingDist 2 m, the destination slides up
//     to 20 m ahead along the segment when the APC is near the line), turning = clamp(3·dot(dir, right)) or a full pivot
//     when the target is behind, throttle = (0.1 + InverseLerp(0, 20, distance to the final node))·(1 − InverseLerp(0, 0.3,
//     |turning|)) + InverseLerp(0.1, 0.4, uphill), stuck reverse (−0.75 for 3 s after 10 s below 0.5 m/s with throttle on).
//     DoPhysicsMove: track throttles, speed cap 15 m/s easing to 1 m/s before sharp corners (and the speed-zone limit that
//     eases in from 0), brakes above the cap, torque 1000 (2000 below 1–2 m/s), side friction 0.75–1.5.
//   • Vehicle physics (PhysX WheelColliders are not reproduced; their parameters from the server prefab are): mass 3500,
//     linear damping 0.5, 8 driven wheels per side r 0.38, wheel damping 25 (top track speed = torque / damping · r =
//     15.2 m/s), brake torque 2000, lateral friction (extremum 2 @ 1 m/s slip, stiffness 0.75–1.5) on all 16
//     wheels for the yaw resistance, gravity along the slope; the hull rests on the terrain or on collider tops it
//     can climb (≤ 0.6 m steps). Yaw rate capped at 35°/s (18°/s at 15 m/s): the parameters alone don't bound the pivot.
//   • Collisions: the Bradley's world colliders (collider_mainbody / collider_turret, layer 15 Vehicle_World — the client's
//     detailed copies use the same meshes; boxes fitted to them) against colliders whose layer collides with Vehicle_World
//     and the terrain. A contact blocks the APC (it stops there, then the stuck logic reverses like the server); 60 s
//     without progress = stuck. Near misses inside the safety margin are warnings.
public partial class Main
{
    const string ApcPrefab = "assets/prefabs/npc/m2bradley/bradleyapc.prefab";
    const float ApcMass = 3500f, ApcLinDamp = 0.5f, ApcAngDamp = 0.05f, ApcWheelR = 0.38f, ApcWheelDamp = 25f, ApcTrack = 3.0f, ApcStopDist = 2f, ApcClimb = 0.6f, ApcRide = 0.09f;
    const float ApcMoveForce = 1000f, ApcTurnForce = 2000f, ApcBrake = 2000f;
    static readonly float[] ApcWheelZ = { 2.340f, 1.584f, 0.778f, -0.199f, -0.907f, -1.643f };   // ground wheels (Unity local z); centre of mass z 0.4
    static readonly float[] ApcAllWheelZ = { 3.142f, 2.340f, 1.584f, 0.778f, -0.199f, -0.907f, -1.643f, -2.373f };   // + the floating front / back wheels (r 0.5)
    const float ApcComZ = 0.4f;
    static readonly string[] ApcModeNames = { "Drive the whole route", "Patrol like the server" };

    sealed class ApcRouteNode { public NV P; public readonly List<int> Links = new(); }
    sealed class ApcSim
    {
        public PathViz Route; public string Name = ""; public List<ApcRouteNode> Nodes = new(); public List<NV> Interest = new(); public bool Loop; public int Mode;
        public bool Endless;   // SimRoadBradley.cs: a watched patrol keeps going until Stop
        public NV Pos; public float Yaw, Pitch, Roll, V, W, Time, Throttle, Turning, SpeedZone, SeemStuck, StuckRev = float.MaxValue, NextPatrol;
        public List<NV> Cur = new(); public int CurIdx = -1; public bool Looping; public NV Dest, FinalDest;
        public int Targets; public bool Done; public string End = "";
        public float Along, ProgressAt, ProgressBest = float.MaxValue, TopV, TopW; public int ProgressKey = -1; public Random Rng = new(1);
        public Node3D Model; public ApcRun Col; public bool Headless;
        public readonly List<string> Warnings = new();
    }
    sealed class ApcRun
    {
        public ChinookWorld W; public bool Check = true, StopFirst, Finished, Clear, Halt, NoTerrain; public float Margin;
        public readonly List<ChinookHit> Hits = new(); public readonly Dictionary<object, ChinookHit> ByKey = new();
        public readonly List<(Vector3 p, int hit)> Path = new(); public float NextSample;
        public string Verdict = ""; public int Steps, Blocks; public double Ms; public bool Dirty; public Transform3D? FirstPose; public float MinClear = float.MaxValue; public string MinWhat = "";
    }

    ApcSim _apc, _apcCheck, _apcLastSim; ApcRun _apcLast; SimUi _apcUi; OptionButton _apcUiRoute, _apcUiMode; CheckBox _apcUiCol, _apcUiStop; SpinBox _apcUiMargin;
    Label _apcUiVerdict; ItemList _apcUiList; Button _apcUiSel; readonly List<ChinookHit> _apcUiRows = new(); Node3D _apcViz; double _apcVizT;
    bool _apcOptCol = true, _apcOptStop; float _apcOptMargin = 0.5f; int _apcOptMode;
    List<ChinookPart> _apcParts; float _apcReach;

    // ---------------------------------------------------------------- window
    void ToggleApcSimWindow()
    {
        if (_apcUi != null && GodotObject.IsInstanceValid(_apcUi.Panel) && _apcUi.Panel.Visible) { _apcUi.Panel.Visible = false; return; }
        ApcShowWindow();
    }

    void ApcShowWindow()
    {
        if (_apcUi == null || !GodotObject.IsInstanceValid(_apcUi.Panel))
        {
            _apcUi = SimMakeUi("ApcSimPanel", "APC (Bradley) Test",
                "Drives the server's Bradley APC along the map's APC route and checks its hull against the terrain and every placed prefab's colliders. View only: nothing is saved.",
                () => { if (_apc != null) ApcStop("stopped"); else ApcStart(_apcUiRoute?.Selected ?? 0, false); },
                () => { if (_apc != null) ApcStop("window closed"); },
                box => ApcUi(box));
        }
        ApcFillRoutes();
        _apcUi.Panel.Visible = true; _apcUi.Panel.MoveToFront();
        ApcUiRefresh();
    }

    void ApcUi(VBoxContainer box)
    {
        var r0 = new HBoxContainer(); r0.AddThemeConstantOverride("separation", 8);
        r0.AddChild(new Label { Text = "Route" });
        _apcUiRoute = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "The APC route to drive (Path Tools ▸ APC)" };
        r0.AddChild(_apcUiRoute);
        box.AddChild(r0);
        var r1 = new HBoxContainer(); r1.AddThemeConstantOverride("separation", 8);
        r1.AddChild(new Label { Text = "Drive" });
        _apcUiMode = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Whole route: every node in order (one lap of a closed route) so every metre is tested. Patrol: the server's own patrol — random interest nodes, A* along the route" };
        foreach (var m in ApcModeNames) _apcUiMode.AddItem(m);
        _apcUiMode.Selected = _apcOptMode;
        _apcUiMode.ItemSelected += i => _apcOptMode = (int)i;
        r1.AddChild(_apcUiMode);
        box.AddChild(r1);
        var r2 = new HBoxContainer(); r2.AddThemeConstantOverride("separation", 8);
        _apcUiCol = new CheckBox { Text = "Check collisions", ButtonPressed = _apcOptCol, FocusMode = Control.FocusModeEnum.None, TooltipText = "Test the Bradley's hull against the terrain and every placed prefab's colliders while it drives" };
        _apcUiCol.Toggled += on => _apcOptCol = on;
        _apcUiStop = new CheckBox { Text = "Stop at first hit", ButtonPressed = _apcOptStop, FocusMode = Control.FocusModeEnum.None, TooltipText = "Stop where the Bradley first runs into something (off: keep driving — it reverses and retries like the server — and list everything)" };
        _apcUiStop.Toggled += on => _apcOptStop = on;
        r2.AddChild(_apcUiCol); r2.AddChild(_apcUiStop);
        box.AddChild(r2);
        var r3 = new HBoxContainer(); r3.AddThemeConstantOverride("separation", 8);
        r3.AddChild(new Label { Text = "Safety margin" });
        _apcUiMargin = new SpinBox { MinValue = 0, MaxValue = 5, Step = 0.25, Value = _apcOptMargin, Suffix = "m", CustomMinimumSize = new Vector2(96, 0), TooltipText = "Extra space the Bradley should keep from anything (0 = only real contact counts)" };
        _apcUiMargin.ValueChanged += v => _apcOptMargin = (float)v;
        r3.AddChild(_apcUiMargin);
        box.AddChild(r3);
        var r4 = new HBoxContainer(); r4.AddThemeConstantOverride("separation", 8);
        var chk = new Button { Text = "Check only", FocusMode = Control.FocusModeEnum.None, TooltipText = "Run the drive instantly without the animation and list what is in the way" };
        chk.Pressed += () => { if (_apcCheck != null) ApcCheckCancel(); else ApcCheckStart(_apcUiRoute?.Selected ?? 0, false); };   // CancelButtons.cs
        _apcUiChk = chk;
        _apcUiSel = new Button { Text = "Select blockers", FocusMode = Control.FocusModeEnum.None, Disabled = true, TooltipText = "Select every prefab the Bradley runs into, to move or delete them" };
        _apcUiSel.Pressed += () => ApcSelectBlockers();
        var clr = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None, TooltipText = "Remove the driven path and the markers" };
        clr.Pressed += ApcClear;
        r4.AddChild(chk); r4.AddChild(_apcUiSel); r4.AddChild(clr);
        box.AddChild(r4);
        _apcUiVerdict = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        _apcUiVerdict.AddThemeFontSizeOverride("font_size", 15);
        box.AddChild(_apcUiVerdict);
        _apcUiList = new ItemList { AutoHeight = true, CustomMinimumSize = new Vector2(360, 0), FocusMode = Control.FocusModeEnum.None, Visible = false, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, MaxTextLines = 1 };
        _apcUiList.ItemSelected += i => ApcPick((int)i);
        box.AddChild(_apcUiList);
    }

    void ApcFillRoutes()
    {
        if (_apcUiRoute == null) return;
        int keep = Math.Max(0, _apcUiRoute.Selected);
        _apcUiRoute.Clear();
        foreach (var pv in _apcVizes) _apcUiRoute.AddItem($"{pv.Data?.name ?? "APC route"} ({pv.Data?.nodes?.Length ?? 0} nodes, {PedInterest(pv).Count} interest)");
        if (_apcVizes.Count == 0) _apcUiRoute.AddItem("(no APC route on this map)");
        _apcUiRoute.Selected = Math.Min(keep, _apcUiRoute.ItemCount - 1);
        if (_selPath != null && _selPath.BlobKind == 2 && _apcVizes.IndexOf(_selPath) is int si && si >= 0) _apcUiRoute.Selected = si;
    }

    void ApcUiRefresh()
    {
        if (_apcUi == null || !GodotObject.IsInstanceValid(_apcUi.Panel)) return;
        _apcUi.Go.Text = _apc != null ? "Stop" : "Start";
        _apcUi.Go.Disabled = _apcVizes.Count == 0;
        if (_apcUiRoute != null) _apcUiRoute.Disabled = _apc != null;
        if (_apcUiMode != null) _apcUiMode.Disabled = _apc != null;
        var s = _apc;
        if (s != null) _apcUi.Status.Text = $"{s.Name}: {SimClock(s.Time)} · {s.V * 3.6f:0} km/h · {s.Along:0} m driven · {(s.Mode == 0 ? $"node {Math.Max(0, s.CurIdx)}/{s.Cur.Count}" : $"{s.Targets} patrol target(s)")}{(s.StuckRev < 3f ? " · reversing (stuck)" : "")}";
        else if (_apcCheck == null) _apcUi.Status.Text = "";
        ApcUiList();
    }

    void ApcSay(string s, bool? ok)
    {
        if (_apcUiVerdict == null || !GodotObject.IsInstanceValid(_apcUiVerdict)) return;
        _apcUiVerdict.Text = s;
        _apcUiVerdict.AddThemeColorOverride("font_color", ok == true ? new Color(0.5f, 0.9f, 0.55f) : ok == false ? new Color(1f, 0.45f, 0.4f) : new Color(0.9f, 0.92f, 0.95f));
    }

    void ApcUiList()
    {
        if (_apcUiList == null || !GodotObject.IsInstanceValid(_apcUiList)) return;
        var run = _apcLast;
        _apcUiList.Clear(); _apcUiRows.Clear();
        if (run == null) { ApcSay("", null); _apcUiList.Visible = false; _apcUiSel.Disabled = true; return; }
        int blocks = run.Hits.Count(x => x.Sev == 0);
        ApcSay(run.Finished ? run.Verdict : blocks > 0 ? $"✗ {blocks} blocker(s) so far" : run.Hits.Count > 0 ? $"⚠ {run.Hits.Count} warning(s) so far" : run.Check ? "Checking collisions while the Bradley drives…" : "", run.Finished ? run.Clear : blocks > 0 ? false : null);
        foreach (var r in run.Hits.OrderBy(x => x.Sev).ThenBy(x => x.Along))
        {
            string bits = r.Bits.Count > 0 ? $" ({string.Join(", ", r.Bits)})" : "";
            string tag = r.Sev == 0 ? "✗" : r.Sev == 4 ? "✗ stuck:" : "⚠ near:";
            int i = _apcUiList.AddItem($"{tag} {r.Name}{bits} · {r.Along:0} m · {r.Part}");
            _apcUiList.SetItemTooltip(i, $"{r.Name}{bits}\n{(r.Sev == 0 ? $"The Bradley's {r.Part} runs into it ({r.Samples} time(s))" : r.Sev == 4 ? r.Part : $"passes within {run.Margin:0.##} m of it (inside the safety margin, no contact)")}\n{r.Along:0} m along the drive, {SimClock(r.Time)} after the spawn\nat {r.Point.X:0}, {r.Point.Y:0}, {-r.Point.Z:0}{(r.Ins != null ? "\nClick to select it and look at it" : "")}");
            _apcUiList.SetItemCustomFgColor(i, (r.Sev == 3 ? new Color(1f, 0.85f, 0.2f) : new Color(1f, 0.25f, 0.2f)).Lightened(0.25f));
            _apcUiRows.Add(r);
        }
        foreach (var w in _apc?.Warnings ?? _apcCheck?.Warnings ?? _apcLastWarn)
        {
            int i = _apcUiList.AddItem("⚠ " + w);
            _apcUiList.SetItemCustomFgColor(i, new Color(1f, 0.75f, 0.35f));
            _apcUiRows.Add(null);
        }
        _apcUiList.Visible = _apcUiList.ItemCount > 0;
        _apcUiSel.Disabled = !run.Hits.Any(r => InstAlive(r.Ins));
    }
    List<string> _apcLastWarn = new();

    void ApcPick(int i)
    {
        if (i < 0 || i >= _apcUiRows.Count || _apcUiRows[i] == null) return;
        var r = _apcUiRows[i];
        if (InstAlive(r.Ins) && !SelBlocked(r.Ins)) Select(r.Ins);
        FocusEntity(r.Point, 30f);
    }

    int ApcSelectBlockers()
    {
        var list = _apcLast?.Hits.Where(r => r.Sev == 0 && InstAlive(r.Ins) && r.Ins.Node.IsInsideTree() && !SelBlocked(r.Ins) && !EntProxySet.Contains(r.Ins)).Select(r => r.Ins).Distinct().ToList() ?? new List<Inst>();
        if (list.Count == 0) return 0;
        _selection.Clear();
        _selection.AddRange(list);
        SetPrimaryBox(list[0]);
        GD.Print($"[apcsim] selected {list.Count} blocker(s): {string.Join(", ", list.Select(x => System.IO.Path.GetFileNameWithoutExtension(InstPath(x))))}");
        return list.Count;
    }

    // ---------------------------------------------------------------- hull (the Bradley's Vehicle_World colliders)
    void ApcParts()
    {
        if (_apcParts != null) return;
        _apcParts = new List<ChinookPart>();
        var root = ResolveDataGo(ApcPrefab);
        if (root != null)
        {
            var stack = new Stack<GameObject>(); stack.Push(root);
            while (stack.Count > 0)
            {
                var g = stack.Pop(); g.EnsureLinks();
                if (g.m_Name is "collider_mainbody_detailed" or "collider_turret_detailed")
                    foreach (var cp in g.m_Components)
                    {
                        if (!cp.TryGet<AssetStudio.Object>(out var c) || c.type != ClassIDType.MeshCollider) continue;
                        if (c.ToType() is not System.Collections.Specialized.OrderedDictionary d || d["m_Mesh"] is not System.Collections.Specialized.OrderedDictionary mp) continue;
                        var pp = new PPtr<AssetStudio.Mesh>(Convert.ToInt32(mp["m_FileID"]), Convert.ToInt64(mp["m_PathID"]), c.assetsFile);
                        if (!pp.TryGet(out var am) || GetArrayMesh(am) is not { } gm) continue;
                        var xf = SimRootXf(g); Vector3 lo = new(1e9f, 1e9f, 1e9f), hi = -lo;
                        foreach (var v in gm.GetFaces()) { var p = xf * v; lo = lo.Min(p); hi = hi.Max(p); }
                        if (lo.X > hi.X) continue;
                        bool body = g.m_Name.Contains("mainbody");
                        if (body) lo.Y = Mathf.Max(lo.Y, ApcRide + ApcClimb * 0.5f);   // the belly rides above the wheels; steps up to 0.6 m are climbed by the wheels
                        _apcParts.Add(new ChinookPart { Name = body ? "hull" : "turret", B = Basis.Identity, O = (lo + hi) * 0.5f, Half = (hi - lo) * 0.5f, Layer = 15 });
                    }
                foreach (var ch in GoChildren(g)) stack.Push(ch);
            }
        }
        if (_apcParts.Count == 0)   // BradleyAPC.bounds of the server prefab (centre 0.04, 1.66, 0.24; extents 1.83, 1.66, 3.31)
            _apcParts.Add(new ChinookPart { Name = "hull", B = Basis.Identity, O = new Vector3(0.042f, 1.663f + (ApcRide + ApcClimb * 0.5f) * 0.5f, -0.240f), Half = new Vector3(1.829f, 1.663f - (ApcRide + ApcClimb * 0.5f) * 0.5f, 3.315f), Layer = 15 });
        _apcReach = _apcParts.Max(p => p.O.Length() + p.Half.Length());
        foreach (var p in _apcParts) p.Rad = p.Half.Length();
        GD.Print($"[apcsim] Bradley hull: {string.Join(", ", _apcParts.Select(p => $"{p.Name} {p.Half.X * 2:F2}x{p.Half.Y * 2:F2}x{p.Half.Z * 2:F2} at {p.O.X:F2},{p.O.Y:F2},{-p.O.Z:F2}"))} reach {_apcReach:F1}");
    }

    ChinookWorld ApcColWorld(Aabb region)
    {
        var w = new ChinookWorld { Rig = null, Lz = new Vector3(1e9f, -1e9f, 1e9f), Half = _heightSize * 0.5f, MaxTerrain = -1000f };
        if (_terrH != null) foreach (var t in _terrH) if (t > w.MaxTerrain) w.MaxTerrain = t;
        var instOf = new Dictionary<ulong, Inst>(); var hostOf = new Dictionary<ulong, Inst>();
        foreach (var ins in instances) if (InstAlive(ins)) instOf[ins.Node.GetInstanceId()] = ins;
        uint want = SimOilRigClearanceLayerMatrix[15];
        foreach (var s in _volSpecs)
        {
            if (!s.Enabled || s.Trigger || s.Host == null || ((want >> s.Layer) & 1) == 0 || !GodotObject.IsInstanceValid(s.Host) || _noMeshCols.Contains(s)) continue;
            if (!s.Host.IsInsideTree() || !s.Host.IsVisibleInTree() || (_simRoot != null && GodotObject.IsInstanceValid(_simRoot) && _simRoot.IsAncestorOf(s.Host))) continue;
            var c = new ChinookClearance { Ins = SimOilRigClearanceInstOf(s.Host, instOf, hostOf), Host = s.Host, Spec = s, Kind = s.Kind, Layer = s.Layer, Gt = s.Host.GlobalTransform };
            if (!SimOilRigClearanceShape(c) || !c.Box.Intersects(region)) continue;
            int ci = w.Cols.Count; w.Cols.Add(c); SimOilRigClearanceGridAdd(w, ci);
        }
        w.ColStamp = new int[w.Cols.Count];
        return w;
    }

    // Highest collider top surface under (x, z) between yLo and yHi (Godot space), or float.MinValue.
    float ApcColliderTop(ChinookWorld w, float x, float z, float yLo, float yHi)
    {
        if (w == null) return float.MinValue;
        var q = new Aabb(new Vector3(x - 0.05f, yLo, z - 0.05f), new Vector3(0.1f, yHi - yLo, 0.1f));
        SimOilRigClearanceCands(w, q, _chinookCastCand);
        float best = float.MinValue;
        foreach (int ci in _chinookCastCand)
        {
            var c = w.Cols[ci];
            SimOilRigClearanceTris(w, c);
            SimOilRigClearanceTriRange(w, c, q, _chinookTriBuf);
            foreach (int ti in _chinookTriBuf)
            {
                var t = w.Tris[ti];
                // vertical ray: barycentric in XZ
                float d = (t.B.Z - t.C.Z) * (t.A.X - t.C.X) + (t.C.X - t.B.X) * (t.A.Z - t.C.Z);
                if (Mathf.Abs(d) < 1e-9f) continue;
                float l1 = ((t.B.Z - t.C.Z) * (x - t.C.X) + (t.C.X - t.B.X) * (z - t.C.Z)) / d;
                float l2 = ((t.C.Z - t.A.Z) * (x - t.C.X) + (t.A.X - t.C.X) * (z - t.C.Z)) / d;
                float l3 = 1f - l1 - l2;
                if (l1 < 0f || l2 < 0f || l3 < 0f) continue;
                float y = l1 * t.A.Y + l2 * t.B.Y + l3 * t.C.Y;
                if (y >= yLo && y <= yHi && y > best) best = y;
            }
        }
        return best;
    }

    // Ground under a wheel: the terrain, or a collider top no more than one step above the current contact.
    float ApcGround(ApcSim s, float ux, float uz, float cur)
    {
        float g = SimTerrainU(ux, uz);
        float top = ApcColliderTop(s.Col?.W, ux, -uz, cur - 3f, cur + ApcClimb);
        return Math.Max(g, top);
    }

    // Godot transform of the APC root: Unity forward / right / up (yaw, then pitch, then roll about the forward axis),
    // z-negated; Godot local −Z is the prefab's forward.
    static Transform3D ApcXf(ApcSim s)
    {
        var f = ApcFwd(s); var rf = ApcRight(s); var up = NV.Cross(f, rf);
        var r = rf * MathF.Cos(s.Roll) - up * MathF.Sin(s.Roll); var u = NV.Cross(f, r);
        var b = new Basis(new Vector3(r.X, r.Y, -r.Z), new Vector3(u.X, u.Y, -u.Z), new Vector3(-f.X, -f.Y, f.Z)).Orthonormalized();
        return new Transform3D(b, G(s.Pos));
    }

    static NV ApcFwd(ApcSim s) => new(MathF.Sin(s.Yaw) * MathF.Cos(s.Pitch), MathF.Sin(s.Pitch), MathF.Cos(s.Yaw) * MathF.Cos(s.Pitch));
    static NV ApcRight(ApcSim s) => new(MathF.Cos(s.Yaw), 0f, -MathF.Sin(s.Yaw));

    // ---------------------------------------------------------------- start / stop
    ApcSim ApcBuild(int routeIx, bool headless)
    {
        if (routeIx < 0 || routeIx >= _apcVizes.Count) return null;
        var pv = _apcVizes[routeIx];
        var n = pv.Data.nodes;
        if (n == null || n.Length < 2) return null;
        var s = new ApcSim { Route = pv, Name = pv.Data.name ?? "APC route", Mode = _apcOptMode, Headless = headless };
        for (int i = 0; i < n.Length; i++) s.Nodes.Add(new ApcRouteNode { P = new NV(n[i].x, n[i].y, n[i].z) });
        s.Loop = n.Length > 2 && NV.Distance(s.Nodes[0].P, s.Nodes[^1].P) < 0.5f;
        int cnt = s.Loop ? s.Nodes.Count - 1 : s.Nodes.Count;
        if (s.Loop) s.Nodes.RemoveAt(s.Nodes.Count - 1);
        for (int i = 0; i + 1 < cnt; i++) { s.Nodes[i].Links.Add(i + 1); s.Nodes[i + 1].Links.Add(i); }
        if (s.Loop) { s.Nodes[0].Links.Add(cnt - 1); s.Nodes[cnt - 1].Links.Add(0); }
        foreach (var ip in PedInterest(pv)) s.Interest.Add(new NV(ip.x, ip.y, ip.z));
        // warnings the server would hit
        if (s.Interest.Count == 0) s.Warnings.Add("the route has no interest node: the server cannot spawn the Bradley (BradleySpawner picks one)");
        for (int i = 0; i < s.Nodes.Count; i++)
        {
            float gy = SimTerrainU(s.Nodes[i].P.X, s.Nodes[i].P.Z), dy = s.Nodes[i].P.Y - gy;
            if (Math.Abs(dy) > ApcStopDist) s.Warnings.Add($"node {i} is {Math.Abs(dy):0.0} m {(dy > 0 ? "above" : "below")} the ground: the Bradley never gets within 2 m of it (it would stop there)");
        }
        // spawn: BradleySpawner — an interest node (identity rotation); whole route: node 0 facing node 1
        if (s.Mode == 1 && s.Interest.Count > 0) { s.Pos = s.Interest[s.Rng.Next(s.Interest.Count)]; s.Yaw = 0f; }
        else
        {
            s.Pos = s.Nodes[0].P; var d = s.Nodes[1].P - s.Nodes[0].P; s.Yaw = MathF.Atan2(d.X, d.Z);
            for (int i = 0; i < s.Nodes.Count; i++) s.Cur.Add(s.Nodes[i].P);
            if (s.Loop) s.Cur.Add(s.Nodes[0].P);   // one full lap, back to the start
            s.CurIdx = -1; s.Looping = false; s.FinalDest = s.Cur[^1];
        }
        s.Pos.Y = SimTerrainU(s.Pos.X, s.Pos.Z);
        s.Dest = s.Pos; if (s.Mode == 1 || s.Cur.Count == 0) s.FinalDest = s.Pos;   // BradleyAPC.Initialize
        ApcParts();
        var run = new ApcRun { Check = _apcOptCol, StopFirst = _apcOptStop, Margin = _apcOptMargin };
        var t0 = Time.GetTicksUsec();
        Vector3 lo = new(1e9f, 1e9f, 1e9f), hi = -lo;
        foreach (var q in s.Nodes.Select(x => G(x.P)).Concat(s.Interest.Select(G)).Append(G(s.Pos))) { lo = lo.Min(q); hi = hi.Max(q); }
        float m = 60f;
        run.W = ApcColWorld(new Aabb(lo - new Vector3(m, 200f, m), hi - lo + new Vector3(2 * m, 400f, 2 * m)));
        run.Ms = (Time.GetTicksUsec() - t0) / 1000.0;
        s.Col = run;
        s.ProgressAt = 0f;
        ApcSettle(s);
        _apcLastSim = s;
        GD.Print($"[apcsim] '{s.Name}' {s.Nodes.Count} nodes{(s.Loop ? " (closed)" : "")}, {s.Interest.Count} interest, mode {ApcModeNames[s.Mode]}, world {run.W.Cols.Count} colliders in {run.Ms:F0} ms");
        return s;
    }

    string ApcStart(int routeIx, bool headless)
    {
        if (!headless && CsApcStartGate(routeIx)) return "sent to the host";   // CoopSimSync.cs: runs on the co-op host
        if (_apc != null) ApcStop("restarted");
        _apcCheck = null;
        var s = ApcBuild(routeIx, headless);
        if (s == null) { ApcSay(_apcVizes.Count == 0 ? "This map has no APC route (Path Tools ▸ APC ▸ New Route)." : "That route has fewer than 2 nodes.", false); return "no route"; }
        _apcLast = s.Col; _apcLastWarn = s.Warnings;
        ApcVizFree();
        s.Model = SimModel(ApcPrefab, ApcXf(s));
        _apc = s;
        if (_apcUi != null) { _apcUi.HasLast = false; _apcUi.Acc = 0f; }
        if (_apcUi != null && _apcUi.Following && _cam != null) FocusEntity(G(s.Pos), 25f);
        ApcUiRefresh();
        return "ok";
    }

    void ApcStop(string why)
    {
        if (CsStopHook(CsApc, why)) return;   // CoopSimSync.cs
        var s = _apc; if (s == null) return;
        _apc = null;
        SimFree(s.Model);
        if (!s.Col.Finished) ApcFinish(s, why.StartsWith("finished"), why);
        ApcUiRefresh();
    }

    string ApcCheckStart(int routeIx, bool sync)
    {
        if (_apc != null) ApcStop("replaced by a check");
        var s = ApcBuild(routeIx, true);
        if (s == null) { ApcSay(_apcVizes.Count == 0 ? "This map has no APC route (Path Tools ▸ APC ▸ New Route)." : "That route has fewer than 2 nodes.", false); return "no route"; }
        s.Col.Check = true;
        _apcLast = s.Col; _apcLastWarn = s.Warnings; _apcCheck = s;
        ApcVizFree();
        if (sync) { while (_apcCheck != null) ApcCheckRun(_apcCheck, 1e9); return s.Col.Verdict; }
        ApcSay("Checking the route…", null);
        return "ok checking";
    }

    bool ApcCheckRun(ApcSim s, double budgetMs)
    {
        var t0 = Time.GetTicksUsec();
        while ((Time.GetTicksUsec() - t0) / 1000.0 < budgetMs)
        {
            ApcStep(s);
            if (s.Done) { _apcCheck = null; ApcFinish(s, true, s.End); return true; }
        }
        ApcSay($"Checking the route… {s.Along:0} m driven, {s.Col.Hits.Count} problem(s)", null);
        return false;
    }

    void ApcClear()
    {
        if (_apc != null) ApcStop("cleared");
        _apcCheck = null; _apcLast = null; _apcLastWarn = new();
        ApcVizFree();
        ApcUiRefresh();
    }

    // ---------------------------------------------------------------- server AI (DoSimpleAI / UpdateMovement_Patrol / AdvancePathMovement)
    int ApcClosest(ApcSim s, NV p) { int b = 0; float bd = float.MaxValue; for (int i = 0; i < s.Nodes.Count; i++) { float d = NV.DistanceSquared(p, s.Nodes[i].P); if (d < bd) { bd = d; b = i; } } return b; }

    List<int> ApcAStar(ApcSim s, int from, int to)
    {
        var dist = new float[s.Nodes.Count]; var prev = new int[s.Nodes.Count]; var done = new bool[s.Nodes.Count];
        Array.Fill(dist, float.MaxValue); Array.Fill(prev, -1); dist[from] = 0f;
        for (int it = 0; it < s.Nodes.Count; it++)
        {
            int u = -1; float bd = float.MaxValue;
            for (int i = 0; i < dist.Length; i++) if (!done[i] && dist[i] + NV.Distance(s.Nodes[i].P, s.Nodes[to].P) < bd) { bd = dist[i] + NV.Distance(s.Nodes[i].P, s.Nodes[to].P); u = i; }
            if (u < 0 || u == to) break;
            done[u] = true;
            foreach (int v in s.Nodes[u].Links) { float nd = dist[u] + NV.Distance(s.Nodes[u].P, s.Nodes[v].P); if (nd < dist[v]) { dist[v] = nd; prev[v] = u; } }
        }
        if (prev[to] < 0) return null;
        var l = new List<int>(); for (int c = to; c >= 0; c = prev[c]) l.Add(c);
        l.Reverse();
        return l;
    }

    void ApcPatrol(ApcSim s)
    {
        if (s.Time < s.NextPatrol) return;
        s.NextPatrol = s.Time + 20f;
        if (s.Cur.Count > 0 && !(SimDist2D(s.Pos, s.FinalDest) <= ApcStopDist)) return;
        if (s.Interest.Count == 0) return;
        // GetRandomInterestNodeAwayFrom (10 m), up to 20 tries
        NV ip = s.Interest[0];
        for (int k = 0; k < 20; k++) { var c = s.Interest[s.Rng.Next(s.Interest.Count)]; if ((c - s.Pos).LengthSquared() >= 100f) { ip = c; break; } }
        int goal = ApcClosest(s, ip);
        // GetEngagementPath: the closest node if it is ahead, else its link best aligned with the APC's forward
        var eng = new List<int>(); int start;
        int close = ApcClosest(s, s.Pos);
        var fwd = ApcFwd(s);
        if (NV.Dot(fwd, SimNorm(s.Nodes[close].P - s.Pos)) > 0f) eng.Add(close);
        else
        {
            int best = -1; float bd = float.NegativeInfinity;
            foreach (int l in s.Nodes[close].Links) { float d = NV.Dot(fwd, SimNorm(s.Nodes[l].P - s.Nodes[close].P)); if (d > bd) { bd = d; best = l; } }
            if (best >= 0) eng.Add(best);
        }
        start = eng.Count > 0 ? eng[^1] : close;
        if (NV.Distance(s.FinalDest, s.Nodes[goal].P) <= 2f && s.Cur.Count > 0) return;
        if (goal == start) { s.Cur.Clear(); s.Cur.Add(s.Nodes[goal].P); }
        else
        {
            var path = ApcAStar(s, start, goal);
            if (path == null) return;
            s.Cur.Clear();
            for (int i = 0; i < eng.Count - 1; i++) s.Cur.Add(s.Nodes[eng[i]].P);
            foreach (int i in path) s.Cur.Add(s.Nodes[i].P);
        }
        s.CurIdx = -1; s.Looping = false; s.FinalDest = s.Nodes[goal].P; s.Targets++;
    }

    int ApcLooped(ApcSim s, int i)
    {
        int c = s.Cur.Count;
        if (!s.Looping) return Math.Clamp(i, 0, c - 1);
        if (i >= c) return i % c;
        if (i < 0) return c - Math.Abs(i % c);
        return i;
    }

    NV ApcPathDir(ApcSim s, int i)
    {
        if (s.Cur.Count <= 1) return ApcFwd(s);
        i = ApcLooped(s, i);
        NV a = s.Looping ? s.Cur[ApcLooped(s, i - 1)] : i - 1 >= 0 ? s.Cur[i - 1] : s.Pos;
        return SimNorm(s.Cur[i] - a);
    }

    bool ApcAtNode(ApcSim s) => s.CurIdx >= 0 && s.CurIdx < s.Cur.Count && NV.Distance(s.Pos, s.Cur[s.CurIdx]) <= ApcStopDist;
    bool ApcPathComplete(ApcSim s) => s.Cur.Count == 0 || (s.CurIdx == s.Cur.Count - 1 && ApcAtNode(s));

    void ApcAdvance(ApcSim s)
    {
        if (s.Cur.Count == 0) return;
        if (ApcAtNode(s) || s.CurIdx == -1) s.CurIdx = ApcLooped(s, s.CurIdx + 1);
        if (ApcPathComplete(s)) { s.Cur.Clear(); s.CurIdx = -1; return; }
        int li = ApcLooped(s, s.CurIdx - 1);
        NV ideal;
        if (li == s.CurIdx) ideal = s.Cur[s.CurIdx];
        else
        {
            NV a = s.Cur[li], b = s.Cur[s.CurIdx], ab = b - a;
            float t = Math.Clamp(NV.Dot(ab, s.Pos - a) / Math.Max(ab.LengthSquared(), 1e-6f), 0f, 1f);
            ideal = a + ab * t;
        }
        NV node = s.Cur[s.CurIdx];
        float len = NV.Distance(ideal, node), off = NV.Distance(s.Pos, ideal);
        float k = SimInvLerp(8f, 0f, off);
        ideal += SimDir2D(node, ideal) * Math.Min(len, k * 20f);
        s.Dest = ideal;
    }

    // ---------------------------------------------------------------- one server step (FixedUpdate)
    void ApcStep(ApcSim s)
    {
        const float dt = SimStep;
        s.Time += dt;
        if (s.Mode == 1) ApcPatrol(s);
        bool wasEmpty = s.Cur.Count == 0;
        ApcAdvance(s);
        if (s.Mode == 0 && s.Cur.Count == 0 && !wasEmpty) { s.Done = true; s.End = "finished: drove the whole route"; return; }
        float speed = Math.Abs(s.V);
        var fwd = ApcFwd(s); var right = ApcRight(s);
        if (NV.Distance(s.Pos, s.Dest) > ApcStopDist)
        {
            var lhs = SimDir2D(s.Dest, s.Pos);
            float r = NV.Dot(lhs, right);
            if (NV.Dot(lhs, -fwd) > r) s.Turning = r >= -r ? 1f : -1f;
            else s.Turning = Math.Clamp(r * 3f, -1f, 1f);
            float scale = 1f - SimInvLerp(0f, 0.3f, Math.Abs(s.Turning));
            float vf = s.V;
            if (!(s.Throttle > 0f) || !(vf < 0.5f)) s.SeemStuck = 0f;
            else if ((s.SeemStuck += dt) > 10f) { s.StuckRev = 0f; s.SeemStuck = 0f; }
            float up = SimInvLerp(0.1f, 0.4f, fwd.Y);
            if (s.StuckRev < 3f) { s.Throttle = -0.75f; s.Turning = 1f; }
            else s.Throttle = (0.1f + SimInvLerp(0f, 20f, NV.Distance(s.Pos, s.FinalDest))) * scale + up;
        }
        if (s.StuckRev < float.MaxValue) s.StuckRev += dt;
        // DoPhysicsMove
        float thr = Math.Clamp(s.Throttle, -1f, 1f), lt = thr, rt = thr;
        if (s.Turning > 0f) { rt = -s.Turning; lt = s.Turning; } else if (s.Turning < 0f) { lt = s.Turning; rt = -s.Turning; }
        float cap = 15f, dn = s.Cur.Count > 0 ? NV.Distance(s.Pos, s.Cur[Math.Clamp(s.CurIdx, 0, s.Cur.Count - 1)]) : 0f;
        if (s.Cur.Count > 0 && dn < 20f)
        {
            float dot = NV.Dot(ApcPathDir(s, s.CurIdx), ApcPathDir(s, s.CurIdx + 1));
            cap = 15f - 14f * ((1f - SimInvLerp(0.5f, 0.8f, dot)) * (1f - SimInvLerp(2f, 10f, dn)));
        }
        s.SpeedZone = s.SpeedZone + (cap - s.SpeedZone) * Math.Clamp(dt, 0f, 1f);
        cap = Math.Min(cap, s.SpeedZone);
        if (ApcPathComplete(s)) cap = 0f;
        bool brake = speed >= cap;
        lt = Math.Clamp(lt + thr, -1f, 1f); rt = Math.Clamp(rt + thr, -1f, 1f);
        float tq = SimLerp(ApcMoveForce, ApcTurnForce, SimInvLerp(2f, 1f, speed));
        float side = 0.75f + 0.75f * (1f - SimInvLerp(5f, 1.5f, speed));
        ApcPhysics(s, lt, rt, tq, brake, side, dt);
    }

    // The wheel parameters alone don't bound the pivot (the torque out-pulls the skid friction, the PhysX tire model isn't
    // reproduced), so the yaw rate is capped to a tracked APC's: 35°/s standing / slow, easing to 18°/s at the 15 m/s cap.
    static float ApcYawMax(float speed) => Mathf.DegToRad(Mathf.Lerp(35f, 18f, Math.Clamp((speed - 2f) / 13f, 0f, 1f)));

    static float ApcCurve(float slip) { slip = Math.Abs(slip); return slip <= 1f ? 2f * slip : 2f; }   // rising to the extremum (2 @ 1 m/s slip), held there

    // Track-vehicle integration (4 sub-steps): drive / wheel damping / brake force per side, yaw from the side difference
    // against the 12 ground wheels' lateral friction, gravity along the slope, Unity's linear damping; then the hull
    // settles onto the ground and is tested for contacts (a contact puts it back and stops it).
    void ApcPhysics(ApcSim s, float lt, float rt, float tq, bool brake, float stiff, float dt)
    {
        var prevPos = s.Pos; float prevYaw = s.Yaw, prevPitch = s.Pitch, prevRoll = s.Roll;
        const int Sub = 4; float h = dt / Sub, g = 9.81f, n = ApcMass * g / 16f;
        float izz = ApcMass * (6.63f * 6.63f + 3.66f * 3.66f) / 12f;
        for (int k = 0; k < Sub; k++)
        {
            float vl = s.V + s.W * ApcTrack * 0.5f, vr = s.V - s.W * ApcTrack * 0.5f;   // W > 0 turns right (left track faster)
            float Side(float thr, float v)
            {
                float f = 8f * (thr * tq - ApcWheelDamp * v / ApcWheelR) / ApcWheelR;
                if (brake) f -= Math.Sign(v) * Math.Min(8f * ApcBrake / ApcWheelR, Math.Abs(v) * ApcMass * 0.5f / h);
                return f;
            }
            float fl = Side(lt, vl), fr = Side(rt, vr);
            var fwd = ApcFwd(s);
            float a = (fl + fr) / ApcMass - g * fwd.Y;
            float m = (fl - fr) * ApcTrack * 0.5f, res = 0f;
            foreach (float z in ApcAllWheelZ) res += 2f * stiff * n * ApcCurve(s.W * (z - ApcComZ)) * Math.Abs(z - ApcComZ);
            float wNew = s.W + (m / izz) * h;
            float stop = res / izz * h;
            if (Math.Abs(wNew) <= stop && Math.Abs(m) <= res) wNew = 0f;
            else wNew -= Math.Sign(wNew) * Math.Min(stop, Math.Abs(wNew));
            s.W = wNew * (1f / (1f + h * ApcAngDamp));
            float wMax = ApcYawMax(Math.Abs(s.V));
            if (Math.Abs(s.W) > wMax) s.W = Math.Sign(s.W) * wMax;
            s.V = (s.V + a * h) * (1f / (1f + h * ApcLinDamp));
            s.Yaw += s.W * h;
            var f2 = ApcFwd(s);
            s.Pos += new NV(f2.X, 0f, f2.Z) / Math.Max(1e-4f, MathF.Sqrt(f2.X * f2.X + f2.Z * f2.Z)) * (s.V * MathF.Cos(s.Pitch) * h);
        }
        ApcSettle(s);
        s.TopV = Math.Max(s.TopV, Math.Abs(s.V)); s.TopW = Math.Max(s.TopW, Math.Abs(s.W));
        float moved = SimDist2D(s.Pos, prevPos);
        bool hit = ApcCollide(s);
        if (hit)
        {
            s.Pos = prevPos; s.Yaw = prevYaw; s.Pitch = prevPitch; s.Roll = prevRoll; s.V = 0f; s.W = 0f;
            s.Col.Blocks++;
        }
        else s.Along += moved;
        // progress = reaching the next node / patrol target, or getting 2 m closer to the current node than ever before
        int key = s.Targets * 100000 + s.CurIdx;
        float dn = s.Cur.Count > 0 && s.CurIdx >= 0 && s.CurIdx < s.Cur.Count ? NV.Distance(s.Pos, s.Cur[s.CurIdx]) : 0f;
        if (key != s.ProgressKey) { s.ProgressKey = key; s.ProgressBest = dn; s.ProgressAt = s.Time; }
        else if (dn < s.ProgressBest - 2f) { s.ProgressBest = dn; s.ProgressAt = s.Time; }
        if (s.Cur.Count == 0) s.ProgressAt = s.Time;   // waiting for the next patrol pick
        if (s.Time - s.ProgressAt > 60f) { s.Done = true; s.End = "stuck: no progress for 60 s"; ApcStuck(s); }
        if (s.Mode == 1 && !s.Endless && (s.Targets > 8 || s.Time > 1800f)) { s.Done = true; s.End = $"finished: {s.Targets - 1} patrol target(s)"; }
        if (s.Time > 3600f && !s.Endless) { s.Done = true; s.End = "stopped after an hour of driving"; }
        if (s.Col.Halt) { s.Done = true; s.End = "stopped at the first hit"; }
    }

    // Ride height / pitch / roll from the ground under the front and rear wheels of both tracks.
    void ApcSettle(ApcSim s)
    {
        float cy = MathF.Cos(s.Yaw), sy = MathF.Sin(s.Yaw);
        float zf = ApcWheelZ[0], zb = ApcWheelZ[^1], xr = ApcTrack * 0.5f;
        float H(float lx, float lz) => ApcGround(s, s.Pos.X + lx * cy + lz * sy, s.Pos.Z - lx * sy + lz * cy, s.Pos.Y);
        float fl = H(-xr, zf), fr = H(xr, zf), bl = H(-xr, zb), br = H(xr, zb);
        float front = (fl + fr) * 0.5f, back = (bl + br) * 0.5f, left = (fl + bl) * 0.5f, rgt = (fr + br) * 0.5f;
        s.Pitch = MathF.Atan2(front - back, zf - zb);
        s.Roll = MathF.Atan2(left - rgt, 2f * xr);
        s.Pos.Y = (front + back) * 0.5f - (zf + zb) * 0.5f * MathF.Sin(s.Pitch) - ApcRide;
    }

    // Hull boxes against the collision world + terrain. True = contact (blocked).
    bool ApcCollide(ApcSim s)
    {
        var run = s.Col;
        if (run == null || !run.Check || run.W == null) return false;
        var t0 = Time.GetTicksUsec();
        run.Steps++;
        var xf = ApcXf(s); var c = xf.Origin;
        float reach = _apcReach + Math.Max(run.Margin, 1f) * 1.7321f + 1f;
        SimOilRigClearanceCands(run.W, new Aabb(c - Vector3.One * reach, Vector3.One * 2f * reach), _simOilRigClearanceCand);
        bool blocked = false; float clear = float.MaxValue; string what = null;
        foreach (var p in _apcParts)
        {
            var pb = xf.Basis * p.B; var po = xf * p.O;
            foreach (int ci in _simOilRigClearanceCand)
            {
                var col = run.W.Cols[ci];
                if (!SimOilRigClearanceMeets(p, col)) continue;
                if (SimOilRigClearancePartHitsCol(run.W, col, p, pb, po, 0f, out var cp)) { blocked = true; ApcRecord(s, col.Ins, SimOilRigClearanceColName(col), col.Host, cp, p.Name, xf, col.Box, 0); clear = 0f; what = SimOilRigClearanceColName(col); }
                else if (run.Margin > 0f && SimOilRigClearancePartHitsCol(run.W, col, p, pb, po, run.Margin, out cp)) { ApcRecord(s, col.Ins, SimOilRigClearanceColName(col), col.Host, cp, p.Name, xf, col.Box, 3); if (clear > run.Margin) { clear = run.Margin; what = SimOilRigClearanceColName(col); } }
            }
            if (!run.NoTerrain && SimOilRigClearancePartTerrain(run.W, p, pb, po, 0f, out var tp)) { blocked = true; ApcRecord(s, null, "Terrain", null, tp, p.Name, xf, null, 0); clear = 0f; what = "terrain"; }
        }
        if (run.Path.Count == 0 || s.Time >= run.NextSample || blocked)
        {
            run.NextSample = s.Time + 0.5f;
            run.Path.Add((c, blocked ? 0 : clear <= run.Margin ? 3 : 9));
        }
        if (clear < run.MinClear) { run.MinClear = clear; run.MinWhat = what ?? ""; }
        run.Ms += (Time.GetTicksUsec() - t0) / 1000.0;
        return blocked;
    }

    void ApcRecord(ApcSim s, Inst ins, string name, Node3D host, Vector3 cp, string part, Transform3D pose, Aabb? box, int sev)
    {
        var run = s.Col;
        object key = ins != null ? ins : host != null ? host : name;
        if (!run.ByKey.TryGetValue(key, out var r)) { r = new ChinookHit { Ins = ins, Name = name, Terrain = ins == null && host == null, Part = part, LastStep = -1 }; run.ByKey[key] = r; run.Hits.Add(r); run.Dirty = true; }
        if (sev < r.Sev)
        {
            r.Sev = sev; r.Point = cp; r.Along = s.Along; r.Time = s.Time; r.Pose = pose; run.Dirty = true;
            if (sev == 0) { run.FirstPose ??= pose; if (run.StopFirst) run.Halt = true; GD.Print($"[apcsim] BLOCKED by {name} ({part}) at {cp.X:F1},{cp.Y:F1},{-cp.Z:F1}, {s.Along:F0} m along, t={s.Time:F1}s"); }
        }
        if (r.LastStep != run.Steps) { r.Samples++; r.LastStep = run.Steps; }
        string bit = SimOilRigClearanceHostName(host, ins);
        if (box is Aabb bb && r.Boxes.Count < 12 && !r.Boxes.Contains(bb)) r.Boxes.Add(bb);
        if (bit != null && r.Bits.Count < 4 && !r.Bits.Contains(bit)) r.Bits.Add(bit);
        if (!r.Part.Contains(part) && r.Part.Length < 40) r.Part += ", " + part;
    }

    void ApcStuck(ApcSim s)
    {
        var run = s.Col;
        var last = run.Hits.Where(x => x.Sev == 0).OrderByDescending(x => x.Time).FirstOrDefault();
        var r = new ChinookHit { Name = last != null ? $"stuck at {last.Name}" : "stuck", Sev = 4, Point = G(s.Pos), Along = s.Along, Time = s.Time, Terrain = true, Ins = last?.Ins,
            Part = last != null ? $"The Bradley could not get past {last.Name}: no progress for 60 s (it reversed and retried like the server)" : "The Bradley made no progress for 60 s (too steep, or its next node is out of reach)" };
        run.Hits.Add(r); run.Dirty = true;
    }

    void ApcFinish(ApcSim s, bool complete, string why)
    {
        var run = s.Col;
        if (run == null || run.Finished) return;
        run.Finished = true;
        int blocks = run.Hits.Count(x => x.Sev == 0), stuck = run.Hits.Count(x => x.Sev == 4), near = run.Hits.Count(x => x.Sev == 3);
        if (!run.Check) { run.Clear = true; run.Verdict = $"Drive {(complete ? "finished" : "stopped")} ({why}), {s.Along:0} m — collisions not checked"; }
        else if (blocks > 0)
        {
            run.Clear = false;
            run.Verdict = $"✗ Blocked: the Bradley runs into {blocks} obstacle(s){(stuck > 0 ? " and gets stuck" : "")} — {string.Join(", ", run.Hits.Where(x => x.Sev == 0).Take(3).Select(x => x.Name))}";
        }
        else if (stuck > 0) { run.Clear = false; run.Verdict = $"✗ Stuck after {s.Along:0} m: no progress for 60 s (too steep, or the next node is out of reach)"; }
        else if (complete && why.StartsWith("finished")) { run.Clear = true; run.Verdict = $"✓ Clear: {s.Along:0} m driven without touching anything" + (near > 0 ? $" ({near} near miss(es) inside {run.Margin:0.##} m)" : run.MinClear < 5f && run.MinWhat.Length > 0 ? $" (closest: {run.MinWhat})" : ""); }
        else { run.Clear = false; run.Verdict = $"Drive incomplete ({why}) after {s.Along:0} m: no contact so far"; }
        if (s.Warnings.Count > 0) run.Verdict += $" · {s.Warnings.Count} route warning(s)";
        GD.Print($"[apcsim] {run.Verdict} | {SimClock(s.Time)}, steps {run.Steps}, {run.Ms:F0} ms, {run.Blocks} blocked steps, {run.Path.Count} samples");
        Notify($"APC test ({s.Name}): {run.Verdict}", run.Clear ? LogNotice : LogWarn, run.Clear ? new Color(0.45f, 0.85f, 0.5f) : new Color(0.95f, 0.38f, 0.32f));
        ApcViz(run);
        ApcUiRefresh();
    }

    // SimTick hook
    void ApcTick(float dt)
    {
        if (_apcCheck != null) ApcCheckRun(_apcCheck, 50.0);
        ApcCheckButton();   // CancelButtons.cs
        if (CsMirrorTick(CsApc, dt)) return;   // CoopSimSync.cs: the co-op host's run
        var s = _apc;
        if (s == null) return;
        int n = _apcUi != null ? SimSteps(_apcUi, dt) : 1;
        for (int i = 0; i < n && !s.Done; i++) ApcStep(s);
        if (s.Model != null && GodotObject.IsInstanceValid(s.Model)) s.Model.GlobalTransform = ApcXf(s);
        if (_apcUi != null) SimFollow(_apcUi, G(s.Pos));
        if (s.Done) { ApcStop("finished: " + s.End); return; }
        if (s.Col.Dirty || Time.GetTicksMsec() / 1000.0 > _apcVizT)
        {
            _apcVizT = Time.GetTicksMsec() / 1000.0 + 0.5;
            s.Col.Dirty = false;
            ApcViz(s.Col);
            ApcUiRefresh();
        }
    }

    // ---------------------------------------------------------------- visuals
    void ApcVizFree() { SimFree(_apcViz); _apcViz = null; }

    void ApcViz(ApcRun run)
    {
        ApcVizFree();
        if (run == null) return;
        _apcViz = new Node3D { Name = "ApcClearance" };
        SimRoot().AddChild(_apcViz);
        if (run.Path.Count > 1)
        {
            var im = new ImmediateMesh();
            im.SurfaceBegin(Mesh.PrimitiveType.Lines, SimOilRigClearanceMat(false));
            for (int i = 0; i + 1 < run.Path.Count; i++)
            {
                var (a, ha) = run.Path[i]; var (b, hb) = run.Path[i + 1];
                var col = Math.Min(ha, hb) == 0 ? new Color(1f, 0.15f, 0.12f) : Math.Min(ha, hb) == 3 ? new Color(1f, 0.85f, 0.2f) : new Color(0.25f, 0.95f, 0.4f);
                im.SurfaceSetColor(col); im.SurfaceAddVertex(a + Vector3.Up * 0.6f); im.SurfaceSetColor(col); im.SurfaceAddVertex(b + Vector3.Up * 0.6f);
            }
            im.SurfaceEnd();
            _apcViz.AddChild(new MeshInstance3D { Mesh = im, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        }
        var lines = new List<(Vector3 p, Color c)>();
        void Edges(Vector3[] v, Color col)
        {
            int[] e = { 0, 1, 1, 3, 3, 2, 2, 0, 4, 5, 5, 7, 7, 6, 6, 4, 0, 4, 1, 5, 2, 6, 3, 7 };
            foreach (int i in e) lines.Add((v[i], col));
        }
        foreach (var r in run.Hits)
        {
            var col = r.Sev == 3 ? new Color(1f, 0.85f, 0.2f) : new Color(1f, 0.2f, 0.15f);
            foreach (var b in r.Boxes) Edges(Enumerable.Range(0, 8).Select(i => b.Position + new Vector3((i & 1) != 0 ? b.Size.X : 0, (i & 2) != 0 ? b.Size.Y : 0, (i & 4) != 0 ? b.Size.Z : 0)).ToArray(), col);
            if (r.Sev == 0 || r.Sev == 4)
            {
                var mk = new MeshInstance3D { Mesh = new SphereMesh { Radius = 0.6f, Height = 1.2f }, MaterialOverride = new StandardMaterial3D { AlbedoColor = col, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true }, Position = r.Point, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
                _apcViz.AddChild(mk);
            }
        }
        if (run.FirstPose is Transform3D fp && _apcParts != null)
            foreach (var p in _apcParts)
                Edges(Enumerable.Range(0, 8).Select(i => fp * (p.O + new Vector3(p.Half.X * ((i & 1) != 0 ? 1 : -1), p.Half.Y * ((i & 2) != 0 ? 1 : -1), p.Half.Z * ((i & 4) != 0 ? 1 : -1)))).ToArray(), new Color(1f, 0.5f, 0.9f));
        if (lines.Count > 0)
        {
            var box = new ImmediateMesh();
            box.SurfaceBegin(Mesh.PrimitiveType.Lines, SimOilRigClearanceMat(true));
            foreach (var (p, c) in lines) { box.SurfaceSetColor(c); box.SurfaceAddVertex(p); }
            box.SurfaceEnd();
            _apcViz.AddChild(new MeshInstance3D { Mesh = box, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        }
    }
}
