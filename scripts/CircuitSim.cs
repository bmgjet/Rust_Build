using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Circuit Simulator (Tools ▸ Entities ▸ Circuit Simulator, or Simulate… in the IO panel): step through an IO circuit one
// connection at a time on the same server rules as play mode (IOSim.cs).
//   • Forward: from the entity to what its outputs feed; Backward: from the entity to what feeds its inputs (a light back
//     to the splitter, the switch, the battery). RF broadcasters and receivers on one frequency link without a wire.
//   • Several connections (splitter, branch, gates): pick one. Each such entity is a fork: Back to fork returns to the
//     latest one in one go, with the paths already tried ticked, so another path is one click.
//   • Use presses the button / flips the switch / swipes the card / pulls the fuse with the server's logic; the circuit
//     settles, everything that changed is listed and the path follows the signal from there. Wait advances timers.
//   • Power: each step shows the power arriving, what the entity uses and what it passes on, from the sources feeding it
//     (test generators: unlimited; solar by daylight, batteries by their output limit and charge, fuel generators when on),
//     so a long run of lights on a small solar panel shows where the power runs out. Why a path stops is said in words
//     (switch off, blocker blocked, not enough power, AND gate missing an input, no fuse, …).
//   • Every IO entity, monument IO included, in the editor and in play mode. What the circuit runs plays as it is
//     triggered: lights light, door controllers open their doors, effects and sounds of powered entities (sirens,
//     alarms, igniters, sprinklers, running generators …) play. Editor: nothing is saved; doors go back on close.
public partial class Main
{
    sealed class CircStep { public IOSimNode N; public int FromSlot = -1, ToSlot = -1; public bool Back, Wireless; }
    sealed class CircFork { public int Index; public readonly HashSet<int> Tried = new(); }

    PanelContainer _circPanel; Control _circWin;
    Label _circHead, _circNode, _circPower, _circWhy, _circSupply, _circChangedLbl;
    VBoxContainer _circOpts, _circChanged;
    ItemList _circPathList;
    OptionButton _circDir, _circStart;
    Button _circUse, _circWait, _circBackFork, _circUndo, _circNext;
    CheckBox _circFollowCam;
    readonly List<CircStep> _circPath = new();
    readonly List<CircFork> _circForks = new();
    readonly List<IOSimNode> _circStartList = new();
    readonly Dictionary<IOSimNode, string> _circChange = new();
    Dictionary<IOSimNode, double[]> _circBIn = new(), _circBOut = new();
    int _circBuildSeen = -1, _circWireStamp;
    bool _circOwnGraph;   // the editor graph was built for the simulator
    Node3D _circViz; MeshInstance3D _circLines; ImmediateMesh _circMesh; Label3D _circTag; MeshInstance3D _circDot;
    const double CircInf = double.PositiveInfinity;

    public void ToggleCircuitSim()
    {
        if (_circWin != null && _circPanel.Visible) { _circPanel.Visible = false; CircClose(); return; }
        CircOpen(true);
    }

    // opened from the IO panel / menu: start at the selected IO entity (play mode: the one under the crosshair)
    void CircOpen(bool startHere)
    {
        if (_circWin == null) CircBuildWindow();
        _circPanel.Visible = true; _circPanel.MoveToFront();
        CircEnsureGraph(true);
        if (startHere) CircStartHere(); else CircRefresh();
    }

    void CircClose()
    {
        _circPath.Clear(); _circForks.Clear(); _circChange.Clear();
        if (_circViz != null && GodotObject.IsInstanceValid(_circViz)) _circViz.QueueFree();
        _circViz = null; _circLines = null; _circTag = null; _circDot = null;
        if (_circOwnGraph && !_playMode)
        {   // doors the simulator opened go back to their saved pose; lights, effects and sounds stop with the graph
            foreach (var kv in _doorClosed) if (GodotObject.IsInstanceValid(kv.Key)) kv.Key.Transform = kv.Value;
            _doorClosed.Clear(); _animActive.Clear();
            foreach (var d in _animDoors.Values) { d.Open = false; d.Playing = false; d.Closing = false; }
            IOSimClear();
        }
        _circOwnGraph = false; _circBuildSeen = -1;
    }

    int CircWireStamp() { int h = _io.Count; foreach (var r in _io) { h = h * 31 + r.outputs.Count(c => c != null); if (r.Inst != null) h = h * 7 + (IOInTree(r.Inst) ? 1 : 0); } return h; }

    // the graph to walk: play mode's own; in the editor one built from the map's IO records (again after wiring edits)
    void CircEnsureGraph(bool force = false)
    {
        if (_playMode) { if (_circBuildSeen != _simBuildId) { _circOwnGraph = false; CircGraphChanged(); } return; }
        int stamp = CircWireStamp();
        if (force && !_circOwnGraph || !_simActive || stamp != _circWireStamp || _circBuildSeen != _simBuildId)
        {
            var keep = _circPath.Select(s => s.N.Rec).ToList();
            IOSimBuildEditor(); _circOwnGraph = true; _circWireStamp = stamp;
            CircGraphChanged(keep);
        }
    }

    void CircGraphChanged(List<int> keepRecs = null)
    {
        _circBuildSeen = _simBuildId;
        _circForks.Clear(); _circChange.Clear();
        IOSimNode first = keepRecs != null && keepRecs.Count > 0 && keepRecs[0] >= 0 ? _sim.FirstOrDefault(n => n.Rec == keepRecs[0]) : null;
        _circPath.Clear();
        if (first != null) _circPath.Add(new CircStep { N = first, Back = CircBack });
        CircBudget(); CircFillStart();
    }

    bool CircBack => _circDir != null && _circDir.Selected == 1;
    IOSimNode CircCur => _circPath.Count > 0 ? _circPath[^1].N : null;

    void CircStartHere()
    {
        IOSimNode n = null;
        if (_playMode) n = PiTargetAt(4f).Io;
        else { int r = IOSelected; if (r >= 0) n = _sim.FirstOrDefault(q => q.Rec == r); }
        if (n == null && _circStartList.Count > 0) n = _circStartList[0];
        CircStartAt(n);
    }

    void CircStartAt(IOSimNode n)
    {
        _circPath.Clear(); _circForks.Clear();
        if (n != null) _circPath.Add(new CircStep { N = n, Back = CircBack });
        CircRefresh(true);
    }

    // ---------------------------------------------------------------- stepping
    // connections out of a node in the walking direction: (slot on this node, node, slot on that node, wireless)
    List<(int slot, IOSimNode n, int other, bool rf)> CircLinks(IOSimNode n, bool back)
    {
        var l = new List<(int, IOSimNode, int, bool)>();
        if (n == null) return l;
        if (!back) { for (int s = 0; s < n.To.Length; s++) if (n.To[s].n != null) l.Add((s, n.To[s].n, n.To[s].slot, false)); }
        else for (int s = 0; s < n.From.Length; s++) if (n.From[s].n != null) l.Add((s, n.From[s].n, n.From[s].slot, false));
        if (!back && n.Kind == KRFB) foreach (var o in _sim) if (o.Kind == KRFR && o.Freq == n.Freq) l.Add((-1, o, -1, true));
        if (back && n.Kind == KRFR) foreach (var o in _sim) if (o.Kind == KRFB && o.Freq == n.Freq) l.Add((-1, o, -1, true));
        return l;
    }

    void CircGo(int slot, IOSimNode to, int other, bool rf)
    {
        var cur = CircCur; if (cur == null || to == null) return;
        bool back = CircBack;
        if (CircLinks(cur, back).Count > 1)
        {
            int idx = _circPath.Count - 1;
            var f = _circForks.LastOrDefault(x => x.Index == idx);
            if (f == null) { f = new CircFork { Index = idx }; _circForks.Add(f); }
            f.Tried.Add(rf ? 100000 + _sim.IndexOf(to) : slot);
        }
        _circPath.Add(new CircStep { N = to, FromSlot = back ? other : slot, ToSlot = back ? slot : other, Back = back, Wireless = rf });
        CircRefresh(true);
    }

    void CircBackToFork()
    {
        if (_circForks.Count == 0) return;
        var f = _circForks[^1];
        if (_circPath.Count - 1 == f.Index)
        {   // already at this fork: every path tried → the one before
            var links = CircLinks(_circPath[f.Index].N, CircBack);
            if (links.All(k => f.Tried.Contains(k.rf ? 100000 + _sim.IndexOf(k.n) : k.slot)) && _circForks.Count > 1) { _circForks.RemoveAt(_circForks.Count - 1); f = _circForks[^1]; }
        }
        _circPath.RemoveRange(f.Index + 1, _circPath.Count - f.Index - 1);
        CircRefresh(true);
    }

    void CircUndo()
    {
        if (_circPath.Count <= 1) return;
        _circPath.RemoveAt(_circPath.Count - 1);
        _circForks.RemoveAll(f => f.Index >= _circPath.Count);
        CircRefresh(true);
    }

    void CircJumpTo(int i)
    {
        if (i < 0 || i >= _circPath.Count - 1) return;
        _circPath.RemoveRange(i + 1, _circPath.Count - i - 1);
        _circForks.RemoveAll(f => f.Index > i);
        CircRefresh(true);
    }

    // ---------------------------------------------------------------- actions (server logic)
    (int[] i, int[] o, bool on, bool pw, bool occ, int cnt, bool fuse, float ch) CircSnap(IOSimNode n) => ((int[])n.In.Clone(), (int[])n.Out.Clone(), n.On, n.Powered, n.Occupied, n.Counter, n.Fuse, n.Charge);

    void CircAct(Func<string> act, string what)
    {
        var before = _sim.ToDictionary(n => n, CircSnap);
        string msg = act();
        _circChange.Clear();
        foreach (var n in _sim)
        {
            if (!before.TryGetValue(n, out var b)) continue;
            var parts = new List<string>();
            if (b.on != n.On) parts.Add(n.On ? "on" : "off");
            if (b.pw != n.Powered && n.Kind is not (KGen or KSolar or KWind or KFuelGen or KBattery)) parts.Add(n.Powered ? "powered" : "lost power");
            for (int s = 0; s < n.In.Length; s++) if (b.i[s] != n.In[s]) parts.Add($"{n.P.InName[s]} {b.i[s]}→{n.In[s]}");
            for (int s = 0; s < n.Out.Length; s++) if (b.o[s] != n.Out[s] && n.To[s].n != null) parts.Add($"{n.P.OutName[s]} {b.o[s]}→{n.Out[s]}");
            if (b.cnt != n.Counter) parts.Add($"count {n.Counter}");
            if (b.fuse != n.Fuse) parts.Add(n.Fuse ? "fuse in" : "fuse out");
            if (b.occ != n.Occupied) parts.Add(n.Occupied ? "triggered" : "clear");
            if (parts.Count > 0) _circChange[n] = string.Join(", ", parts);
        }
        _circChangedLbl.Text = $"{what}: {msg ?? "nothing happened"} — {_circChange.Count} entit{(_circChange.Count == 1 ? "y" : "ies")} changed";
        CircRefresh(true);
    }

    void CircUse()
    {
        var n = CircCur; if (n == null) return;
        // the signal is followed forwards from the entity used
        _circDir.Selected = 0; _circPath.Clear(); _circForks.Clear(); _circPath.Add(new CircStep { N = n });
        CircAct(() => SimUse(n), SimNice(n));
    }

    void CircWait(float sec)
    {
        var far = new Vector3(1e7f, 1e7f, 1e7f);   // editor: no player in the sensors
        var pl = _playMode && _player != null ? _player.GlobalPosition : far;
        CircAct(() => { for (float t = 0; t < sec - 0.001f; t += 0.1f) SimAdvance(0.1f, pl); return $"{sec:0.#} s later"; }, "Wait");
    }

    // ---------------------------------------------------------------- power budget (test generators unlimited)
    void CircBudget()
    {
        _circBIn = _sim.ToDictionary(n => n, n => new double[n.In.Length]);
        _circBOut = _sim.ToDictionary(n => n, n => new double[n.Out.Length]);
        for (int pass = 0; pass < 80; pass++)
        {
            bool changed = false;
            foreach (var n in _sim)
            {
                var bi = _circBIn[n]; var bo = _circBOut[n];
                for (int s = 0; s < n.Out.Length; s++)
                {
                    double v = n.P.OutType[s] != 0 ? 0 : CircOut(n, s, bi);
                    if (v != bo[s]) { bo[s] = v; changed = true; }
                    var t = n.To[s];
                    if (t.n != null && t.slot < _circBIn[t.n].Length && _circBIn[t.n][t.slot] != v) { _circBIn[t.n][t.slot] = v; changed = true; }
                }
            }
            if (!changed) break;
        }
    }

    static double CircFloor(double v) => double.IsInfinity(v) ? v : Math.Floor(v);

    // SimOutput on doubles: the same rules, an unlimited source stays unlimited down the line
    double CircOut(IOSimNode n, int s, double[] bin)
    {
        double A(int i) => i < bin.Length ? bin[i] : 0;
        double e0 = A(0), cons = SimCons(n), cur = Math.Max(0, e0 - cons);
        int used = Math.Max(1, SimUsed(n));
        double baseOut = CircFloor(cur / used);
        bool powered = e0 > 0 && e0 >= cons;
        switch (n.Kind)
        {
            case KGen: return CircInf;
            case KFuelGen: return n.On ? IOF(n.P.F, "outputEnergy", 35f) : 0;
            case KSolar: return Math.Floor(IOF(n.P.F, "maximalPowerOutput", 10f) * SimDaylight());
            case KWind: return Math.Floor(IOF(n.P.F, "maxPowerGeneration", 100f) * 0.5f);
            case KBattery: return n.Charge > 0f ? Math.Min(n.MaxOut, SimDrain(n)) : 0;
            case KSwitch: return n.On ? cur : 0;
            case KTimer: return powered && n.On ? baseOut : 0;
            case KPress: return n.On ? (n.SmallBurst ? (n.Flag3 ? Math.Max(n.PressAmount, baseOut) : 0) : baseOut) : 0;
            case KCard: return n.On ? baseOut : 0;
            case KAnd: return A(0) > 0 && A(1) > 0 ? Math.Max(A(0), A(1)) : 0;
            case KOr: return Math.Max(A(0), A(1));
            case KXor: return A(0) > 0 && A(1) > 0 ? 0 : Math.Max(A(0), A(1));
            case KSplit:
            {
                if (s >= n.To.Length || n.To[s].n == null) return 0;
                if (double.IsInfinity(cur)) return cur;
                int q = (int)cur / used, rem = (int)cur % used, k = 0;
                for (int i = 0; i < n.To.Length; i++) { if (n.To[i].n == null) continue; if (i == s) return k < rem ? q + 1 : q; k++; }
                return 0;
            }
            case KBranch: return s == 0 ? Math.Max(0, cur - n.Branch) : s == 1 ? Math.Min(cur, n.Branch) : 0;
            case KBlock: return A(1) > 0 ? 0 : baseOut;
            case KComb: return A(0) + A(1) + A(2);
            case KCounter: return n.PassMode ? cur : (n.Counter >= n.Target ? baseOut : 0);
            case KFlipFlop: return s == 0 ? (n.On ? cur : 0) : s == 1 ? (n.On ? 0 : cur) : 0;
            case KRFR: return n.On ? cur : 0;
            case KRestrict: return n.Fuse ? baseOut : 0;
            case KPad: return n.Occupied ? (n.Flag3 ? Math.Max(n.PressAmount, baseOut) : (powered ? baseOut : 0)) : 0;
            case KHBHF: return Math.Min(n.Occupied ? 1 : 0, cur);
            case KLaser: return n.Occupied ? e0 : 0;
            case KDetector: return n.Occupied ? baseOut : 0;
            default: return baseOut;
        }
    }

    static string CircP(double v) => double.IsInfinity(v) ? "unlimited" : v.ToString("0");

    // why nothing (or too little) comes out of this entity, in words; null = it passes power on
    string CircWhyStops(IOSimNode n)
    {
        var bi = _circBIn.TryGetValue(n, out var x) ? x : new double[n.In.Length];
        double e0 = bi.Length > 0 ? bi[0] : 0; int cons = SimCons(n);
        bool src = n.Kind is KGen or KFuelGen or KSolar or KWind or KBattery;
        bool gate = n.Kind is KAnd or KOr or KXor or KComb;
        if (!src && !gate && n.In.Length > 0 && e0 <= 0) return n.From.Length > 0 && n.From[0].n == null ? "nothing is wired to its power input" : "no power arrives";
        if (!src && !gate && e0 > 0 && e0 < cons) return $"not enough power: needs {cons}, gets {CircP(e0)}";
        bool anyOut = _circBOut.TryGetValue(n, out var bo) && bo.Any(v => v > 0);
        if (anyOut || n.Out.Length == 0) return null;
        return n.Kind switch
        {
            KSwitch => "the switch is OFF",
            KTimer => "the timer is not running (press it or power its toggle input)",
            KPress => "the button is not pressed",
            KCard => "no card swiped",
            KAnd => bi.Length > 1 && (bi[0] > 0) != (bi[1] > 0) ? $"AND gate: only input {(bi[0] > 0 ? 2 : 1)} is missing" : "AND gate: neither input has power",
            KOr or KComb => "no input has power",
            KXor => bi.Length > 1 && bi[0] > 0 && bi[1] > 0 ? "XOR gate: both inputs have power" : "no input has power",
            KBlock => "the blocker is blocking (power on its block input)",
            KCounter => $"counter at {n.Counter} of {n.Target}",
            KFlipFlop => "memory cell output follows its set / reset state",
            KRFR => "no broadcaster on " + n.Freq + " MHz is on",
            KRestrict => "no fuse in the fuse box",
            KFuelGen => "the generator is off",
            KSolar => "no daylight on the solar panel",
            KBattery => "the battery is empty",
            KPad or KHBHF or KLaser or KDetector => "the sensor is not triggered",
            KBranch => "the branch passes nothing on",
            _ => SimCons(n) > 0 && e0 - cons <= 0 ? "it uses all the power it gets" : null,
        };
    }

    // the sources feeding a node (backwards over wires and RF) and the circuit they drive
    string CircSupply(IOSimNode n)
    {
        var srcs = new List<IOSimNode>(); var seen = new HashSet<IOSimNode>(); var st = new Stack<IOSimNode>(); st.Push(n);
        while (st.Count > 0)
        {
            var q = st.Pop(); if (!seen.Add(q)) continue;
            if (q.Kind is KGen or KFuelGen or KSolar or KWind or KBattery) srcs.Add(q);
            foreach (var l in CircLinks(q, true)) st.Push(l.n);
            if (q.Kind == KBattery && q != n) continue;
        }
        if (srcs.Count == 0) return n.Kind is KGen or KFuelGen or KSolar or KWind or KBattery ? "" : "Fed by: no power source reaches this entity";
        var sb = new System.Text.StringBuilder("Fed by: ");
        sb.Append(string.Join(", ", srcs.Take(4).Select(s => s.Kind switch
        {
            KGen => "test generator (unlimited)",
            KSolar => $"solar panel {CircP(CircOut(s, 0, new double[0]))} of {IOF(s.P.F, "maximalPowerOutput", 10f):0} (daylight)",
            KBattery => $"battery {100f * s.Charge / Mathf.Max(1f, s.Cap):0}% (up to {s.MaxOut} out)",
            KFuelGen => $"fuel generator {(s.On ? "running" : "OFF")} ({IOF(s.P.F, "outputEnergy", 35f):0})",
            _ => $"{SimNice(s)} {CircP(CircOut(s, 0, new double[0]))}",
        })));
        if (srcs.Count > 4) sb.Append($" and {srcs.Count - 4} more");
        // supply vs what the circuit behind them uses
        bool inf = srcs.Any(s => s.Kind == KGen);
        double supply = srcs.Sum(s => s.Out.Length > 0 && _circBOut.TryGetValue(s, out var so) ? so.Where(v => !double.IsInfinity(v)).Sum() : 0);
        int want = 0, got = 0; var seen2 = new HashSet<IOSimNode>(); var st2 = new Stack<IOSimNode>(srcs);
        while (st2.Count > 0)
        {
            var q = st2.Pop(); if (!seen2.Add(q)) continue;
            int c = SimCons(q);
            if (c > 0 && q.Kind is not (KGen or KFuelGen or KSolar or KWind or KBattery))
            {
                want += c;
                if (_circBIn.TryGetValue(q, out var qi) && qi.Length > 0 && qi[0] >= c) got += c;
            }
            foreach (var l in CircLinks(q, false)) st2.Push(l.n);
        }
        sb.Append(inf ? $"\nCircuit: unlimited supply · {got} used now, {want} if everything were on"
                      : $"\nCircuit: supply {supply:0} · {got} used now, {want} if everything were on · {(supply - got >= 0 ? $"{supply - got:0} left" : $"{got - supply:0} short")}");
        if (!inf && want > supply) sb.Append($"\n⚠ the sources cannot run everything at once ({want - supply:0} short)");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- window
    void CircBuildWindow()
    {
        _circPanel = new PanelContainer { Name = "CircuitSim", CustomMinimumSize = new Vector2(470, 600), Visible = false };
        var vs = GetViewport().GetVisibleRect().Size;
        _circPanel.Position = new Vector2(Mathf.Max(0, vs.X - 520), 90);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(470, 600), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var v = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; v.AddThemeConstantOverride("separation", 6);
        Label L(string t = "", float a = 1f) { var l = new Label { Text = t, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0) }; if (a < 1f) l.Modulate = new Color(1, 1, 1, a); return l; }
        Button B(string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; return b; }

        _circHead = L("", 0.75f); v.AddChild(_circHead);
        var r1 = new HBoxContainer(); r1.AddThemeConstantOverride("separation", 6);
        r1.AddChild(B("Start Here", "Start at the selected IO entity (play mode: the one under the crosshair)", CircStartHere));
        _circStart = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "Start at a source, switch, button or other entity (nearest first)", FitToLongestItem = false, ClipText = true, CustomMinimumSize = new Vector2(180, 0) };
        _circStart.ItemSelected += i => { if (i > 0 && i - 1 < _circStartList.Count) CircStartAt(_circStartList[(int)i - 1]); _circStart.Selected = 0; };
        r1.AddChild(_circStart);
        _circDir = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Forward: follow outputs to what they power. Backward: follow inputs back to where the power comes from." };
        _circDir.AddItem("Forward ▸"); _circDir.AddItem("◂ Backward");
        _circDir.ItemSelected += _ => { var c = CircCur; _circForks.Clear(); _circPath.Clear(); if (c != null) _circPath.Add(new CircStep { N = c, Back = CircBack }); CircRefresh(true); };
        r1.AddChild(_circDir);
        v.AddChild(r1);
        v.AddChild(new HSeparator());

        _circNode = L(); _circNode.AddThemeFontSizeOverride("font_size", 15); _circNode.AddThemeColorOverride("font_color", new Color(1f, 0.9f, 0.55f)); v.AddChild(_circNode);
        _circPower = L(); v.AddChild(_circPower);
        _circWhy = L(); _circWhy.AddThemeColorOverride("font_color", new Color(1f, 0.55f, 0.45f)); v.AddChild(_circWhy);
        _circSupply = L("", 0.85f); v.AddChild(_circSupply);
        var r2 = new HBoxContainer(); r2.AddThemeConstantOverride("separation", 6);
        r2.AddChild(_circUse = B("Use", "Use this entity the way a player would (server logic): press, flip, swipe, insert / remove the fuse, start / stop", CircUse));
        r2.AddChild(_circWait = B("Wait 1 s", "Let one second pass: timers, buttons and card readers run out, batteries charge / drain", () => CircWait(1f)));
        r2.AddChild(B("Wait 10 s", "Let ten seconds pass", () => CircWait(10f)));
        v.AddChild(r2);
        v.AddChild(new HSeparator());

        v.AddChild(L("Next connection:", 0.75f));
        _circOpts = new VBoxContainer(); _circOpts.AddThemeConstantOverride("separation", 3); v.AddChild(_circOpts);
        var r3 = new HBoxContainer(); r3.AddThemeConstantOverride("separation", 6);
        r3.AddChild(_circNext = B("Next ▸", "Follow the only connection (or the first path not tried yet)", CircNextAuto));
        r3.AddChild(_circBackFork = B("⤺ Back to Fork", "Go back to the last splitter / branch / gate in one go to try another path", CircBackToFork));
        r3.AddChild(_circUndo = B("Step Back", "Undo the last step", CircUndo));
        v.AddChild(r3);
        _circFollowCam = new CheckBox { Text = "Move the camera to each step", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None };
        v.AddChild(_circFollowCam);
        v.AddChild(new HSeparator());

        v.AddChild(L("Path (click a step to go back to it):", 0.75f));
        _circPathList = new ItemList { CustomMinimumSize = new Vector2(440, 170), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _circPathList.ItemClicked += (i, _, _) => CircJumpTo((int)i);
        v.AddChild(_circPathList);
        _circChangedLbl = L("", 0.75f); v.AddChild(_circChangedLbl);
        _circChanged = new VBoxContainer(); _circChanged.AddThemeConstantOverride("separation", 2); v.AddChild(_circChanged);

        scroll.AddChild(v); _circPanel.AddChild(scroll);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_circPanel);
        _circWin = MakeFloating(_circPanel, "Circuit Simulator", 470, 640);
        _circPanel.VisibilityChanged += () => { if (!_circPanel.Visible) CircClose(); };
    }

    void CircNextAuto()
    {
        var cur = CircCur; if (cur == null) return;
        var links = CircLinks(cur, CircBack);
        if (links.Count == 0) return;
        var f = _circForks.LastOrDefault(x => x.Index == _circPath.Count - 1);
        var pick = links.FirstOrDefault(k => f == null || !f.Tried.Contains(k.rf ? 100000 + _sim.IndexOf(k.n) : k.slot));
        if (pick.n == null) pick = links[0];
        CircGo(pick.slot, pick.n, pick.other, pick.rf);
    }

    string CircName(IOSimNode n)
    {
        string nm = SimNice(n);
        if (n.Rec >= 0) nm += $" #{n.Rec}";
        else if (n.Root != null && GodotObject.IsInstanceValid(n.Root)) nm += $" ({System.Text.RegularExpressions.Regex.Replace(n.Root.Name.ToString(), @"[_\d]+$", "")})";
        return nm;
    }

    string CircStateText(IOSimNode n)
    {
        string d = SimDescribe(n).Split('\n')[0];
        int cut = d.IndexOf("  ⚡", StringComparison.Ordinal); if (cut < 0) cut = d.IndexOf("  no power", StringComparison.Ordinal);
        if (cut >= 0) d = d[..cut];
        int dash = d.IndexOf(" — ", StringComparison.Ordinal);
        return dash >= 0 ? d[(dash + 3)..] : "";
    }

    void CircFillStart()
    {
        if (_circStart == null) return;
        _circStartList.Clear();
        var cp = _cam != null ? _cam.GlobalPosition : Vector3.Zero;
        _circStartList.AddRange(_sim.Where(n => n.Host != null && GodotObject.IsInstanceValid(n.Host) && n.Host.IsInsideTree())
            .OrderBy(n => n.Kind is KGen or KFuelGen or KSolar or KWind or KBattery || SimInteractive(n) ? 0 : 1).ThenBy(n => n.Pos.DistanceSquaredTo(cp)).Take(80));
        _circStart.Clear(); _circStart.AddItem($"Start at… ({_sim.Count} entities)");
        foreach (var n in _circStartList) _circStart.AddItem($"{CircName(n)}  {n.Pos.DistanceTo(cp):0} m");
        _circStart.Selected = 0;
    }

    void CircRefresh(bool moved = false)
    {
        if (_circPanel == null || !_circPanel.Visible) return;
        CircBudget();
        _circHead.Text = (_playMode ? "Play mode: every IO entity, monuments included, live." : "Editor: every IO entity, monuments included. Lights, doors, effects and sounds play; nothing on the map is saved.")
                       + $"  {_sim.Count} entities.";
        var n = CircCur;
        foreach (var c in _circOpts.GetChildren()) c.QueueFree();
        foreach (var c in _circChanged.GetChildren()) c.QueueFree();
        _circPathList.Clear();
        if (n == null)
        {
            _circNode.Text = _sim.Count == 0 ? "No IO entities on this map." : "Pick where to start: select an IO entity and press Start Here, or choose one from the list.";
            _circPower.Text = _circWhy.Text = _circSupply.Text = "";
            _circUse.Disabled = _circWait.Disabled = _circNext.Disabled = _circBackFork.Disabled = _circUndo.Disabled = true;
            CircViz(); return;
        }
        bool back = CircBack;
        string st = CircStateText(n);
        _circNode.Text = $"{_circPath.Count}. {CircName(n)}" + (st.Length > 0 ? $" — {st}" : "");
        var bi = _circBIn[n]; var bo = _circBOut[n]; int cons = SimCons(n);
        var ps = new List<string>();
        if (n.In.Length > 0) ps.Add("In: " + string.Join("  ", Enumerable.Range(0, n.In.Length).Where(i => n.From[i].n != null || i == 0).Select(i => $"{n.P.InName[i]} {CircP(bi[i])}")));
        if (cons > 0 && n.Kind is not (KGen or KFuelGen or KSolar or KWind or KBattery)) ps.Add($"Uses {cons}");
        if (n.Out.Length > 0) ps.Add("Out: " + string.Join("  ", Enumerable.Range(0, n.Out.Length).Where(i => n.To[i].n != null || i == 0).Select(i => $"{n.P.OutName[i]} {CircP(bo[i])}")));
        _circPower.Text = string.Join("   ·   ", ps);
        string why = CircWhyStops(n);
        _circWhy.Text = why != null ? "■ " + why : "";
        _circSupply.Text = CircSupply(n);
        _circUse.Disabled = !SimInteractive(n) && !(n.Kind == KDoor);
        _circUse.Text = n.Kind switch { KSwitch => n.On ? "Turn Off" : "Turn On", KTimer => "Start Timer", KPress => "Press", KCard => "Swipe Card", KRestrict => n.Fuse ? "Remove Fuse" : "Insert Fuse", KFuelGen => n.On ? "Stop" : "Start", _ => "Use" };
        if (n.Kind == KDoor) _circUse.Disabled = true;
        _circWait.Disabled = false;

        // options
        var links = CircLinks(n, back);
        var fork = _circForks.LastOrDefault(x => x.Index == _circPath.Count - 1);
        int loopAt = _circPath.Take(_circPath.Count - 1).ToList().FindIndex(s => s.N == n);
        if (loopAt >= 0)
            _circOpts.AddChild(new Label { Text = $"↻ this is step {loopAt + 1} again: the circuit loops back on itself here", Modulate = new Color(1f, 0.8f, 0.5f) });
        if (links.Count == 0)
            _circOpts.AddChild(new Label { Text = back ? (n.Kind is KGen or KFuelGen or KSolar or KWind ? "⚡ a power source: the start of the circuit" : "nothing is wired into this entity") : (n.Out.Length == 0 ? "the end of the line (no outputs)" : "nothing is wired to its outputs"), Modulate = new Color(1, 1, 1, 0.7f) });
        foreach (var (slot, to, other, rf) in links)
        {
            int key = rf ? 100000 + _sim.IndexOf(to) : slot;
            double pw = rf ? (_circBIn.TryGetValue(to, out var ti) && ti.Length > 0 ? ti[0] : 0) : back ? (other < _circBOut[to].Length ? _circBOut[to][other] : 0) : bo[slot];
            string slotName = rf ? $"RF {n.Freq} MHz" : back ? $"{n.P.InName[slot]} ← {to.P.OutName[Math.Clamp(other, 0, to.P.OutName.Length - 1)]}" : $"{n.P.OutName[slot]} → {to.P.InName[Math.Clamp(other, 0, to.P.InName.Length - 1)]}";
            string power = rf ? (to.On ? "receiving" : "silent") : $"{CircP(pw)} power";
            bool tried = fork != null && fork.Tried.Contains(key);
            bool chg = _circChange.ContainsKey(to);
            var b = new Button
            {
                Text = $"{(tried ? "✓ " : "")}{(back ? "◂" : "▸")} {CircName(to)}   ({slotName}, {power}){(chg ? "  ⚡ changed" : "")}",
                Alignment = HorizontalAlignment.Left, FocusMode = Control.FocusModeEnum.None, ClipText = true, CustomMinimumSize = new Vector2(440, 0),
                TooltipText = CircStateText(to) is var ts && ts.Length > 0 ? CircName(to) + ": " + ts : CircName(to),
            };
            if (!rf && pw <= 0 && !back) b.Modulate = new Color(1, 1, 1, 0.6f);
            var (s0, t0, o0, r0) = (slot, to, other, rf);
            b.Pressed += () => CircGo(s0, t0, o0, r0);
            _circOpts.AddChild(b);
        }
        _circNext.Disabled = links.Count == 0;
        _circNext.Text = links.Count > 1 ? "Next Untried ▸" : "Next ▸";
        _circBackFork.Disabled = _circForks.Count == 0;
        _circBackFork.Text = _circForks.Count > 0 ? $"⤺ Back to {SimNice(_circPath[_circForks[^1].Index].N)}" : "⤺ Back to Fork";
        _circUndo.Disabled = _circPath.Count <= 1;

        // path
        for (int i = 0; i < _circPath.Count; i++)
        {
            var s = _circPath[i]; var q = s.N;
            var qi = _circBIn[q]; var qo = _circBOut[q];
            string pw = s.Back ? (qo.Length > 0 ? $"out {CircP(qo.Max())}" : "") : (qi.Length > 0 ? $"in {CircP(qi[0])}" + (qo.Length > 0 ? $" → {CircP(qo.Where((_, k) => q.To[k].n != null).DefaultIfEmpty(0).Max())}" : "") : (qo.Length > 0 ? $"out {CircP(qo.Max())}" : ""));
            string w = CircWhyStops(q);
            int idx = _circPathList.AddItem($"{i + 1}. {(i == 0 ? "" : s.Back ? "◂ " : "▸ ")}{(s.Wireless ? "(RF) " : "")}{CircName(q)}   {pw}{(w != null ? "   ■ " + w : "")}{(_circForks.Any(f => f.Index == i) ? "   ⑂" : "")}");
            if (w != null) _circPathList.SetItemCustomFgColor(idx, new Color(1f, 0.6f, 0.5f));
            if (i == _circPath.Count - 1) _circPathList.SetItemCustomBgColor(idx, new Color(0.3f, 0.4f, 0.6f, 0.5f));
        }
        _circPathList.EnsureCurrentIsVisible();
        if (_circPathList.ItemCount > 0) _circPathList.EnsureCurrentIsVisible();

        // what the last action changed
        foreach (var (cn, txt) in _circChange.OrderBy(kv => kv.Key.Pos.DistanceSquaredTo(n.Pos)).Take(14))
        {
            var b = new Button { Text = $"{CircName(cn)}: {txt}", Flat = true, Alignment = HorizontalAlignment.Left, ClipText = true, CustomMinimumSize = new Vector2(440, 0), FocusMode = Control.FocusModeEnum.None, TooltipText = "Start the path here" };
            var c0 = cn; b.Pressed += () => CircStartAt(c0);
            _circChanged.AddChild(b);
        }
        if (_circChange.Count > 14) _circChanged.AddChild(new Label { Text = $"and {_circChange.Count - 14} more", Modulate = new Color(1, 1, 1, 0.6f) });
        CircViz();
        _circFxT = 0;   // lights / effects follow the change at once
        if (moved && _circFollowCam.ButtonPressed && !_playMode) CircFocus(CircPosOf(n));
    }

    Vector3 CircPosOf(IOSimNode n)
    {
        if (n.Host == null || !GodotObject.IsInstanceValid(n.Host) || !n.Host.IsInsideTree()) return Vector3.Zero;
        if (!n.LightPosSet) { n.LightPos = SimBulbPos(n); n.LightPosSet = true; }
        return n.LightPos;
    }

    // editor camera: same direction, ~7 m back from the entity
    void CircFocus(Vector3 p)
    {
        if (_cam == null || p == Vector3.Zero) return;
        var fwd = -_cam.GlobalTransform.Basis.Z;
        if (fwd.Y > -0.25f) { fwd = new Vector3(fwd.X, -0.35f, fwd.Z).Normalized(); _pitch = Mathf.Asin(fwd.Y); _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f); }
        _cam.GlobalPosition = p - fwd * 7f;
    }

    // path in the world: walked wires yellow, the choices from here cyan, the current entity tagged
    void CircViz()
    {
        Node parent = _playMode ? (_playRoot ?? (Node)world) : world;
        if (parent == null) return;
        if (_circViz == null || !GodotObject.IsInstanceValid(_circViz) || _circViz.GetParent() != parent)
        {
            if (_circViz != null && GodotObject.IsInstanceValid(_circViz)) _circViz.QueueFree();
            _circViz = new Node3D { Name = "CircuitSimViz" }; parent.AddChild(_circViz);
            _circMesh = new ImmediateMesh();
            _circLines = new MeshInstance3D { Mesh = _circMesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha } };
            _circViz.AddChild(_circLines);
            _circDot = new MeshInstance3D { Mesh = new SphereMesh { Radius = 0.18f, Height = 0.36f, RadialSegments = 12, Rings = 6 }, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(1f, 0.85f, 0.2f), NoDepthTest = true } };
            _circViz.AddChild(_circDot);
            _circTag = new Label3D { Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = true, FontSize = 40, PixelSize = 0.004f, OutlineSize = 10, Modulate = new Color(1f, 0.92f, 0.6f), FixedSize = false };
            _circViz.AddChild(_circTag);
        }
        _circMesh.ClearSurfaces();
        var n = CircCur;
        _circDot.Visible = _circTag.Visible = n != null;
        if (n == null) return;
        bool any = false;
        void Seg(Vector3 a, Vector3 b, Color c)
        {
            if (a == Vector3.Zero || b == Vector3.Zero) return;
            if (!any) { _circMesh.SurfaceBegin(Mesh.PrimitiveType.Lines); any = true; }
            // three strands so the line reads at a distance
            foreach (var o in new[] { Vector3.Zero, new Vector3(0.03f, 0, 0), new Vector3(0, 0.03f, 0) }) { _circMesh.SurfaceSetColor(c); _circMesh.SurfaceAddVertex(a + o); _circMesh.SurfaceSetColor(c); _circMesh.SurfaceAddVertex(b + o); }
        }
        for (int i = 1; i < _circPath.Count; i++)
        {
            var pw = _circBIn.TryGetValue(_circPath[i].Back ? _circPath[i - 1].N : _circPath[i].N, out var bi) && bi.Length > 0 ? bi[0] : 0;
            Seg(CircPosOf(_circPath[i - 1].N), CircPosOf(_circPath[i].N), pw > 0 || _circPath[i].Wireless ? new Color(1f, 0.85f, 0.2f, 0.95f) : new Color(1f, 0.35f, 0.3f, 0.95f));
        }
        foreach (var l in CircLinks(n, CircBack)) Seg(CircPosOf(n), CircPosOf(l.n), new Color(0.35f, 0.85f, 1f, 0.7f));
        if (any) _circMesh.SurfaceEnd();
        var p = CircPosOf(n);
        _circDot.GlobalPosition = p;
        var bo = _circBOut[n]; var bin = _circBIn[n];
        string why = CircWhyStops(n);
        _circTag.Text = $"{CircName(n)}\n" + (bin.Length > 0 ? $"in {CircP(bin[0])}" : "") + (bo.Length > 0 ? $"  out {CircP(bo.DefaultIfEmpty(0).Max())}" : "") + (why != null ? "\n■ " + why : "");
        _circTag.GlobalPosition = p + Vector3.Up * 0.6f;
    }

    // per frame (Main._Process): rebuild after wiring edits / play mode changes
    bool CircDoorsLive => _circPanel != null && _circPanel.Visible && !_playMode;
    double _circFxT;

    void CircuitSimTick(float dt)
    {
        if (_circPanel == null || !_circPanel.Visible) return;
        if (!_playMode && _simActive)
        {   // editor: lights, doors, effects and sounds of what the circuit runs (play mode does this in its own tick)
            DoorAnimTick(dt);
            if ((_circFxT -= dt) <= 0) { _circFxT = 0.25; SimLights(); SimFxUpdate(); }
        }
        if (_playMode && _circBuildSeen != _simBuildId) { CircGraphChanged(); CircRefresh(); return; }
        if (!_playMode && (_circBuildSeen != _simBuildId || !_simActive || (Engine.GetProcessFrames() % 30 == 0 && CircWireStamp() != _circWireStamp))) { CircEnsureGraph(); CircRefresh(); }
    }
}
