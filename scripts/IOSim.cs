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

namespace RustBuild;

// Play mode electricity: every IO entity in the world (placed IO prefabs and the ones nested in monuments) becomes a node;
// wires come from the map's ioentitydata records and from the monuments' own IOSlot.connectedTo.ioEnt references
// (generator → fuse box → switch → card reader → OR → door manipulator …). Rules follow the server classes
// (IOEntity.GetPassthroughAmount / UpdateFromInput / ConsumptionAmount and the overrides of ElectricSwitch, Splitter,
// ElectricalBranch, AND/OR/XOR, TimerSwitch, PressButton, CardReader, Blocker, Combiner, PowerCounter, DFlipFlop,
// battery, RF, detectors, lights, DoorManipulator). Event driven: an input change re-evaluates that node and pushes its
// outputs on; timers / sensors tick at 10 Hz. View only — everything resets when play mode ends.
public partial class Main
{
    const int KBase = 0, KGen = 1, KSwitch = 2, KTimer = 3, KPress = 4, KCard = 5, KAnd = 6, KOr = 7, KXor = 8, KSplit = 9, KBranch = 10, KBlock = 11,
        KComb = 12, KCounter = 13, KLight = 14, KDoor = 15, KRFB = 16, KRFR = 17, KFuse = 18, KRestrict = 19, KPad = 20, KHBHF = 21, KLaser = 22,
        KDetector = 23, KBattery = 24, KFlipFlop = 25, KSolar = 26, KFuelGen = 27, KWind = 28, KSlide = 29, KWheel = 30, KElev = 31;

    static readonly HashSet<string> IOClassNames = new()
    {
        "IOEntity", "ANDSwitch", "AppIOEntity", "AudioAlarm", "BaseDetector", "CardReader", "CeilingLight", "Chandelier", "ChargeUpIOEntity", "ComputerStationIO",
        "ConnectedSpeaker", "DigitalClock", "DoorManipulator", "DummySwitch", "ElectricBattery", "ElectricFurnaceIO", "ElectricGenerator", "ElectricSwitch",
        "ElectricWaterWheel", "ElectricWindmill", "ElectricalBlocker", "ElectricalBranch", "ElectricalCombiner", "ElectricalDFlipFlop", "ElectricalHeater", "Elevator",
        "FlasherLight", "FuelElectricGenerator", "FuseBox", "Igniter", "ItemBasedFlowRestrictor", "ORSwitch", "PowerCounter", "PressButton", "ProgressDoor",
        "RFBroadcaster", "RFReceiver", "SearchLight", "SeismicSensor", "SimpleLight", "SirenLight", "SolarPanel", "Splitter", "Sprinkler", "StringLights", "StrobeLight",
        "TeslaCoil", "TimerSwitch", "WheelSwitch", "XORSwitch", "SmartAlarm", "SmartSwitch", "StorageMonitor", "AudioVisualisationEntityLight", "DiscoFloor", "LaserLight",
        "HBHFSensor", "LaserDetector", "PressurePad", "AutoTurret", "BiofuelGenerator", "FogMachine", "FuelGenerator", "SamSite", "Telephone", "CustomDoorManipulator",
        "RANDSwitch", "ElevatorStatic", "ItemRestrictedWheelSwitch", "CCTV_RC", "PressButton_TrainTunnel", "SlidingProgressDoor", "NeonSign", "ReactiveTarget",
        "OrientableLight", "PanelLight", "ChristmasLights", "CustomTimerSwitch", "NPCAutoTurret", "SnowMachine", "PoweredWaterPurifier", "PowergridIOAccessPoint",
        "DeployableBoomBox",   // BoomboxStations.cs
    };

    static int IOKindOf(string c) => c switch
    {
        "ElectricGenerator" => KGen,
        "FuelGenerator" or "FuelElectricGenerator" or "BiofuelGenerator" => KFuelGen,
        "SolarPanel" => KSolar,
        "ElectricWindmill" or "ElectricWaterWheel" => KWind,
        "ElectricSwitch" or "DummySwitch" or "SmartSwitch" => KSwitch,
        "WheelSwitch" or "ItemRestrictedWheelSwitch" => KWheel,
        "SlidingProgressDoor" or "ProgressDoor" => KSlide,
        "TimerSwitch" or "CustomTimerSwitch" => KTimer,
        "PressButton" or "PressButton_TrainTunnel" => KPress,
        "CardReader" => KCard,
        "ANDSwitch" or "RANDSwitch" => KAnd, "ORSwitch" => KOr, "XORSwitch" => KXor,
        "Splitter" => KSplit, "ElectricalBranch" => KBranch, "ElectricalBlocker" => KBlock, "ElectricalCombiner" => KComb, "PowerCounter" => KCounter,
        "ElectricalDFlipFlop" => KFlipFlop,
        "DoorManipulator" or "CustomDoorManipulator" => KDoor,
        "RFBroadcaster" => KRFB, "RFReceiver" => KRFR,
        "FuseBox" => KFuse, "ItemBasedFlowRestrictor" => KRestrict,
        "PressurePad" => KPad, "HBHFSensor" => KHBHF, "LaserDetector" => KLaser, "BaseDetector" or "SeismicSensor" => KDetector,
        "ElectricBattery" => KBattery,
        "ElevatorStatic" => KElev,   // monument / train tunnel elevators: always powered in the game (ElevatorPlay.cs)
        "SimpleLight" or "SirenLight" or "CeilingLight" or "FlasherLight" or "StrobeLight" or "StringLights" or "ChristmasLights" or "OrientableLight" or "PanelLight"
            or "SearchLight" or "LaserLight" or "AudioVisualisationEntityLight" or "Chandelier" or "NeonSign" => KLight,
        _ => KBase,
    };

    sealed class IOProto
    {
        public string Cls = ""; public int Kind; public System.Collections.IDictionary F; public long Mb;
        public string[] InName = Array.Empty<string>(), OutName = Array.Empty<string>(); public int[] InType = Array.Empty<int>(), OutType = Array.Empty<int>();
        public (long pid, int slot)[] Links = Array.Empty<(long, int)>();   // per output: IORef.ioEnt inside the same prefab
        public (long pid, int slot)[] InLinks = Array.Empty<(long, int)>();   // per input (wheel switches have no readable IOEntity: link from the door side)
        public MonoBehaviour MbObj;
    }

    sealed class IOSimNode
    {
        public Node3D Host, Root; public Inst Ins; public int Rec = -1; public IOProto P; public string Cls = ""; public int Kind;
        public (IOSimNode n, int slot)[] To; public (IOSimNode n, int slot)[] From;
        public int[] In, Out;
        public bool On, Powered, Flag3, Fuse, Occupied, Queued, Bcast, DoorSearched, LastPowered;
        public float T1, T2, Charge, Cap, TimerLen, PressPowerTime = 0.5f;
        public int Counter, Target = 1, Branch = 2, Freq, Access = 1, PowerAction = 1, MaxOut = 10, PressAmount = 2, Range = 10;
        public bool SmallBurst, PassMode;
        public Main.AnimDoor Door; public List<VolSpec> Trig;
        public OmniLight3D Light; public MeshInstance3D Bulb; public Vector3 LightPos; public bool LightPosSet;
        public SimKin K;   // DoorControllerCheck.cs: wheel switch / sliding progress door state
        public Vector3 Pos => Host != null && GodotObject.IsInstanceValid(Host) && Host.IsInsideTree() ? Host.GlobalPosition : Vector3.Zero;
    }

    readonly List<(Node3D host, MonoBehaviour mb)> _ioEmb = new();
    readonly Dictionary<(SerializedFile, long), MonoBehaviour> _ioGoCache = new();
    readonly Dictionary<(SerializedFile, long), IOProto> _ioProtoCache = new();
    readonly List<IOSimNode> _sim = new();
    readonly Dictionary<Node3D, IOSimNode> _simByHost = new();
    readonly Queue<IOSimNode> _simQ = new();
    readonly HashSet<int> _simBcast = new();
    double _simTick, _simLightT, _simSolarT;
    int _simEvals, _simLinksMap, _simLinksPrefab;
    bool _simActive;
    int _simBuildId;   // CircuitSim.cs: the graph it walks was rebuilt / cleared
    string _simLastMsg = "";

    // PlayTagGo hook (every built GameObject): remember IO entities and the node built for them.
    void PlayIOTagGo(GameObject go, Node3D host)
    {
        if (host == null || go?.m_Components == null) return;
        var key = (go.assetsFile, go.m_PathID);
        if (!_ioGoCache.TryGetValue(key, out var mb))
        {
            mb = null;
            foreach (var cp in go.m_Components)
                if (cp.TryGet<AssetStudio.Object>(out var c) && c is MonoBehaviour m && m.m_Script.TryGet(out var ms) && IOClassNames.Contains(ms.m_ClassName)) { mb = m; break; }
            _ioGoCache[key] = mb;
        }
        if (mb != null) _ioEmb.Add((host, mb));
        else if (WheelGoNames.Contains(go.m_Name ?? "")) _ioWheels.Add((host, go));   // DoorControllerCheck.cs
    }

    IOProto IOProtoOf(MonoBehaviour mb)
    {
        var key = (mb.assetsFile, mb.m_PathID);
        if (_ioProtoCache.TryGetValue(key, out var p)) return p;
        p = null;
        try
        {
            if (mb.ToType() is System.Collections.IDictionary t && t["inputs"] is System.Collections.IList ins && t["outputs"] is System.Collections.IList outs)
            {
                p = new IOProto { Cls = mb.m_Script.TryGet(out var ms) ? ms.m_ClassName : "", F = t, Mb = mb.m_PathID };
                p.Kind = IOKindOf(p.Cls);
                static string Nm(object o) => o is System.Collections.IDictionary d && d["niceName"] is string s && s.Length > 0 ? s : "Slot";
                static int Ty(object o) { try { return o is System.Collections.IDictionary d ? Convert.ToInt32(d["type"]) : 0; } catch { return 0; } }
                p.InName = ins.Cast<object>().Select(Nm).ToArray(); p.InType = ins.Cast<object>().Select(Ty).ToArray();
                p.OutName = outs.Cast<object>().Select(Nm).ToArray(); p.OutType = outs.Cast<object>().Select(Ty).ToArray();
                static (long, int) Ln(object o)
                {
                    try
                    {
                        if (o is System.Collections.IDictionary d && d["connectedTo"] is System.Collections.IDictionary ct && ct["ioEnt"] is System.Collections.IDictionary ie)
                            return (Convert.ToInt64(ie["m_PathID"]), Convert.ToInt32(d["connectedToSlot"]));
                    }
                    catch { }
                    return (0L, 0);
                }
                p.Links = outs.Cast<object>().Select(Ln).ToArray();
                p.InLinks = ins.Cast<object>().Select(Ln).ToArray();
                p.MbObj = mb;
            }
        }
        catch (Exception ex) { GD.Print($"[iosim] {mb.m_Name}: {ex.Message}"); }
        _ioProtoCache[key] = p;
        return p;
    }

    static float IOF(System.Collections.IDictionary f, string k, float def) { try { return f != null && f.Contains(k) && f[k] != null ? Convert.ToSingle(f[k]) : def; } catch { return def; } }
    static bool IOB(System.Collections.IDictionary f, string k) { try { return f != null && f.Contains(k) && f[k] != null && Convert.ToBoolean(f[k]); } catch { return false; } }

    IOSimNode SimMake(IOProto p, Node3D host, Node3D root)
    {
        var n = new IOSimNode { Host = host, Root = root, P = p, Cls = p.Cls, Kind = p.Kind };
        n.In = new int[p.InName.Length]; n.Out = new int[p.OutName.Length];
        n.To = new (IOSimNode, int)[p.OutName.Length]; n.From = new (IOSimNode, int)[p.InName.Length];
        var f = p.F;
        n.TimerLen = n.Kind switch { KCard => IOF(f, "accessDuration", 10f), KPress => IOF(f, "pressDuration", 5f), _ => IOF(f, "timerLength", 10f) };
        n.PressPowerTime = IOF(f, "pressPowerTime", 0.5f); n.PressAmount = (int)IOF(f, "pressPowerAmount", 2); n.SmallBurst = IOB(f, "smallBurst");
        n.Branch = (int)IOF(f, "branchAmount", 2); n.Freq = (int)IOF(f, "frequency", 0); n.Access = (int)IOF(f, "accessLevel", 1);
        n.PowerAction = (int)IOF(f, "powerAction", 1); n.Target = (int)IOF(f, "targetCounterNumber", 1); n.Range = (int)IOF(f, "range", 10);
        n.MaxOut = (int)IOF(f, "maxOutput", 10); n.Cap = IOF(f, "maxCapactiySeconds", 1000f); n.Charge = n.Cap;   // batteries start charged (view-only test bench)
        if (host != null) _simByHost[host] = n;
        _sim.Add(n);
        return n;
    }

    // Record settings (ioentitydata) override the prefab defaults (IO tool panel fields).
    static void SimApplyRec(IOSimNode n, IOEntityRec r)
    {
        if (r.timerLength > 0 && n.Kind is KTimer or KPress or KCard) n.TimerLen = r.timerLength;
        if (r.branchAmount > 0) n.Branch = r.branchAmount;
        if (n.Kind is KRFB or KRFR) n.Freq = r.frequency;
        if (r.targetCounterNumber > 0) n.Target = r.targetCounterNumber;
        n.PassMode = r.counterPassthrough;
        if (n.Kind == KCard) n.Access = IoCardGameLevel(r.accessLevel);   // record 0..2 → Rust's 1..3 (CardReaderLevels.cs)
        if (r.doorEffect >= 0) n.PowerAction = r.doorEffect;
    }

    static void SimLink(IOSimNode a, int aSlot, IOSimNode b, int bSlot)
    {
        if (a == null || b == null || a == b || aSlot < 0 || aSlot >= a.To.Length || bSlot < 0 || bSlot >= b.From.Length) return;
        if (a.P.OutType[aSlot] != b.P.InType[bSlot] || a.P.OutType[aSlot] is not (0 or 2)) return;   // electric + kinetic (wheel → blast door); industrial / fluid are not simulated
        var old = a.To[aSlot].n; if (old != null && a.To[aSlot].slot < old.From.Length) old.From[a.To[aSlot].slot] = default;
        var prev = b.From[bSlot].n; if (prev != null) prev.To[b.From[bSlot].slot] = default;
        a.To[aSlot] = (b, bSlot); b.From[bSlot] = (a, aSlot);
    }

    Node3D SimRootOf(Node3D host)
    {
        Node n = host;
        while (n != null && n.GetParent() != world) n = n.GetParent();
        return n as Node3D;
    }

    // PlayItemsEnter: build the graph and power it up.
    void IOSimBuild()
    {
        IOSimClear();
        if (world == null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var byRoot = new Dictionary<(Node3D, long), IOSimNode>();
        var rootNodes = new Dictionary<Node3D, IOSimNode>();
        _ioEmb.RemoveAll(e => !GodotObject.IsInstanceValid(e.host));
        foreach (var (host, mb) in _ioEmb)
        {
            if (!host.IsInsideTree() || !host.IsVisibleInTree() || _simByHost.ContainsKey(host)) continue;
            var p = IOProtoOf(mb); if (p == null) continue;
            var root = SimRootOf(host); if (root == null) continue;
            var n = SimMake(p, host, root);
            byRoot[(root, p.Mb)] = n;
            int d = 0; for (Node q = host; q != root && q != null; q = q.GetParent()) d++;
            if (d <= 1 && !rootNodes.ContainsKey(root)) rootNodes[root] = n;
        }
        SimAddWheels(byRoot, rootNodes);   // DoorControllerCheck.cs
        foreach (var n in _sim.ToList())
            for (int s = 0; s < n.P.Links.Length; s++)
                if (n.P.Links[s].pid != 0 && byRoot.TryGetValue((n.Root, n.P.Links[s].pid), out var t)) { SimLink(n, s, t, n.P.Links[s].slot); _simLinksPrefab++; }
        foreach (var n in _sim.ToList())
            for (int s = 0; s < n.P.InLinks.Length; s++)
                if (n.P.InLinks[s].pid != 0 && n.From[s].n == null && byRoot.TryGetValue((n.Root, n.P.InLinks[s].pid), out var t) && t.Kind == KWheel) { SimLink(t, n.P.InLinks[s].slot, n, s); _simLinksPrefab++; }
        SimBuildRecords(rootNodes);
        // sensors: trigger volumes of the detector's own prefab
        foreach (var s in _volSpecs)
        {
            if (!s.Trigger || s.Host == null || !GodotObject.IsInstanceValid(s.Host)) continue;
            Node q = s.Host;
            for (int k = 0; k < 8 && q != null && q != world; k++, q = q.GetParent())
                if (q is Node3D q3 && _simByHost.TryGetValue(q3, out var n))
                {
                    if (n.Kind is KPad or KHBHF or KLaser or KDetector) (n.Trig ??= new()).Add(s);
                    break;
                }
        }
        SimKinSetup();   // DoorControllerCheck.cs
        _simActive = true;
        foreach (var n in _sim) SimQueue(n);
        SimRun(100000);
        _simBuildId++;
        GD.Print($"[iosim] {_sim.Count} IO entities ({_ioEmb.Count} built), wires: {_simLinksMap} map + {_simLinksPrefab} in prefabs, settled in {_simEvals} updates, {sw.ElapsedMilliseconds} ms");
    }


    // map wiring (ioentitydata): record → its placed prefab's IO node (play mode: on top of the monuments' own IO;
    // the circuit simulator in the editor: on its own)
    void SimBuildRecords(Dictionary<Node3D, IOSimNode> rootNodes)
    {
        var recNode = new IOSimNode[_io.Count];
        for (int i = 0; i < _io.Count; i++)
        {
            var r = _io[i];
            if (!IOInTree(r.Inst)) continue;
            if (!rootNodes.TryGetValue(r.Inst.Node, out var n))
            {
                var def = GetIODef(r.fullPath);
                if (def == null) continue;
                var p = new IOProto { Cls = def.Class, Kind = IOKindOf(def.Class), F = def.Fields, InName = def.Inputs.Select(x => x.Name).ToArray(), InType = def.Inputs.Select(x => x.Type).ToArray(),
                    OutName = def.Outputs.Select(x => x.Name).ToArray(), OutType = def.Outputs.Select(x => x.Type).ToArray() };
                p.Links = new (long, int)[p.OutName.Length];
                n = SimMake(p, r.Inst.Node, r.Inst.Node);
                rootNodes[r.Inst.Node] = n;
            }
            n.Rec = i; n.Ins = r.Inst; SimApplyRec(n, r); recNode[i] = n;
        }
        for (int i = 0; i < _io.Count; i++)
        {
            var n = recNode[i]; if (n == null) continue;
            var r = _io[i];
            for (int s = 0; s < r.outputs.Count; s++)
            {
                var c = r.outputs[s]; if (c == null) continue;
                int ti = FindRecAt(c.fullPath, c.x, c.y, c.z);
                if (ti >= 0 && recNode[ti] != null) { SimLink(n, s, recNode[ti], c.connectedTo); _simLinksMap++; }
            }
        }
    }

    // Circuit simulator in the editor: the same graph as play mode (PlayTagGo tags every built prefab, monuments too)
    void IOSimBuildEditor() => IOSimBuild();

    // gen60: effects and sounds of the IO entities that are running (powered lights, sirens, alarms, igniters, sprinklers,
    // fuel generators that are on …) play like a selected prefab's (ParticleFx.cs / FxSound.cs), while the sim runs
    readonly List<Node3D> _ioFxRoots = new();
    void SimFxUpdate()
    {
        var want = new List<Node3D>();
        if (_simActive)
            foreach (var n in _sim)
            {
                if (n.Host == null || !GodotObject.IsInstanceValid(n.Host) || !n.Host.IsInsideTree()) continue;
                bool on = n.Kind switch
                {
                    KLight => n.On, KFuelGen => n.On, KWind => true,
                    KGen or KSolar or KBattery or KSwitch or KTimer or KPress or KCard or KAnd or KOr or KXor or KSplit or KBranch or KBlock or KComb or KCounter or KFlipFlop or KDoor or KWheel or KSlide => false,
                    _ => SimCons(n) > 0 && n.Powered,
                };
                if (on) want.Add(n.Host);
            }
        if (want.SequenceEqual(_ioFxRoots)) return;
        _ioFxRoots.Clear(); _ioFxRoots.AddRange(want);
        _fxForce = true;
    }

    void IOSimClear()
    {
        foreach (var n in _sim)
        {
            if (n.Light != null && GodotObject.IsInstanceValid(n.Light)) n.Light.QueueFree();
            if (n.Bulb != null && GodotObject.IsInstanceValid(n.Bulb)) n.Bulb.QueueFree();
        }
        SimKinClear();   // DoorControllerCheck.cs
        _sim.Clear(); _simByHost.Clear(); _simQ.Clear(); _simBcast.Clear();
        _simEvals = _simLinksMap = _simLinksPrefab = 0; _simActive = false; _simBuildId++;
        if (_ioFxRoots.Count > 0) { _ioFxRoots.Clear(); _fxForce = true; }
    }

    void SimQueue(IOSimNode n) { if (n != null && !n.Queued) { n.Queued = true; _simQ.Enqueue(n); } }

    int SimRun(int maxEvals)
    {
        int done = 0;
        while (_simQ.Count > 0 && done < maxEvals) { var n = _simQ.Dequeue(); n.Queued = false; SimEval(n); done++; }
        _simEvals += done;
        return done;
    }

    static int SimCons(IOSimNode n) => n.Kind switch
    {
        KGen or KSwitch or KTimer or KPress or KAnd or KOr or KXor or KSplit or KBranch or KBlock or KComb or KCounter or KBattery or KPad or KFuelGen or KSolar or KWind or KFlipFlop or KSlide or KWheel => 0,
        KLight => (int)IOF(n.P.F, "powerConsumption", 1),
        _ when BbIsBoombox(n) => (int)BbPower,   // BoomboxStations.cs: DeployableBoomBox.ConsumptionAmount
        _ => n.P.F != null && n.P.F.Contains("powerConsumption") ? (int)IOF(n.P.F, "powerConsumption", 1) : 1,
    };

    static int SimUsed(IOSimNode n) { int u = 0; foreach (var t in n.To) if (t.n != null) u++; return u; }

    float SimDaylight() { float d = Mathf.Sin(Mathf.Pi * (_timeOfDay - 6f) / 12f); return Mathf.Clamp(d, 0f, 1f); }

    int SimOutput(IOSimNode n, int s)
    {
        int e0 = n.In.Length > 0 ? n.In[0] : 0;
        int cons = SimCons(n);
        int cur = Math.Clamp(e0 - cons, 0, Math.Max(0, e0));
        int baseOut = cur / Math.Max(1, SimUsed(n));
        int A(int i) => i < n.In.Length ? n.In[i] : 0;
        switch (n.Kind)
        {
            case KGen: return (int)IOF(n.P.F, "electricAmount", 8f);
            case KFuelGen: return n.On ? (int)IOF(n.P.F, "outputEnergy", 35f) : 0;
            case KSolar: return (int)(IOF(n.P.F, "maximalPowerOutput", 10f) * SimDaylight());
            case KWind: return (int)(IOF(n.P.F, "maxPowerGeneration", 100f) * 0.5f);
            case KSwitch: return n.On ? cur : 0;
            case KTimer: return n.Powered && n.On ? baseOut : 0;
            case KPress: return n.On ? (n.SmallBurst ? (n.Flag3 ? Math.Max(n.PressAmount, baseOut) : 0) : baseOut) : 0;
            case KCard: return n.On ? baseOut : 0;
            case KAnd: return A(0) > 0 && A(1) > 0 ? Math.Max(A(0), A(1)) : 0;
            case KOr: return Math.Max(0, Math.Max(A(0), A(1)));
            case KXor: return A(0) > 0 && A(1) > 0 ? 0 : Math.Max(0, Math.Max(A(0), A(1)));
            case KSplit:
            {
                if (s >= n.To.Length || n.To[s].n == null) return 0;
                int used = Math.Max(1, SimUsed(n)), q = cur / used, rem = cur % used, k = 0;
                for (int i = 0; i < n.To.Length; i++) { if (n.To[i].n == null) continue; if (i == s) return k < rem ? q + 1 : q; k++; }
                return 0;
            }
            case KBranch: return s == 0 ? Math.Clamp(cur - n.Branch, 0, cur) : s == 1 ? Math.Min(cur, n.Branch) : 0;
            case KBlock: return A(1) > 0 ? 0 : baseOut;
            case KComb: return A(0) + A(1) + A(2);
            case KCounter: return n.PassMode ? cur : (n.Counter >= n.Target ? baseOut : 0);
            case KFlipFlop: return s == 0 ? (n.On ? cur : 0) : s == 1 ? (n.On ? 0 : cur) : 0;
            case KRFR: return n.On ? cur : 0;
            case KRestrict: return n.Fuse ? baseOut : 0;
            case KPad: return n.Occupied ? (n.Flag3 ? Math.Max(n.PressAmount, baseOut) : (n.Powered ? baseOut : 0)) : 0;
            case KHBHF: return Math.Min(n.Occupied ? 1 : 0, cur);
            case KLaser: return n.Occupied ? e0 : 0;
            case KDetector: return n.Occupied ? baseOut : 0;
            case KBattery: return n.Charge > 0f ? Math.Min(n.MaxOut, SimDrain(n)) : 0;
            default: return baseOut;
        }
    }

    // ElectricBattery.GetDrain: what the circuit behind output 0 wants (consumers reached through pass-through entities).
    int SimDrain(IOSimNode bat)
    {
        int sum = 0; var seen = new HashSet<IOSimNode>(); var st = new Stack<IOSimNode>();
        if (bat.To.Length > 0 && bat.To[0].n != null) st.Push(bat.To[0].n);
        while (st.Count > 0 && sum < bat.MaxOut)
        {
            var n = st.Pop(); if (!seen.Add(n) || n == bat) continue;
            sum += SimCons(n);
            if (n.Kind is KSwitch && !n.On) continue;
            if (n.Kind is KBlock && n.In.Length > 1 && n.In[1] > 0) continue;
            foreach (var t in n.To) if (t.n != null) st.Push(t.n);
        }
        return Math.Max(sum, 1);
    }

    void SimEval(IOSimNode n)
    {
        int e0 = n.In.Length > 0 ? n.In[0] : 0;
        bool wasPowered = n.Powered;
        n.Powered = n.Kind switch
        {
            KGen or KFuelGen or KSolar or KWind or KBattery or KElev => true,
            KAnd or KOr or KXor or KComb => n.In.Any(v => v > 0),
            KBlock => e0 > 0,
            _ => e0 >= SimCons(n) && e0 > 0,
        };
        if (n.Kind == KTimer && wasPowered && !n.Powered && n.On) { n.On = false; n.T1 = 0; }
        if (n.Kind == KRFR) n.On = n.Powered && _simBcast.Contains(n.Freq);
        if (n.Kind == KRFB)
        {
            bool b = n.Powered;
            if (b != n.Bcast)
            {
                n.Bcast = b;
                bool any = _sim.Any(o => o.Kind == KRFB && o.Bcast && o.Freq == n.Freq);
                if (any) _simBcast.Add(n.Freq); else _simBcast.Remove(n.Freq);
                foreach (var o in _sim) if (o.Kind == KRFR && o.Freq == n.Freq) SimQueue(o);
            }
        }
        if (n.Kind == KLight && n.On != n.Powered) { n.On = n.Powered; _simLightT = 0; }
        if (n.Kind == KDoor && n.Powered != n.LastPowered) { n.LastPowered = n.Powered; SimDoorAction(n); }
        for (int s = 0; s < n.Out.Length; s++)
        {
            if (n.P.OutType[s] != 0) { n.Out[s] = 0; continue; }   // kinetic: SimKinTick
            int v = SimOutput(n, s);
            n.Out[s] = v;
            var t = n.To[s];
            if (t.n != null) SimSetIn(t.n, t.slot, v);
        }
    }

    void SimSetIn(IOSimNode n, int slot, int v)
    {
        if (slot < 0 || slot >= n.In.Length || n.In[slot] == v) return;
        int old = n.In[slot]; n.In[slot] = v;
        switch (n.Kind)
        {
            case KSwitch: if (slot == 1 && v > 0) n.On = true; if (slot == 2 && v > 0) n.On = false; break;
            case KTimer: if (slot == 1 && v > 0 && old == 0) SimTimerPress(n, v); break;
            case KCounter:
                if (!n.PassMode && slot > 0 && v > 0)
                {
                    if (slot == 1) n.Counter++; else if (slot == 2) n.Counter = Math.Max(0, n.Counter - 1); else if (slot == 3) n.Counter = 0;
                    n.Counter = Math.Clamp(n.Counter, 0, 999);
                }
                break;
            case KFlipFlop:
                if (n.In[0] > 0)
                {
                    int set = n.In.Length > 1 ? n.In[1] : 0, reset = n.In.Length > 2 ? n.In[2] : 0, tog = n.In.Length > 3 ? n.In[3] : 0;
                    if (set > 0) n.On = true; else if (reset > 0) n.On = false; else if (slot == 3 && tog > 0 && old == 0) n.On = !n.On;
                }
                break;
        }
        SimQueue(n);
    }

    void SimTimerPress(IOSimNode n, int power)
    {
        bool powered = n.In.Length > 0 && n.In[0] > 0;
        if (!n.On && powered) { n.On = true; n.T1 = n.TimerLen; SimQueue(n); }
    }

    // DoorManipulator.DoAction: Close / Open / Toggle (powerAction 0 / 1 / 2) on the door within reach.
    void SimDoorAction(IOSimNode n)
    {
        if (!n.DoorSearched) { n.DoorSearched = true; n.Door = SimFindDoor(n); }
        var d = n.Door; if (d == null) return;
        bool isOpen = d.Open || (d.Playing && !d.Closing);
        bool want = isOpen;
        if (n.PowerAction == 1) want = n.Powered;
        else if (n.PowerAction == 0) want = !n.Powered;
        else if (n.Powered) want = !isOpen;
        if (want != isOpen && (_playMode || CircDoorsLive)) ToggleAnimDoor(d);   // CircuitSim.cs: the editor simulator opens doors too
    }

    Main.AnimDoor SimFindDoor(IOSimNode n)
    {
        if (n.Host == null || !GodotObject.IsInstanceValid(n.Host)) return null;
        var dc = DcFindDoor(n.Host.GlobalPosition, n.Root);   // DoorControllerCheck.cs: DoorManipulator.FindDoor (doors within 1 m)
        if (dc.Anim != null) { var fa = FindAnimDoor(dc.Anim); if (fa != null) return fa; }
        return null;
    }

    // PlayItemsTick: timers, sensors, batteries at 10 Hz; lights follow the camera.
    void IOSimTick(float dt)
    {
        if (!_simActive) return;
        _simTick += dt;
        if (_simTick >= 0.1)
        {
            float step = (float)_simTick; _simTick = 0;
            SimAdvance(step, _player != null ? _player.GlobalPosition : _cam.GlobalPosition);
        }
        if ((_simLightT -= dt) <= 0) { _simLightT = 0.5; SimLights(); SimFxUpdate(); }
    }

    // timers, sensors, batteries, solar: one step of 'step' seconds, then the changes settle (pl = the player for sensors)
    void SimAdvance(float step, Vector3 pl)
    {
        {
            bool solar = (_simSolarT -= step) <= 0; if (solar) _simSolarT = 5;
            foreach (var n in _sim)
            {
                switch (n.Kind)
                {
                    case KTimer: if (n.On && (n.T1 -= step) <= 0) { n.On = false; SimQueue(n); } break;
                    case KPress:
                        if (n.Flag3 && (n.T2 -= step) <= 0) { n.Flag3 = false; SimQueue(n); }
                        if (n.On && (n.T1 -= step) <= 0) { n.On = false; SimQueue(n); }
                        break;
                    case KCard:
                        if (n.T2 > 0 && (n.T2 -= step) <= 0) { n.On = true; n.T1 = n.TimerLen; SimQueue(n); }
                        else if (n.On && (n.T1 -= step) <= 0) { n.On = false; SimQueue(n); }
                        break;
                    case KPad: if (n.Flag3 && (n.T2 -= step) <= 0) { n.Flag3 = false; SimQueue(n); } goto case KDetector;
                    case KLaser: case KHBHF: case KDetector:
                    {
                        bool occ = SimOccupied(n, pl);
                        if (occ != n.Occupied)
                        {
                            n.Occupied = occ;
                            if (n.Kind == KPad && occ) { n.Flag3 = true; n.T2 = n.PressPowerTime; }
                            SimQueue(n);
                        }
                        break;
                    }
                    case KBattery:
                    {
                        float before = n.Charge;
                        n.Charge = Mathf.Clamp(n.Charge + ((n.In.Length > 0 ? n.In[0] : 0) - (n.Out.Length > 0 ? n.Out[0] : 0)) * step, 0f, n.Cap);
                        if ((before > 0) != (n.Charge > 0)) SimQueue(n);
                        break;
                    }
                    case KSolar: if (solar) SimQueue(n); break;
                }
            }
            SimKinTick(step);   // DoorControllerCheck.cs
            SimRun(Math.Max(2000, _sim.Count * 8));
        }
    }

    bool SimOccupied(IOSimNode n, Vector3 p)
    {
        if (n.Kind == KHBHF && (n.Trig == null || n.Trig.Count == 0))
            return n.Host != null && GodotObject.IsInstanceValid(n.Host) && n.Host.GlobalPosition.DistanceTo(p + Vector3.Up) <= n.Range;
        if (n.Trig == null) return n.Kind == KPad && n.Host != null && GodotObject.IsInstanceValid(n.Host) && new Vector2(p.X - n.Pos.X, p.Z - n.Pos.Z).Length() < 0.6f && Mathf.Abs(p.Y - n.Pos.Y) < 0.6f;
        var feet = p + new Vector3(0, 0.15f, 0); var mid = p + new Vector3(0, 0.9f, 0); var head = p + new Vector3(0, 1.7f, 0);
        foreach (var s in n.Trig)
            if (GodotObject.IsInstanceValid(s.Host) && (InsideSpec(s, feet, 0.1f) || InsideSpec(s, mid, 0.1f) || InsideSpec(s, head, 0.1f))) return true;
        return false;
    }

    // Powered lights near the camera get a real light (at most 16 at once — the GPU is small) and a glowing bulb.
    void SimLights()
    {
        var cp = _cam.GlobalPosition;
        var lit = _sim.Where(n => n.Kind == KLight && n.On && n.Host != null && GodotObject.IsInstanceValid(n.Host) && n.Host.IsInsideTree())
            .Select(n => (n, d: n.Host.GlobalPosition.DistanceTo(cp))).Where(x => x.d < 80f).OrderBy(x => x.d).Take(16).Select(x => x.n).ToHashSet();
        foreach (var n in _sim)
        {
            if (n.Kind != KLight) continue;
            bool want = lit.Contains(n);
            if (!want) { if (n.Light != null && GodotObject.IsInstanceValid(n.Light)) n.Light.Visible = false; if (n.Bulb != null && GodotObject.IsInstanceValid(n.Bulb)) n.Bulb.Visible = n.On; continue; }
            if (!n.LightPosSet) { n.LightPos = SimBulbPos(n); n.LightPosSet = true; }
            bool siren = n.Cls is "SirenLight" or "FlasherLight" or "StrobeLight";
            var col = siren ? new Color(1f, 0.45f, 0.1f) : n.Cls == "NeonSign" ? new Color(1f, 0.3f, 0.8f) : new Color(1f, 0.86f, 0.62f);
            if (n.Light == null || !GodotObject.IsInstanceValid(n.Light))
            {
                n.Light = new OmniLight3D { Name = "IOSimLight", LightColor = col, LightEnergy = siren ? 2.5f : 1.6f, OmniRange = siren ? 9f : 7f, ShadowEnabled = false };
                (_playRoot ?? (Node)world).AddChild(n.Light);
            }
            n.Light.GlobalPosition = n.LightPos + (n.Host.GlobalTransform.Basis.Y.Normalized() * -0.15f);
            n.Light.Visible = true;
            if (n.Bulb == null || !GodotObject.IsInstanceValid(n.Bulb))
            {
                var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = col * 1.4f, EmissionEnabled = true, Emission = col, EmissionEnergyMultiplier = 3f };
                n.Bulb = new MeshInstance3D { Name = "IOSimBulb", Mesh = new SphereMesh { Radius = 0.07f, Height = 0.14f, RadialSegments = 10, Rings = 5 }, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
                (_playRoot ?? (Node)world).AddChild(n.Bulb);
            }
            n.Bulb.GlobalPosition = n.LightPos; n.Bulb.Visible = true;
        }
    }

    static Vector3 SimBulbPos(IOSimNode n)
    {
        bool any = false; Aabb box = default;
        foreach (var mi in n.Host.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Prepend(n.Host as MeshInstance3D))
        {
            if (mi == null || !mi.IsVisibleInTree() || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly) continue;
            var b = mi.GlobalTransform * mi.GetAabb(); box = any ? box.Merge(b) : b; any = true;
        }
        if (!any || box.Size.Length() > 6f) return n.Host.GlobalPosition + Vector3.Up * 0.3f;
        return box.GetCenter();
    }

    // ---- player use (E) and hover text ----
    IOSimNode SimNodeFor(Node from)
    {
        for (Node q = from; q != null && q != world; q = q.GetParent())
            if (q is Node3D q3 && _simByHost.TryGetValue(q3, out var n)) return n;
        return null;
    }

    // IO entity nearest to the view ray (within 'reach' m, 0.4 m off the ray) — for prefabs whose colliders are not blocking.
    IOSimNode SimNodeOnRay(Vector3 from, Vector3 dir, float reach)
    {
        IOSimNode best = null; float bd = reach;
        foreach (var n in _sim)
        {
            if (n.Host == null || !GodotObject.IsInstanceValid(n.Host) || !n.Host.IsInsideTree()) continue;
            var c = n.LightPosSet ? n.LightPos : n.Host.GlobalPosition;
            if (c.DistanceSquaredTo(from) > (reach + 2) * (reach + 2)) continue;
            if (!n.LightPosSet) { n.LightPos = SimBulbPos(n); n.LightPosSet = true; c = n.LightPos; }
            var to = c - from; float along = to.Dot(dir);
            float score = along + (SimInteractive(n) ? 0f : 0.5f);   // a card reader beats the door controller behind it
            if (along <= 0 || along >= reach || score >= bd || (to - dir * along).Length() > 0.4f) continue;
            bd = score; best = n;
        }
        return best;
    }

    static bool SimInteractive(IOSimNode n) => n.Kind is KSwitch or KTimer or KPress or KCard or KRestrict or KFuelGen or KCounter or KWheel;

    static string SimNice(IOSimNode n)
    {
        string c = n.Cls switch { "ElectricSwitch" => "Switch", "ItemBasedFlowRestrictor" => "Fuse box", "ElectricGenerator" => "Generator", "ElectricalBranch" => "Branch", "ElectricalBlocker" => "Blocker",
            "ElectricalCombiner" => "Combiner", "PowerCounter" => "Counter", "ElectricBattery" => "Battery", "DoorManipulator" or "CustomDoorManipulator" => "Door controller", "ElectricalDFlipFlop" => "Memory cell",
            "WheelSwitch" => "Wheel switch", "SlidingProgressDoor" => "Blast door", "FuseBox" => "Fuse box", _ => n.Cls };
        return System.Text.RegularExpressions.Regex.Replace(c, "(?<=[a-z])(?=[A-Z])", " ");
    }

    string SimDescribe(IOSimNode n)
    {
        var sb = new System.Text.StringBuilder(SimNice(n));
        string state = n.Kind switch
        {
            KSwitch => n.On ? "ON" : "OFF",
            KTimer => n.On ? $"running {n.T1:F0}s" : "idle",
            KPress => n.On ? "pressed" : "",
            KCard => n.On ? "access granted" : n.T2 > 0 ? "checking…" : $"{(n.Access == 1 ? "green" : n.Access == 2 ? "blue" : "red")} card",
            KCounter => $"{n.Counter} / {n.Target}{(n.PassMode ? " (passthrough)" : "")}",
            KBattery => $"{100f * n.Charge / Mathf.Max(1f, n.Cap):F0}% charged",
            KRestrict => n.Fuse ? "fuse in" : "no fuse",
            KLight => n.On ? "lit" : "off",
            KDoor => n.Door != null ? (n.Door.Open || (n.Door.Playing && !n.Door.Closing) ? "door open" : "door closed") : "",
            KRFB or KRFR => $"{n.Freq} MHz{(n.On || n.Bcast ? " active" : "")}",
            KFuelGen => n.On ? "running" : "off",
            KPad or KHBHF or KLaser or KDetector => n.Occupied ? "triggered" : "clear",
            KFlipFlop => n.On ? "set" : "reset",
            KWheel or KSlide => SimKinState(n),
            _ => BbSimState(n),   // BoomboxStations.cs: boombox / speaker state
        };
        if (state.Length > 0) sb.Append(" — ").Append(state);
        if (n.Kind is not (KWheel or KSlide)) sb.Append(n.Powered || n.Kind is KGen or KSolar or KWind or KFuelGen ? "  ⚡ powered" : "  no power");
        if (n.In.Length > 0) sb.Append("\nin: ").Append(string.Join("  ", n.In.Select((v, i) => $"{n.P.InName[i]} {v}")));
        if (n.Out.Length > 0) sb.Append("\nout: ").Append(string.Join("  ", n.Out.Select((v, i) => (v, i)).Where(x => n.To[x.i].n != null || x.i == 0).Select(x => $"{n.P.OutName[x.i]} {x.v}")));
        string use = n.Kind switch
        {
            KSwitch => n.On ? "E: turn off" : "E: turn on", KTimer => "E: start timer", KPress => "E: press button", KCard => "E: swipe card",
            KRestrict => n.Fuse ? "E: remove fuse" : "E: insert fuse", KFuelGen => n.On ? "E: turn off" : "E: turn on", KWheel => "Hold E: turn wheel",
            KSlide => SimKinUseHint(n), KElev => "E: call the elevator", _ => BbSimUseHint(n),   // BoomboxStations.cs
        };
        if (use.Length > 0) sb.Append("\n[").Append(use).Append(']');
        return sb.ToString();
    }

    string SimUse(IOSimNode n)
    {
        string msg;
        switch (n.Kind)
        {
            case KSwitch: n.On = !n.On; msg = $"switch {(n.On ? "ON" : "OFF")}"; break;
            case KTimer: if (n.In.Length > 0 && n.In[0] > 0) { if (!n.On) { n.On = true; n.T1 = n.TimerLen; } msg = $"timer running ({n.TimerLen:F0} s)"; } else msg = "timer has no power"; break;
            case KPress: if (!n.On) { n.On = true; n.Flag3 = true; n.T1 = n.TimerLen; n.T2 = n.PressPowerTime; } msg = "button pressed"; break;
            case KCard:
                if (!n.Powered) msg = "the card reader has no power";
                else if (n.On || n.T2 > 0) msg = "card reader busy";
                else { n.T2 = 0.5f; msg = $"swiped a {(n.Access == 1 ? "green" : n.Access == 2 ? "blue" : "red")} keycard — access granted"; }
                break;
            case KRestrict: n.Fuse = !n.Fuse; msg = n.Fuse ? "fuse inserted" : "fuse removed"; break;
            case KFuelGen: n.On = !n.On; msg = $"generator {(n.On ? "started" : "stopped")}"; break;
            case KCounter: msg = $"counter {n.Counter} / {n.Target}"; break;
            case KWheel: case KSlide: msg = SimKinUse(n); if (msg == null) return null; break;
            case KElev: msg = ElevCallAt(n.Host); break;   // ElevatorPlay.cs
            default: msg = BbSimUse(n); if (msg == null) return null; break;   // BoomboxStations.cs: E plays / stops a boombox
        }
        SimQueue(n);
        if (n.Kind == KPress) TpDoorOpened(n.Host, null);   // TeleportDoors.cs: a linked button teleports the player
        SimRun(Math.Max(2000, _sim.Count * 8));
        _simLightT = 0;
        _simLastMsg = msg;
        GD.Print($"[iosim] {SimNice(n)}: {msg}");
        return msg;
    }

}
