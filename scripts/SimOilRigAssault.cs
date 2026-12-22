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
using NQ = System.Numerics.Quaternion;

namespace RustBuild;

// Oil rig locked crate + CH47 assault (view only).
//   • Every oil rig gets a dummy timed locked crate (codelockedhackablecrate_oilrig) where the server spawns it: the
//     rig's HackedCrateSpawn SpawnGroup point (server-only data, read from the server's oilrig_1 / oilrig_2 prefabs),
//     dropped onto the floor. Clicking it offers "Simulate CH47 assault".
//   • Hacking starts → the rig's CH47ReinforcementListener (listenString HackingStarted) calls ch47scientists.entity:
//     spawned startDist out from the closest CH47LandingZone, away from the map centre, at the zone's height, with a
//     landing target. Flight = the server's CH47HelicopterAIController (SetDefaultInputState pitch / roll / yaw /
//     throttle, desired altitude + MaintainAIAltutide force) on BaseHelicopter.MovementUpdate forces, integrated as a
//     rigid body (server Rigidbody: 500 kg, damping 0.5 / 0.8; inertia of the entity bounds box) at 16 Hz.
//     CH47AIBrain LandState: landing height 15 m sinking at 4 m/s near the zone, facing the zone's forward within
//     40 m; landed = within 3 m height, 5 m distance, below 1 m/s; one passenger dismounts every 0.5 s after 1 s;
//     8 s after touching down EgressState: climb to 100 m over the water, fly 8 km out (east side), despawn after 300 s.
//   • Passengers: floor((12 seats − 2) × dropoffScale) + 1 heavy scientists (scientistnpc_heavy), seated nearest the
//     front / rear spawn points, dismounted at the closest free dismount point; shown as idle heavy-suit avatars that
//     stand for 30 s and then despawn (the server would let them roam).
//   Collisions, altitude-protection sphere casts and the landing detour on the real colliders: SimOilRigClearance.cs.
public partial class Main
{
    const string RigCratePrefab = "assets/prefabs/deployable/chinooklockedcrate/codelockedhackablecrate_oilrig.prefab";
    const string Ch47Prefab = "assets/prefabs/npc/ch47/ch47scientists.entity.prefab";
    const string HeavyNpcPrefab = "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_heavy.prefab";
    const float HeavyStandSeconds = 30f, CrateHackSeconds = 900f;

    // HackedCrateSpawn → GenericSpawnPoint of the server prefabs (prefab-root Unity space, forward).
    static readonly Dictionary<string, (NV p, NV fwd)> RigCrateSpawns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["oilrig_1"] = (new NV(-13.10f, 36.39f, -1.16f), new NV(-0.98f, 0f, 0.19f)),
        ["oilrig_2"] = (new NV(27.07f, 27.20f, -9.37f), new NV(-0.12f, 0f, 0.99f)),
    };

    sealed class RigInfo { public NV Crate, CrateFwd, Lz, LzFwd; public float DropScale = 1f, StartDist = 300f; }
    sealed class RigCrate { public Inst Ins; public Node3D Node; public Label3D Label; public Transform3D InsXf, Xf; public RigInfo Info; public Vector3 LzG, LzFwdG; }
    readonly Dictionary<string, RigInfo> _rigInfo = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<Inst, RigCrate> _rigCrates = new();
    bool _rigCratesOn = true; double _rigScanT;

    RigInfo RigInfoFor(string path)
    {
        if (path == null) return null;
        if (_rigInfo.TryGetValue(path, out var r)) return r;
        r = null;
        if (path.Contains("/monument/", StringComparison.OrdinalIgnoreCase))
        {
            var scan = SimScan(path);
            var lz = scan.FirstOrDefault(e => e.cls == "CH47LandingZone");
            var li = scan.FirstOrDefault(e => e.cls == "CH47ReinforcementListener");
            if (lz.go != null)   // the listener is optional: the November 2026 rigs no longer carry one (startDist: the game default)
            {
                var lzx = SimRootXf(lz.go);
                r = new RigInfo { Lz = U(lzx.Origin), LzFwd = U(-lzx.Basis.Z), DropScale = IOF(SimFields(lz.mb), "dropoffScale", 1f), StartDist = li.go != null ? IOF(SimFields(li.mb), "startDist", 300f) : 300f };
                if (RigCrateSpawns.TryGetValue(System.IO.Path.GetFileNameWithoutExtension(path), out var cs)) { r.Crate = cs.p; r.CrateFwd = cs.fwd; }
                else { r.Crate = U(li.go != null ? SimRootXf(li.go).Origin : lzx.Origin); r.CrateFwd = NV.UnitZ; }
            }
        }
        _rigInfo[path] = r;
        return r;
    }

    void ToggleRigCrates() { _rigCratesOn = !_rigCratesOn; if (!_rigCratesOn) RigCratesClear(); _rigScanT = 0; }

    void RigCratesClear()
    {
        foreach (var c in _rigCrates.Values) SimFree(c.Node);
        _rigCrates.Clear();
    }

    void RigCratesTick(float dt)
    {
        if (!_rigCratesOn || MapLoading || BusyActive) return;
        if ((_rigScanT -= dt) > 0) return;
        _rigScanT = 1.0;
        var seen = new HashSet<Inst>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            var info = RigInfoFor(InstPath(ins));   // cached path lookup first: 2 tree queries per rig, not per prefab (PerfEdit.cs)
            if (info == null || !ins.Node.IsInsideTree() || !ins.Node.IsVisibleInTree()) continue;
            seen.Add(ins);
            var xf = ins.Node.GlobalTransform;
            if (_rigCrates.TryGetValue(ins, out var c) && GodotObject.IsInstanceValid(c.Node) && c.InsXf.IsEqualApprox(xf)) continue;
            if (c != null) SimFree(c.Node);
            c = new RigCrate { Ins = ins, Info = info, InsXf = xf };
            var p = xf * G(info.Crate);
            float t = 3f;   // GenericSpawnPoint.dropToGround: onto the rig floor below the point
            var from = p + new Vector3(0, 0.6f, 0);
            if (PickRefineFast(ins, from, Vector3.Down, ref t) && t < 3f) p = from + Vector3.Down * t;
            var fwd = xf.Basis * G(info.CrateFwd); fwd.Y = 0;
            c.Xf = new Transform3D(new Basis(Vector3.Up, Mathf.Atan2(-fwd.X, -fwd.Z)), p);
            c.LzG = xf * G(info.Lz); c.LzFwdG = (xf.Basis * G(info.LzFwd)).Normalized();
            c.Node = SimModel(RigCratePrefab, c.Xf);
            if (c.Node == null) { c.Node = new Node3D { Name = "RigCrate", Transform = c.Xf }; SimRoot().AddChild(c.Node); }
            c.Node.Name = "RigCrate_" + System.IO.Path.GetFileNameWithoutExtension(InstPath(ins)) + "_" + _rigCrates.Count;
            c.Label = new Label3D { Text = "Locked Crate\n(click: CH47 assault)", Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, FixedSize = true, PixelSize = 0.0011f, FontSize = 22, OutlineSize = 6,
                Position = new Vector3(0, 1.9f, 0), Modulate = new Color(1f, 0.85f, 0.45f), VisibilityRangeEnd = 160f, NoDepthTest = false };
            c.Node.AddChild(c.Label);
            _rigCrates[ins] = c;
        }
        foreach (var k in _rigCrates.Keys.Where(k => !seen.Contains(k)).ToList()) { if (_ch47 != null && _ch47.Crate == _rigCrates[k]) Ch47Stop("the oil rig was removed"); SimFree(_rigCrates[k].Node); _rigCrates.Remove(k); }
    }

    // Editor click hook (before prefab picking): a click on a rig crate offers the CH47 assault.
    bool SimClickCrate(Vector2 mouse)
    {
        if (_rigCrates.Count == 0 || _cam == null) return false;
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        RigCrate best = null; float bt = float.MaxValue;
        foreach (var c in _rigCrates.Values)
        {
            if (!GodotObject.IsInstanceValid(c.Node) || !c.Node.Visible) continue;
            var box = new Aabb(c.Xf.Origin + new Vector3(-0.9f, 0f, -0.9f), new Vector3(1.8f, 1.7f, 1.8f));
            if (RayAabb(o, d, box, out float t) && t < bt) { bt = t; best = c; }
        }
        if (best == null) return false;
        var dlg = new ConfirmationDialog
        {
            Title = "Locked Crate",
            DialogText = $"Timed locked crate on {System.IO.Path.GetFileNameWithoutExtension(InstPath(best.Ins))}.\nHacking it calls in a CH47 with heavy scientists, like on the server.\n\nSimulate CH47 assault? (view only, nothing is saved)",
            OkButtonText = "Simulate CH47 assault",
        };
        dlg.Confirmed += () => { dlg.QueueFree(); Ch47ShowWindow(); Ch47Start(best, true); };
        dlg.AddButton("Check clearance only", false, "clearance");
        dlg.CustomAction += a => { if (a == "clearance") { dlg.QueueFree(); Ch47ShowWindow(); Ch47ColCheckStart(best, false); } };
        dlg.Canceled += () => dlg.QueueFree();
        AddChild(dlg);
        dlg.PopupCentered();
        return true;
    }

    // ---------------------------------------------------------------- simulation state
    sealed class Ch47Heavy { public AnimAvatar Av; public Vector3 Pos; public float Yaw, Until; }
    sealed class Ch47Sim
    {
        public RigCrate Crate; public Node3D Heli; public readonly List<(MeshInstance3D mi, Transform3D baseXf, bool front)> Rotors = new(); public Transform3D FrontPivot, RearPivot;
        public float Rotor;
        public NV P, V, W; public NQ Q = NQ.Identity;
        public float Throttle, AvgTerrain, DesiredAlt, AltOverride;
        public NV MoveTarget, AimDir = NV.UnitZ; public bool AimOverride, AltProtect = true; public float HoverHeight = 30f;
        public float InPitch, InRoll, InYaw, InThrottle;
        public int State;   // 0 land, 1 egress, 2 gone
        public float LandingHeight = 15f, LandedFor, NextDismount, StateTime, Time, KillAt = -1f, FirstLanded = -1f, TookOffAt = -1f;
        public bool EgressAlt; public NV EgressPoint;
        public NV Lz, LzFwd; public float DropScale;
        public NV[] Seats = Array.Empty<NV>(), Dismounts = Array.Empty<NV>(); public bool[] Seated = Array.Empty<bool>(), DismountUsed = Array.Empty<bool>(); public bool Spawned;
        public int Passengers, Out; public readonly List<Ch47Heavy> Heavies = new(); public readonly List<(NV pos, float at)> HeavyLog = new();
        public float LandErr = -1f, LandDy = -1f, MaxTilt; public bool Bad;
        public readonly List<string> Log = new();
        public Ch47ColRun Col;   // SimOilRigClearance.cs
        public NV Root => P - NV.Transform(Ch47Com, Q);
    }
    Ch47Sim _ch47; SimUi _ch47Ui;

    // CH47HelicopterAIController / BaseHelicopter fields of ch47scientists.entity (client prefab), Rigidbody from the server prefab.
    static NV Ch47Com = new(0f, 2.15f, 0f);
    const float Ch47Mass = 500f, Ch47LinDamp = 0.5f, Ch47AngDamp = 0.8f;
    float _simOilRigAssaultThrust = 15000f, _chinookLiftDot = 0.75f, _chinookAltDot = 0.85f, _chinookLiftFrac = 0.25f, _chinookTilt = 0.35f, _chinookAltForce = 10000f; NV _simOilRigAssaultTorque = new(15000f, 10000f, 1500f), _chinookInertia;
    NV[] _simOilRigAssaultSeats, _chinookDismounts; bool _simOilRigAssaultRead;

    void Ch47ReadPrefab()
    {
        if (_simOilRigAssaultRead) return;
        _simOilRigAssaultRead = true;
        var ext = new NV(2.5f, 3.7f, 8.99f);   // entity bounds extents
        var go = ResolveDataGo(Ch47Prefab);
        go?.EnsureLinks();
        var seats = new List<NV>(); var dis = new List<NV>();
        if (go != null)
            foreach (var cp in go.m_Components)
            {
                if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms) || ms.m_ClassName != "CH47HelicopterAIController") continue;
                var f = SimFields(mb); if (f == null) break;
                _simOilRigAssaultThrust = IOF(f, "engineThrustMax", _simOilRigAssaultThrust); _chinookLiftDot = IOF(f, "liftDotMax", _chinookLiftDot); _chinookAltDot = IOF(f, "altForceDotMin", _chinookAltDot);
                _chinookLiftFrac = IOF(f, "liftFraction", _chinookLiftFrac); _chinookTilt = IOF(f, "maxTiltAngle", _chinookTilt); _chinookAltForce = IOF(f, "AiAltitudeForce", _chinookAltForce);
                if (f["torqueScale"] is System.Collections.IDictionary ts) _simOilRigAssaultTorque = new NV(IOF(ts, "x", 15000f), IOF(ts, "y", 10000f), IOF(ts, "z", 1500f));
                if (f["bounds"] is System.Collections.IDictionary bd && bd["m_Extent"] is System.Collections.IDictionary ex) ext = new NV(IOF(ex, "x", ext.X), IOF(ex, "y", ext.Y), IOF(ex, "z", ext.Z));
                if (f["mountPoints"] is System.Collections.IList mps)
                    foreach (var m in mps) if (m is System.Collections.IDictionary md && md["pos"] is System.Collections.IDictionary pd) seats.Add(new NV(IOF(pd, "x", 0), IOF(pd, "y", 0), IOF(pd, "z", 0)));
                if (f["dismountPositions"] is System.Collections.IList dps)
                    foreach (var e in dps) if (PPtrOf<AssetStudio.Transform>(e, mb.assetsFile) is { } pp && pp.TryGet(out var tr)) dis.Add(U(SimXfOf(tr).Origin));
                break;
            }
        var sz = ext * 2f;
        _chinookInertia = new NV(Ch47Mass / 12f * (sz.Y * sz.Y + sz.Z * sz.Z), Ch47Mass / 12f * (sz.X * sz.X + sz.Z * sz.Z), Ch47Mass / 12f * (sz.X * sz.X + sz.Y * sz.Y));
        Ch47ServerMass();   // SimOilRigClearance.cs: the server Rigidbody's implicit centre of mass / inertia from its colliders
        _simOilRigAssaultSeats = seats.Count > 2 ? seats.ToArray() : Enumerable.Range(0, 12).Select(i => new NV(i % 2 == 0 ? -0.6f : 0.6f, 1.3f, 7f - i)).ToArray();
        _chinookDismounts = dis.Count > 0 ? dis.ToArray() : Enumerable.Range(0, 12).Select(i => new NV(i % 2 == 0 ? -3f : 3f, 1.18f, 6f - i)).ToArray();
    }

    // ---------------------------------------------------------------- window
    void Ch47ShowWindow()
    {
        if (_ch47Ui == null || !GodotObject.IsInstanceValid(_ch47Ui.Panel))
            _ch47Ui = SimMakeUi("Ch47SimPanel", "CH47 Assault (oil rig)",
                "Hacking an oil rig's locked crate calls in a CH47 that lands and drops off heavy scientists, like on the server. Click the crate on an oil rig, or Start for the nearest one. View only.",
                () => { if (_ch47 != null) Ch47Stop("stopped"); else Ch47StartNearest(); },
                () => { if (_ch47 != null) Ch47Stop("window closed"); Ch47ColClear(); }, Ch47ColUi);
        _ch47Ui.Panel.Visible = true; _ch47Ui.Panel.MoveToFront();
        Ch47UiRefresh();
    }

    void Ch47UiRefresh() { if (_ch47Ui != null && GodotObject.IsInstanceValid(_ch47Ui.Go)) _ch47Ui.Go.Text = _ch47 != null ? "Stop" : "Start (nearest oil rig)"; }
    string Ch47Say(string s) { if (_ch47Ui != null && GodotObject.IsInstanceValid(_ch47Ui.Status)) _ch47Ui.Status.Text = s; return s; }

    string Ch47StartNearest()
    {
        if (!_rigCratesOn) { _rigCratesOn = true; }
        _rigScanT = 0; RigCratesTick(0f);
        var c = _rigCrates.Values.OrderBy(k => k.Xf.Origin.DistanceTo(_cam.GlobalPosition)).FirstOrDefault();
        if (c == null) return Ch47Say("No oil rig on this map.");
        return Ch47Start(c, true);
    }

    string Ch47Start(RigCrate crate, bool withModels)
    {
        if (withModels && SimOilRigAssaultStartGate(crate)) return "sent to the host";   // CoopSimSync.cs: runs on the co-op host
        if (_ch47 != null) Ch47Stop("restarted");
        Ch47ReadPrefab();
        // CH47ReinforcementListener.TryCall: closest landing zone (2D) to the listener among all rigs
        var lzc = _rigCrates.Values.Concat(new[] { crate }).OrderBy(k => new Vector2(k.LzG.X - crate.Xf.Origin.X, k.LzG.Z - crate.Xf.Origin.Z).Length()).First();
        var h = new Ch47Sim { Crate = crate, Lz = U(lzc.LzG), LzFwd = SimNorm(U(lzc.LzFwdG)), DropScale = lzc.Info.DropScale };
        var outDir = _chinookDirOverride ?? SimDir2D(h.Lz, new NV(0, h.Lz.Y, 0));   // SimOilRigClearance.cs: forced approach directions
        var start = h.Lz + outDir * crate.Info.StartDist; start.Y = h.Lz.Y;
        h.P = start + Ch47Com;
        h.MoveTarget = start;
        h.Seats = _simOilRigAssaultSeats; h.Seated = new bool[h.Seats.Length]; h.Dismounts = _chinookDismounts; h.DismountUsed = new bool[h.Dismounts.Length];
        h.Passengers = (int)MathF.Floor((h.Seats.Length - 2) * h.DropScale) + 1;
        h.Log.Add($"hacking started on {System.IO.Path.GetFileNameWithoutExtension(InstPath(crate.Ins))}: CH47 called from {crate.Info.StartDist:0} m out");
        _ch47 = h;
        Ch47ColBegin(h, lzc);
        if (withModels)
        {
            h.Heli = SimModel(Ch47Prefab, Ch47Xf(h));
            if (h.Heli != null) Ch47Rotors(h);
            if (_ch47Ui != null) { _ch47Ui.HasLast = false; _ch47Ui.Acc = 0; if (_ch47Ui.Following) FocusEntity(G(h.Root) + new Vector3(0, 10, 0), 90f); }
        }
        Ch47UiRefresh();
        GD.Print($"[ch47sim] start: lz={h.Lz.X:F0},{h.Lz.Y:F1},{h.Lz.Z:F0} start={start.X:F0},{start.Z:F0} passengers={h.Passengers}");
        return "ok " + h.Log[0];
    }

    // Rotor blades (ch47Animator: front +, rear − around their own Y at rotorBladeSpeed 100 × 15 °/s; blurred blades
    // above blurSpeedThreshold): the skinned blade meshes turn about their bone pivots.
    void Ch47Rotors(Ch47Sim h)
    {
        var anim = ResolveDataGo(Ch47Prefab) is { } root ? FindMb(root, "ch47Animator") : null;
        var af = anim != null ? SimFields(anim) : null;
        Transform3D Piv(string k) => af != null && PPtrOf<AssetStudio.Transform>(af[k], anim.assetsFile) is { } pp && pp.TryGet(out var t) ? SimXfOf(t) : Transform3D.Identity;
        h.FrontPivot = Piv("frontRotorBlade"); h.RearPivot = Piv("rearRotorBlade");
        var inv = h.Heli.GlobalTransform.AffineInverse();
        // the blade renderers are not part of the static build (skinned siblings of the body): build them here
        if (anim != null && anim.m_GameObject.TryGet<GameObject>(out var ag))
            foreach (var bg in GoChildren(ag))
            {
                bg.EnsureLinks();
                if (!bg.m_Name.StartsWith("propellor_") || bg.m_SkinnedMeshRenderer is not { } smr || !smr.m_Mesh.TryGet(out var bm) || h.Heli.FindChild(bg.m_Name, true, false) != null) continue;
                var am = GetSkinnedPose(bm, smr, bg.m_Transform);
                if (am == null) continue;
                var bmi = new MeshInstance3D { Name = bg.m_Name, Mesh = am, Transform = SimRootXf(bg) };
                ApplyMaterials(bmi, smr, bm.assetsFile, bm.m_PathID);
                FixMaterialOrder(bmi);
                h.Heli.AddChild(bmi);
            }
        foreach (var mi in h.Heli.FindChildren("propellor_*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().ToList())
        {
            string n = mi.Name.ToString();
            if (!n.Contains("blurred")) { mi.Visible = false; continue; }
            var bx = inv * mi.GlobalTransform;
            mi.GetParent().RemoveChild(mi); h.Heli.AddChild(mi); mi.Transform = bx;
            h.Rotors.Add((mi, bx, n.Contains("front")));
        }
    }

    static MonoBehaviour FindMb(GameObject root, string cls)
    {
        var st = new Stack<GameObject>(); st.Push(root);
        while (st.Count > 0)
        {
            var g = st.Pop(); g.EnsureLinks();
            foreach (var cp in g.m_Components) if (cp.TryGet<AssetStudio.Object>(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == cls) return mb;
            foreach (var ch in GoChildren(g)) st.Push(ch);
        }
        return null;
    }

    static Transform3D Ch47Xf(Ch47Sim h) => new(new Basis(G(h.Q)), G(h.Root));

    void Ch47Stop(string why)
    {
        if (CsStopHook(CsCh47, why)) return;   // CoopSimSync.cs
        var h = _ch47; _ch47 = null;
        if (h == null) return;
        Ch47ColEnd(h, why);
        SimFree(h.Heli);
        foreach (var hv in h.Heavies) SimFree(hv.Av?.Root);
        h.Heavies.Clear();
        if (h.Crate?.Label != null && GodotObject.IsInstanceValid(h.Crate.Label)) h.Crate.Label.Text = "Locked Crate\n(click: CH47 assault)";
        GD.Print($"[ch47sim] stopped ({why}) after {SimClock(h.Time)}");
        Ch47Say($"Simulation {why}. {(h.Log.Count > 0 ? h.Log[^1] : "")}");
        Ch47UiRefresh();
    }

    // ---------------------------------------------------------------- per frame
    void Ch47Tick(float dt)
    {
        if (CsMirrorTick(CsCh47, dt)) return;   // CoopSimSync.cs: the co-op host's run
        var h = _ch47;
        if (h == null || _ch47Ui == null) return;
        int n = SimSteps(_ch47Ui, dt);
        for (int i = 0; i < n && h.State < 3 && !Ch47ColHalt(h); i++) Ch47Step(h, SimStep, true);
        if (h.State == 3) { Ch47Stop("finished: " + h.Log[^1]); return; }
        if (Ch47ColHalt(h)) { Ch47Stop("halted at the first hit"); return; }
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
        float adt = Math.Clamp(dt, 0f, 0.1f);
        foreach (var hv in h.Heavies)
            if (hv.Av?.Root != null && GodotObject.IsInstanceValid(hv.Av.Root))
            {
                AnimAvatarTick(hv.Av, new AnimIn { Vel = Vector3.Zero, Yaw = hv.Yaw, Grounded = true }, adt);
                hv.Av.Root.GlobalTransform = new Transform3D(new Basis(Vector3.Up, hv.Av.BodyYaw), hv.Pos);
            }
        if (h.Crate?.Label != null && GodotObject.IsInstanceValid(h.Crate.Label)) h.Crate.Label.Text = $"Hacking… {SimClock(CrateHackSeconds - h.Time)}";
        if (h.State < 2) SimFollow(_ch47Ui, G(h.Root));
        Ch47Say(Ch47Status(h));
    }

    string Ch47Status(Ch47Sim h)
    {
        var r = h.Root;
        string what = h.State switch
        {
            0 when h.LandedFor > 0f => $"Landed: {h.Out}/{h.Passengers} heavy scientists out",
            0 => $"Inbound: {SimDist2D(r, h.Lz):0} m to the landing zone, height {r.Y - h.Lz.Y:+0;-0} m",
            1 => $"Leaving: {(h.EgressAlt ? $"flying out, despawns in {SimClock(300f + 2f - h.StateTime)}" : "climbing to 100 m")}",
            _ => "CH47 despawned",
        };
        int alive = h.Heavies.Count;
        string hv = alive > 0 ? $"\nHeavy scientists on the rig: {alive} (despawn in {SimClock(h.Heavies.Max(x => x.Until) - h.Time)})" : "";
        return $"{what}\nSpeed {h.V.Length():0} m/s · altitude {r.Y:0} m · time {SimClock(h.Time)} (×{_ch47Ui?.Mult ?? 1}){hv}";
    }

    // ---------------------------------------------------------------- server step
    static NV Rot(NQ q, NV v) => NV.Transform(v, q);
    static float SimAngle(NV a, NV b) { float d = SimNorm(a).Length() * SimNorm(b).Length(); return d < 1e-6f ? 0f : MathF.Acos(Math.Clamp(NV.Dot(SimNorm(a), SimNorm(b)), -1f, 1f)) * 180f / MathF.PI; }
    float Ch47Ground(NV p) => Math.Max(SimTerrainU(p.X, p.Z), 0f);

    // State: 0 land, 1 egress, 2 heli gone (heavies still standing), 3 all done.
    void Ch47Step(Ch47Sim h, float dt, bool models)
    {
        h.Time += dt; h.StateTime += dt; h.Rotor = (h.Rotor + dt * 100f * 15f) % 360f;
        for (int i = h.Heavies.Count - 1; i >= 0; i--)
            if (h.Time >= h.Heavies[i].Until) { SimFree(h.Heavies[i].Av?.Root); h.Heavies.RemoveAt(i); }
        if (h.State == 2) { if (h.Heavies.Count == 0) { h.State = 3; h.Log.Add($"{SimClock(h.Time)} heavy scientists despawned"); } return; }
        if (!h.Spawned && h.Time >= 2.25f) Ch47Board(h);
        var root = h.Root;
        Ch47Think(h, dt, root, models);
        if (h.State >= 2) return;
        // SetDefaultInputState
        var right = Rot(h.Q, NV.UnitX); var up = Rot(h.Q, NV.UnitY); var fwd = Rot(h.Q, NV.UnitZ);
        var mt = h.MoveTarget;
        var v1 = NV.Cross(right, NV.UnitY); var v2 = NV.Cross(NV.UnitY, v1);
        float num = -NV.Dot(NV.UnitY, right), num2 = NV.Dot(NV.UnitY, fwd), num3 = SimDist2D(root, mt), y = root.Y, num4 = h.DesiredAlt;
        var lhs = SimDir2D(mt, root);
        float num5 = -NV.Dot(lhs, v2), num6 = NV.Dot(lhs, v1), num7 = SimInvLerp(0f, 25f, num3), tilt = _chinookTilt;
        float pitch = num6 > 0f ? num6 * SimInvLerp(-tilt, 0f, num2) * num7 : num6 * (1f - SimInvLerp(0f, tilt, num2)) * num7;
        float roll = num5 > 0f ? num5 * SimInvLerp(-tilt, 0f, num) * num7 : num5 * (1f - SimInvLerp(0f, tilt, num)) * num7;
        float num12 = 1f - SimInvLerp(10f, 30f, Math.Abs(num4 - y));
        pitch *= num12; roll *= num12;
        pitch += SimInvLerp(Math.Abs(pitch) * tilt, tilt + Math.Abs(pitch) * tilt, Math.Abs(num2)) * (num2 < 0f ? -1f : 1f);
        roll += SimInvLerp(Math.Abs(roll) * tilt, tilt + Math.Abs(roll) * tilt, Math.Abs(num)) * (num < 0f ? -1f : 1f);
        float yaw = 0f;
        if (h.AimOverride || num3 > 30f)
        {
            var rhs = h.AimOverride ? h.AimDir : SimDir2D(mt, root);
            float num16 = NV.Dot(v2, rhs);
            yaw = (num16 > 0f ? 1f : 0f) - (num16 < 0f ? 1f : 0f);
            yaw *= SimInvLerp(0f, 70f, Math.Abs(SimAngle(v1, rhs)));
        }
        h.InPitch = pitch; h.InRoll = roll; h.InYaw = yaw; h.InThrottle = SimInvLerp(5f, 30f, num3);
        // CalculateDesiredAltitude / CalculateOverrideAltitude
        float alt = Math.Max(mt.Y, Ch47Ground(mt) + h.HoverHeight);
        if (h.AltProtect && !Ch47AltProtect(h, root, fwd, up, ref alt))   // SimOilRigClearance.cs: the server's sphere casts on the collision world
        {
            // sphere casts (20 m) forward-down for terrain ahead, on the height map
            var dir = h.V.Length() < 0.1f ? fwd : SimNorm(h.V); dir.Y = 0; dir = SimNorm(dir);
            float hi = float.MinValue;
            for (float t = 0f; t <= 75f; t += 7.5f) { var q = root + dir * t; hi = Math.Max(hi, SimTerrainU(q.X, q.Z)); }
            if (hi > root.Y - 20f - 0.3f * 75f) alt = Math.Max(alt, hi + h.HoverHeight);
        }
        h.AltOverride = alt;
        h.DesiredAlt = alt > h.DesiredAlt ? alt : SimMoveTowards(h.DesiredAlt, alt, dt * 5f);
        var force = NV.Zero; var torque = NV.Zero;
        // MaintainAIAltutide
        {
            float vy = root.Y + h.V.Y, d = h.DesiredAlt;
            force += NV.UnitY * (SimInvLerp(0f, 10f, Math.Abs(d - vy)) * _chinookAltForce * (d > vy ? 1f : -1f));
        }
        // BaseHelicopter.MovementUpdate
        h.Throttle = Math.Clamp(SimLerp(h.Throttle, h.InThrottle, 2f * dt), -0.8f, 1f);
        if (pitch != 0f || roll != 0f || yaw != 0f) torque += Rot(h.Q, new NV(pitch * _simOilRigAssaultTorque.X, yaw * _simOilRigAssaultTorque.Y, roll * _simOilRigAssaultTorque.Z));
        float value = Math.Clamp(NV.Dot(up, NV.UnitY), 0f, 1f);
        float lift = SimInvLerp(_chinookLiftDot, 1f, value);
        h.AvgTerrain = SimLerp(h.AvgTerrain, Math.Max(0f, SimTerrainU(root.X, root.Z)), dt);
        lift *= 1f - SimInvLerp(h.AvgTerrain + 1000f - 20f, h.AvgTerrain + 1000f, root.Y);
        float n4 = 1f - SimInvLerp(_chinookAltDot, 1f, value);
        force += NV.UnitY * (_simOilRigAssaultThrust * _chinookLiftFrac * h.Throttle * lift);
        force += SimNorm(up - NV.UnitY) * (_simOilRigAssaultThrust * h.Throttle * n4);
        force += up * (Ch47Mass * 9.81f * lift);   // hoverForceScale 1 (AI)
        force += new NV(0f, -9.81f * Ch47Mass, 0f);
        // rigid body
        h.V += force / Ch47Mass * dt;
        h.V *= 1f / (1f + dt * Ch47LinDamp);
        h.P += h.V * dt;
        var qi = NQ.Inverse(h.Q);
        var wb = Rot(qi, h.W); var tb = Rot(qi, torque); var I = _chinookInertia;
        var gyro = NV.Cross(wb, wb * I);
        wb += (tb - gyro) / I * dt;
        h.W = Rot(h.Q, wb) * (1f / (1f + dt * Ch47AngDamp));
        var dq = new NQ(h.W.X, h.W.Y, h.W.Z, 0f) * h.Q;
        h.Q = NQ.Normalize(new NQ(h.Q.X + 0.5f * dt * dq.X, h.Q.Y + 0.5f * dt * dq.Y, h.Q.Z + 0.5f * dt * dq.Z, h.Q.W + 0.5f * dt * dq.W));
        // ground: the landing pad around the zone, terrain elsewhere
        root = h.Root;
        float floor = SimDist2D(root, h.Lz) < 12f ? h.Lz.Y : SimTerrainU(root.X, root.Z);
        if (root.Y < floor)
        {
            h.P.Y += floor - root.Y;
            if (h.V.Y < 0f) h.V.Y = 0f;
            float k = Math.Max(0f, 1f - 4f * dt); h.V.X *= k; h.V.Z *= k; h.W *= k;
        }
        h.MaxTilt = Math.Max(h.MaxTilt, SimAngle(Rot(h.Q, NV.UnitY), NV.UnitY));
        Ch47ColStep(h);
        if (float.IsNaN(h.P.X) || float.IsNaN(h.Q.W)) { h.Bad = true; h.State = 2; h.Log.Add("simulation became unstable"); }
    }

    // SpawnScientists (shouldLand): passengers board the seats nearest the front / rear spawn points.
    void Ch47Board(Ch47Sim h)
    {
        h.Spawned = true;
        var root = h.Root; var fwd = Rot(h.Q, NV.UnitZ);
        for (int i = 0; i < h.Passengers; i++)
        {
            var at = i < h.Passengers - 1 ? root + fwd * 10f : root - fwd * 15f;
            int best = -1; float bd = float.MaxValue;
            for (int s = 0; s < h.Seats.Length; s++)
            {
                if (h.Seated[s]) continue;
                float d = NV.Distance(root + Rot(h.Q, h.Seats[s]), at);
                if (d <= bd) { bd = d; best = s; }
            }
            if (best >= 0) h.Seated[best] = true;
        }
        h.Log.Add($"{SimClock(h.Time)} {h.Seated.Count(x => x)} heavy scientists aboard");
    }

    void Ch47Think(Ch47Sim h, float dt, NV root, bool models)
    {
        if (h.State == 0)
        {
            float speed = h.V.Length(), num = SimDist2D(h.Lz, root);
            h.AimOverride = num < 40f;
            h.AltProtect = num > 15f && root.Y < h.Lz.Y + 10f;
            bool landed = Math.Abs(h.Lz.Y - root.Y) < 3f && num <= 5f && speed < 1f;
            if (landed)
            {
                h.LandedFor += dt;
                if (h.FirstLanded < 0f) { h.FirstLanded = h.Time; h.LandErr = num; h.LandDy = Math.Abs(h.Lz.Y - root.Y); h.Log.Add($"{SimClock(h.Time)} landed {num:0.0} m from the zone centre"); }
            }
            float num3 = 1f - SimInvLerp(0f, 7f, num);
            h.LandingHeight = Math.Max(-5f, h.LandingHeight - 4f * num3 * dt);
            h.AimDir = h.LzFwd;
            h.MoveTarget = h.Lz + new NV(0f, h.LandingHeight, 0f);
            Ch47LandDetour(h, root, num);
            if (landed)
            {
                if (h.LandedFor > 1f && h.Time > h.NextDismount && Ch47DismountOne(h, models)) h.NextDismount = h.Time + 0.5f;
                if (h.LandedFor > 8f) Ch47Egress(h, root);
            }
        }
        else if (h.State == 1)
        {
            if (h.KillAt > 0f) { if (h.Time >= h.KillAt) { h.State = 2; SimFree(h.Heli); h.Heli = null; h.Log.Add($"{SimClock(h.Time)} CH47 despawned {SimDist2D(root, NV.Zero):0} m from the map centre"); } return; }
            if (root.Y < 85f && !h.EgressAlt && SimDist2D(h.Lz, root) < 20f)
            {
                h.MoveTarget = new NV(root.X, Ch47Ground(root) + 100f, root.Z);
                return;
            }
            h.EgressAlt = true;
            h.MoveTarget = h.EgressPoint;
            if (h.StateTime > 300f) h.KillAt = h.Time + 2f;
        }
    }

    void Ch47Egress(Ch47Sim h, NV root)
    {
        h.State = 1; h.StateTime = 0f; h.TookOffAt = h.Time;
        h.AimOverride = false; h.AltProtect = true; h.HoverHeight = 30f;   // LandState.StateLeave
        var up = Rot(h.Q, NV.UnitY);
        var vd = h.V.Length() < 0.1f ? Rot(h.Q, NV.UnitZ) : SimNorm(h.V);
        var v = NV.Cross(NV.Cross(up, vd), NV.UnitY);
        if (v.X <= 0f) { v.X = -v.X; v = SimNorm(new NV(v.X, 0f, v.Z)); }
        h.EgressPoint = root + v * 8000f; h.EgressPoint.Y = 100f;
        h.MoveTarget = h.EgressPoint;
        h.Log.Add($"{SimClock(h.Time)} taking off, leaving the map");
    }

    // TryDismountOne: the first occupied seat (mount point order), at the closest free dismount point.
    bool Ch47DismountOne(Ch47Sim h, bool models)
    {
        int s = Array.IndexOf(h.Seated, true);
        if (s < 0) return false;
        var root = h.Root;
        var seat = root + Rot(h.Q, h.Seats[s]);
        int best = -1; float bd = float.MaxValue;
        for (int k = 0; k < h.Dismounts.Length; k++)
        {
            if (h.DismountUsed[k]) continue;
            float d = NV.Distance(root + Rot(h.Q, h.Dismounts[k]), seat);
            if (d < bd) { bd = d; best = k; }
        }
        if (best < 0) return false;
        h.Seated[s] = false; h.DismountUsed[best] = true; h.Out++;
        var p = G(root + Rot(h.Q, h.Dismounts[best]));
        float t = 6f;
        var from = p + new Vector3(0, 1.5f, 0);
        if (h.Crate?.Ins != null && InstAlive(h.Crate.Ins) && PickRefineFast(h.Crate.Ins, from, Vector3.Down, ref t) && t < 6f) p = from + Vector3.Down * t;
        else p.Y = h.Lz.Y;
        var away = p - G(root); away.Y = 0;
        var hv = new Ch47Heavy { Pos = p, Yaw = away.LengthSquared() > 1e-4f ? Mathf.Atan2(-away.X, -away.Z) : 0f, Until = h.Time + HeavyStandSeconds };
        if (models)
        {
            hv.Av = SimAvatar(HumanNpcSuit(HeavyNpcPrefab));
            if (hv.Av?.Root != null) { SimRoot().AddChild(hv.Av.Root); hv.Av.Root.GlobalTransform = new Transform3D(new Basis(Vector3.Up, hv.Yaw), p); }
        }
        h.Heavies.Add(hv); h.HeavyLog.Add((U(p), h.Time));
        if (h.Out == h.Passengers) h.Log.Add($"{SimClock(h.Time)} {h.Out} heavy scientists dropped off");
        return true;
    }

    // An idle avatar in a suit, without registering its colliders / IO / animators with the map.
    AnimAvatar SimAvatar(string suit)
    {
        int vs0 = _volSpecs.Count, ah = _animHosts.Count, ie = _ioEmb.Count;
        AnimAvatar a = null;
        try { a = BuildAnimAvatar(suit); }
        catch (Exception ex) { GD.Print($"[ch47sim] avatar: {ex.Message}"); }
        if (_volSpecs.Count > vs0) _volSpecs.RemoveRange(vs0, _volSpecs.Count - vs0);
        if (_animHosts.Count > ah) _animHosts.RemoveRange(ah, _animHosts.Count - ah);
        if (_ioEmb.Count > ie) _ioEmb.RemoveRange(ie, _ioEmb.Count - ie);
        if (a?.Root != null) a.Root.Name = "HeavyScientist";
        return a;
    }

}
