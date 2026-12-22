using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GQuat = Godot.Quaternion;
using NV = System.Numerics.Vector3;

namespace RustBuild;

// Co-op simulations (batch 13): Tools ▸ Simulations run once, on the host. A joined editor's Start / Stop / speed change is
// a request to the host (host setting: only the host, or the host and editors); the host runs the server logic and streams
// what everybody sees: the vehicle's pose at 10 Hz (20 Hz from ×8), the cargo ship's harbor parts, the CH47's state and
// dropped heavy scientists, the APC's drive read-out, the status line, and the clearance results (CH47 collisions / APC
// blockers, the flight path and hit markers) incrementally while a live run goes and in full when it ends. Joined editors
// show the same vehicle model ~0.1–0.15 s behind the host, interpolated between samples (short extrapolation), rotors and
// idle animations run locally. Late joiners get the running simulations and the last results when their map has loaded.
// Check-only runs stay local; the host's check results are shared.
public partial class Main
{
    const byte CsCargo = 1, CsCh47 = 2, CsApc = 3;
    const byte CsReq = 1, CsStart = 2, CsState = 3, CsStop = 4, CsResult = 5, CsRefused = 6;
    static readonly string[] CsNames = { "", "Cargo Ship Test", "CH47 assault", "APC (Bradley) Test" };
    int _csWho = 1;   // host setting: 0 = only the host runs simulations, 1 = the host and editors (viewers never)
    int _csWhoHost = 1;   // joined editor: the host's setting (World13 Settings)
    bool _csOn;
    // host
    readonly object[] _csHostObj = new object[4]; readonly int[] _csSimId = new int[4]; readonly double[] _csNextSend = new double[4];
    readonly double[] _csStatusAt = new double[4]; float _csHeavySig = -1f;
    readonly string[] _csWhy = new string[4], _csLastLog = new string[4], _csSentStatus = new string[4]; readonly int[] _csStarter = new int[4];
    int _csNextId; readonly Dictionary<CoopPeer, double> _csSynced = new();
    object _csResRun2, _csResRun3; int _csResPath2, _csResPath3, _csResId; string _csResSig2, _csResSig3; double _csResNext2, _csResNext3; int _csResId2, _csResId3;
    long _csBytesOut, _csMsgsOut;
    readonly List<(double utc, Vector3 p)>[] _csTrack = { null, new(), new(), new() };   // verifier: poses over time (host: truth, joined editor: what it shows)
    // joined editor
    sealed class CsSample { public double T; public Vector3 O; public GQuat Q; }
    sealed class CsMirror
    {
        public int Id, Starter; public readonly List<CsSample> Buf = new(); public int Mult = 1, UiMult = -1; public bool Paused; public string Status = "";
        public float Time; public byte HeliGone; public float[] Moves; public Vector3[] MoveAt; public int[] MoveMap; public List<(Vector3 p, float yaw)> Heavies = new();
        public float V, Along, StuckRev = float.MaxValue; public int CurIdx, CurCount, Targets; public SimUi UiRef; public double Gap = 0.1;
    }
    readonly CsMirror[] _csMirror = new CsMirror[4]; readonly int[] _csDismissed = new int[4];
    double _csOff = double.NaN; bool _csApplying;
    Ch47ColRun _csCMirror; int _csCMirrorId = -1; ApcRun _csApcMirror; int _csApcMirrorId = -1;
    readonly List<(HBoxContainer row, OptionButton opt, Label info)> _csRows = new(); double _csRowsT;

    SimUi CsUi(byte k) => k == CsCargo ? _cargoUi : k == CsCh47 ? _ch47Ui : _apcUi;
    bool CsMayRun => _coopHost || (_csWhoHost == 1 && !CoopViewOnly);

    // ---------------------------------------------------------------- per frame (SimTick hook)
    void CoopSyncCoopSyncTick(float dt)
    {
        if (!CoopActive) { if (_csOn) CoopSyncEnd(); return; }
        _csOn = true;
        double now = CoopNow;
        if (_coopHost)
        {
            foreach (var p in _csSynced.Keys.Where(p => !_coopPeers.Contains(p)).ToList()) _csSynced.Remove(p);
            foreach (var p in _coopPeers)
                if (p.Authed && p.Loaded && !p.Closing && (!_csSynced.TryGetValue(p, out var at) || at != p.LoadedAt)) { _csSynced[p] = p.LoadedAt; CsLateJoin(p); WsLateJoin(p); }
            CsHostTick(now);
            WsHostTick(now);
        }
        else if (_coopReady && !_coopLoading) WsClientTick(now);
        if (now >= _csRowsT) { _csRowsT = now + 0.5; CsRowsRefresh(); WsRowsRefresh(); }
    }

    void CoopSyncEnd()
    {
        _csOn = false;
        _csApplying = true;
        try
        {
            if (_csMirror[CsCargo] != null && _cargo != null) CargoStop("the co-op session ended");
            if (_csMirror[CsCh47] != null && _ch47 != null) Ch47Stop("the co-op session ended");
            if (_csMirror[CsApc] != null && _apc != null) { _apc.Col.Finished = true; ApcStop("the co-op session ended"); }
        }
        finally { _csApplying = false; }
        Array.Clear(_csMirror); Array.Clear(_csHostObj); Array.Clear(_csDismissed); _csSynced.Clear(); _csOff = double.NaN;
        _csResRun2 = _csResRun3 = null; _csCMirror = null; _csApcMirror = null; _csCMirrorId = _csApcMirrorId = -1; _csWhoHost = 1;
        WsSessionEnd();
        CsRowsRefresh(); WsRowsRefresh();
    }

    // Host: to every editor whose map is loaded (the others get everything once it is).
    void CsSendAll(CoopMsg t, byte[] pl)
    {
        byte[] fr = null;
        foreach (var p in _coopPeers)
        {
            if (!p.Authed || !p.Loaded || p.Closing) continue;
            fr ??= Frame(t, pl);
            p.Out.Enqueue(fr);
            if (t == CoopMsg.SimSync) { _csBytesOut += fr.Length; _csMsgsOut++; } else { _wsBytesOut += fr.Length; _wsMsgsOut++; }
        }
    }

    void CsSendTo(CoopPeer p, CoopMsg t, byte[] pl)
    {
        var fr = Frame(t, pl);
        p.Out.Enqueue(fr);
        if (t == CoopMsg.SimSync) { _csBytesOut += fr.Length; _csMsgsOut++; } else { _wsBytesOut += fr.Length; _wsMsgsOut++; }
    }

    // ---------------------------------------------------------------- host side
    object CsHostSim(byte k) => k == CsCargo ? (_cargo != null && _cargo.Started ? _cargo : null) : k == CsCh47 ? _ch47 : _apc;

    void CsHostTick(double now)
    {
        for (byte k = 1; k <= 3; k++)
        {
            var obj = CsHostSim(k);
            if (!ReferenceEquals(obj, _csHostObj[k]))
            {
                if (_csHostObj[k] != null) CsSendAll(CoopMsg.SimSync, CsStopMsg(k));
                _csHostObj[k] = obj; _csSentStatus[k] = null; _csTrack[k].Clear(); if (k == CsCh47) _csHeavySig = -1f;
                if (obj != null)
                {
                    _csSimId[k] = ++_csNextId;
                    CsSendAll(CoopMsg.SimSync, CsStartMsg(k));
                    _csNextSend[k] = 0;
                    GD.Print($"[coopsim] host runs {CsNames[k]} #{_csSimId[k]} for everyone{(_csStarter[k] != 0 ? $" (asked by {_coopNames.GetValueOrDefault(_csStarter[k], "?")})" : "")}");
                }
                _csStarter[k] = 0; _csWhy[k] = null; _csLastLog[k] = null;
            }
            if (obj == null) continue;
            if (CsPose(k, out var o, out _)) { var tr = _csTrack[k]; tr.Add((DateTime.UtcNow.Ticks / 1e7, o)); if (tr.Count > 3000) tr.RemoveRange(0, 1000); }
            if (now >= _csNextSend[k])
            {
                int mult = CsUi(k)?.Mult ?? 1;
                _csNextSend[k] = now + (mult >= 8 ? 0.05 : 0.1);
                CsSendAll(CoopMsg.SimSync, CsStateMsg(k, now, false));
            }
        }
        CsHostResults(now);
    }

    bool CsPose(byte k, out Vector3 o, out GQuat q)
    {
        o = default; q = GQuat.Identity;
        Transform3D xf;
        if (k == CsCargo && _cargo != null) xf = CargoXf(_cargo);
        else if (k == CsCh47 && _ch47 != null) xf = Ch47Xf(_ch47);
        else if (k == CsApc && _apc != null) xf = ApcXf(_apc);
        else return false;
        o = xf.Origin; q = xf.Basis.Orthonormalized().GetRotationQuaternion();
        return !float.IsNaN(o.X);
    }

    byte[] CsStartMsg(byte k) => Bytes(w =>
    {
        w.Write(CsStart); w.Write(k); w.Write(_csSimId[k]); w.Write(_csStarter[k]);
        CsPose(k, out var o, out var q); CoopWV(w, o); w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W);
        if (k == CsCargo)
        {
            var s = _cargo;
            w.Write(s.TempPath); w.Write(s.TempPath ? s.Path.Count : 0);
            if (s.TempPath) foreach (var p in s.Path) { w.Write(p.X); w.Write(p.Z); }
            var mv = s.Harbors.SelectMany(h => h.Moves).ToList();
            w.Write(mv.Count); foreach (var m in mv) CoopWV(w, m.Min.Origin);
        }
        else if (k == CsCh47) w.Write(_ch47.Crate?.Ins != null && InstAlive(_ch47.Crate.Ins) ? NetIdOf(_ch47.Crate.Ins) : "");
        else { w.Write(_apc.Name ?? ""); w.Write(_apc.Mode); }
    });

    byte[] CsStopMsg(byte k) => Bytes(w => { w.Write(CsStop); w.Write(k); w.Write(_csSimId[k]); w.Write(_csWhy[k] ?? "stopped"); w.Write(_csLastLog[k] ?? ""); });

    byte[] CsStateMsg(byte k, double now, bool force) => Bytes(w =>
    {
        var ui = CsUi(k);
        w.Write(CsState); w.Write(k); w.Write(_csSimId[k]); w.Write(now); w.Write(ui?.Mult ?? 1); w.Write(ui?.Paused ?? false);
        CsPose(k, out var o, out var q); CoopWV(w, o); w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W);
        string st = k == CsCargo ? CargoStatus(_cargo) : k == CsCh47 ? Ch47Status(_ch47) : "";
        bool send = force || st != _csSentStatus[k] && now >= _csStatusAt[k];   // the clock in it changes every second: ≤ 2 Hz
        if (send && !force) { _csSentStatus[k] = st; _csStatusAt[k] = now + 0.5; }
        w.Write(send); if (send) w.Write(st);
        if (k == CsCargo)
        {
            var s = _cargo; w.Write(s.Time);
            var mv = s.Harbors.SelectMany(h => h.Moves).ToList();
            w.Write(mv.Count); foreach (var m in mv) w.Write(m.State);
        }
        else if (k == CsCh47)
        {
            var h = _ch47; w.Write(h.Time); w.Write((byte)(h.State >= 2 ? 1 : 0));
            float sig = h.Heavies.Count + h.Heavies.Sum(hv => hv.Pos.X * 0.37f + hv.Pos.Z);   // the scientists only when they change
            bool hs = force || sig != _csHeavySig;
            if (hs && !force) _csHeavySig = sig;
            w.Write(hs); if (hs) { w.Write(h.Heavies.Count); foreach (var hv in h.Heavies) { CoopWV(w, hv.Pos); w.Write(hv.Yaw); } }
        }
        else
        {
            var s = _apc; w.Write(s.Time); w.Write(s.V); w.Write(s.Along); w.Write(s.CurIdx); w.Write(s.Cur.Count); w.Write(s.Targets); w.Write(s.StuckRev);
        }
    });

    void CsLateJoin(CoopPeer p)
    {
        double now = CoopNow;
        for (byte k = 1; k <= 3; k++)
        {
            if (_csHostObj[k] == null || !ReferenceEquals(_csHostObj[k], CsHostSim(k))) continue;
            CsSendTo(p, CoopMsg.SimSync, CsStartMsg(k));
            CsSendTo(p, CoopMsg.SimSync, CsStateMsg(k, now, true));
        }
        if (_csResRun2 is Ch47ColRun r2) CsSendTo(p, CoopMsg.SimSync, CsResultMsg(CsCh47, _csResId2, r2, 0));
        if (_csResRun3 is ApcRun r3) CsSendTo(p, CoopMsg.SimSync, CsResultMsg(CsApc, _csResId3, r3, 0));
    }

    // Clearance results: live runs incrementally (2 Hz), check-only runs once they are done (with the direction sweep).
    void CsHostResults(double now)
    {
        var c = _simOilRigClearanceLast;
        if (c != null && _simOilRigClearanceCheck == null && _simOilRigClearanceDirMain == null && (c == _ch47?.Col || c.Finished))
        {
            string sig = $"{c.Finished}|{c.Hits.Count}|{c.Hits.Sum(x => x.Sev)}|{c.Verdict}|{c.DirSummary}|{c.Avoid.Count}";
            bool fresh = !ReferenceEquals(c, _csResRun2);
            if (fresh || (sig != _csResSig2 || c.Path.Count != _csResPath2) && (c.Finished || now >= _csResNext2))
            {
                if (fresh) { _csResRun2 = c; _csResPath2 = 0; _csResId2 = ++_csResId; }
                int from = c.Finished ? 0 : _csResPath2;
                CsSendAll(CoopMsg.SimSync, CsResultMsg(CsCh47, _csResId2, c, from));
                _csResPath2 = c.Path.Count; _csResSig2 = sig; _csResNext2 = now + 0.5;
            }
        }
        var a = _apcLast;
        if (a != null && _apcCheck == null && (a == _apc?.Col || a.Finished))
        {
            string sig = $"{a.Finished}|{a.Hits.Count}|{a.Hits.Sum(x => x.Sev + x.Samples)}|{a.Verdict}";
            bool fresh = !ReferenceEquals(a, _csResRun3);
            if (fresh || (sig != _csResSig3 || a.Path.Count != _csResPath3) && (a.Finished || now >= _csResNext3))
            {
                if (fresh) { _csResRun3 = a; _csResPath3 = 0; _csResId3 = ++_csResId; }
                int from = a.Finished ? 0 : _csResPath3;
                CsSendAll(CoopMsg.SimSync, CsResultMsg(CsApc, _csResId3, a, from));
                _csResPath3 = a.Path.Count; _csResSig3 = sig; _csResNext3 = now + 0.5;
            }
        }
    }

    // Stop hook (CargoStop / Ch47Stop / ApcStop): true = keep running (a joined editor's window only shows the host's run).
    bool CsStopHook(byte k, string why)
    {
        if (!CoopActive || _csApplying) return false;
        if (_coopHost)
        {
            _csWhy[k] = why;
            _csLastLog[k] = k == CsCargo ? _cargo?.Log.LastOrDefault() : k == CsCh47 ? _ch47?.Log.LastOrDefault() : _apc?.End;
            return false;
        }
        var m = _csMirror[k];
        if (m == null) return false;
        if (why == "window closed") return true;   // the host's simulation goes on; the window only showed it
        if (why == "stopped" && CsMayRun && _coopReady)
        {
            CoopSend(_coopLink, CoopMsg.SimSync, Bytes(w => { w.Write(CsReq); w.Write(k); w.Write((byte)2); }));
            CsSay(k, "Asked the host to stop the simulation…");
            return true;
        }
        // anything else (map closed, replaced by a local check, not allowed to stop it): this editor stops showing it
        _csMirror[k] = null; _csDismissed[k] = m.Id;
        if (k == CsApc && _apc != null) _apc.Col.Finished = true;
        return false;
    }

    // Start hooks: a joined editor asks the host instead of running it here. true = handled.
    bool CsStartGate(byte k, Action<BinaryWriter> args)
    {
        if (!CoopActive || _coopHost || _csApplying) return false;
        if (!_coopReady || _coopLoading) { CsSay(k, "Wait until the session's map has loaded."); return true; }
        if (!CsMayRun) { CsSay(k, CoopViewOnly ? "View-only players can't start simulations; the host's runs show here." : "Only the host starts simulations in this session; they show here for everyone."); return true; }
        CoopSend(_coopLink, CoopMsg.SimSync, Bytes(w => { w.Write(CsReq); w.Write(k); w.Write((byte)1); args(w); }));
        CsSay(k, "Asked the host to start the simulation (it runs on the host and shows here for everyone)…");
        GD.Print($"[coopsim] asked the host to start {CsNames[k]}");
        return true;
    }

    bool CsCargoStartGate(int startIx)
    {
        if (!CoopActive || _coopHost || _csApplying) return false;
        if (startIx == -2) startIx = (_cargoStartOpt?.Selected ?? 0) - 1;
        var hs = startIx >= 0 ? CargoFindHarbors() : null;
        var at = hs != null && startIx < hs.Count ? G(hs[startIx].Nodes[0]) : Vector3.Zero;
        return CsStartGate(CsCargo, w => { w.Write(startIx); CoopWV(w, at); });
    }

    bool SimOilRigAssaultStartGate(RigCrate crate) => CsStartGate(CsCh47, w => { w.Write(crate?.Ins != null ? NetIdOf(crate.Ins) : ""); w.Write(_simOilRigClearanceOptCol); w.Write(_chinookOptStopFirst); w.Write(_simOilRigClearanceOptMargin); });

    bool CsApcStartGate(int routeIx)
    {
        if (!CoopActive || _coopHost || _csApplying) return false;
        var pv = routeIx >= 0 && routeIx < _apcVizes.Count ? _apcVizes[routeIx] : null;
        var n0 = pv?.Data?.nodes != null && pv.Data.nodes.Length > 0 ? new Vector3(pv.Data.nodes[0].x, pv.Data.nodes[0].y, -pv.Data.nodes[0].z) : Vector3.Zero;
        return CsStartGate(CsApc, w => { w.Write(routeIx); CoopWV(w, n0); w.Write(_apcOptMode); w.Write(_apcOptCol); w.Write(_apcOptStop); w.Write(_apcOptMargin); });
    }

    void CsSay(byte k, string s)
    {
        if (k == CsCargo) CargoSay(s);
        else if (k == CsCh47) Ch47Say(s);
        else if (_apcUi != null && GodotObject.IsInstanceValid(_apcUi.Status)) _apcUi.Status.Text = s;
        if (CsUi(k) == null || !GodotObject.IsInstanceValid(CsUi(k).Panel) || !CsUi(k).Panel.Visible) CoopNotify(s, new Color(0.75f, 0.85f, 1f));
    }

    // Host: a joined editor's request.
    void CsHostIn(CoopPeer p, byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        if (r.ReadByte() != CsReq) return;
        byte k = r.ReadByte(), act = r.ReadByte();
        if (k < 1 || k > 3) return;
        if (_csWho != 1 || CoopRoleOf(p.Id) == CoopRole.Viewer)
        {
            CsSendTo(p, CoopMsg.SimSync, Bytes(w => { w.Write(CsRefused); w.Write(k); w.Write(CoopRoleOf(p.Id) == CoopRole.Viewer ? "View-only players can't start or stop simulations." : "Only the host starts or stops simulations in this session."); }));
            return;
        }
        if (act == 3) { int mult = r.ReadInt32(); var ui = CsUi(k); if (ui != null) SimSetSpeed(ui, mult); GD.Print($"[coopsim] {p.Name} set {CsNames[k]} to ×{mult}"); return; }
        if (act == 2)
        {
            string why = $"stopped by {p.Name}";
            if (k == CsCargo) CargoStop(why); else if (k == CsCh47) Ch47Stop(why); else ApcStop(why);
            return;
        }
        string fail = null;
        if (k == CsCargo)
        {
            int ix = r.ReadInt32(); var at = CoopRV(r);
            if (_cargo != null) { fail = "a cargo ship simulation is already running"; }
            else
            {
                if (ix >= 0) { var hs = CargoFindHarbors(); ix = hs.Count == 0 ? -1 : Enumerable.Range(0, hs.Count).OrderBy(i => G(hs[i].Nodes[0]).DistanceTo(at)).First(); }
                CargoShowWindow(); CsNoFollow(_cargoUi);
                _csStarter[k] = p.Id;
                _ = CargoStart(ix, true);
            }
        }
        else if (k == CsCh47)
        {
            string id = r.ReadString(); _simOilRigClearanceOptCol = r.ReadBoolean(); _chinookOptStopFirst = r.ReadBoolean(); _simOilRigClearanceOptMargin = r.ReadSingle();
            _rigCratesOn = true; _rigScanT = 0; RigCratesTick(0f);
            var crate = _rigCrates.Values.FirstOrDefault(c => c.Ins != null && NetIdOf(c.Ins) == id);
            if (crate == null) fail = "that oil rig is not on the host's map";
            else
            {
                Ch47ShowWindow(); CsNoFollow(_ch47Ui);
                if (_simOilRigClearanceUiCol != null) _simOilRigClearanceUiCol.SetPressedNoSignal(_simOilRigClearanceOptCol);
                if (_chinookUiStop != null) _chinookUiStop.SetPressedNoSignal(_chinookOptStopFirst);
                if (_simOilRigClearanceUiMargin != null) _simOilRigClearanceUiMargin.SetValueNoSignal(_simOilRigClearanceOptMargin);
                _csStarter[k] = p.Id;
                Ch47Start(crate, true);
            }
        }
        else
        {
            int ix = r.ReadInt32(); var n0 = CoopRV(r); _apcOptMode = r.ReadInt32(); _apcOptCol = r.ReadBoolean(); _apcOptStop = r.ReadBoolean(); _apcOptMargin = r.ReadSingle();
            int best = -1; float bd = 5f;
            for (int i = 0; i < _apcVizes.Count; i++)
            {
                var nd = _apcVizes[i].Data?.nodes; if (nd == null || nd.Length == 0) continue;
                float d = new Vector3(nd[0].x, nd[0].y, -nd[0].z).DistanceTo(n0); if (d < bd) { bd = d; best = i; }
            }
            if (best < 0 && ix >= 0 && ix < _apcVizes.Count) best = ix;
            if (best < 0) fail = "that APC route is not on the host's map";
            else
            {
                ApcShowWindow(); CsNoFollow(_apcUi);
                if (_apcUiRoute != null && best < _apcUiRoute.ItemCount) _apcUiRoute.Selected = best;
                if (_apcUiMode != null) _apcUiMode.Selected = _apcOptMode;
                if (_apcUiCol != null) _apcUiCol.SetPressedNoSignal(_apcOptCol);
                if (_apcUiStop != null) _apcUiStop.SetPressedNoSignal(_apcOptStop);
                if (_apcUiMargin != null) _apcUiMargin.SetValueNoSignal(_apcOptMargin);
                _csStarter[k] = p.Id;
                ApcStart(best, false);
            }
        }
        if (fail != null) CsSendTo(p, CoopMsg.SimSync, Bytes(w => { w.Write(CsRefused); w.Write(k); w.Write("Not started: " + fail + "."); }));
        else CoopNotify($"{p.Name} started the {CsNames[k]} (it runs here and shows for everyone)", new Color(0.75f, 0.85f, 1f));
    }

    // A run another player asked for doesn't drag the host's camera along.
    static void CsNoFollow(SimUi ui) { if (ui?.Follow != null && GodotObject.IsInstanceValid(ui.Follow)) ui.Follow.ButtonPressed = false; }

    // ---------------------------------------------------------------- joined editor side
    void CsClientIn(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        byte sub = r.ReadByte(), k = r.ReadByte();
        if (k < 1 || k > 3) return;
        switch (sub)
        {
            case CsRefused: CsSay(k, r.ReadString()); return;
            case CsStart: CsMirrorStart(k, r); return;
            case CsState: CsMirrorState(k, r); return;
            case CsStop:
            {
                int id = r.ReadInt32(); string why = r.ReadString(), last = r.ReadString();
                var m = _csMirror[k];
                if (m == null || m.Id != id) return;
                _csMirror[k] = null;
                _csApplying = true;
                try
                {
                    if (k == CsCargo && _cargo != null) { if (last.Length > 0) _cargo.Log.Add(last); CargoStop(why); }
                    else if (k == CsCh47 && _ch47 != null) { if (last.Length > 0) _ch47.Log.Add(last); Ch47Stop(why); }
                    else if (k == CsApc && _apc != null) { _apc.Col.Finished = true; ApcStop(why); }
                }
                finally { _csApplying = false; }
                GD.Print($"[coopsim] host's {CsNames[k]} #{id} ended: {why}");
                return;
            }
            case CsResult: CsResultIn(k, r); return;
        }
    }

    void CsMirrorStart(byte k, BinaryReader r)
    {
        int id = r.ReadInt32(), starter = r.ReadInt32();
        var o = CoopRV(r); var q = new GQuat(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        if (_csDismissed[k] == id) return;
        _csApplying = true;
        try
        {
            if (k == CsCargo && _cargo != null) CargoStop("replaced by the host's run");
            if (k == CsCh47 && _ch47 != null) Ch47Stop("replaced by the host's run");
            if (k == CsApc && _apc != null) { _apc.Col.Finished = true; ApcStop("replaced by the host's run"); }
        }
        finally { _csApplying = false; }
        var m = new CsMirror { Id = id, Starter = starter };
        m.Buf.Add(new CsSample { T = double.NaN, O = o, Q = q });
        var xf = new Transform3D(new Basis(q), o);
        var ui = CsUi(k); bool shown = ui != null && GodotObject.IsInstanceValid(ui.Panel) && ui.Panel.Visible;
        if (k == CsCargo)
        {
            bool temp = r.ReadBoolean(); int np = r.ReadInt32();
            var path = new List<NV>(); for (int i = 0; i < np; i++) path.Add(new NV(r.ReadSingle(), 0f, r.ReadSingle()));
            int nm = r.ReadInt32(); m.MoveAt = new Vector3[nm]; for (int i = 0; i < nm; i++) m.MoveAt[i] = CoopRV(r);
            var s = new CargoSim { Harbors = CargoFindHarbors(), Started = true, TempPath = temp, Path = path };
            var local = s.Harbors.SelectMany(h => h.Moves).ToList();
            m.MoveMap = m.MoveAt.Select(a => { int bi = -1; float bd = 3f; for (int i = 0; i < local.Count; i++) { float d = local[i].Min.Origin.DistanceTo(a); if (d < bd) { bd = d; bi = i; } } return bi; }).ToArray();
            s.Ship = SimModel(CargoShipPath, xf);
            if (temp && path.Count >= 3)
            {
                var pts = path.Select(G).ToList(); pts.Add(pts[0]);
                var am = BuildBlobRibbon(pts, 4f, false, 0.5f, out _);
                if (am != null)
                {
                    s.PathViz = new MeshInstance3D { Name = "CargoTempPath", Mesh = am, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                        MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(0.3f, 0.9f, 1f, 0.45f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled } };
                    SimRoot().AddChild(s.PathViz);
                }
            }
            _cargo = s;
            if (shown && ui.Following) FocusEntity(o + new Vector3(0, 20, 0), 260f);
            CargoUiRefresh();
        }
        else if (k == CsCh47)
        {
            string rig = r.ReadString();
            _rigCratesOn = true; _rigScanT = 0; RigCratesTick(0f);
            var crate = _rigCrates.Values.FirstOrDefault(c => c.Ins != null && NetIdOf(c.Ins) == rig);
            var h = new Ch47Sim { Crate = crate };
            h.Heli = SimModel(Ch47Prefab, xf);
            if (h.Heli != null) Ch47Rotors(h);
            _ch47 = h;
            if (shown && ui.Following) FocusEntity(o + new Vector3(0, 10, 0), 90f);
            Ch47UiRefresh();
        }
        else
        {
            string name = r.ReadString(); int mode = r.ReadInt32();
            var s = new ApcSim { Name = name, Mode = mode, Col = new ApcRun { Check = true } };
            s.Model = SimModel(ApcPrefab, xf);
            _apc = s; _apcLast = s.Col; _apcLastWarn = s.Warnings;
            ApcVizFree();
            if (shown && ui.Following) FocusEntity(o, 25f);
            ApcUiRefresh();
        }
        if (ui != null) { ui.HasLast = false; ui.Acc = 0; }
        _csMirror[k] = m;
        string who = starter == _coopPeerId ? "you" : _coopNames.GetValueOrDefault(starter, "the host");
        CoopNotify($"{CsNames[k]} running on the host for everyone (started by {who})", new Color(0.75f, 0.85f, 1f));
        GD.Print($"[coopsim] showing the host's {CsNames[k]} #{id} (started by {who})");
    }

    void CsMirrorState(byte k, BinaryReader r)
    {
        int id = r.ReadInt32();
        var m = _csMirror[k];
        if (m == null || m.Id != id) return;
        double ht = r.ReadDouble(); int mult = r.ReadInt32(); bool paused = r.ReadBoolean();
        var o = CoopRV(r); var q = new GQuat(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        if (r.ReadBoolean()) m.Status = r.ReadString();
        double est = ht - CoopNow;
        if (double.IsNaN(_csOff) || est > _csOff) _csOff = est; else _csOff += (est - _csOff) * 0.02;
        if (m.Buf.Count == 1 && double.IsNaN(m.Buf[0].T)) m.Buf.Clear();
        if (m.Buf.Count > 0 && ht > m.Buf[^1].T) m.Gap += (Math.Min(ht - m.Buf[^1].T, 1.0) - m.Gap) * 0.2;   // a slow host sends less often: show it further behind
        if (m.Buf.Count == 0 || ht > m.Buf[^1].T) m.Buf.Add(new CsSample { T = ht, O = o, Q = q.Normalized() });
        if (m.Buf.Count > 64) m.Buf.RemoveRange(0, m.Buf.Count - 64);
        if (mult != m.Mult || m.UiMult < 0) { m.Mult = mult; var ui = CsUi(k); if (ui != null) SimSetSpeed(ui, mult); m.UiMult = ui?.Mult ?? mult; m.UiRef = ui; }
        m.Paused = paused;
        if (k == CsCargo)
        {
            m.Time = r.ReadSingle(); int n = r.ReadInt32(); m.Moves ??= new float[n];
            if (m.Moves.Length != n) m.Moves = new float[n];
            for (int i = 0; i < n; i++) m.Moves[i] = r.ReadSingle();
        }
        else if (k == CsCh47)
        {
            m.Time = r.ReadSingle(); m.HeliGone = r.ReadByte();
            if (r.ReadBoolean()) { int n = r.ReadInt32(); m.Heavies.Clear(); for (int i = 0; i < n; i++) m.Heavies.Add((CoopRV(r), r.ReadSingle())); }
        }
        else { m.Time = r.ReadSingle(); m.V = r.ReadSingle(); m.Along = r.ReadSingle(); m.CurIdx = r.ReadInt32(); m.CurCount = r.ReadInt32(); m.Targets = r.ReadInt32(); m.StuckRev = r.ReadSingle(); }
    }

    // Pose at the render time: host clock − delay, interpolated (≤ 0.25 s extrapolation past the newest sample).
    bool CsSamplePose(CsMirror m, out Vector3 o, out GQuat q)
    {
        o = default; q = GQuat.Identity;
        var b = m.Buf; if (b.Count == 0) return false;
        if (b.Count == 1 || double.IsNaN(_csOff)) { o = b[^1].O; q = b[^1].Q; return true; }
        double delay = Math.Clamp(m.Gap * 1.5 + 0.03, m.Mult >= 8 ? 0.1 : 0.15, 1.2), t = CoopNow + _csOff - delay;
        if (t <= b[0].T) { o = b[0].O; q = b[0].Q; return true; }
        for (int i = b.Count - 1; i >= 1; i--)
        {
            if (b[i - 1].T > t) continue;
            var a = b[i - 1]; var c = b[i];
            if (t <= c.T) { float f = (float)((t - a.T) / Math.Max(1e-6, c.T - a.T)); o = a.O.Lerp(c.O, f); q = a.Q.Slerp(c.Q, f); return true; }
            float e = (float)(Math.Min(t - c.T, 0.25) / Math.Max(1e-6, c.T - a.T));   // past the newest sample: keep moving a little
            o = c.O + (c.O - a.O) * e; q = c.Q; return true;
        }
        o = b[^1].O; q = b[^1].Q; return true;
    }

    // CargoTick / Ch47Tick / ApcTick hook: a joined editor shows the host's run instead of simulating. true = handled.
    bool CsMirrorTick(byte k, float dt)
    {
        var m = _csMirror[k];
        if (m == null) return false;
        if ((k == CsCargo && _cargo == null) || (k == CsCh47 && _ch47 == null) || (k == CsApc && _apc == null)) { _csMirror[k] = null; return false; }
        if (!CsSamplePose(m, out var o, out var q)) return true;
        var ui = CsUi(k);
        if (ui != null && !ReferenceEquals(ui, m.UiRef)) { m.UiRef = ui; SimSetSpeed(ui, m.Mult); m.UiMult = ui.Mult; }   // window opened now: the host's speed
        if (ui != null && m.UiMult >= 0 && ui.Mult != m.UiMult)
        {   // speed picked in this window: the host's run changes speed for everyone
            m.UiMult = ui.Mult;
            if (CsMayRun) CoopSend(_coopLink, CoopMsg.SimSync, Bytes(w => { w.Write(CsReq); w.Write(k); w.Write((byte)3); w.Write(ui.Mult); }));
            else { SimSetSpeed(ui, m.Mult); m.UiMult = ui.Mult; }
        }
        var xf = new Transform3D(new Basis(q), o);
        float adt = Math.Clamp(dt, 0f, 0.1f);
        if (k == CsCargo)
        {
            var s = _cargo; s.Pos = U(o); s.Time = m.Time;
            var f = q.GetEuler(); s.Yaw = -Mathf.RadToDeg(f.Y);
            if (s.Ship != null && GodotObject.IsInstanceValid(s.Ship)) s.Ship.GlobalTransform = xf;
            if (m.Moves != null && m.MoveMap != null)
            {
                var local = s.Harbors.SelectMany(h => h.Moves).ToList();
                for (int i = 0; i < m.Moves.Length && i < m.MoveMap.Length; i++)
                {
                    int li = m.MoveMap[i]; if (li < 0 || li >= local.Count) continue;
                    var mv = local[li]; mv.State = m.Moves[i];
                    if (!GodotObject.IsInstanceValid(mv.Host)) continue;
                    var rq = mv.Min.Basis.GetRotationQuaternion().Slerp(mv.Max.Basis.GetRotationQuaternion(), mv.State);
                    mv.Host.GlobalTransform = new Transform3D(new Basis(rq), mv.Min.Origin.Lerp(mv.Max.Origin, mv.State));
                }
            }
            if (m.Status.Length > 0) CargoSay(m.Status);
        }
        else if (k == CsCh47)
        {
            var h = _ch47; h.Time = m.Time;
            if (m.HeliGone != 0) { if (h.Heli != null) { SimFree(h.Heli); h.Heli = null; } h.State = 2; }
            if (h.Heli != null && GodotObject.IsInstanceValid(h.Heli))
            {
                h.Heli.GlobalTransform = xf;
                if (!m.Paused) h.Rotor = (h.Rotor + adt * 100f * 15f * m.Mult) % 360f;
                foreach (var (mi, bx, front) in h.Rotors)
                {
                    var piv = front ? h.FrontPivot : h.RearPivot;
                    float a = Mathf.DegToRad(front ? -h.Rotor : h.Rotor);
                    mi.Transform = piv * new Transform3D(new Basis(Vector3.Up, a), Vector3.Zero) * piv.AffineInverse() * bx;
                }
            }
            // heavy scientists: same set as the host (matched by where they stand)
            var want = m.Heavies;
            for (int i = h.Heavies.Count - 1; i >= 0; i--)
                if (!want.Any(x => x.p.DistanceTo(h.Heavies[i].Pos) < 0.05f)) { SimFree(h.Heavies[i].Av?.Root); h.Heavies.RemoveAt(i); }
            foreach (var (p, yaw) in want)
            {
                if (h.Heavies.Any(x => x.Pos.DistanceTo(p) < 0.05f)) continue;
                var hv = new Ch47Heavy { Pos = p, Yaw = yaw, Until = float.MaxValue };
                hv.Av = SimAvatar(HumanNpcSuit(HeavyNpcPrefab));
                if (hv.Av?.Root != null) { SimRoot().AddChild(hv.Av.Root); hv.Av.Root.GlobalTransform = new Transform3D(new Basis(Vector3.Up, yaw), p); }
                h.Heavies.Add(hv); h.Out++;
            }
            foreach (var hv in h.Heavies)
                if (hv.Av?.Root != null && GodotObject.IsInstanceValid(hv.Av.Root))
                {
                    AnimAvatarTick(hv.Av, new AnimIn { Vel = Vector3.Zero, Yaw = hv.Yaw, Grounded = true }, adt);
                    hv.Av.Root.GlobalTransform = new Transform3D(new Basis(Vector3.Up, hv.Av.BodyYaw), hv.Pos);
                }
            if (h.Crate?.Label != null && GodotObject.IsInstanceValid(h.Crate.Label)) h.Crate.Label.Text = $"Hacking… {SimClock(CrateHackSeconds - h.Time)}";
            if (m.Status.Length > 0) Ch47Say(m.Status);
        }
        else
        {
            var s = _apc; s.Pos = U(o); s.Time = m.Time; s.V = m.V; s.Along = m.Along; s.CurIdx = m.CurIdx; s.Targets = m.Targets; s.StuckRev = m.StuckRev;
            while (s.Cur.Count < m.CurCount) s.Cur.Add(NV.Zero);
            if (s.Cur.Count > m.CurCount) s.Cur.RemoveRange(m.CurCount, s.Cur.Count - m.CurCount);
            if (s.Model != null && GodotObject.IsInstanceValid(s.Model)) s.Model.GlobalTransform = xf;
            if (CoopNow > _apcVizT) { _apcVizT = CoopNow + 0.5; ApcUiRefresh(); }
        }
        if (ui != null && GodotObject.IsInstanceValid(ui.Panel) && ui.Panel.Visible && (k != CsCh47 || m.HeliGone == 0)) SimFollow(ui, o);
        var tr = _csTrack[k]; tr.Add((DateTime.UtcNow.Ticks / 1e7, o)); if (tr.Count > 3000) tr.RemoveRange(0, 1000);
        return true;
    }

    // ---------------------------------------------------------------- clearance results
    void CsWHit(BinaryWriter w, ChinookHit x)
    {
        w.Write(x.Ins != null && InstAlive(x.Ins) ? NetIdOf(x.Ins) : ""); w.Write(x.Name ?? ""); w.Write(x.Part ?? ""); w.Write(x.Terrain);
        CoopWV(w, x.Point); w.Write(x.Along); w.Write(x.Time); w.Write(x.Speed); w.Write(x.Phase); w.Write(x.PhaseMask); w.Write(x.Samples); w.Write(x.Sev);
        CsWXf(w, x.Pose);
        w.Write(x.Bits.Count); foreach (var b in x.Bits) w.Write(b);
        w.Write(x.Boxes.Count); foreach (var b in x.Boxes) { CoopWV(w, b.Position); CoopWV(w, b.Size); }
    }
    ChinookHit CsRHit(BinaryReader r)
    {
        string id = r.ReadString();
        var x = new ChinookHit { Ins = id.Length > 0 && _coopById.TryGetValue(id, out var ins) && InstAlive(ins) ? ins : null, Name = r.ReadString(), Part = r.ReadString(), Terrain = r.ReadBoolean() };
        x.Point = CoopRV(r); x.Along = r.ReadSingle(); x.Time = r.ReadSingle(); x.Speed = r.ReadSingle(); x.Phase = r.ReadInt32(); x.PhaseMask = r.ReadInt32(); x.Samples = r.ReadInt32(); x.Sev = r.ReadInt32();
        x.Pose = CsRXf(r);
        int nb = r.ReadInt32(); for (int i = 0; i < nb; i++) x.Bits.Add(r.ReadString());
        int nx = r.ReadInt32(); for (int i = 0; i < nx; i++) x.Boxes.Add(new Aabb(CoopRV(r), CoopRV(r)));
        return x;
    }
    static void CsWXf(BinaryWriter w, Transform3D t) { CoopWV(w, t.Origin); CoopWV(w, t.Basis.X); CoopWV(w, t.Basis.Y); CoopWV(w, t.Basis.Z); }
    static Transform3D CsRXf(BinaryReader r) { var o = CoopRV(r); var x = CoopRV(r); var y = CoopRV(r); var z = CoopRV(r); return new Transform3D(new Basis(x, y, z), o); }

    byte[] CsResultMsg(byte k, int id, object run, int from)
    {
        var body = Deflate(Bytes(w =>
        {
            if (run is Ch47ColRun c)
            {
                w.Write(c.Check); w.Write(c.StopFirst); w.Write(c.Halt); w.Write(c.Finished); w.Write(c.Clear); w.Write(c.Complete); w.Write(c.Margin);
                w.Write(c.Verdict ?? ""); w.Write(c.Rig ?? ""); w.Write(c.DirSummary ?? ""); CoopWV(w, c.W?.Lz ?? Vector3.Zero);
                w.Write(c.MinClear); w.Write(c.MinWhat ?? ""); w.Write(c.MinPhase); CoopWV(w, c.MinAt); w.Write(c.DirDeg); w.Write(c.Steps); w.Write(c.Ms); w.Write(c.Along); w.Write(c.LandYawErr);
                w.Write(c.Dirs.Count); foreach (var d in c.Dirs) { w.Write(d.deg); w.Write(d.clear); w.Write(d.why ?? ""); }
                w.Write(c.Avoid.Count); foreach (var (key, v) in c.Avoid) { w.Write(key); w.Write(v.n); CoopWV(w, v.at); w.Write(v.phase); }
                w.Write(c.Hits.Count); foreach (var x in c.Hits) CsWHit(w, x);
                int n = Math.Max(0, c.Path.Count - from); w.Write(from); w.Write(n);
                for (int i = from; i < c.Path.Count; i++) { var s = c.Path[i]; CoopWV(w, s.P); CoopWV(w, s.Right); w.Write(s.Clear); w.Write((byte)s.Phase); w.Write((byte)s.Hit); }
            }
            else if (run is ApcRun a)
            {
                w.Write(a.Check); w.Write(a.StopFirst); w.Write(a.Halt); w.Write(a.Finished); w.Write(a.Clear); w.Write(a.Margin);
                w.Write(a.Verdict ?? ""); w.Write(a.Steps); w.Write(a.Blocks); w.Write(a.Ms); w.Write(a.MinClear); w.Write(a.MinWhat ?? "");
                w.Write(a.FirstPose.HasValue); if (a.FirstPose is Transform3D fp) CsWXf(w, fp);
                var warn = (_apc?.Col == a ? _apc.Warnings : _apcLastWarn) ?? new List<string>();
                w.Write(warn.Count); foreach (var s in warn) w.Write(s);
                w.Write(a.Hits.Count); foreach (var x in a.Hits) CsWHit(w, x);
                int n = Math.Max(0, a.Path.Count - from); w.Write(from); w.Write(n);
                for (int i = from; i < a.Path.Count; i++) { CoopWV(w, a.Path[i].p); w.Write((byte)a.Path[i].hit); }
            }
        }));
        return Bytes(w => { w.Write(CsResult); w.Write(k); w.Write(id); w.Write(body.Length); w.Write(body); });
    }

    void CsResultIn(byte k, BinaryReader rr)
    {
        int id = rr.ReadInt32(); int len = rr.ReadInt32();
        using var r = new BinaryReader(new MemoryStream(Inflate(rr.ReadBytes(len))));
        if (k == CsCh47)
        {
            bool same = id == _csCMirrorId && _csCMirror != null;
            var c = new Ch47ColRun { W = new ChinookWorld() };
            c.Check = r.ReadBoolean(); c.StopFirst = r.ReadBoolean(); c.Halt = r.ReadBoolean(); c.Finished = r.ReadBoolean(); c.Clear = r.ReadBoolean(); c.Complete = r.ReadBoolean(); c.Margin = r.ReadSingle();
            c.Verdict = r.ReadString(); c.Rig = r.ReadString(); c.DirSummary = r.ReadString(); c.W.Lz = CoopRV(r);
            c.MinClear = r.ReadSingle(); c.MinWhat = r.ReadString(); c.MinPhase = r.ReadInt32(); c.MinAt = CoopRV(r); c.DirDeg = r.ReadSingle(); c.Steps = r.ReadInt32(); c.Ms = r.ReadDouble(); c.Along = r.ReadSingle(); c.LandYawErr = r.ReadSingle();
            int nd = r.ReadInt32(); for (int i = 0; i < nd; i++) c.Dirs.Add((r.ReadSingle(), r.ReadBoolean(), r.ReadString()));
            int na = r.ReadInt32(); for (int i = 0; i < na; i++) { string key = r.ReadString(); c.Avoid[key] = (r.ReadInt32(), CoopRV(r), r.ReadInt32()); }
            int nh = r.ReadInt32(); for (int i = 0; i < nh; i++) c.Hits.Add(CsRHit(r));
            int from = r.ReadInt32(), np = r.ReadInt32();
            if (same && from > 0) c.Path.AddRange(_csCMirror.Path.Take(from));
            for (int i = 0; i < np; i++) c.Path.Add(new ChinookSample { P = CoopRV(r), Right = CoopRV(r), Clear = r.ReadSingle(), Phase = r.ReadByte(), Hit = r.ReadByte() });
            bool newlyDone = c.Finished && !(same && _csCMirror.Finished);
            _csCMirror = c; _csCMirrorId = id;
            if (_simOilRigClearanceCheck != null) return;   // a local check is running: it owns the window's result
            _simOilRigClearanceLast = c;
            Ch47ColParts();
            Ch47ColViz(c); Ch47ColUiRefresh();
            if (newlyDone) Notify($"CH47 clearance ({c.Rig}, host's run): {c.Verdict}", c.Clear ? LogNotice : LogWarn, c.Clear ? new Color(0.45f, 0.85f, 0.5f) : new Color(0.95f, 0.38f, 0.32f));
        }
        else if (k == CsApc)
        {
            bool same = id == _csApcMirrorId && _csApcMirror != null;
            var a = new ApcRun();
            a.Check = r.ReadBoolean(); a.StopFirst = r.ReadBoolean(); a.Halt = r.ReadBoolean(); a.Finished = r.ReadBoolean(); a.Clear = r.ReadBoolean(); a.Margin = r.ReadSingle();
            a.Verdict = r.ReadString(); a.Steps = r.ReadInt32(); a.Blocks = r.ReadInt32(); a.Ms = r.ReadDouble(); a.MinClear = r.ReadSingle(); a.MinWhat = r.ReadString();
            if (r.ReadBoolean()) a.FirstPose = CsRXf(r);
            var warn = new List<string>(); int nw = r.ReadInt32(); for (int i = 0; i < nw; i++) warn.Add(r.ReadString());
            int nh = r.ReadInt32(); for (int i = 0; i < nh; i++) a.Hits.Add(CsRHit(r));
            int from = r.ReadInt32(), np = r.ReadInt32();
            if (same && from > 0) a.Path.AddRange(_csApcMirror.Path.Take(from));
            for (int i = 0; i < np; i++) a.Path.Add((CoopRV(r), r.ReadByte()));
            bool newlyDone = a.Finished && !(same && _csApcMirror.Finished);
            _csApcMirror = a; _csApcMirrorId = id;
            if (_apcCheck != null) return;
            _apcLast = a; _apcLastWarn = warn;
            if (_apc != null && _csMirror[CsApc] != null) { _apc.Col = a; _apc.Warnings.Clear(); _apc.Warnings.AddRange(warn); }
            ApcParts();
            ApcViz(a); ApcUiRefresh();
            if (newlyDone) Notify($"APC test (host's run): {a.Verdict}", a.Clear ? LogNotice : LogWarn, a.Clear ? new Color(0.45f, 0.85f, 0.5f) : new Color(0.95f, 0.38f, 0.32f));
        }
    }

    // ---------------------------------------------------------------- simulation windows: co-op row (SimMakeUi hook)
    void CoopSimUiRow(VBoxContainer box)
    {
        var row = new HBoxContainer { Visible = false };
        row.AddThemeConstantOverride("separation", 8);
        row.AddChild(new Label { Text = "Co-op" });
        var opt = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Simulations run on the host and show for everyone in the session. Who may start, stop and change their speed:" };
        opt.AddItem("Only I start simulations"); opt.AddItem("I and editors start simulations");
        opt.Selected = _csWho;
        opt.ItemSelected += i => { _csWho = (int)i; WsSendSettings(); CsRowsRefresh(); };
        var info = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Modulate = new Color(0.75f, 0.85f, 1f) };
        row.AddChild(opt); row.AddChild(info);
        box.AddChild(row);
        _csRows.Add((row, opt, info));
        CsRowsRefresh();
    }

    void CsRowsRefresh()
    {
        _csRows.RemoveAll(x => !GodotObject.IsInstanceValid(x.row));
        foreach (var (row, opt, info) in _csRows)
        {
            row.Visible = CoopActive;
            opt.Visible = _coopHost;
            if (_coopHost && opt.Selected != _csWho) opt.Selected = _csWho;
            info.Visible = _coopClient;
            info.Text = !_coopClient ? "" : CsMayRun ? "Runs on the host and shows for everyone; you may start / stop it." : "The host's runs show here; only the host starts them in this session.";
        }
    }
}
