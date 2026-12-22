using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// coop45: massive changes in a co-op session. A whole-map change (New Procedural Map, Rerun Generation Steps, Set Up the
// Terrain, height map import, or any step that turns out big by ui41's rule: >= 500 prefabs, >= 25 paths, >= 25 % of the
// terrain) is not streamed to the other players edit by edit:
//   1. every other player is asked first ("<name> is ... Save a copy of your map first?" Save copy & continue / Continue /
//      Leave session); the change waits until all answered (20 s timeout, 2 min while someone saves);
//   2. the others get the loading screen with the map picture and the progress of the change;
//   3. the finished map goes to everyone in one go (the late-join snapshot); a joined editor that made the change uploads it.
// Step by Step runs stay live (each step syncs as it finishes). Editors without this message (older versions) are not asked
// and get the finished map as a snapshot. Message Massive = [sub][...]; older editors ignore it.
public partial class Main
{
    const double CoopBigChangesAskSecs = 20, BigChangeSaveSecs = 120, BigChangeProgEvery = 0.5;
    enum BigChangeMsg : byte { Caps, Ask, Answer, Begin, Progress, End, Request, Go, Done, Cancel, Abort }
    const byte CoopBigChangesAnsSaving = 1, BigChangeAnsSaved = 2, BigChangeAnsContinue = 3, BigChangeAnsLeave = 4;

    string _coopBigChangesOp;                 // this editor runs a massive change (host, or the joined editor that started it)
    int _coopBigChangesRemote = -1;           // host: id of the joined editor running a massive change
    string _coopBigChangesLate; bool _coopBigChangesLateRunning;   // a big step was pushed outside a gated change: shared as a whole map
    readonly HashSet<int> _coopBigChangesCaps = new();  // host: editors that understand Massive
    bool _coopBigChangesHostCaps; int _coopBigChangesCapsFor = -1;
    int _coopBigChangesToken, _bigChangeOpToken;
    readonly Dictionary<int, byte> _coopBigChangesAns = new(); int _coopBigChangesAskToken; bool _coopBigChangesAskAbort, _bigChangeAsking;
    int _coopBigChangesReqToken; byte _coopBigChangesGoState; string _coopBigChangesGoWhy = "";
    bool _coopBigChangesShown; double _coopBigChangesProgIn, _bigChangeProgOut, _bigChangeHandoffAt, _bigChangeLastTick; string _coopBigChangesShowTitle = ""; LoadSess _coopBigChangesSess;
    AcceptDialog _coopBigChangesDlg; Label _coopBigChangesDlgTime; int _coopBigChangesDlgToken; double _coopBigChangesDlgUntil; System.Action<byte> _coopBigChangesDlgAnswer;
    public int CoopBigChangesAsked, BigChangeShownCount, BigChangeProgressIn, BigChangeBegins, BigChangeEnds, BigChangeSnapsAfter; public string CoopBigChangesSavedPath = "", BigChangeLastAsk = "", BigChangeTrace = "";
    public double CoopBigChangesSavedAt, BigChangeBeginAt, BigChangeAnsweredAt;

    bool CoopBigChangesMassive => _coopBigChangesOp != null || _coopBigChangesRemote >= 0;
    bool CoopBigChangesHold => CoopBigChangesMassive || _coopBigChangesLate != null;
    bool CoopBigChangesQuiet => CoopBigChangesHold || (_busy != null && !_busy.Soft);   // also no partial streaming while a long step runs
    void CoopBigChangesLog(string s) { GD.Print("[coopchanges] " + s); BigChangeTrace = (BigChangeTrace.Length > 3000 ? BigChangeTrace[^2000..] : BigChangeTrace) + s + "\n"; }
    static double CoopBigChangesNow => Time.GetTicksMsec() / 1000.0;

    IEnumerable<CoopPeer> CoopBigChangesLive => _coopPeers.Where(p => p.Authed && !p.Closing);

    void CoopBigChangesReset()   // hook (CoopStop)
    {
        _coopBigChangesOp = null; _coopBigChangesRemote = -1; _coopBigChangesLate = null; _coopBigChangesCaps.Clear(); _coopBigChangesHostCaps = false; _coopBigChangesCapsFor = -1;
        _coopBigChangesAns.Clear(); _coopBigChangesGoState = 2; _coopBigChangesGoWhy = "the session ended"; _coopBigChangesAskAbort = true;
        CoopBigChangesCloseDialog(); CoopBigChangesOverlayOff(true);
    }

    void CoopBigChangesSend(CoopPeer p, BigChangeMsg sub, System.Action<BinaryWriter> w = null) => CoopSend(p, CoopMsg.Massive, Bytes(b => { b.Write((byte)sub); w?.Invoke(b); }));
    void CoopBigChangesSendAll(BigChangeMsg sub, System.Action<BinaryWriter> w, int except = -1) { foreach (var p in CoopBigChangesLive) if (p.Id != except && _coopBigChangesCaps.Contains(p.Id)) CoopBigChangesSend(p, sub, w); }

    // ---------------------------------------------------------------- wrapping a massive change
    // true: this call should run the change through the gate (co-op with somebody else, not already inside one).
    bool CoopBigChangesWrap()
    {
        if (_coopBigChangesOp != null || !CoopActive || !_coopReady || _coopLoading) return false;
        if (_coopHost) return CoopBigChangesLive.Any();
        return _coopLink != null && _coopBigChangesHostCaps && !CoopViewOnly;
    }

    async Task CoopBigChangesRun(string what, System.Func<Task> op) { if (!await CoopBigChangesBegin(what, true)) return; try { await op(); } finally { CoopBigChangesEnd(); } }
    async Task<T> CoopBigChangesRun<T>(string what, System.Func<Task<T>> op, T refused) { if (!await CoopBigChangesBegin(what, true)) return refused; try { return await op(); } finally { CoopBigChangesEnd(); } }

    // Asks the other players, then shows them the loading screen. false = not started (cancelled / refused).
    async Task<bool> CoopBigChangesBegin(string what, bool cancellable)
    {
        if (_coopHost)
        {
            if (_coopBigChangesRemote >= 0 || _coopBigChangesOp != null) { CoopStatus("Another player's big change is still running."); return false; }
            _coopBigChangesOp = what;   // hold: nothing streams while the others answer
            if (!await CoopBigChangesAsk(_coopName, what, 0, cancellable)) { _coopBigChangesOp = null; CoopStatus("Cancelled: the map was not changed."); return false; }
            _bigChangeOpToken = _coopBigChangesAskToken;
            CoopBigChangesSendAll(BigChangeMsg.Begin, w => { w.Write(_bigChangeOpToken); w.Write(_coopName); w.Write(what); });
            CoopBigChangesLog($"begin '{what}' (host), {CoopBigChangesLive.Count()} other editor(s)");
            CoopStatus($"Changing the whole map: the other players see the loading screen until it is done.");
            return true;
        }
        if (!_coopClient || _coopLink == null) return false;
        _coopBigChangesReqToken = ++_coopBigChangesToken; _coopBigChangesGoState = 0; _coopBigChangesGoWhy = "";
        _coopBigChangesOp = what;   // quiet while we wait
        CoopBigChangesSend(_coopLink, BigChangeMsg.Request, w => { w.Write(_coopBigChangesReqToken); w.Write(what); });
        CoopBigChangesLog($"request '{what}' token {_coopBigChangesReqToken}");
        var b = BusyBegin("Waiting for the other players", cancellable);
        double t0 = CoopBigChangesNow;
        try
        {
            while (_coopBigChangesGoState == 0)
            {
                BusyReport(b, -1f, "They are asked whether to save a copy of their map first…");
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                if (!_coopClient || _coopLink == null) { _coopBigChangesGoState = 2; _coopBigChangesGoWhy = "the session ended"; }
                else if (b.Cancelled) { CoopBigChangesSend(_coopLink, BigChangeMsg.Abort, w => w.Write(_coopBigChangesReqToken)); _coopBigChangesGoState = 2; _coopBigChangesGoWhy = "cancelled"; }
                else if (CoopBigChangesNow - t0 > BigChangeSaveSecs + 30) { _coopBigChangesGoState = 2; _coopBigChangesGoWhy = "the host did not answer"; }
            }
        }
        finally { BusyEnd(b); }
        if (_coopBigChangesGoState != 1) { _coopBigChangesOp = null; CoopStatus($"Not started: {_coopBigChangesGoWhy}."); CoopBigChangesLog("refused: " + _coopBigChangesGoWhy); return false; }
        _bigChangeOpToken = _coopBigChangesReqToken;
        CoopBigChangesLog($"go '{what}'");
        return true;
    }

    void CoopBigChangesEnd()
    {
        if (_coopBigChangesOp == null) return;
        string what = _coopBigChangesOp; _coopBigChangesOp = null;
        if (_coopHost)
        {
            CoopInitShadows();   // the finished map is the new shared state
            foreach (var p in CoopBigChangesLive) p.NeedSnap = true;   // CoopProtocolTick sends it (built once)
            CoopBigChangesSendAll(BigChangeMsg.End, w => { w.Write(_bigChangeOpToken); w.Write((byte)1); });
            CoopBigChangesLog($"end '{what}': map to {CoopBigChangesLive.Count()} editor(s)");
            CoopStatus("Sending the changed map to everyone…");
        }
        else if (_coopClient && _coopLink != null)
        {
            CoopUploadOrRevert();   // the host reloads it and sends it to everyone
            CoopBigChangesSend(_coopLink, BigChangeMsg.Done, w => w.Write(_bigChangeOpToken));
            CoopBigChangesLog($"end '{what}': uploaded");
        }
    }

    // Host: ask every other editor that understands it (and the host's own user when a joined editor starts the change).
    async Task<bool> CoopBigChangesAsk(string who, string what, int initiator, bool cancellable)
    {
        var ask = CoopBigChangesLive.Where(p => p.Id != initiator && _coopBigChangesCaps.Contains(p.Id)).Select(p => p.Id).ToList();
        if (initiator > 0) ask.Add(0);
        _coopBigChangesAskToken = ++_coopBigChangesToken; _coopBigChangesAskAbort = false;
        if (ask.Count == 0) return true;
        _coopBigChangesAns.Clear(); foreach (int id in ask) _coopBigChangesAns[id] = 0;
        int token = _coopBigChangesAskToken;
        CoopBigChangesSendAll(BigChangeMsg.Ask, w => { w.Write(token); w.Write(who); w.Write(what); w.Write((float)CoopBigChangesAskSecs); }, initiator);
        if (initiator > 0) CoopBigChangesShowAsk(token, who, what, a => { if (_coopBigChangesAskToken == token) _coopBigChangesAns[0] = a; });
        CoopBigChangesLog($"ask '{what}' token {token}: {ask.Count} player(s)");
        var b = initiator == 0 ? BusyBegin("Waiting for the other players", cancellable) : null;
        double t0 = CoopBigChangesNow, until = t0 + CoopBigChangesAskSecs, last = t0;
        _bigChangeAsking = true;
        try
        {
            while (true)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                if (!_coopHost) return false;
                double gap = CoopBigChangesNow - last; last = CoopBigChangesNow;
                if (gap > 1.0) { until += gap; t0 += gap; }   // a stalled frame (heavy load, swapping) does not use up the players' time
                foreach (int id in _coopBigChangesAns.Keys.ToList()) if (id != 0 && !CoopBigChangesLive.Any(p => p.Id == id)) _coopBigChangesAns[id] = BigChangeAnsLeave;
                if (initiator > 0 && !CoopBigChangesLive.Any(p => p.Id == initiator)) _coopBigChangesAskAbort = true;
                if (_coopBigChangesAns.Values.Any(a => a == CoopBigChangesAnsSaving)) until = System.Math.Max(until, t0 + BigChangeSaveSecs);
                bool all = _coopBigChangesAns.Values.All(a => a >= BigChangeAnsSaved);
                double now = CoopBigChangesNow;
                if (_coopBigChangesAskAbort || (b != null && b.Cancelled))
                {
                    CoopBigChangesSendAll(BigChangeMsg.Cancel, w => w.Write(token), initiator);
                    if (_coopBigChangesDlgToken == token) CoopBigChangesCloseDialog();
                    CoopBigChangesLog("ask cancelled");
                    return false;
                }
                if (all || now > until) break;
                string list = string.Join(" · ", _coopBigChangesAns.Select(kv => $"{(kv.Key == 0 ? _coopName : _coopNames.GetValueOrDefault(kv.Key, "?"))}: {CoopBigChangesAnsText(kv.Value)}"));
                BusyReport(b, (float)((now - t0) / (until - t0)), $"{list}  (starts in {until - now:0} s)");
                if (initiator == 0) CoopStatus($"Waiting for the other players before the change: {list}");
            }
        }
        finally { BusyEnd(b); _bigChangeAsking = false; }
        CoopBigChangesLog("answers: " + string.Join(", ", _coopBigChangesAns.Select(kv => $"{kv.Key}={CoopBigChangesAnsText(kv.Value)}")));
        if (_coopBigChangesDlgToken == token) CoopBigChangesCloseDialog();   // the host's own question timed out: continue
        return true;
    }
    static string CoopBigChangesAnsText(byte a) => a switch { CoopBigChangesAnsSaving => "saving a copy", BigChangeAnsSaved => "saved a copy", BigChangeAnsContinue => "ready", BigChangeAnsLeave => "left", _ => "not answered yet" };

    // ---------------------------------------------------------------- messages
    void CoopBigChangesHostMsg(CoopPeer p, byte[] pl)   // hook (CoopHostHandleExtra)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        var sub = (BigChangeMsg)r.ReadByte();
        switch (sub)
        {
            case BigChangeMsg.Caps: _coopBigChangesCaps.Add(p.Id); CoopBigChangesSend(p, BigChangeMsg.Caps, w => w.Write(1)); return;
            case BigChangeMsg.Answer:
            {
                int token = r.ReadInt32(); byte a = r.ReadByte();
                if (token == _coopBigChangesAskToken && _coopBigChangesAns.ContainsKey(p.Id)) _coopBigChangesAns[p.Id] = a;
                return;
            }
            case BigChangeMsg.Request: { int token = r.ReadInt32(); string what = r.ReadString(); _ = CoopBigChangesHostRequest(p, token, what); return; }
            case BigChangeMsg.Abort: if (_coopBigChangesRemote == p.Id) _coopBigChangesAskAbort = true; return;
            case BigChangeMsg.Progress:
            {
                if (_coopBigChangesRemote != p.Id) return;
                float f = r.ReadSingle(); string t = r.ReadString(), s = r.ReadString();
                CoopBigChangesShowProgress(f, t, s);
                CoopBigChangesSendAll(BigChangeMsg.Progress, w => { w.Write(f); w.Write(t); w.Write(s); }, p.Id);
                return;
            }
            case BigChangeMsg.Done:
            {
                if (_coopBigChangesRemote != p.Id) return;
                _coopBigChangesRemote = -1; int token = r.ReadInt32();
                CoopBigChangesSendAll(BigChangeMsg.End, w => { w.Write(token); w.Write((byte)1); }, p.Id);
                CoopBigChangesHandoff();
                CoopBigChangesLog($"{p.Name} finished: their map is reloaded and sent to everyone");
                return;
            }
        }
    }

    async Task CoopBigChangesHostRequest(CoopPeer p, int token, string what)
    {
        if (_coopBigChangesOp != null || _coopBigChangesRemote >= 0 || MapLoading || !CoopMayEdit(p)) { CoopBigChangesSend(p, BigChangeMsg.Go, w => { w.Write(token); w.Write((byte)0); w.Write(!CoopMayEdit(p) ? "you are view-only" : "another big change is running"); }); return; }
        _coopBigChangesRemote = p.Id;
        CoopBigChangesLog($"{p.Name} asks to start '{what}'");
        bool ok = await CoopBigChangesAsk(p.Name, what, p.Id, false);
        if (!ok || !_coopPeers.Contains(p) || p.Closing) { _coopBigChangesRemote = -1; if (_coopPeers.Contains(p)) CoopBigChangesSend(p, BigChangeMsg.Go, w => { w.Write(token); w.Write((byte)0); w.Write("cancelled"); }); return; }
        CoopBigChangesSendAll(BigChangeMsg.Begin, w => { w.Write(token); w.Write(p.Name); w.Write(what); }, p.Id);
        CoopBigChangesOverlayOn($"{p.Name} {what}…");
        CoopBigChangesSend(p, BigChangeMsg.Go, w => { w.Write(token); w.Write((byte)1); w.Write(""); });
        CoopStatus($"{p.Name} {what}: waiting for the finished map.");
    }

    void CoopBigChangesClientMsg(byte[] pl)   // hook (CoopClientHandleExtra)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        var sub = (BigChangeMsg)r.ReadByte();
        switch (sub)
        {
            case BigChangeMsg.Caps: _coopBigChangesHostCaps = true; return;
            case BigChangeMsg.Ask:
            {
                int token = r.ReadInt32(); string who = r.ReadString(), what = r.ReadString();
                CoopBigChangesAsked++; BigChangeLastAsk = $"{who} {what}";
                CoopBigChangesShowAsk(token, who, what, a => CoopBigChangesSend(_coopLink, BigChangeMsg.Answer, w => { w.Write(token); w.Write(a); }));
                return;
            }
            case BigChangeMsg.Cancel: { int token = r.ReadInt32(); if (_coopBigChangesDlgToken == token) CoopBigChangesCloseDialog(); return; }
            case BigChangeMsg.Begin:
            {
                r.ReadInt32(); string who = r.ReadString(), what = r.ReadString();
                CoopBigChangesCloseDialog();
                BigChangeBegins++; BigChangeBeginAt = CoopBigChangesNow;
                if (!_coopLoading) CoopBigChangesOverlayOn($"{who} {what}…");
                return;
            }
            case BigChangeMsg.Progress: { float f = r.ReadSingle(); string t = r.ReadString(), s = r.ReadString(); CoopBigChangesShowProgress(f, t, s); return; }
            case BigChangeMsg.End:
            {
                r.ReadInt32(); bool snap = r.ReadByte() == 1;
                BigChangeEnds++;
                if (!snap) CoopBigChangesOverlayOff(true);
                else { if (_coopBigChangesShown && _loadSub != null) _loadSub.Text = "receiving the map…"; _bigChangeHandoffAt = CoopBigChangesNow + 180; }   // the snapshot takes the loading screen over
                return;
            }
            case BigChangeMsg.Go:
            {
                int token = r.ReadInt32(); byte ok = r.ReadByte(); string why = r.ReadString();
                if (token == _coopBigChangesReqToken) { _coopBigChangesGoState = ok == 1 ? (byte)1 : (byte)2; _coopBigChangesGoWhy = why; }
                return;
            }
        }
    }

    // CoopBeginSnapshot hook: the map load's own loading screen takes over from ours.
    void CoopBigChangesSnapshotStarts()
    {
        if (_coopBigChangesShown || _bigChangeHandoffAt > 0) BigChangeSnapsAfter++;
        if (_coopBigChangesShown) { _generatorMemoryOverlay = false; _coopBigChangesShown = false; }
        _bigChangeHandoffAt = 0;
    }

    // CoopOnMapLoaded / CoopOnWorldRebuilt hook: loads that are part of a massive change are not shared one by one.
    bool CoopBigChangesMapEvent(string path)
    {
        if (_coopHost && CoopBigChangesHold) { CoopInitShadows(); CoopBigChangesLog($"map load during the change ({System.IO.Path.GetFileName(path)}): shared at the end"); return true; }
        if (_coopClient && _coopBigChangesOp != null) return true;   // our own change: uploaded at the end
        return false;
    }

    // Push hook: a big step made outside a gated change (generator, map-wide edit) goes out as a whole map.
    void CoopBigChangesOnPush(IUndoable op)
    {
        if (op == null || _coopBigChangesOp != null || _coopBigChangesLate != null || _sbsActive || !CoopActive || !_coopReady || _coopLoading || CoopMapLoading || _coopAwaitSnap) return;
        if (_coopHost ? !CoopBigChangesLive.Any() || _coopBigChangesRemote >= 0 : (!_coopBigChangesHostCaps || CoopViewOnly)) return;
        var s = UndoSafetyMeasure(op);   // UndoSafety.cs: the same "big step" rule as the undo prompt
        if (!UndoSafetyIsBig(s)) return;
        _coopBigChangesLate = s.Label ?? "a big change";
        CoopBigChangesLog($"big step '{_coopBigChangesLate}' ({UndoSafetySummary(s)}): shared as a whole map");
    }

    async Task CoopBigChangesLateRun()
    {
        _coopBigChangesLateRunning = true;
        string what = $"made a big change ({_coopBigChangesLate})";
        try
        {
            bool ok;   // _coopBigChangesLate stays set while asking: nothing streams meanwhile
            if (_coopHost) { _coopBigChangesOp = what; ok = await CoopBigChangesAskLate(what); }
            else ok = await CoopBigChangesBegin(what, false);
            if (ok) CoopBigChangesEnd(); else _coopBigChangesOp = null;   // refused (another change is running): it streams as before
        }
        finally { _coopBigChangesLate = null; _coopBigChangesLateRunning = false; }
    }
    async Task<bool> CoopBigChangesAskLate(string what)   // host: like CoopBigChangesBegin, the change is already made (no Cancel)
    {
        await CoopBigChangesAsk(_coopName, what, 0, false);
        _bigChangeOpToken = _coopBigChangesAskToken;
        CoopBigChangesSendAll(BigChangeMsg.Begin, w => { w.Write(_bigChangeOpToken); w.Write(_coopName); w.Write(what); });
        return true;
    }

    // ---------------------------------------------------------------- per frame
    void CoopBigChangesTick(double now)   // hook (CoopTick)
    {
        if (_coopClient && _coopLink != null && _coopReady && _coopPeerId > 0 && _coopBigChangesCapsFor != _coopPeerId) { _coopBigChangesCapsFor = _coopPeerId; CoopBigChangesSend(_coopLink, BigChangeMsg.Caps, w => w.Write(1)); }
        double gap = now - _bigChangeLastTick; _bigChangeLastTick = now;
        if (gap > 1.0) _coopBigChangesDlgUntil += gap;   // a stalled frame does not count against the answer time
        if (_coopBigChangesDlg != null && GodotObject.IsInstanceValid(_coopBigChangesDlg) && _coopBigChangesDlg.Visible)
        {
            double left = _coopBigChangesDlgUntil - now;
            if (_coopBigChangesDlgTime != null) _coopBigChangesDlgTime.Text = $"Continues by itself in {System.Math.Max(0, left):0} s.";
            if (left <= 0) CoopBigChangesDlgPick(BigChangeAnsContinue);
        }
        if (_coopBigChangesOp != null && now >= _bigChangeProgOut)
        {
            _bigChangeProgOut = now + BigChangeProgEvery;
            var (f, t, s) = BigChangeSample();
            if (_coopHost) CoopBigChangesSendAll(BigChangeMsg.Progress, w => { w.Write(f); w.Write(t); w.Write(s); });
            else if (_coopLink != null) CoopBigChangesSend(_coopLink, BigChangeMsg.Progress, w => { w.Write(f); w.Write(t); w.Write(s); });
        }
        if (_coopHost && _coopBigChangesRemote >= 0 && !_bigChangeAsking && !CoopBigChangesLive.Any(p => p.Id == _coopBigChangesRemote))
        {
            CoopBigChangesLog("the editor making the change left: the host's map goes to everyone");
            _coopBigChangesRemote = -1; CoopBigChangesOverlayOff(true);
            CoopInitShadows(); foreach (var p in CoopBigChangesLive) p.NeedSnap = true;
            CoopBigChangesSendAll(BigChangeMsg.End, w => { w.Write(0); w.Write((byte)1); });
        }
        if (_coopBigChangesLate != null && !_coopBigChangesLateRunning && _busy == null && !CoopLocalBusy && !MapLoading && _coopBigChangesOp == null && _coopBigChangesRemote < 0) _ = CoopBigChangesLateRun();
        if (_bigChangeHandoffAt > 0 && now > _bigChangeHandoffAt)
        {
            _bigChangeHandoffAt = 0;
            if (_coopBigChangesShown || (_ld != null && _ld == _coopBigChangesSess)) { CoopBigChangesLog("no map load took the loading screen over: closed"); CoopBigChangesOverlayOff(true); }
        }
        if (_coopBigChangesShown && _coopBigChangesProgIn > 0 && now - _coopBigChangesProgIn > 900 && _bigChangeHandoffAt == 0) { CoopBigChangesLog("no progress for 15 min: loading screen closed"); CoopBigChangesOverlayOff(true); }
    }

    (float, string, string) BigChangeSample()
    {
        if (_busy != null) return (_busy.Frac, _busy.Title ?? "", _busy.Text ?? "");
        if (_loadLayer != null && _loadLayer.Visible && _loadBar != null) return ((float)(_loadBar.Value / 100.0), _loadLabel?.Text ?? "", _loadSub?.Text ?? "");
        return (-1f, "working", "");
    }

    // ---------------------------------------------------------------- loading screen for the other players
    void CoopBigChangesOverlayOn(string title)
    {
        if (_coopBigChangesShown) return;
        _coopBigChangesShowTitle = title;
        var s = new LoadSess { Path = MapFile ?? "", Fast = true, Cancellable = false };
        _coopBigChangesSess = s;
        LoadSessBegin(s);   // MapLoadingView.cs: 3-D view off, picture tick
        ShowLoading(title, "waiting for progress…");
        _generatorMemoryOverlay = true;   // not a map load (MapLoading stays false: the snapshot can start)
        _coopBigChangesShown = true; BigChangeShownCount++; _coopBigChangesProgIn = CoopBigChangesNow;
        if (_loadBar != null) _loadBar.Value = 2;
        string path = _coopClient ? _coopSnapPath : MapFile;
        if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
        {
            var read = Task.Run(() => RustBuild.MapIO.WorldFile.Load(path, out uint _, out long _));
            async void Pic() { try { var w = await read; if (_ld == s && s.Pic == null && s.PicTask == null) LoadPicStart(s, w, path); } catch (System.Exception e) { GD.Print("[coopchanges] map picture: " + e.Message); } }
            Pic();
        }
        CoopBigChangesLog("loading screen: " + title);
    }

    void CoopBigChangesShowProgress(float f, string t, string s)
    {
        if (!_coopBigChangesShown || _loadLayer == null) return;
        BigChangeProgressIn++; _coopBigChangesProgIn = CoopBigChangesNow;
        if (_loadLabel != null) _loadLabel.Text = _coopBigChangesShowTitle;
        if (_loadSub != null) _loadSub.Text = string.IsNullOrEmpty(s) ? t : $"{t}: {s}";
        if (_loadBar != null && f >= 0f) _loadBar.Value = Mathf.Clamp(f * 100f, 2f, 99f);
    }

    void CoopBigChangesOverlayOff(bool hide)
    {
        if (!_coopBigChangesShown && _coopBigChangesSess == null) return;
        bool mine = _coopBigChangesShown;
        _coopBigChangesShown = false; _generatorMemoryOverlay = false;
        if (hide && _ld != null && _ld == _coopBigChangesSess) { LoadSessDone(); HideLoading(); }
        else if (hide && mine && _ld == null) HideLoading();
        _coopBigChangesSess = null; _bigChangeHandoffAt = 0;
    }

    // Host after a joined editor's Done: its upload's reload takes the loading screen over (closed in 5 s if none starts).
    void CoopBigChangesHandoff()
    {
        if (!_coopBigChangesShown) return;
        _coopBigChangesShown = false; _generatorMemoryOverlay = false;
        _bigChangeHandoffAt = CoopBigChangesNow + 5;
    }

    // ---------------------------------------------------------------- the question
    void CoopBigChangesShowAsk(int token, string who, string what, System.Action<byte> answer)
    {
        CoopBigChangesCloseDialog();
        _coopBigChangesDlgToken = token; _coopBigChangesDlgUntil = CoopBigChangesNow + CoopBigChangesAskSecs; _coopBigChangesDlgAnswer = answer;
        var dlg = new AcceptDialog { Title = "Co-op: the whole map changes", OkButtonText = "Save copy & continue", DialogHideOnOk = false, Exclusive = false, Name = "Coop45Ask" };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 8);
        vb.AddChild(new Label { Text = $"{who} {what}.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) });
        vb.AddChild(new Label { Text = "When it is done your map is replaced with the result, and changes that are only on your computer are lost. Save a copy of your map first?", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) });
        _coopBigChangesDlgTime = new Label { Modulate = new Color(1, 1, 1, 0.6f) };
        vb.AddChild(_coopBigChangesDlgTime);
        dlg.AddChild(vb);
        dlg.GetOkButton().TooltipText = "Saves your current map as a copy (File ▸ Recent Files lists it), then lets the change go ahead";
        var cont = dlg.AddButton("Continue", false, "continue"); cont.TooltipText = "Don't save; the change goes ahead";
        var leave = dlg.AddButton("Leave session", false, "leave"); leave.TooltipText = "Leave the co-op session and keep your map as it is";
        dlg.Confirmed += () => CoopBigChangesDlgPick(CoopBigChangesAnsSaving);
        dlg.CustomAction += a => CoopBigChangesDlgPick(a == "leave" ? BigChangeAnsLeave : BigChangeAnsContinue);
        dlg.Canceled += () => CoopBigChangesDlgPick(BigChangeAnsContinue);
        AddChild(dlg);
        _coopBigChangesDlg = dlg;
        dlg.PopupCentered(new Vector2I(460, 170));
        CoopBigChangesLog($"asked: {who} {what}");
    }

    async void CoopBigChangesDlgPick(byte a)
    {
        var answer = _coopBigChangesDlgAnswer; int token = _coopBigChangesDlgToken;
        _coopBigChangesDlgAnswer = null;
        CoopBigChangesCloseDialog();
        if (answer == null) return;
        BigChangeAnsweredAt = CoopBigChangesNow;
        if (a == CoopBigChangesAnsSaving)
        {
            answer(CoopBigChangesAnsSaving);
            string path = await CoopBigChangesSaveCopy();
            answer(path != null ? BigChangeAnsSaved : BigChangeAnsContinue);
            return;
        }
        if (a == BigChangeAnsLeave)
        {
            answer(BigChangeAnsLeave);
            if (_coopClient) CoopStop("you left before the map was changed");
            return;
        }
        answer(a);
    }

    void CoopBigChangesCloseDialog()
    {
        var d = _coopBigChangesDlg; _coopBigChangesDlg = null; _coopBigChangesDlgTime = null; _coopBigChangesDlgToken = 0;
        if (d != null && GodotObject.IsInstanceValid(d)) { d.Hide(); d.QueueFree(); }
    }

    static string CoopBigChangesCopyDir => System.IO.Path.Combine(UserDataDir, "coop_copies");
    async Task<string> CoopBigChangesSaveCopy()
    {
        string name = System.IO.Path.GetFileNameWithoutExtension(string.IsNullOrEmpty(MapFile) ? "map" : MapFile);
        if (name.StartsWith("session_")) name = name[8..];
        System.IO.Directory.CreateDirectory(CoopBigChangesCopyDir);
        string path = System.IO.Path.Combine(CoopBigChangesCopyDir, $"{name}_copy_{System.DateTime.Now:yyyyMMdd_HHmmss}.map");
        bool ok = false;
        try { await BusyRunSync("Saving a copy of your map", () => ok = SaveTo(path), System.IO.Path.GetFileName(path)); }
        catch (System.Exception e) { GD.PrintErr("[coopchanges] save copy: " + e.Message); }
        if (!ok) { CoopNotify("Could not save the copy of your map.", new Color(1f, 0.5f, 0.4f)); return null; }
        RecordRecent(path);
        CoopBigChangesSavedPath = path; CoopBigChangesSavedAt = CoopBigChangesNow;
        CoopNotify($"Your copy was saved: {path} (File ▸ Recent Files).", new Color(0.6f, 0.9f, 0.6f));
        CoopBigChangesLog("copy saved: " + path);
        return path;
    }
}
