using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using Color = Godot.Color;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// coopfix17: co-op link robustness.
//  • Heartbeat thread: when the main thread has not pumped a link for 1.5 s (a long load step, a BusyExclusive worker step
//    that pauses Main._Process, a slow frame) a background thread writes a keep-alive Ping between frames and notes incoming
//    bytes, so neither side times the other out while it is merely busy. Socket calls of the pump and the thread share a
//    per-link lock; the thread only writes when no frame is half-sent (OutOff == 0).
//  • A lost link (no Bye / Reject / kick) reconnects by itself (password kept in memory) for up to 2 minutes; the map stays.
//  • Resume: the reconnecting editor sends the host's session id + its state hashes in Hello. Same session and same map
//    structure → no snapshot: the host sends only the parts whose hashes differ (the anti-entropy resync) and the editor
//    stays on its loaded map. The host closes the editor's old link (not timed out yet) instead of keeping a frozen twin
//    "Bob (2)", and a player whose join was already answered does not get the join popup again.
//  • Message trace (env RUSTBUILD_COOP_TRACE=1 or DebugCoopTrace): every frame in / out with time, peer, type and size, plus
//    link events, to <user data>/coop_trace.log.
public partial class Main
{
    bool _coopTrace = System.Environment.GetEnvironmentVariable("RUSTBUILD_COOP_TRACE") == "1";
    StreamWriter _coopTraceW; string _coopTracePath;

    void CoopTraceLine(string s)
    {
        if (!_coopTrace) return;
        try
        {
            if (_coopTraceW == null)
            {
                _coopTracePath ??= System.IO.Path.Combine(UserDataDir, "coop_trace.log");
                _coopTraceW = new StreamWriter(_coopTracePath, true) { AutoFlush = true };
            }
            _coopTraceW.WriteLine($"{CoopNow,10:F3} {(_coopHost ? "H" : _coopClient ? "C" : "-")} {s}");
        }
        catch { }
    }
    void CoopTraceMsg(CoopPeer p, bool inbound, byte t, int len)
    {
        if (_coopTrace) CoopTraceLine($"{(inbound ? "<-" : "->")} {(p == _coopLink ? "host" : $"p{p.Id}")} {(CoopMsg)t} {len}");
    }


    const int CoopReadMax = 8 << 20;   // bytes read per link per frame
    int CoopAvail(CoopPeer p) { lock (p) return p.Tcp.GetAvailableBytes(); }

    // Host: an editor still downloading / loading the map gets 4× the time (its loader may hold the main thread for long).
    double CoopPeerTimeout(CoopPeer p) => p.Loaded ? _coopTimeout : _coopTimeout * 4;

    // ---------------------------------------------------------------- per frame (session running)
    double _coopGapMaxHost, _coopGapMaxClient, _coopNextGapLog;   // longest silence seen on any link (s)
    void CoopLinkRobustnessTick(double now)
    {
        double tnow = Time.GetTicksMsec() / 1000.0;
        if (_coopClient && _coopLink != null)
        {
            double g = tnow - _coopLink.LastRecv; if (g > _coopGapMaxClient) _coopGapMaxClient = g;
            if (g > 3 && _coopTrace && now >= _coopNextGapLog) { _coopNextGapLog = now + 1; CoopTraceLine($"!! nothing from the host for {g:F1} s"); }
            if (_coopAutoAttempt && !_coopWelcomed && tnow - _coopLink.Joined > 15) { CoopLinkLost("lost connection to the host (no answer)"); return; }   // a reconnect attempt that hangs
        }
        foreach (var p in _coopPeers) if (p.Authed)
        {
            double g = tnow - p.LastRecv; if (g > _coopGapMaxHost) _coopGapMaxHost = g;
            if (g > 3 && _coopTrace && now >= _coopNextGapLog) { _coopNextGapLog = now + 1; CoopTraceLine($"!! nothing from p{p.Id} {p.Name} for {g:F1} s"); }
        }
        CoopResumeTrack();
    }

    // ---------------------------------------------------------------- heartbeat thread
    sealed class CoopHbState { public long PumpTick, LastBeat; public byte[] Pending; public int PendingOff; public int Beats, Seen; }
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoopPeer, CoopHbState> _coopHb = new();
    CoopHbState CoopHbOf(CoopPeer p) => _coopHb.GetValue(p, _ => new CoopHbState());
    volatile CoopPeer[] _coopHbLinks = System.Array.Empty<CoopPeer>();
    volatile bool _coopHbRun, _coopHbPause; System.Threading.Thread _coopHbThread;
    double _coopHbClock0; int _coopHbBeats, _coopHbSeen; bool _coopHbOff;
    static readonly byte[] CoopHbFrame = Frame(CoopMsg.Ping, null);

    // CoopPump (under the link lock): the main thread is serving this link.
    void CoopHbPumped(CoopPeer p) => System.Threading.Volatile.Write(ref CoopHbOf(p).PumpTick, System.Diagnostics.Stopwatch.GetTimestamp());

    // CoopPump: finish a keep-alive the thread could only half-write; false = not done yet, write nothing else.
    bool CoopHbFlush(CoopPeer p)
    {
        if (!_coopHb.TryGetValue(p, out var h) || h.Pending == null) return true;
        lock (p) return h.Pending == null || CoopHbWritePending(p, h);
    }
    static bool CoopHbWritePending(CoopPeer p, CoopHbState h)
    {
        var rest = new byte[h.Pending.Length - h.PendingOff];
        System.Buffer.BlockCopy(h.Pending, h.PendingOff, rest, 0, rest.Length);
        var r = p.Tcp.PutPartialData(rest);
        if ((Error)(int)r[0] == Error.Ok) h.PendingOff += (int)r[1];
        if (h.PendingOff < h.Pending.Length) return false;
        h.Pending = null; h.PendingOff = 0;
        return true;
    }

    void CoopHbLoop()
    {
        long f = System.Diagnostics.Stopwatch.Frequency;
        while (_coopHbRun)
        {
            System.Threading.Thread.Sleep(250);
            if (_coopHbPause) continue;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var p in _coopHbLinks)
            {
                var h = CoopHbOf(p);
                if (now - System.Threading.Volatile.Read(ref h.PumpTick) < f * 3 / 2) continue;   // the main thread is pumping it
                if (!System.Threading.Monitor.TryEnter(p, 50)) continue;
                try
                {
                    if (p.Tcp == null || p.Closing) continue;
                    p.Tcp.Poll();
                    if (p.Tcp.GetStatus() != StreamPeerTcp.Status.Connected) continue;
                    if (p.Tcp.GetAvailableBytes() > 0) { p.LastRecv = _coopHbClock0 + now / (double)f; h.Seen++; _coopHbSeen++; }   // data waiting = the other side is alive
                    if (now - h.LastBeat < f) continue;
                    h.LastBeat = now;
                    if (h.Pending != null) { CoopHbWritePending(p, h); continue; }
                    if (p.OutOff != 0) continue;   // a frame is half-written: never cut into it
                    var r = p.Tcp.PutPartialData(CoopHbFrame);
                    int sent = (Error)(int)r[0] == Error.Ok ? (int)r[1] : 0;
                    if (sent > 0 && sent < CoopHbFrame.Length) { h.Pending = CoopHbFrame; h.PendingOff = sent; }
                    if (sent > 0) { h.Beats++; _coopHbBeats++; }
                }
                catch { }
                finally { System.Threading.Monitor.Exit(p); }
            }
        }
    }

    void CoopHbManage()
    {
        bool want = CoopActive;
        if (want && !_coopHbRun)
        {
            _coopHbClock0 = Time.GetTicksMsec() / 1000.0 - System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
            _coopHbRun = true;
            _coopHbThread = new System.Threading.Thread(CoopHbLoop) { IsBackground = true, Name = "coop-heartbeat" };
            _coopHbThread.Start();
        }
        else if (!want && _coopHbRun) { _coopHbRun = false; _coopHbThread = null; }
        _coopHbPause = _coopFrozen || _coopHbOff;   // verifier: a frozen editor must look dead
        if (!want) { if (_coopHbLinks.Length > 0) _coopHbLinks = System.Array.Empty<CoopPeer>(); return; }
        if (_coopClient) { if (_coopHbLinks.Length != 1 || _coopHbLinks[0] != _coopLink) _coopHbLinks = _coopLink != null ? new[] { _coopLink } : System.Array.Empty<CoopPeer>(); return; }
        int n = 0; foreach (var p in _coopPeers) if (p.Authed) n++;
        var cur = _coopHbLinks; bool same = cur.Length == n;
        if (same) { int i = 0; foreach (var p in _coopPeers) if (p.Authed && cur[i++] != p) { same = false; break; } }
        if (!same) _coopHbLinks = _coopPeers.Where(p => p.Authed).ToArray();
    }

    // ---------------------------------------------------------------- automatic reconnect (joined editor)
    bool _coopLostNow, _coopAutoRe, _coopAutoAttempt, _coopWelcomed; int _coopAutoTries, _coopAutoOk; double _coopAutoNext, _coopAutoUntil;
    bool CoopAutoReconnecting => _coopAutoRe;
    double _coopAutoMax = 120.0;

    void CoopLinkLost(string why)
    {
        CoopTraceLine("link lost: " + why);
        _coopLostNow = true;
        try { CoopStop(why); } finally { _coopLostNow = false; }
    }

    // CoopStop hook (before anything is reset).
    void CoopLinkRobustnessOnStop(string why)
    {
        CoopTraceLine($"stop: {why} (lost={_coopLostNow})");
        if (_coopHost) { _coopSessHost = null; _coopSeen.Clear(); _coopResumeReq.Clear(); }
        if (!_coopClient) return;
        _coopWelcomed = false; _coopLinkRobustnessStops++;
        if (_coopLostNow && _coopLastJoin != null && _coopLastPass != null)
        {
            if (!_coopAutoRe) { _coopAutoRe = true; _coopAutoTries = 0; _coopAutoUntil = CoopNow + _coopAutoMax; _coopAutoNext = CoopNow + 1.0; }
        }
        else if (why != "restarting") { _coopAutoRe = false; _coopAutoAttempt = false; if (!_coopLostNow) _coopResumeSess = null; }   // left / host ended / kicked / refused: no resume
    }

    // CoopTick, every frame (also when no session runs).
    long _coopIdleT; double _coopStallMax;
    void CoopLinkRobustnessIdle()
    {
        long t = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_coopIdleT != 0 && CoopActive)
        {
            double gap = (t - _coopIdleT) / (double)System.Diagnostics.Stopwatch.Frequency;   // time since the last co-op tick (a long frame or a paused Main._Process)
            if (gap > _coopStallMax) _coopStallMax = gap;
            if (gap > 1.0) CoopTraceLine($"!! no co-op tick for {gap:F1} s (map loading={MapLoading}, joining={_coopLoading})");
        }
        _coopIdleT = t;
        CoopHbManage();
        if (!_coopAutoRe || CoopActive || _coopFrozen) return;
        double now = CoopNow;
        if (now > _coopAutoUntil || _coopLastJoin is not (string h, int port, string name))
        {
            _coopAutoRe = false; _coopAutoAttempt = false;
            CoopStatus("Could not reconnect to the host.");
            CoopAdminDialog("Connection lost", "The connection to the host was lost and reconnecting did not work. The map stays open here (File ▸ Save Map As keeps a copy).\nReconnect tries again.", true);
            return;
        }
        if (now < _coopAutoNext) return;
        _coopAutoTries++;
        _coopAutoNext = now + System.Math.Min(10.0, 1.0 + 1.5 * _coopAutoTries);
        GD.Print($"[coop] reconnecting to {h}:{port} (attempt {_coopAutoTries})");
        _coopAutoPass = _coopLastPass; _coopAutoAttempt = true;
        CoopJoin(h, port, name);
        if (CoopActive) CoopStatus($"Connection lost — reconnecting (attempt {_coopAutoTries})…");
    }

    // ---------------------------------------------------------------- resume
    string _coopSessHost, _coopResumeSess, _coopResumeMap, _coopResumeHostKey; int _coopResumePrevId; bool _coopResumeAsked;
    int _coopResumes, _coopResumeFull;   // host: reconnects resumed / that needed the whole map
    string CoopSessId => _coopHost ? (_coopSessHost ??= System.Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12))) : "";
    sealed class CoopResumeReq { public string Sess; public int PrevId; public Dictionary<string, ulong> Hashes = new(); }
    readonly Dictionary<CoopPeer, CoopResumeReq> _coopResumeReq = new();

    // Joined editor: remember the session map once it is loaded and in sync (what a reconnect can resume onto).
    void CoopResumeTrack()
    {
        if (!_coopClient) return;
        if (_coopLoading || _coopAwaitSnap) _coopResumeMap = null;
        else if (_coopReady && !string.IsNullOrEmpty(MapFile) && !MapLoading) _coopResumeMap = MapFile;
    }

    bool CoopResumeCandidate(string host, int port)
    {
        _coopResumeAsked = _coopResumeSess != null && _coopResumeMap != null && MapFile == _coopResumeMap && !MapLoading && _world != null
            && _coopResumeHostKey == $"{host.Trim()}:{port}";
        return _coopResumeAsked;
    }

    void CoopResumeHello(BinaryWriter w)
    {
        CoopInitShadows();   // shadows were cleared at the stop: hashes of the map as it is now
        var h = CoopStateHashes();
        w.Write("R17"); w.Write(_coopResumeSess); w.Write(_coopResumePrevId);
        w.Write(h.Count); foreach (var kv in h) { w.Write(kv.Key); w.Write(kv.Value); }
        CoopTraceLine($"resume asked: session {_coopResumeSess} prev peer {_coopResumePrevId}, {h.Count} hashes");
    }

    void CoopResumeReadHello(CoopPeer p, BinaryReader r)
    {
        _coopResumeReq.Remove(p);
        try
        {
            if (r.BaseStream.Position >= r.BaseStream.Length || r.ReadString() != "R17") return;
            var q = new CoopResumeReq { Sess = r.ReadString(), PrevId = r.ReadInt32() };
            int n = r.ReadInt32(); if (n < 0 || n > 512) return;
            for (int i = 0; i < n; i++) { string k = r.ReadString(); ulong v = r.ReadUInt64(); if (k.Length <= 80) q.Hashes[k] = v; }
            if (q.Sess.Length <= 64) _coopResumeReq[p] = q;
        }
        catch { }
    }

    // Host, at Auth: the parts to resend for a resumed reconnect, or null when the editor needs the whole map.
    List<string> CoopResumeCheck(CoopPeer p)
    {
        if (!_coopResumeReq.TryGetValue(p, out var q)) return null;
        _coopResumeReq.Remove(p);
        if (q.Sess != CoopSessId || !_coopReady) { _coopResumeFull++; GD.Print($"[coop] {p.Name} reconnects from another session: whole map"); return null; }
        if (!CoopLocalBusy) CoopScanLocal(true);   // flush first: the hashes describe what everyone was sent
        var mine = CoopStateHashes();
        if (!q.Hashes.TryGetValue("meta", out var m) || !mine.TryGetValue("meta", out var mm) || m != mm) { _coopResumeFull++; GD.Print($"[coop] {p.Name} reconnects with another map size: whole map"); return null; }
        var bad = mine.Keys.Union(q.Hashes.Keys).Where(k => !mine.TryGetValue(k, out var a) || !q.Hashes.TryGetValue(k, out var b) || a != b)
            .Select(k => k == "prefabs.count" ? "prefabs" : k).Where(k => mine.ContainsKey(k)).Distinct().ToList();
        _coopResumes++;
        GD.Print($"[coop] {p.Name} reconnected: resumed, {(bad.Count == 0 ? "map up to date" : "resending " + string.Join(", ", bad))}");
        return bad;
    }

    void CoopResumeSend(CoopPeer p, List<string> keys)
    {
        p.Loaded = false; p.SnapFrom = p.SnapTo = 0;
        if (keys.Count > 0) CoopHostResync(p, Bytes(w => { w.Write(keys.Count); foreach (var k in keys) w.Write(k); }));
    }

    // Joined editor: Welcome (+ session id, resume flag). True when the session resumed on the loaded map.
    bool CoopResumeWelcome(BinaryReader r, string hostName)
    {
        _coopWelcomed = true; _coopAutoRe = false; _coopAutoAttempt = false;
        string sess = null; bool resumed = false;
        if (r.BaseStream.Position < r.BaseStream.Length) { sess = r.ReadString(); resumed = r.ReadBoolean(); }
        _coopResumeSess = string.IsNullOrEmpty(sess) ? null : sess; _coopResumePrevId = _coopPeerId;
        if (_coopLastJoin is (string h, int port, _)) _coopResumeHostKey = $"{h.Trim()}:{port}";
        bool asked = _coopResumeAsked; _coopResumeAsked = false;
        if (!resumed || !asked) return false;
        _coopSnapIds = new(); _coopLoading = false; _coopReady = true;
        CoopInitShadows();
        CoopSend(_coopLink, CoopMsg.Loaded, null);
        _coopSelSentSig = null; _coopAvatarSent = null;
        _coopAutoOk++;
        CoopStatus($"Reconnected to {hostName}'s session (map kept, no download).");
        CoopNotify("Reconnected to the co-op session.", new Color(0.55f, 0.92f, 0.55f));
        GD.Print($"[coop] reconnected as peer {_coopPeerId}: resumed on the loaded map");
        RefreshCoopPanel();
        return true;
    }

    // Host: the reconnecting editor's previous link, when the host has not noticed yet that it is dead.
    CoopPeer CoopStaleTwin(CoopPeer p)
    {
        if (!_coopResumeReq.TryGetValue(p, out var q) || q.PrevId <= 0 || q.Sess != CoopSessId) return null;
        return _coopPeers.FirstOrDefault(o => o != p && o.Authed && o.Id == q.PrevId && CoopAddrHost(o.Addr) == CoopAddrHost(p.Addr)
            && _admSessionCid.GetValueOrDefault(o, "") == _admSessionCid.GetValueOrDefault(p, ""));
    }
    void CoopDropStaleTwin(CoopPeer p)
    {
        var old = CoopStaleTwin(p);
        if (old == null) return;
        GD.Print($"[coop] {old.Name} reconnected: closing the old link (peer {old.Id})");
        old.Gone = "replaced";
        CoopDropPeer(old);
        old.Authed = false;   // the pump loop may still meet it this frame: no second "left"
    }

    // ---------------------------------------------------------------- join popup: once per player per session
    readonly Dictionary<string, bool> _coopSeen = new();   // players who were in this session → popup still unanswered when they left
    string CoopSeenKey(CoopPeer p) { string cid = _admSessionCid.GetValueOrDefault(p, ""); return cid.Length > 0 ? "c:" + cid + "|" + (p.Name ?? "").Trim().ToLowerInvariant() : "a:" + CoopRoleKey(p); }
    void CoopLinkRobustnessLeft(CoopPeer p) { _coopLinkRobustnessLefts++; _coopSeen[CoopSeenKey(p)] = _coopReqRows.ContainsKey(p.Id); _coopResumeReq.Remove(p); }
    bool CoopKnownRejoin(CoopPeer p) => _coopSeen.ContainsKey(CoopSeenKey(p));   // its role is remembered or the host's default; the session window still changes it

    int _coopLinkRobustnessLefts, _coopLinkRobustnessStops;
}
