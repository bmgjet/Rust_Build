using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;
using FileAccess = Godot.FileAccess;

namespace RustBuild;

// Co-op editing (Co-op menu). One editor hosts the map on a TCP port with a password; other editors join with the
// host's IP + port and are asked for the password (challenge/response: HMAC-SHA256 of a random nonce, the password
// itself never crosses the network). A joining editor receives a snapshot of the host's current map — including
// unsaved edits — and from then on every editor sends its changes as they are committed (end of a stroke, drag,
// undo/redo, panel edit):
//   • prefabs: per-object state (path + transform) keyed by a network id, added / changed / removed;
//   • terrain: changed blocks of height, splat, biome, alpha, topology and custom-topology maps;
//   • paths (roads/rivers/rails + ocean/APC paths) and entity data (NPC, vehicle, loot, vending, IO).
// The host applies each change and re-broadcasts it to everybody (sender included), so all editors converge on the
// host's order. Undo stays local: undoing simply produces another change that syncs. Only the host saves the map
// file; joined editors can still Save As a local copy. Players see each other as their chosen hazmat avatar
// (CoopVisuals.cs), with their gizmo / brush / placement ghost and a minimap arrow.
// Protocol 4 (CoopSync.cs): every edit carries [origin peer][sequence]; an editor skips the echo of its own edits and
// never overwrites cells / prefabs it changed but has not sent yet. Terrain goes as 64×64 tiles of changed cells,
// gizmo drags and brush strokes stream at 10–15 Hz, and the host compares state hashes every few seconds
// (anti-entropy: a joined editor whose state drifted asks for a resync of that part).
public partial class Main
{
    const int CoopProtocol = 9, CoopDefaultPort = 28150;
    double _coopTimeout = 45.0;   // seconds without any data from the other side → connection is dead
    bool _coopFrozen;             // verifier: stop pumping to simulate a vanished editor
    enum CoopMsg : byte { Hello = 1, Challenge, Auth, Welcome, Reject, Snapshot, Prefabs, Terrain, Paths, Entity, Presence, PeerList, Bye, CustomTopo, Chat, Ping, Roles, Denied, RequestEdit, SyncHash, SyncReport, Resync, MapUpload, MapPw, Pings,
        PresenceBatch, Selection, EditAck, Loaded, PeerInfo,   // protocol 8 (CoopScale.cs)
        PlayHit, PlayEvent,   // protocol 9 (CoopPlay.cs)
        AdminOp, Teleport, Zones, ZoneDenied, Dm, Removed,   // coopadmin13 (CoopAdmin.cs / CoopZones.cs / CoopChat.cs)
        Info,   // browser13: server info query before auth (CoopAdvertise.cs)
        PvpFx, PvpState,   // coopplay13 (CoopPvp.cs)
        SimSync, WorldSync,   // coopsync13: simulations (CoopSimSync.cs), Server Spawns + play-mode world state (CoopSpawnSync.cs)
        Voice, VoiceCtl,   // coop30: proximity voice chat (CoopVoice.cs); older editors ignore both
        Massive,   // coop45: massive changes (CoopBigChanges.cs); older editors ignore it
        SysInfo }   // coop48: a joined editor's memory / graphics engine (CoopJoinMemory.cs); older editors ignore it

    sealed class CoopPeer
    {
        public StreamPeerTcp Tcp; public int Id; public string Name = "?"; public bool Authed; public byte[] Nonce;
        public byte[] In = new byte[64 * 1024]; public int InLen;
        public readonly Queue<byte[]> Out = new(); public int OutOff;
        public double Joined, LastRecv; public string Addr = "";
        public bool Closing; public string Gone;   // Gone: why the link ended ("closed" = the other side hung up cleanly)
        public double Rtt = -1; public bool NeedSnap;   // CoopProtocol.cs: round trip (s); snapshot owed once the host's map load finishes
        public long BytesIn, BytesOut;   // CoopScale.cs: traffic counters
        public bool Loaded; public long SnapFrom, SnapTo; public double SnapAt, LoadedAt;   // map download / load state (Loaded message)
        public readonly Dictionary<int, (int ver, double at)> Fwd = new();   // presence forwarded to this editor: sender → version, time
        public string Avatar = ""; public double ChatAt; public int ChatBurst; public bool NoDelay;
        public byte[] Big; public int BigOff; public CoopMsg BigT; public string ByeWhy, Sys;   // CoopJoinMemory.cs: a big frame is received straight into its own array; leave reason / system info
    }

    bool _coopHost, _coopClient, _coopLoading, _coopReady;   // ready: host from the start, a joiner once the host's map is loaded
    TcpServer _coopServer; string _coopPassword = "", _coopName = System.Environment.UserName; int _coopPort = CoopDefaultPort;
    readonly List<CoopPeer> _coopPeers = new(); CoopPeer _coopLink; int _coopPeerId, _coopNextPeer, _coopNetCounter;
    bool _coopDirty; double _coopNextScan, _coopNextPresence;
    readonly List<(CoopMsg t, byte[] p)> _coopPending = new();
    List<(string id, string path, Vector3 pos, Basis b)> _coopSnapIds; string _coopSnapPath;
    readonly Dictionary<string, CoopPrefRec> _coopPrefShadow = new();
    readonly Dictionary<string, Inst> _coopById = new();
    readonly Dictionary<string, byte[]> _coopLayerShadow = new();
    readonly Dictionary<string, byte[]> _coopHash = new();
    readonly Dictionary<int, string> _coopNames = new();
    readonly Dictionary<int, Node3D> _coopMarkers = new();
    long _coopRecvTotal, _coopRecvExpected; double _coopNextProgress;

    bool CoopActive => _coopHost || _coopClient;

    static string CoopDir => System.IO.Path.Combine(UserDataDir, "coop");
    static bool IsCoopTempMap(string path)
    {
        try { return System.IO.Path.GetFullPath(path).StartsWith(System.IO.Path.GetFullPath(CoopDir) + System.IO.Path.DirectorySeparatorChar, System.StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    // ---------------------------------------------------------------- framing
    static byte[] Frame(CoopMsg t, byte[] payload)
    {
        payload ??= System.Array.Empty<byte>();
        var f = new byte[5 + payload.Length];
        System.BitConverter.TryWriteBytes(new System.Span<byte>(f, 0, 4), payload.Length + 1);
        f[4] = (byte)t;
        System.Buffer.BlockCopy(payload, 0, f, 5, payload.Length);
        return f;
    }

    void CoopSend(CoopPeer p, CoopMsg t, byte[] payload) { if (p != null && !p.Closing) p.Out.Enqueue(Frame(t, payload)); }

    // state changes: client → host; host → every joined editor
    void CoopBroadcast(CoopMsg t, byte[] payload, CoopPeer except = null)
    {
        if (_coopClient) { CoopSend(_coopLink, t, payload); return; }
        if (t is CoopMsg.Prefabs or CoopMsg.Terrain or CoopMsg.Paths or CoopMsg.Entity or CoopMsg.CustomTopo) _coopStateVer++;   // CoopScale.cs: cached snapshot is stale
        var f = Frame(t, payload);
        foreach (var p in _coopPeers) if (p.Authed && p != except && !p.Closing) p.Out.Enqueue(f);
    }

    static byte[] Deflate(byte[] data, int off = 0, int len = -1)
    {
        if (len < 0) len = data.Length - off;
        using var ms = new MemoryStream();
        using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, true)) ds.Write(data, off, len);
        return ms.ToArray();
    }
    static byte[] Inflate(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var ds = new DeflateStream(ms, CompressionMode.Decompress);
        using var o = new MemoryStream();
        ds.CopyTo(o);
        return o.ToArray();
    }
    static byte[] Bytes(System.Action<BinaryWriter> w) { using var ms = new MemoryStream(); using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) w(bw); return ms.ToArray(); }
    static byte[] Sha(byte[] b) => System.Security.Cryptography.SHA256.HashData(b ?? System.Array.Empty<byte>());

    // Pump one connection: read whole frames, write as much queued data as the socket takes.
    bool CoopPump(CoopPeer p, System.Action<CoopPeer, CoopMsg, byte[]> handle)
    {
        StreamPeerTcp.Status st;
        lock (p) { p.Tcp.Poll(); st = p.Tcp.GetStatus(); CoopHbPumped(p); }   // CoopLinkRobustness.cs: the heartbeat thread shares the socket
        if (st == StreamPeerTcp.Status.Error || st == StreamPeerTcp.Status.None) { p.Gone = st == StreamPeerTcp.Status.None ? "closed" : "error"; GD.Print($"[coop] link {p.Addr} status {st}"); return false; }
        if (st != StreamPeerTcp.Status.Connected) return true;
        if (!p.NoDelay) { p.NoDelay = true; p.Tcp.SetNoDelay(true); }   // only works once connected (set while connecting it failed: Nagle delays on the joiner's link)
        int avail; lock (p) avail = p.Tcp.GetAvailableBytes();
        for (int got = 0; avail > 0 && got < (p.Authed || p == _coopLink ? CoopReadMax : 128 * 1024); got += avail, avail = CoopAvail(p))   // CoopLinkRobustness.cs: drain the socket (one read per frame capped a slow editor's download at 64 KB × fps)
        {
            p.LastRecv = Time.GetTicksMsec() / 1000.0;
            Godot.Collections.Array r; lock (p) r = p.Tcp.GetPartialData(avail);
            if ((Error)(int)r[0] != Error.Ok) { GD.Print($"[coop] read error {(Error)(int)r[0]}"); return false; }
            var data = (byte[])r[1];
            if (p.Big != null && CoopBigFeed(p, ref data)) continue;   // CoopJoinMemory.cs: the rest of a big frame
            if (p.InLen + data.Length > p.In.Length) System.Array.Resize(ref p.In, System.Math.Max(p.In.Length * 2, p.InLen + data.Length));
            System.Buffer.BlockCopy(data, 0, p.In, p.InLen, data.Length);
            p.InLen += data.Length; p.BytesIn += data.Length;
            if (p == _coopLink) _coopRecvTotal += data.Length;
        }
        if (p.Big != null && p.BigOff >= p.Big.Length && !CoopBigDispatch(p, handle)) return true;   // CoopJoinMemory.cs
        if (p.InLen >= 4)
        {
            // frames are handled within a time budget; the rest waits in the buffer for the next frame (a flood of edits or
            // strokes never freezes this editor for long)
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp(), budget = System.Diagnostics.Stopwatch.Frequency / 125;   // 8 ms per link per frame
            int pos = 0;
            while (p.InLen - pos >= 4)
            {
                int len = System.BitConverter.ToInt32(p.In, pos);
                int max = p.Authed || p == _coopLink ? 1 << 30 : 64 * 1024;   // before the password nothing big is accepted
                if (len < 1 || len > max) { GD.Print($"[coop] bad frame length {len} from {p.Addr}"); return false; }   // corrupt / hostile stream
                if (p == _coopLink && _coopLoading == false && _coopSnapIds == null) _coopRecvExpected = len;
                if (p.InLen - pos - 4 < len && CoopBigStart(p, len, ref pos)) break;   // CoopJoinMemory.cs: no second copy in the read buffer
                if (p.InLen - pos - 4 < len) break;
                var t = (CoopMsg)p.In[pos + 4];
                var payload = new byte[len - 1];
                System.Buffer.BlockCopy(p.In, pos + 5, payload, 0, len - 1);
                pos += 4 + len;
                if (!p.Authed && p != _coopLink && t != CoopMsg.Hello && t != CoopMsg.Auth && t != CoopMsg.Ping && t != CoopMsg.Info) { GD.Print($"[coop] {t} before auth from {p.Addr}"); return false; }   // nothing else before auth
                if (_coopTrace) CoopTraceMsg(p, true, (byte)t, len);   // CoopLinkRobustness.cs
                try { handle(p, t, payload); } catch (System.Exception ex) { GD.PrintErr($"[coop] {t} failed: {ex.Message}"); }
                if (!CoopActive || p.Tcp == null) return true;
                if (System.Diagnostics.Stopwatch.GetTimestamp() - t0 > budget) { _coopPumpDeferred++; break; }
            }
            if (pos > 0) { System.Buffer.BlockCopy(p.In, pos, p.In, 0, p.InLen - pos); p.InLen -= pos; }
            CoopInShrink(p);   // CoopJoinMemory.cs
        }
        int guard = 0;
        if (!CoopHbFlush(p)) guard = 64;   // CoopLinkRobustness.cs: a heartbeat half-written by the watchdog thread goes first
        while (p.Out.Count > 0 && guard++ < 64)
        {
            var f = p.Out.Peek();
            if (_coopTrace && p.OutOff == 0 && f.Length >= 5) CoopTraceMsg(p, false, f[4], f.Length - 4);   // CoopLinkRobustness.cs
            int n = System.Math.Min(f.Length - p.OutOff, CoopChunk);
            byte[] chunk;
            if (p.OutOff == 0 && n == f.Length) chunk = f;   // whole small frame: no copy
            else { chunk = n == CoopChunk ? (_coopChunkBuf ??= new byte[CoopChunk]) : new byte[n]; System.Buffer.BlockCopy(f, p.OutOff, chunk, 0, n); }
            Godot.Collections.Array r; int sent;
            lock (p)
            {
                r = p.Tcp.PutPartialData(chunk);
                sent = (Error)(int)r[0] == Error.Ok ? (int)r[1] : 0;
                p.OutOff += sent;   // under the lock: the heartbeat thread writes only between frames (OutOff == 0)
            }
            if ((Error)(int)r[0] != Error.Ok) { GD.Print($"[coop] write error {(Error)(int)r[0]}"); return false; }
            p.BytesOut += sent;
            if (p.OutOff >= f.Length) { p.Out.Dequeue(); p.OutOff = 0; }
            if (sent < n) break;
        }
        if (p.Closing && p.Out.Count == 0) return false;
        return true;
    }

    // ---------------------------------------------------------------- session start / stop
    bool CoopStartHost(int port, string password, string name)
    {
        if (CoopActive) CoopStop("restarting");
        if (string.IsNullOrEmpty(password) && !_coopAdvertise) { CoopStatus("Set a password first (or tick Advertise this server for an open public server)."); return false; }
        if (_world == null) { CoopStatus("Open or create a map first."); return false; }
        _coopServer = new TcpServer();
        var err = _coopServer.Listen((ushort)port, "*");
        if (err != Error.Ok) { _coopServer = null; CoopStatus($"Could not listen on port {port} ({err}). Pick another port."); return false; }
        _coopHost = true; _coopPort = port; _coopPassword = password; _coopName = string.IsNullOrWhiteSpace(name) ? "Host" : name.Trim();
        _coopPeerId = 0; CoopNetIdsAbove();
        _coopReady = true;
        _coopNames.Clear(); _coopNames[0] = _coopName;
        CoopItemsReset();
        CoopInitShadows();
        var ips = IP.GetLocalAddresses().Where(a => a.Contains('.') && !a.StartsWith("127.") && !a.StartsWith("169.254.")).ToArray();
        CoopStatus($"Hosting on port {port}. Others join with: {(ips.Length > 0 ? string.Join(" or ", ips) : "this PC's IP")} : {port}");
        GD.Print($"[coop] hosting on port {port} as '{_coopName}'");
        CoopAdvOnHostStart();   // CoopAdvertise.cs: public server list
        RefreshCoopPanel();
        return true;
    }

    void CoopJoin(string host, int port, string name)
    {
        if (CoopActive) CoopStop("restarting");
        string ip = host.Trim();
        if (!System.Net.IPAddress.TryParse(ip, out _)) ip = IP.ResolveHostname(ip);
        if (string.IsNullOrEmpty(ip)) { CoopStatus($"Could not find host '{host}'."); return; }
        var tcp = new StreamPeerTcp();
        var err = tcp.ConnectToHost(ip, port);
        if (err != Error.Ok) { CoopStatus($"Could not connect to {ip}:{port} ({err})."); return; }
        _coopLastJoin = (host, port, name);   // CoopScale.cs: Reconnect
        double t0 = Time.GetTicksMsec() / 1000.0;
        _coopLink = new CoopPeer { Tcp = tcp, Authed = true, Addr = $"{ip}:{port}", Joined = t0, LastRecv = t0 };
        _coopClient = true; _coopName = string.IsNullOrWhiteSpace(name) ? System.Environment.UserName : name.Trim();
        _coopSnapIds = null; _coopRecvTotal = 0; _coopRecvExpected = 0;
        _coopReady = false;
        var keepIds = _coopItemIds; CoopItemsReset(); bool resume = CoopResumeCandidate(host, port); if (resume) _coopItemIds = keepIds;   // CoopLinkRobustness.cs: a reconnect keeps the session map's ids
        CoopSend(_coopLink, CoopMsg.Hello, Bytes(w => { w.Write(CoopProtocol); w.Write(_coopName); w.Write(_coopAvatar ?? ""); w.Write(CoopClientId); if (resume) CoopResumeHello(w); }));
        CoopStatus($"Connecting to {ip}:{port}…");
        GD.Print($"[coop] joining {ip}:{port} as '{_coopName}'");
        RefreshCoopPanel();
    }

    void CoopStop(string why)
    {
        CoopLinkRobustnessOnStop(why);   // CoopLinkRobustness.cs
        if (_coopHost)
        {
            CoopAdvOnStop();   // CoopAdvertise.cs
            CoopCloseGracefully(_coopPeers, Frame(CoopMsg.Bye, Bytes(w => w.Write(why))));   // CoopItems.cs
            _coopServer?.Stop(); _coopServer = null;
        }
        if (_coopClient && _coopLink != null) CoopClientBye(why);   // CoopJoinMemory.cs: Bye after any half-sent frame, socket kept open until the host has read it (an instant close lost the reason)
        _coopPeers.Clear(); _coopLink = null;
        bool was = CoopActive; CoopJoinFailNotice(why);   // CoopJoinMemory.cs
        _coopHost = _coopClient = false; _coopLoading = false; _coopReady = false; _coopPending.Clear();
        foreach (var id in _coopNames.Keys.Concat(_coopMarkers.Keys).Concat(_coopSelViz.Keys).Distinct().ToList()) CoopRemovePeerVisuals(id);
        _coopMarkers.Clear(); _coopSelViz.Clear(); _coopNames.Clear();
        _coopLayerShadow.Clear(); _coopPrefShadow.Clear(); _coopHash.Clear();
        CoopSyncReset(); CoopProtocolReset(); CoopScaleReset(); CoopBigChangesReset();
        if (was) { CoopStatus($"Session ended: {why}"); GD.Print($"[coop] stopped: {why}"); CoopNotify($"Co-op session ended: {why}" + (MapFile != null && IsCoopTempMap(MapFile) ? ". The map stays open: File ▸ Save Map As keeps a copy." : ""), new Color(1f, 0.6f, 0.4f)); }
        RefreshCoopPanel();
    }

    // ---------------------------------------------------------------- per frame
    void CoopTick()
    {
        CoopLingerTick();
        CoopBotsTick();   // CoopBots.cs: load-test bots (own links, not this editor's session)
        CoopFrameStat();   // CoopScale.cs
        CoopLinkRobustnessIdle();   // CoopLinkRobustness.cs: heartbeat thread, automatic reconnect
        VcTick();   // CoopVoice.cs: voice chat (also the microphone test outside a session)
        if (!CoopActive || _coopFrozen) return;
        double now = Time.GetTicksMsec() / 1000.0;
        long pt = CoopPerfStart();   // CoopProtocol.cs: per-section frame cost (DebugCoopPerf)
        if (_coopHost)
        {
            while (_coopServer != null && _coopServer.IsConnectionAvailable())
            {
                var tcp = _coopServer.TakeConnection();
                if (CoopAuthBlocked(tcp.GetConnectedHost(), now)) { tcp.DisconnectFromHost(); continue; }   // CoopScale.cs: too many wrong passwords from that address
                _coopPeers.Add(new CoopPeer { Tcp = tcp, Joined = now, LastRecv = now, Addr = tcp.GetConnectedHost() });
                GD.Print($"[coop] connection from {tcp.GetConnectedHost()}");
            }
            foreach (var p in _coopPeers.ToList())
            {
                bool alive = CoopPump(p, CoopHostHandle);
                if (alive && !p.Authed && now - p.Joined > 60) alive = false;   // must authenticate within a minute
                if (alive && p.Authed && now - p.LastRecv > CoopPeerTimeout(p)) { GD.Print($"[coop] {p.Name} timed out"); alive = false; }
                if (!alive) CoopDropPeer(p);
            }
            CoopPresFanout(now);   // CoopScale.cs: everyone's latest presence, batched per editor, nearer players more often
        }
        else if (_coopLink != null)
        {
            if (!CoopPump(_coopLink, CoopClientHandle)) { if (_coopLink != null) CoopLinkLost(_coopLink.Gone == "closed" ? "the host closed the connection" : "lost connection to the host"); return; }   // CoopLinkRobustness.cs: a Bye / Reject ends it in the pump
            if (_coopLink == null) return;   // a Reject / Bye handled in the pump already ended the session
            if (now - _coopLink.LastRecv > _coopTimeout) { CoopLinkLost("the host stopped responding"); return; }
            if (_coopSnapIds == null && _coopRecvTotal > 0 && _coopRecvExpected > 4096 && now >= _coopNextProgress)
            {
                _coopNextProgress = now + 1.0;   // once a second is plenty
                CoopStatus($"Downloading map… {_coopRecvTotal / 1048576.0:F1} / {_coopRecvExpected / 1048576.0:F1} MB");
            }
        }
        if (!CoopActive) return;
        CoopLinkRobustnessTick(now);   // CoopLinkRobustness.cs
        CoopPerfLap(0, ref pt);
        CoopProtocolTick(now);   // CoopProtocol.cs: queued snapshots / uploads, pings
        // push local changes: after commits (dirty) and a light periodic sweep for anything that bypassed undo
        CoopLoadTick(now);   // CoopLoadingBar.cs: queued incoming changes (sliced apply), loading bar
        CoopBigChangesTick(now);   // CoopBigChanges.cs: massive changes (question, loading screen, progress)
        bool busy = CoopLocalBusy;
        if (CoopInBusy || CoopBigChangesQuiet) { }   // CoopLoadingBar.cs: our edits go out after the received ones are in
        else if (_coopReady && !_coopLoading && _coopDirty && !busy)
        {
            _coopDirty = false; _coopNextScan = now + 3.0; _coopSweep = null;
            CoopScanLocal(true);
        }
        else if (_coopReady && !_coopLoading && !busy && (now >= _coopNextScan || _coopSweep != null)) { if (CoopSweepStep()) _coopNextScan = now + 3.0; }   // CoopProtocol.cs: sliced over frames
        else if (_coopReady && !_coopLoading && busy) CoopStreamLive(now);   // gizmo drags / strokes: 10–15 Hz partial diffs
        CoopPerfLap(1, ref pt);
        if (!CoopBigChangesQuiet) CoopSyncTick(now);   // CoopBigChanges.cs: no hash checks while the whole map changes
        CoopPerfLap(2, ref pt);
        if (_coopReady && now >= _coopNextPresence && !_coopLoading && _cam != null)
        {
            _coopNextPresence = now + (_playMode ? 1.0 / 20.0 : CoopViewOnly ? 1.0 / 10.0 : 1.0 / 15.0);   // viewers: 10 Hz (nobody follows their tools)
            CoopPresenceSend(now);   // CoopProtocol.cs: only when something changed (+ a stop sample, 1 s keep-alive)
        }
        else if (now >= _coopNextPresence)
        {
            // keep-alive while a map is loading (no presence yet), so the other side does not time us out
            _coopNextPresence = now + 2.0;
            if (_coopClient) CoopSend(_coopLink, CoopMsg.Ping, null);
            else foreach (var q in _coopPeers) if (q.Authed && !q.Closing) CoopSend(q, CoopMsg.Ping, null);
        }
        CoopPerfLap(3, ref pt);
        if (!CoopInBusy) CoopFlushRefreshTimed();   // CoopLoadingBar.cs: one terrain rebuild after a big change, not one per frame
        CoopPerfLap(4, ref pt);
        CoopPlayTick();   // CoopPlay.cs: collision bodies, respawn, health
        CoopVisualsTick();
        CoopPerfLap(5, ref pt);
        CoopPerfEnd();
        if (_coopChatToast != null && _coopChatToast.Visible && now > _coopChatToastUntil) _coopChatToast.Visible = false;
    }

    void CoopBroadcastPresence(byte[] payload)
    {
        if (_coopClient) CoopSend(_coopLink, CoopMsg.Presence, payload);
        else CoopPresStore(0, payload);   // CoopScale.cs: goes out with the batches
    }

    void CoopMarkDirty() { if (CoopActive) _coopDirty = true; }

    void CoopDropPeer(CoopPeer p)
    {
        _coopPeers.Remove(p);
        if (p.Closing && p.Gone == null) CoopLinger(p.Tcp);   // kicked / rejected: let it read the reason before the socket closes
        else try { p.Tcp.DisconnectFromHost(); } catch { }
        if (p.Authed)
        {
            GD.Print($"[coop] {p.Name} left");
            var oldNames = new Dictionary<int, string>(_coopNames);
            _coopNames.Remove(p.Id);
            CoopLinkRobustnessLeft(p);   // CoopLinkRobustness.cs
            CoopScaleForget(p);   // CoopScale.cs: presence slot, selection, role memory
            CoopRemovePeerVisuals(p.Id);
            CoopSendPeerList();
            CoopStatus(CoopLeftText(p));   // CoopJoinMemory.cs: why / while loading
            CoopNotifyPeerChanges(oldNames);
        }
        RefreshCoopPanel();
    }

    // ---------------------------------------------------------------- host protocol
    void CoopHostHandle(CoopPeer p, CoopMsg t, byte[] pl)
    {
        switch (t)
        {
            case CoopMsg.Hello:
            {
                using var r = new BinaryReader(new MemoryStream(pl));
                int proto = r.ReadInt32();
                if (proto != CoopProtocol) { CoopSend(p, CoopMsg.Reject, Bytes(w => w.Write($"This Rust Build version is not compatible with the host's. Both need the same version (this is {AppVersion})."))); p.Closing = true; return; }
                p.Name = r.ReadString(); p.Avatar = r.BaseStream.Position < r.BaseStream.Length ? r.ReadString() : "";
                if (!CoopAvatarOk(p.Avatar)) p.Avatar = "";   // Outfit.cs: only list suits / known wearables are ever built
                if (CoopBanRefused(p, r)) return;   // CoopAdmin.cs: install id; banned players are refused before the password
                CoopResumeReadHello(p, r);   // CoopLinkRobustness.cs: a reconnecting editor's session + state hashes
                if (CoopStaleTwin(p) == null && CoopAdvFull(p)) return;   // CoopAdvertise.cs: max players (a reconnect replaces its own old link)
                p.Nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                CoopSend(p, CoopMsg.Challenge, p.Nonce);
                return;
            }
            case CoopMsg.Auth:
            {
                if (p.Nonce == null) { p.Closing = true; return; }
                var role = CoopCheckPassword(p, pl);   // CoopRoles.cs: session password → default role, editor password → editor
                p.Nonce = null;
                if (role == null)
                {
                    GD.Print($"[coop] wrong password from {p.Addr}");
                    CoopAuthFailed(p.Addr, Time.GetTicksMsec() / 1000.0);   // CoopScale.cs: repeated failures lock the address out for a while
                    CoopSend(p, CoopMsg.Reject, Bytes(w => w.Write("Wrong password.")));
                    p.Closing = true;
                    return;
                }
                CoopDropStaleTwin(p);   // CoopLinkRobustness.cs: its old link (not timed out yet) goes first
                if (CoopAdvFull(p)) return;   // CoopAdvertise.cs: filled up meanwhile
                p.Authed = true; p.Id = ++_coopNextPeer;
                p.Name = CoopUniqueName(p.Name);   // CoopScale.cs: trimmed, no duplicates
                var oldNames = new Dictionary<int, string>(_coopNames);
                _coopNames[p.Id] = p.Name;
                CoopOnPeerAuthed(p, role.Value);   // CoopRoles.cs: role from the password / the host's default / this session's memory
                CoopNotifyPeerChanges(oldNames);
                var resume = CoopMapLoading ? null : CoopResumeCheck(p);   // CoopLinkRobustness.cs: null = full snapshot
                CoopSend(p, CoopMsg.Welcome, Bytes(w => { w.Write(p.Id); w.Write(_coopName); w.Write(CoopSessId); w.Write(resume != null); }));
                if (CoopMapLoading) p.NeedSnap = true; else if (resume != null) CoopResumeSend(p, resume); else CoopSendSnapshot(p);   // mid-load: the finished map goes out (CoopProtocol.cs)
                CoopSendPeerList();
                CoopStatus($"{p.Name} joined from {p.Addr} ({CoopRoleName(CoopRoleOf(p.Id))}).");
                GD.Print($"[coop] {p.Name} joined as peer {p.Id}");
                RefreshCoopPanel();
                return;
            }
            case CoopMsg.Presence: CoopHostPresenceIn(p, pl); return;   // CoopScale.cs: id stamped, forwarded in batches
            case CoopMsg.Selection: CoopHostSelectionIn(p, pl); return;
            case CoopMsg.Loaded: CoopHostLoaded(p); return;
            case CoopMsg.PeerInfo: CoopHostPeerInfo(p, pl); return;
            case CoopMsg.PlayHit: CoopHostPlayIn(p, pl); return;   // CoopPlay.cs
            case CoopMsg.PvpFx: CoopPvpHostIn(p, t, pl); return;   // CoopPvp.cs
            case CoopMsg.Bye: p.Closing = true; p.ByeWhy = CoopByeText(pl); return;   // CoopJoinMemory.cs: the reason is shown
            case CoopMsg.Ping: CoopOnPing(p, pl); return;
            case CoopMsg.Info: CoopInfoQuery(p, pl); return;   // CoopAdvertise.cs
            case CoopMsg.Chat:
            {
                using var r = new BinaryReader(new MemoryStream(pl));
                r.ReadInt32(); string text = r.ReadString();
                if (text.Length > 500) text = text[..500];
                if (!CoopChatAllowed(p)) return;   // CoopScale.cs: a few lines per few seconds per editor
                var fwd = Bytes(w => { w.Write(p.Id); w.Write(text); });   // the host stamps the real sender id
                CoopShowChat(p.Id, text);
                foreach (var q in _coopPeers) if (q.Authed && q != p && !q.Closing) CoopSend(q, CoopMsg.Chat, fwd);
                return;
            }
            case CoopMsg.Prefabs: case CoopMsg.Terrain: case CoopMsg.Paths: case CoopMsg.Entity: case CoopMsg.CustomTopo:
            {
                if (pl.Length < 8) return;
                int seq = System.BitConverter.ToInt32(pl, 4);
                System.BitConverter.TryWriteBytes(new System.Span<byte>(pl, 0, 4), p.Id);   // the host stamps the real origin
                var body = pl.AsSpan(8).ToArray();
                if (!CoopMayEdit(p)) { CoopDenyEdit(p, t, seq, body); return; }
                if (!CoopZoneFilterEdit(p, t, seq, ref body, ref pl)) return;   // CoopZones.cs: edit zones (only the part inside is applied)
                if (CoopMapLoading || CoopBigChangesMassive) return;   // host is reloading the map: everyone gets the new map right after
                CoopInEnqueue(t, body, p.Id);   // CoopLoadingBar.cs: big changes decode on a worker and apply over frames
                CoopBroadcast(t, pl, p);   // authoritative order: everyone else gets it from the host
                CoopSend(p, CoopMsg.EditAck, Bytes(w => { w.Write((byte)t); w.Write(seq); }));   // protocol 8: the sender gets a receipt, not its own data back
                return;
            }
            case CoopMsg.Resync: CoopHostResync(p, pl); return;
            case CoopMsg.SyncReport: CoopHostSyncReport(p, pl); return;
            case CoopMsg.MapUpload: CoopHostMapUpload(p, pl); return;
            default: CoopHostHandleExtra(p, t, pl); return;
        }
    }

    void CoopSendPeerList()
    {
        var pl = Bytes(w => { w.Write(_coopNames.Count); foreach (var kv in _coopNames) { w.Write(kv.Key); w.Write(kv.Value); w.Write(CoopAvatarOf(kv.Key)); } });   // protocol 8: + suit
        CoopBroadcast(CoopMsg.PeerList, pl);
        CoopSendRoles();
    }

    // Snapshot = the host's current state saved to a .map + (network id, path, position, rotation) of every live prefab.
    // The joiner matches its loaded instances to them by path + position (save order is not instance order: building
    // blocks go to their own blob and generated block skins are interleaved), then gets the session-only state
    // (groups, hidden, locked) as a Prefabs message.
    // Protocol 8: the id list and item ids travel deflated (the map file is compressed already), and the frames are built
    // once per state version — editors joining together, a map change or a size change no longer save the map once per
    // editor (CoopScale.cs keeps the cache and the download progress).
    void CoopSendSnapshot(CoopPeer p)
    {
        if (CoopInBusy || CoopBigChangesHold) { p.NeedSnap = true; return; }   // CoopLoadingBar.cs: received changes still applying — the finished state goes out
        p.NeedSnap = false;
        if (_coopReady && !_coopLoading) CoopScanLocal(true);   // flush pending local edits so shadows == what we send
        if (!CoopSnapCacheValid())
        {
            long sw0 = System.Diagnostics.Stopwatch.GetTimestamp();
            string tmp = System.IO.Path.Combine(CoopDir, "host_snapshot.map");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(tmp));
            var live = instances.Where(CoopLive).ToList();
            if (!SaveTo(tmp)) { CoopSend(p, CoopMsg.Reject, Bytes(w => w.Write("The host could not create a map snapshot."))); p.Closing = true; return; }
            long mapLen = new FileInfo(tmp).Length;   // CoopJoinMemory.cs: read straight into the frame
            var ids = Deflate(Bytes(w =>
            {
                w.Write(live.Count);
                foreach (var ins in live)
                {
                    var xf = ins.Node.GlobalTransform;
                    w.Write(NetIdOf(ins)); w.Write((InstPath(ins) ?? "").ToLowerInvariant());
                    foreach (var v in new[] { xf.Origin, xf.Basis.X, xf.Basis.Y, xf.Basis.Z }) { w.Write(v.X); w.Write(v.Y); w.Write(v.Z); }
                }
            }));
            var items = Deflate(Bytes(CoopWriteSnapshotItemIds));   // CoopItems.cs: ids of paths / entity records in save order
            var snap = CoopSnapFrame(System.IO.Path.GetFileName(MapFile ?? "map.map"), ids, tmp, mapLen, items);   // CoopJoinMemory.cs: one buffer
            var extra = live.Where(i => i.GroupId != 0 || _selHidden.Contains(i) || _selLocked.Contains(i)).Select(i => (NetIdOf(i), CoopRecOf(i))).ToList();
            var extraF = extra.Count > 0 ? Frame(CoopMsg.Prefabs, CoopEditFrame(0, 0, CoopEncodePrefabs(extra, new List<string>(), false))) : null;
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - sw0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; _coopSnapBuilds++; _coopSnapMs += ms;
            CoopSnapCacheSet(snap, extraF);
            GD.Print($"[coop] snapshot built: {mapLen / 1048576.0:F1} MB map + {ids.Length / 1024.0:F0} KB ids, {live.Count} prefabs, {extra.Count} with session state, {ms:F0} ms");
        }
        CoopSnapEnqueue(p);   // CoopScale.cs
        GD.Print($"[coop] snapshot to {p.Name}");
    }

    // ---------------------------------------------------------------- client protocol
    void CoopClientHandle(CoopPeer p, CoopMsg t, byte[] pl)
    {
        switch (t)
        {
            case CoopMsg.Challenge: CoopAskPassword(pl); return;
            case CoopMsg.Reject: { using var r = new BinaryReader(new MemoryStream(pl)); string why = r.ReadString(); if (why == "Wrong password.") _coopLastPass = null; CoopStop(why); return; }
            case CoopMsg.Welcome:
            {
                using var r = new BinaryReader(new MemoryStream(pl));
                _coopPeerId = r.ReadInt32(); string hostName = r.ReadString();
                CoopSendSysInfo();   // CoopJoinMemory.cs: this PC's memory / graphics engine for the host's log
                if (CoopResumeWelcome(r, hostName)) return;   // CoopLinkRobustness.cs: reconnected onto the same map, no download
                CoopStatus($"Joined {hostName}'s session. Downloading the map…");
                return;
            }
            case CoopMsg.Snapshot: CoopClientSnapshot(pl); return;   // CoopProtocol.cs: one load at a time (a snapshot arriving mid-load waits)
            case CoopMsg.PeerList:
            {
                using var r = new BinaryReader(new MemoryStream(pl));
                var oldNames = new Dictionary<int, string>(_coopNames);
                int n = r.ReadInt32(); _coopNames.Clear();
                for (int i = 0; i < n; i++) { int id = r.ReadInt32(); _coopNames[id] = r.ReadString(); _coopAvatars[id] = r.ReadString(); }
                foreach (var id in _coopMarkers.Keys.Concat(_coopSelViz.Keys).Where(k => !_coopNames.ContainsKey(k)).Distinct().ToList()) CoopRemovePeerVisuals(id);
                if (_coopPeerId > 0) CoopNotifyPeerChanges(oldNames);
                RefreshCoopPanel();
                return;
            }
            case CoopMsg.Presence: if (!_coopLoading) CoopApplyPresence(pl); return;
            case CoopMsg.PresenceBatch: if (!_coopLoading) CoopClientPresenceBatch(pl); return;   // CoopScale.cs
            case CoopMsg.Selection: CoopClientSelection(pl); return;
            case CoopMsg.PlayEvent: CoopPlayEvent(pl); return;   // CoopPlay.cs
            case CoopMsg.PvpFx: case CoopMsg.PvpState: CoopPvpClientIn(t, pl); return;   // CoopPvp.cs
            case CoopMsg.EditAck: if (pl.Length >= 5) _coopEchoSeq = System.Math.Max(_coopEchoSeq, System.BitConverter.ToInt32(pl, 1)); return;
            case CoopMsg.Ping: CoopOnPing(p, pl); return;
            case CoopMsg.Chat: { using var r = new BinaryReader(new MemoryStream(pl)); int from = r.ReadInt32(); CoopShowChat(from, r.ReadString()); return; }
            case CoopMsg.Bye: { using var r = new BinaryReader(new MemoryStream(pl)); CoopStop("the host ended the session (" + r.ReadString() + ")"); return; }
            case CoopMsg.Prefabs: case CoopMsg.Terrain: case CoopMsg.Paths: case CoopMsg.Entity: case CoopMsg.CustomTopo:
                if (_coopLoading) _coopPending.Add((t, pl)); else if (_coopReady) CoopClientApplyEdit(t, pl);   // before the first snapshot: already in it
                return;
            case CoopMsg.SyncHash: CoopClientSyncHash(pl); return;
            case CoopMsg.Pings: CoopClientPings(pl); return;   // CoopProtocol.cs
            default: CoopClientHandleExtra(p, t, pl); return;
        }
    }

    // Called at the end of every map load.
    void CoopOnMapLoaded(string path)
    {
        if (CoopActive) GroupCustomPrefabsOnLoad();   // idempotent; before the shadows so groups are part of the shared state
        if (CoopBigChangesMapEvent(path)) return;   // CoopBigChanges.cs: loads inside a massive change are shared at its end
        if (_coopClient && _coopLoading && path == _coopSnapPath)
        {
            if (_coopSnapQueued != null) { GD.Print("[coop] a newer snapshot is queued: loading it next"); return; }   // CoopProtocol.cs
            int matched = CoopMatchSnapshotIds();
            var resyncKinds = CoopAssignSnapshotItemIds();
            CoopClientPasswordOnLoad();
            CoopInitShadows();
            if (resyncKinds.Count > 0) CoopRequestResync(resyncKinds.ToArray());
            _coopLoading = false; _coopReady = true;
            if (_coopKeepCam is GTransform kc && _cam != null) { _cam.GlobalTransform = kc; _coopKeepCam = null; }
            foreach (var (t, pl) in _coopPending) { try { CoopClientApplyEdit(t, pl); } catch (System.Exception ex) { GD.PrintErr($"[coop] pending {t}: {ex.Message}"); } }
            _coopPending.Clear();
            CoopStatus($"In session — {_coopNames.Count} player(s). Edits sync live.");
            GD.Print($"[coop] joined: {instances.Count(CoopLive)} prefabs, ids={_coopSnapIds?.Count} matched={matched}");
            _coopSnapIds = new();   // non-null = joined (download progress only shows before the first snapshot)
            CoopSend(_coopLink, CoopMsg.Loaded, null);   // CoopScale.cs: the host starts the presence batches / shows us as in session
            _coopSelSentSig = null; _coopAvatarSent = null;   // our selection / suit again for everyone
            RefreshCoopPanel();
        }
        else if (_coopClient && !_coopLoading && path == _coopSnapPath) CoopRequestResync("meta");   // reloaded the session copy: fetch the host's state again
        else if (_coopClient && !_coopLoading) CoopStop("you opened another map");
        else if (_coopHost)
        {
            // host switched map: everyone gets the new one
            CoopInitShadows();
            foreach (var p in _coopPeers.Where(p => p.Authed && !p.Closing)) CoopSendSnapshot(p);   // built once (CoopScale.cs cache)
        }
    }

    // Called at the end of ReloadFromWorld (new map, import, rotate): the host shares the result; a joined editor that
    // rebuilt the session map in place (rotate) uploads it to the host, any other map ends its session.
    void CoopOnWorldRebuilt(string path)
    {
        if (!CoopActive) return;
        if (_coopClient && CoopBigChangesMapEvent(path)) return;   // CoopBigChanges.cs
        if (_coopClient && !_coopLoading && (path == _coopSnapPath || (!string.IsNullOrEmpty(path) && path == _coopLastMapFile))) { CoopUploadOrRevert(); return; }   // rotate (also after Save As)
        CoopOnMapLoaded(path);
    }

    // ---------------------------------------------------------------- ids + shadows
    // Objects keep their ids between sessions (also removed ones that redo can bring back): the numbers never start over,
    // and go on above any id an earlier host handed out.
    void CoopNetIdsAbove()
    {
        foreach (var i in instances)
        {
            if (i.NetId is not { } id) continue;
            int c = id.IndexOf(':');
            if (c <= 0 || !int.TryParse(id.AsSpan(0, c), out int peer)) continue;
            _coopNextPeer = System.Math.Max(_coopNextPeer, peer);
            if (int.TryParse(id.AsSpan(c + 1).TrimStart('u'), out int n)) _coopNetCounter = System.Math.Max(_coopNetCounter, n);
        }
    }
    string NetIdOf(Inst ins) => ins.NetId ??= ins.MapIndex >= 0 ? "m" + ins.MapIndex : $"{_coopPeerId}:{++_coopNetCounter}";
    static bool CoopLive(Inst ins) => InstAlive(ins) && ins.Node.IsInsideTree() && !EntProxySet.Contains(ins);   // entity proxies travel as entity items
    bool CoopMapLoading => MapLoading;   // mid-reload: instances are torn down, never diff

    delegate System.Span<byte> LayerSpan();

    // Terrain layers as planes of res×res cells of elem bytes (splat: 8 planes, biome: 4–5, the others 1).
    IEnumerable<(string key, LayerSpan get, int res, int elem)> CoopLayers()
    {
        if (_heightRaw != null) yield return ("height", () => MemoryMarshal.AsBytes(_heightRaw.AsSpan()), _heightRes, 2);
        if (_splat != null) yield return ("splat", () => _splat.AsSpan(), _splatRes, 1);
        if (_biomeMap?.data != null) yield return ("biome", () => _biomeMap.data.AsSpan(), _biomeRes, 1);
        if (_alphaMap?.data != null) yield return ("alpha", () => _alphaMap.data.AsSpan(), _alphaRes, 1);
        if (_topo != null) yield return ("topo", () => MemoryMarshal.AsBytes(_topo.AsSpan()), _topoRes, 4);
        if (PftWaterBlob()?.data is byte[] wd && wd.Length >= 8) { int wr = (int)System.Math.Sqrt(wd.Length / 2); if (wr * wr * 2 == wd.Length) yield return ("water", () => { var b = PftWaterBlob()?.data; return b != null ? b.AsSpan() : System.Span<byte>.Empty; }, wr, 2); }   // prefab-terrain Water layer
        foreach (var c in _customTopo) if (c.grid != null) { var cc = c; yield return ("c:" + cc.name, () => MemoryMarshal.AsBytes(cc.grid.AsSpan()), cc.res, 4); }
    }

    void CoopInitShadows()
    {
        _coopPrefShadow.Clear(); _coopById.Clear(); _coopLayerShadow.Clear(); _coopHash.Clear();
        _coopAwaitSnap = false; _coopStateVer++;
        foreach (var ins in instances)
        {
            if (!CoopLive(ins)) continue;
            string id = NetIdOf(ins);
            _coopById[id] = ins;
            _coopPrefShadow[id] = CoopRecOf(ins);
        }
        foreach (var (key, get, _, _) in CoopLayers()) _coopLayerShadow[key] = get().ToArray();
        _coopLayerHashes.Clear();   // CoopProtocol.cs
        CoopInReset();   // CoopLoadingBar.cs
        CoopInitItemShadows();   // CoopItems.cs: paths, entity records, custom topology layers
        _coopHash["e:orph"] = Sha(CoopEntityBytes("orph"));
        _coopMetaSig = CoopMetaSig();
    }

    // ---------------------------------------------------------------- local diff → messages
    void CoopScanLocal(bool terrain)
    {
        if (!CoopActive || !_coopReady || _coopLoading || _world == null || CoopMapLoading || _coopAwaitSnap || CoopInBusy || CoopBigChangesHold) return;
        // map size / layer resolution changed: the host re-sends the whole map, a joined editor uploads it (CoopSync.cs)
        string meta = CoopMetaSig();
        if (meta != _coopMetaSig) { CoopStructuralChange(meta); return; }
        CoopScanPrefabs(instances, true);
        CoopScanCustomTopo();   // layer structure (added / removed / changed layers) before the per-layer tile diff
        if (terrain) foreach (var (key, get, res, elem) in CoopLayers()) CoopDiffLayer(key, get(), res, elem);
        foreach (var k in CoopItemKinds) CoopScanItems(k);   // paths + entity records, per item
        var eb = CoopEntityBytes("orph"); var eh = Sha(eb);
        if (!eh.AsSpan().SequenceEqual(_coopHash.GetValueOrDefault("e:orph") ?? System.Array.Empty<byte>()))
        {
            _coopHash["e:orph"] = eh;
            CoopBroadcastEdit(CoopMsg.Entity, Bytes(w => { w.Write("orph"); var z = Deflate(eb); w.Write(z.Length); w.Write(z); }));
        }
    }

    // Prefab records that differ from the shadow (+ removals when the list is every instance).
    void CoopScanPrefabs(IEnumerable<Inst> list, bool removals)
    {
        var up = new List<(string id, CoopPrefRec r)>(); var rm = new List<string>();
        var seen = removals ? new HashSet<string>() : null;
        foreach (var ins in list)
        {
            if (!CoopLive(ins)) continue;
            string id = NetIdOf(ins); seen?.Add(id); _coopById[id] = ins;
            if (_coopPrefShadow.TryGetValue(id, out var s) && CoopRecUnchanged(ins, s)) continue;   // CoopProtocol.cs: no record allocated
            var rec = CoopRecOf(ins);
            up.Add((id, rec)); _coopPrefShadow[id] = rec;
        }
        if (removals) foreach (var id in _coopPrefShadow.Keys.Where(k => !seen.Contains(k)).ToList()) { rm.Add(id); _coopPrefShadow.Remove(id); }
        if (up.Count > 0 || rm.Count > 0) CoopBroadcastEdit(CoopMsg.Prefabs, CoopEncodePrefabs(up, rm, false));
    }

    // ---------------------------------------------------------------- apply remote changes
    // Body without the [origin][seq] header. Parts changed here but not sent yet are kept (ours is ordered after).
    void CoopApply(CoopMsg t, byte[] pl)
    {
        switch (t)
        {
            case CoopMsg.Prefabs: CoopApplyPrefabs(pl); break;
            case CoopMsg.Terrain: CoopApplyTerrain(pl); break;
            case CoopMsg.Paths: CoopApplyItems(pl); break;
            case CoopMsg.Entity:
            {
                using var r = new BinaryReader(new MemoryStream(pl));
                string kind = r.ReadString();
                if (kind != "orph") { CoopApplyItems(pl); break; }
                int zl = r.ReadInt32();
                var xml = Inflate(r.ReadBytes(zl));
                if (!Sha(CoopEntityBytes(kind)).AsSpan().SequenceEqual(_coopHash.GetValueOrDefault("e:" + kind) ?? System.Array.Empty<byte>())) { _coopHash["e:" + kind] = Sha(xml); break; }
                CoopApplyEntity(kind, xml, null);
                break;
            }
            case CoopMsg.CustomTopo: CoopApplyCustomTopo(pl); break;
        }
    }

    void CoopApplyPrefabs(byte[] pl)
    {
        var (full, up, rm) = CoopDecodePrefabs(pl);
        CoopApplyPrefabsRange(full, up, rm, 0, long.MaxValue);
    }

    // Records [from, …) until the Stopwatch deadline (CoopLoadingBar.cs slices big messages over frames); returns the next index.
    // Removals / the full-list sweep run with the last record.
    int CoopApplyPrefabsRange(bool full, List<(string id, CoopPrefRec r)> up, List<string> rm, int from, long deadline)
    {
        int created = 0, moved = 0, removed = 0, flagged = 0, kept = 0;
        var blocks = new List<Inst>();
        var drag = CoopDragSet();
        Dictionary<string, Inst> byNet = null;
        Inst Find(string id)
        {
            if (_coopById.TryGetValue(id, out var i)) return i;
            byNet ??= instances.Where(x => x.NetId != null).GroupBy(x => x.NetId).ToDictionary(g => g.Key, g => g.First());
            return byNet.GetValueOrDefault(id);
        }
        int at = from;
        for (; at < up.Count; at++)
        {
            if (at > from && System.Diagnostics.Stopwatch.GetTimestamp() > deadline) break;
            var (id, rec) = up[at];
            var ins = Find(id);
            bool protect = !full && ins != null && CoopLive(ins) && (drag.Contains(ins) || (_coopPrefShadow.TryGetValue(id, out var sh) && !sh.Same(CoopRecOf(ins))));
            _coopPrefShadow[id] = rec;
            if (protect) { kept++; continue; }   // changed here and not sent yet / being dragged: ours reaches the host after this
            if (ins != null && ins.Node != null && GodotObject.IsInstanceValid(ins.Node) && !CoopLive(ins))
            {
                // re-created (remote undo of a delete)
                ins.Deleted = false; if (ins.MapIndex >= 0) deletedMapIndices.Remove(ins.MapIndex);
                if (!ins.Node.IsInsideTree()) world.AddChild(ins.Node);
                if (!instances.Contains(ins)) instances.Add(ins);
            }
            if (ins != null && CoopLive(ins) && string.Equals(InstPath(ins) ?? "", rec.Path, System.StringComparison.OrdinalIgnoreCase))
            {
                if (!ins.Node.GlobalTransform.IsEqualApprox(rec.Xf))
                {
                    ins.Node.GlobalTransform = rec.Xf; ins.Modified = true; moved++; RebuildWaterFor(ins);
                    if (rec.Grade >= 0) blocks.Add(ins);
                }
                flagged += CoopApplyRecState(ins, rec, blocks);
                _coopById[id] = ins;
                continue;
            }
            // new prefab, or the path changed (replace / layout swap): build a node for the path
            var go = rec.Path != "" ? ResolveDataGo(rec.Path) : null;
            Node3D node;
            _blockBuildGrade = System.Math.Max(0, rec.Grade);
            try { node = go != null ? PlacePrefabXf(go, rec.Path, rec.Xf) : null; } finally { _blockBuildGrade = 0; }
            if (node == null) { node = new Node3D { Name = System.IO.Path.GetFileNameWithoutExtension(rec.Path) }; node.Transform = rec.Xf; AddPrefabGizmo(node, rec.Path); }
            world.AddChild(node);
            uint pid = rec.Path != "" ? (pathToId.TryGetValue(rec.Path, out var pp) ? pp : (pool.TryGetId(rec.Path) ?? rec.Pid)) : rec.Pid;
            if (pid != 0 && rec.Path != "") { _mapPaths.Add(rec.Path); pathToId[rec.Path] = pid; }
            if (ins != null && InstAlive(ins))
            {
                ins.Node.GetParent()?.RemoveChild(ins.Node);
                ins.Node.QueueFree();
                if (ins.MapIndex >= 0) deletedMapIndices.Add(ins.MapIndex);   // replaced map entry is not kept beside it on save
                ins.Node = node; ins.Id = pid; ins.IsNew = true; ins.NewPath = rec.Path; ins.Modified = true; ins.MapIndex = -1; ins.Orig = null;
            }
            else
            {
                ins = new Inst { NetId = id, Node = node, Id = pid, MapIndex = -1, IsNew = true, NewPath = rec.Path, Modified = true };
                instances.Add(ins); _newPlacements.Add(rec.Path);
            }
            if (rec.Grade >= 0) { _blockGrade[ins] = rec.Grade; blocks.Add(ins); }
            flagged += CoopApplyRecState(ins, rec, blocks);
            _coopById[id] = ins; created++;
            RebuildWaterFor(ins);
        }
        bool last = at >= up.Count;
        var gone = last ? new List<string>(rm) : new List<string>();
        if (full && last)
        {
            var keep = new HashSet<string>(up.Select(u => u.id));
            foreach (var ins in instances) if (CoopLive(ins) && !keep.Contains(NetIdOf(ins))) gone.Add(ins.NetId);
            foreach (var id in _coopPrefShadow.Keys.Where(k => !keep.Contains(k)).ToList()) _coopPrefShadow.Remove(id);
        }
        foreach (var id in gone)
        {
            _coopPrefShadow.Remove(id);
            var ins = Find(id);
            if (ins == null || ins.Deleted) continue;
            ins.Deleted = true; if (ins.MapIndex >= 0) deletedMapIndices.Add(ins.MapIndex);
            if (ins.Node != null && ins.Node.IsInsideTree()) ins.Node.GetParent().RemoveChild(ins.Node);
            if (_selected == ins || _selection.Contains(ins)) Select(null);
            RebuildWaterFor(ins);
            removed++;
        }
        if (blocks.Count > 0) { try { BpRefreshSkins(blocks.Where(CoopLive).SelectMany(b => BpLinkedBlocks(b).Append(b)).Distinct().ToList()); } catch (System.Exception ex) { GD.PrintErr($"[coop] block joins: {ex.Message}"); } }
        if (flagged > 0) { PurgeBlockedSelection(); SelectionToolsChanged(); }
        if (created + moved + removed + flagged > 0) { if (_selected != null && InstAlive(_selected)) SetPrimaryBox(_selected); ZipMarkDirty(); }
        _coopApplied += created + moved + removed + flagged;
        if (kept > 0) GD.Print($"[coop] kept {kept} local prefab change(s) over a remote update");
        return at;
    }

    // Grade, group, hidden / locked and category of a record onto an instance; returns 1 when group / hide / lock changed.
    int CoopApplyRecState(Inst ins, CoopPrefRec rec, List<Inst> blocks)
    {
        int changed = 0;
        if (rec.Grade >= 0 && IsBlockInst(ins) && BlockGrade(ins) != rec.Grade) { ApplyBlockGrade(ins, rec.Grade); ins.Modified = true; blocks.Add(ins); }
        int gid = CoopGroupLocal(rec.Group);
        if (ins.GroupId != gid) { ins.GroupId = gid; changed = 1; }
        bool hid = (rec.Flags & 1) != 0, lck = (rec.Flags & 2) != 0;
        if (hid != _selHidden.Contains(ins)) { SetHidden(new[] { ins }, hid); changed = 1; }
        if (lck != _selLocked.Contains(ins)) { SetLocked(new[] { ins }, lck); changed = 1; }
        CoopSetCat(ins, rec.Cat);
        return changed;
    }

    MapData CoopFindBlob(string id)
    {
        foreach (var m in _world.maps) if (m.data != null && BlobCrypto.DecryptName(m.name, _loadedPrefabCount) == id) return m;
        return null;
    }

    // ---------------------------------------------------------------- entity data
    static readonly string[] CoopEntityKinds = { "npc", "vehicle", "loot", "vending", "io", "orph" };   // orph: map prefabs without an instance (CoopSync.cs)

    byte[] CoopEntityBytes(string kind)
    {
        try
        {
            switch (kind)
            {
                case "npc": return _npc.Count > 0 ? BuildNpcXml() : System.Array.Empty<byte>();
                case "vehicle": return _vehicle.Count > 0 ? BuildVehicleXml() : System.Array.Empty<byte>();
                case "loot": return _loot != null && _loot.Count > 0 ? BuildLootXml() : System.Array.Empty<byte>();
                case "vending": return _vending != null && _vending.Count > 0 ? BuildVendingXml() : System.Array.Empty<byte>();
                case "io": SyncIOPositions(); return _io.Count > 0 ? BuildIOXml() : System.Array.Empty<byte>();
                case "orph": return CoopOrphanBytes();
            }
        }
        catch (System.Exception ex) { GD.PrintErr($"[coop] {kind} data: {ex.Message}"); }
        return System.Array.Empty<byte>();
    }

    // Whole entity blob of one kind â†’ the editor's list (CoopItems.cs builds xml from the merged records). keepIo: local
    // IO records of deleted prefabs (not in the blob), kept so a local undo of the delete gets its wires back.
    void CoopApplyEntity(string kind, byte[] xml, List<IOEntityRec> keepIo)
    {
        if (kind == "orph") { CoopApplyOrphans(xml); _coopHash["e:orph"] = Sha(CoopOrphanBytes()); return; }
        string id = kind switch { "npc" => "npcspawnpoints", "vehicle" => "vehiclespawnpoints", "loot" => "lootcontainerdata", "vending" => "vendingdata", "io" => "ioentitydata", _ => null };
        if (id == null) return;
        var fake = new WorldData { size = _world.size, prefabs = _world.prefabs, paths = _world.paths, maps = new List<MapData>() };
        if (xml.Length > 0) fake.maps.Add(new MapData { name = BlobCrypto.EncryptName(id, _loadedPrefabCount), data = xml });
        var real = CoopFindBlob(id);
        if (real != null && xml.Length > 0) real.data = xml;
        switch (kind)
        {
            case "npc": LoadNpcData(fake); _npcMapData = real; _npcDirty = true; RebuildNpcMarkers(); break;
            case "vehicle": LoadVehicleData(fake); _vehicleMapData = real; _vehicleDirty = true; RebuildVehicleMarkers(); break;
            case "loot": LoadLootData(fake); _loot ??= new(); _lootMapData = real; _lootDirty = true; try { RefreshLootPanel(); } catch { } break;
            case "vending": LoadVendingData(fake); _vending ??= new(); _vendingMapData = real; _vendingDirty = true; try { RefreshVendingPanel(); } catch { } break;
            case "io": LoadIOData(fake); _ioMapData = real; _ioDirty = true; LinkIO(); if (keepIo != null) _io.AddRange(keepIo); RebuildIOVisuals(); try { RefreshIOPanel(); } catch { } break;
        }
        GD.Print($"[coop] {kind} data updated");
    }

    // ---------------------------------------------------------------- presence (avatars, tools, minimap: CoopVisuals.cs)

    // ---------------------------------------------------------------- remote selections
    readonly Dictionary<int, Node3D> _coopSelViz = new();
    static ArrayMesh _coopBoxLines;

    List<string> CoopSelectedIds()
    {
        var l = new List<string>();
        if (_selected != null && InstAlive(_selected)) l.Add(NetIdOf(_selected));
        foreach (var i in _selection) { if (l.Count >= 256) break; if (i != _selected && InstAlive(i)) l.Add(NetIdOf(i)); }
        return l;
    }

    // Outline (in that editor's colour) around every prefab another editor has selected, so two people
    // don't grab the same object.
    void CoopShowRemoteSelection(int peer, List<string> ids)
    {
        if (!CoopSelChanged(peer, ids)) return;   // CoopProtocol.cs: same list → boxes refreshed twice a second only
        Dictionary<string, Inst> byNet = null;
        if (!_coopSelViz.TryGetValue(peer, out var root) || !GodotObject.IsInstanceValid(root))
        {
            root = new Node3D { Name = $"CoopSel{peer}" };
            AddChild(root);
            _coopSelViz[peer] = root;
        }
        if (_coopBoxLines == null)
        {
            var c = new Vector3[8];
            for (int k = 0; k < 8; k++) c[k] = new Vector3((k & 1) != 0 ? 1 : 0, (k & 2) != 0 ? 1 : 0, (k & 4) != 0 ? 1 : 0);
            int[] e = { 0, 1, 2, 3, 4, 5, 6, 7, 0, 2, 1, 3, 4, 6, 5, 7, 0, 4, 1, 5, 2, 6, 3, 7 };
            var v = new Vector3[e.Length];
            for (int k = 0; k < e.Length; k++) v[k] = c[e[k]];
            var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max); arr[(int)Mesh.ArrayType.Vertex] = v;
            _coopBoxLines = new ArrayMesh(); _coopBoxLines.AddSurfaceFromArrays(Mesh.PrimitiveType.Lines, arr);
        }
        var kids = root.GetChildren();
        int used = 0;
        foreach (var id in ids)
        {
            if (!_coopById.TryGetValue(id, out var ins)) { byNet ??= CoopNetIndex(); ins = byNet.GetValueOrDefault(id); }
            if (ins == null || !InstAlive(ins)) continue;
            var bb = LocalBounds(ins.Node).Grow(0.3f);
            MeshInstance3D box;
            if (used < kids.Count) box = (MeshInstance3D)kids[used];
            else
            {
                var col = Color.FromHsv((peer * 0.37f) % 1f, 0.7f, 1f);
                box = new MeshInstance3D
                {
                    Mesh = _coopBoxLines, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = col, NoDepthTest = true, RenderPriority = 108 },
                };
                root.AddChild(box);
            }
            box.Visible = true;
            box.GlobalTransform = ins.Node.GlobalTransform * new GTransform(Basis.FromScale(bb.Size), bb.Position);
            used++;
        }
        for (int k = used; k < kids.Count; k++) ((Node3D)kids[k]).Visible = false;
    }

    // ---------------------------------------------------------------- chat
    RichTextLabel _coopChatLog; LineEdit _coopChatEdit; Label _coopChatToast; double _coopChatToastUntil;
    readonly List<string> _coopChatLines = new();

    void CoopSendChat(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0 || !CoopActive || !_coopReady) return;
        if (text.Length > 500) text = text[..500];
        var pl = Bytes(w => { w.Write(_coopPeerId); w.Write(text); });
        if (_coopClient) CoopSend(_coopLink, CoopMsg.Chat, pl);
        else foreach (var q in _coopPeers) if (q.Authed && !q.Closing) CoopSend(q, CoopMsg.Chat, pl);
        CoopShowChat(_coopPeerId, text);
    }

    void CoopShowChat(int from, string text)
    {
        string who = _coopNames.TryGetValue(from, out var n) ? n : $"editor {from}";
        GD.Print($"[coop] chat {who}: {text}");
        CoopLog($"[color=#{Color.FromHsv((from * 0.37f) % 1f, 0.55f, 1f).ToHtml(false)}]{EscapeBB(who)}:[/color] {EscapeBB(text)}");
        if (_coopPanel == null || !_coopPanel.Visible) CoopToast($"{who}: {text}");
    }

    static string EscapeBB(string s) => (s ?? "").Replace("[", "[lb]");

    void CoopLog(string bb)
    {
        _coopChatLines.Add(bb);
        if (_coopChatLines.Count > 200) _coopChatLines.RemoveAt(0);
        _coopChatLog?.AppendText(bb + "\n");
    }

    // Chat line shown over the viewport for a few seconds when the Co-op panel is closed.
    void CoopToast(string text)
    {
        if (_uiLayer == null) return;
        if (_coopChatToast == null || !GodotObject.IsInstanceValid(_coopChatToast))
        {
            _coopChatToast = new Label { Name = "CoopToast", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(520, 0) };
            _coopChatToast.AddThemeColorOverride("font_color", new Color(1f, 0.95f, 0.7f));
            _coopChatToast.AddThemeColorOverride("font_outline_color", Colors.Black);
            _coopChatToast.AddThemeConstantOverride("outline_size", 6);
            _uiLayer.AddChild(_coopChatToast);
        }
        var vs = GetViewport().GetVisibleRect().Size;
        _coopChatToast.Position = new Vector2(16, vs.Y - 190);
        _coopChatToast.Text = text.Length > 200 ? text[..200] + "…" : text;
        _coopChatToast.Visible = true;
        _coopChatToastUntil = Time.GetTicksMsec() / 1000.0 + 8.0;
    }

    // ---------------------------------------------------------------- UI
    PanelContainer _coopPanel; Label _coopStatusLabel; ItemList _coopUserList;
    LineEdit _coopNameEdit, _coopPortEdit, _coopPassEdit, _coopHostEdit;
    VBoxContainer _coopHostBox, _coopJoinBox; Button _coopLeaveBtn;
    string _coopLastStatus = "Not in a session.";
    bool _coopFromStart;   // panel was opened from the start screen → return there if closed without a session

    void CoopStatus(string s)
    {
        _coopLastStatus = s; if (_coopStatusLabel != null) _coopStatusLabel.Text = s; GD.Print("[coop] " + s);
        if (!s.StartsWith("Downloading map")) CoopLog($"[color=#8a93a3]{EscapeBB(s)}[/color]");
    }

    void ShowCoopPanel(int mode)   // 0 = host, 1 = join, 2 = session
    {
        if (_coopPanel == null) BuildCoopPanel();
        _coopPanel.Visible = true;
        _coopHostBox.Visible = !CoopActive && mode == 0;
        _coopJoinBox.Visible = !CoopActive && mode == 1;
        RefreshCoopPanel();
    }

    void BuildCoopPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _coopPanel = new PanelContainer { Name = "CoopPanel", Position = new Vector2(vs.X * 0.5f - 200, 90), Size = new Vector2(400, 680) };
        var box = new VBoxContainer();
        LineEdit Field(VBoxContainer parent, string label, string text, bool secret = false)
        {
            var row = new HBoxContainer();
            row.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(110, 0) });
            var e = new LineEdit { Text = text, Secret = secret, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            row.AddChild(e); parent.AddChild(row);
            return e;
        }
        _coopNameEdit = Field(box, "Your name", _coopName);
        _coopHostBox = new VBoxContainer();
        _coopPortEdit = Field(_coopHostBox, "Port", _coopPrefPort.ToString());   // default from Preferences ▸ Co-op
        _coopPassEdit = Field(_coopHostBox, "Password", "", true);
        var edPass = Field(_coopHostBox, "Editor password", "", true);   // CoopRoles.cs: optional, joins as editor
        edPass.PlaceholderText = "optional";
        edPass.TooltipText = "Optional. Players who join with this password can edit straight away; the normal password follows the setting below.";
        var defRow = new HBoxContainer();
        defRow.AddChild(new Label { Text = "New players", CustomMinimumSize = new Vector2(110, 0) });
        var defOpt = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Role of people who join with the normal password. You can change anyone's role later in the session panel." };
        defOpt.AddItem("join view-only"); defOpt.AddItem("join as editors");
        defOpt.Select(_coopDefaultRole == CoopRole.Editor ? 1 : 0);
        defRow.AddChild(defOpt); _coopHostBox.AddChild(defRow);
        CoopAdvHostUi(_coopHostBox);   // CoopAdvertise.cs: max players, server name, description, address, advertise
        var hostBtn = new Button { Text = "Start hosting this map" };
        hostBtn.Pressed += () =>
        {
            if (!int.TryParse(_coopPortEdit.Text.Trim(), out int port) || port < 1024 || port > 65535) { CoopStatus("Port must be a number from 1024 to 65535."); return; }
            if (edPass.Text.Length > 0 && edPass.Text == _coopPassEdit.Text) { CoopStatus("The editor password must differ from the password (or leave it empty)."); return; }
            _coopEditPassword = edPass.Text; _coopDefaultRole = defOpt.Selected == 1 ? CoopRole.Editor : CoopRole.Viewer;
            if (CoopStartHost(port, _coopPassEdit.Text, _coopNameEdit.Text)) { _coopHostBox.Visible = false; }
        };
        _coopHostBox.AddChild(hostBtn);
        _coopHostBox.AddChild(new Label { Text = "Others need this PC's IP address, the port and the password.\nAllow the editor through the Windows firewall when asked.", Modulate = new Color(0.8f, 0.82f, 0.86f) });
        box.AddChild(_coopHostBox);
        box.AddChild(CoopAdvStatusLabel());
        _coopJoinBox = new VBoxContainer();
        _coopHostEdit = Field(_coopJoinBox, "Host IP", "");
        var joinPort = Field(_coopJoinBox, "Port", _coopPrefPort.ToString());
        CoopBrowserJoinUi(_coopJoinBox, joinPort);   // CoopBrowser.cs: host names, Public servers…, favorites
        var joinBtn = new Button { Text = "Join session" };
        joinBtn.Pressed += () =>
        {
            CoopBrowserSplitAddr(_coopHostEdit, joinPort);   // CoopBrowser.cs: host:port
            if (!int.TryParse(joinPort.Text.Trim(), out int port) || port < 1 || port > 65535) { CoopStatus("Enter the host's port."); return; }
            if (string.IsNullOrWhiteSpace(_coopHostEdit.Text)) { CoopStatus("Enter the host's IP address."); return; }
            AskUnsaved("Join a session", () =>
            {
                CoopJoin(_coopHostEdit.Text, port, _coopNameEdit.Text);
                _coopJoinBox.Visible = false;
            });
        };
        _coopJoinBox.AddChild(joinBtn);
        _coopJoinBox.AddChild(new Label { Text = "Your current map is replaced by the host's map.\nOnly the host saves the shared file (Save As keeps a local copy).", Modulate = new Color(0.8f, 0.82f, 0.86f) });
        box.AddChild(_coopJoinBox);
        box.AddChild(new HSeparator());
        _coopStatusLabel = new Label { Text = _coopLastStatus, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(380, 0) };
        box.AddChild(_coopStatusLabel);
        _coopListHead = new Label { Text = "Players in this session:" };   // CoopRoles.cs: counts per role
        box.AddChild(_coopListHead);
        _coopUserList = new ItemList { CustomMinimumSize = new Vector2(380, 150), SelectMode = ItemList.SelectModeEnum.Multi, TooltipText = "Ctrl / Shift + click selects several players" };
        box.AddChild(_coopUserList);
        box.AddChild(new Label { Text = "Chat:" });
        _coopChatLog = new RichTextLabel { BbcodeEnabled = true, ScrollFollowing = true, CustomMinimumSize = new Vector2(380, 120), SelectionEnabled = true };
        foreach (var l in _coopChatLines) _coopChatLog.AppendText(l + "\n");
        box.AddChild(_coopChatLog);
        _coopChatEdit = new LineEdit { PlaceholderText = "Message everyone… (Enter)", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _coopChatEdit.TextSubmitted += t => { CoopSendChat(t); _coopChatEdit.Text = ""; };
        box.AddChild(_coopChatEdit);
        _coopLeaveBtn = new Button { Text = "Leave / stop session" };
        _coopLeaveBtn.Pressed += () => CoopStop(_coopHost ? "the host stopped hosting" : "left");
        box.AddChild(_coopLeaveBtn);
        _coopReconnectBtn = new Button { Text = "Reconnect", TooltipText = "Join the last session again" };   // CoopScale.cs
        _coopReconnectBtn.Pressed += CoopReconnect;
        box.AddChild(_coopReconnectBtn);
        _coopPanel.AddChild(box);
        _uiLayer.AddChild(_coopPanel);
        MakeFloating(_coopPanel, "Co-op", 400, 680);
        // Opened from the start screen: if the user closes it without joining/hosting,
        // go back to the start screen instead of sitting on the blank placeholder map.
        _coopPanel.VisibilityChanged += () =>
        {
            if (_coopFromStart && !_coopPanel.Visible)
            {
                _coopFromStart = false;
                if (!CoopActive && string.IsNullOrEmpty(MapFile)) ShowStartMenu();
            }
        };
        _coopPanel.Visible = false;
    }

    void RefreshCoopPanel()
    {
        CoopAdminPanel();   // CoopAdmin.cs: admin tick + message / teleport / kick / ban / zones rows
        VcPanel();   // CoopVoiceUi.cs: mute / voice row
        CoopRolesRefresh();
        if (_coopPanel == null) return;
        _coopStatusLabel.Text = _coopLastStatus;
        _coopLeaveBtn.Visible = CoopActive;
        if (_coopReconnectBtn != null) _coopReconnectBtn.Visible = !CoopActive && _coopLastJoin != null;
        _coopNameEdit.Editable = !CoopActive;
        if (_coopChatEdit != null) _coopChatEdit.Editable = CoopActive;
        CoopRolesPanel();
    }

    void CoopAskPassword(byte[] nonce)
    {
        if (_coopAutoPass != null) { _coopLastPass = _coopAutoPass; CoopSend(_coopLink, CoopMsg.Auth, System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(_coopAutoPass), nonce)); _coopAutoPass = null; return; }
        var dlg = new AcceptDialog { Title = "Co-op password", OkButtonText = "Join", DialogHideOnOk = true };
        var vb = new VBoxContainer();
        vb.AddChild(new Label { Text = $"Password for {_coopLink?.Addr}:" });
        var pass = new LineEdit { Secret = true, CustomMinimumSize = new Vector2(260, 0) };
        vb.AddChild(pass);
        dlg.AddChild(vb);
        dlg.AddCancelButton("Cancel");
        void Send()
        {
            var mac = System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(pass.Text), nonce);
            _coopLastPass = pass.Text;   // memory only: Reconnect (CoopScale.cs)
            CoopSend(_coopLink, CoopMsg.Auth, mac);
            CoopStatus("Checking password…");
            dlg.QueueFree();
        }
        dlg.Confirmed += Send;
        pass.TextSubmitted += _ => { dlg.Hide(); Send(); };
        dlg.Canceled += () => { dlg.QueueFree(); CoopStop("cancelled"); };
        AddChild(dlg);
        dlg.PopupCentered(new Vector2I(320, 120));
        pass.CallDeferred(Control.MethodName.GrabFocus);
    }

    string _coopAutoPass;




}
