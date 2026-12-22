using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Co-op protocol 8: sessions with many players (designed for 32+, most of them view-only).
//  • Presence fan-out: the host keeps every player's latest presence and sends each player one batch per tick with the
//    samples that changed since it last got them. The nearest 8 players come at their full rate, the next 8 at 8 Hz, the
//    rest at 4 Hz; past 250 / 600 / 1500 m at most 8 / 4 / 2 Hz. Idle players send nothing but a 1 s keep-alive, players
//    still loading the map get no presence at all (Loaded message). The sender id is stamped by the host.
//  • Presence no longer repeats the suit (it is in the player list) or the selection (a Selection message on change,
//    editors only; the host keeps the last one for players who join later).
//  • Edits are relayed to everyone but the sender, who gets a small EditAck instead of its own data back (a paste of
//    thousands of prefabs is no longer sent back to the editor that made it).
//  • Snapshot: built once per state version (players joining together, a map change or a size change save the map once),
//    id lists deflated; the host's session panel shows each joiner's download progress and "loading the map" until it is
//    in. Socket writes reuse one 64 KB buffer.
//  • Frames are handled within 8 ms per link per frame (a flood of edits waits for the next frame instead of freezing),
//    nothing larger than 64 KB is accepted before the password, five wrong passwords lock an address out for 30 s, chat is
//    limited to a few lines per 10 s per player, duplicate names get a number.
//  • Avatars: full animated suits for the nearest 12 players only (one suit build per frame), names for the nearest 16 or
//    anyone within 250 m, fading with distance; far bodies animate at 20 Hz; minimap arrows update ≤ 10 Hz per player.
public partial class Main
{
    const int CoopChunk = 64 * 1024;
    static byte[] _coopChunkBuf;
    int _coopPumpDeferred;
    long _coopStateVer;

    void CoopScaleReset()
    {
        _coopPres.Clear(); _coopSelCache.Clear(); _coopSelIds.Clear(); _coopAvatars.Clear(); _coopRoleMemory.Clear(); _coopAsked.Clear();
        _coopSnapFrame = _coopSnapExtra = null; _coopSnapVer = -1; _coopSelSentSig = null; _coopAvatarSent = null;
        CoopPlayReset();   // CoopPlay.cs
    }

    // Host: an editor left — forget its presence slot, selection and what every other editor was sent of it.
    void CoopScaleForget(CoopPeer p)
    {
        _coopPres.Remove(p.Id); _coopSelCache.Remove(p.Id); _coopSelIds.Remove(p.Id); _coopAsked.Remove(p.Id); _coopHp.Remove(p.Id);
        foreach (var q in _coopPeers) q.Fwd.Remove(p.Id);
    }

    // ---------------------------------------------------------------- presence fan-out (host)
    sealed class CoopPresSlot { public byte[] Pl; public int Ver; public Vector3 Pos; }
    readonly Dictionary<int, CoopPresSlot> _coopPres = new();
    double _coopNextFan; long _coopFanBatches, _coopFanSamples, _coopFanSkipped;

    void CoopPresStore(int id, byte[] pl)
    {
        if (pl == null || pl.Length < 24) return;
        if (!_coopPres.TryGetValue(id, out var s)) _coopPres[id] = s = new CoopPresSlot();
        s.Pl = pl; s.Ver++;
        s.Pos = new Vector3(System.BitConverter.ToSingle(pl, 12), System.BitConverter.ToSingle(pl, 16), System.BitConverter.ToSingle(pl, 20));
    }

    void CoopHostPresenceIn(CoopPeer p, byte[] pl)
    {
        if (pl.Length < 24) return;
        System.BitConverter.TryWriteBytes(new System.Span<byte>(pl, 0, 4), p.Id);   // the real sender: a joiner can't move someone else's avatar
        CoopApplyPresence(pl);
        CoopPresStore(p.Id, pl);
    }

    // Seconds between two samples of a sender for a receiver: by rank (nearest first) and distance.
    static double CoopPresInterval(int rank, float d)
    {
        double iv = rank < 8 ? 0 : rank < 16 ? 1.0 / 8 : 1.0 / 4;
        if (d > 1500f) iv = System.Math.Max(iv, 0.5); else if (d > 600f) iv = System.Math.Max(iv, 0.25); else if (d > 250f) iv = System.Math.Max(iv, 1.0 / 8);
        return iv;
    }

    readonly List<(int id, CoopPresSlot s, float d)> _coopFanOrder = new();
    void CoopPresFanout(double now)
    {
        if (now < _coopNextFan || _coopPres.Count == 0) return;
        _coopNextFan = now + 1.0 / 30.0;
        foreach (var q in _coopPeers)
        {
            if (!q.Authed || q.Closing || !q.Loaded) continue;
            bool hasMe = _coopPres.TryGetValue(q.Id, out var mine);
            _coopFanOrder.Clear();
            foreach (var (id, s) in _coopPres) if (id != q.Id) _coopFanOrder.Add((id, s, hasMe ? mine.Pos.DistanceTo(s.Pos) : 0f));
            if (_coopFanOrder.Count > 8) _coopFanOrder.Sort((a, b) => a.d.CompareTo(b.d));
            MemoryStream ms = null; BinaryWriter w = null; int n = 0;
            for (int i = 0; i < _coopFanOrder.Count; i++)
            {
                var (id, s, d) = _coopFanOrder[i];
                q.Fwd.TryGetValue(id, out var f);
                if (f.ver == s.Ver) continue;
                if (now - f.at < CoopPresInterval(i, d)) { _coopFanSkipped++; continue; }   // newer samples replace this one before it goes
                q.Fwd[id] = (s.Ver, now);
                if (w == null) { ms = new MemoryStream(256); w = new BinaryWriter(ms); w.Write(0); }
                w.Write((ushort)s.Pl.Length); w.Write(s.Pl); n++;
            }
            if (n == 0) continue;
            w.Flush();
            var b = ms.ToArray(); System.BitConverter.TryWriteBytes(new System.Span<byte>(b, 0, 4), n);
            CoopSend(q, CoopMsg.PresenceBatch, b);
            _coopFanBatches++; _coopFanSamples += n;
        }
    }

    void CoopClientPresenceBatch(byte[] pl)
    {
        if (pl.Length < 4) return;
        int n = System.BitConverter.ToInt32(pl, 0), pos = 4;
        for (int k = 0; k < n && pos + 2 <= pl.Length; k++)
        {
            int len = System.BitConverter.ToUInt16(pl, pos); pos += 2;
            if (pos + len > pl.Length) return;
            var one = new byte[len]; System.Buffer.BlockCopy(pl, pos, one, 0, len); pos += len;
            try { CoopApplyPresence(one); } catch (System.Exception ex) { GD.PrintErr($"[coop] presence: {ex.Message}"); }
        }
    }

    // ---------------------------------------------------------------- selection + suit (own messages, on change)
    readonly Dictionary<int, byte[]> _coopSelCache = new();          // host: last Selection payload per editor
    readonly Dictionary<int, List<string>> _coopSelIds = new();      // everyone: selected ids per remote editor
    readonly Dictionary<int, string> _coopAvatars = new();           // joined editor: suits from the player list
    string _coopSelSentSig, _coopAvatarSent; double _coopSelSentAt;

    string CoopAvatarOf(int id) => _coopHost ? (id == 0 ? _coopAvatar ?? "" : _coopPeers.FirstOrDefault(q => q.Authed && q.Id == id)?.Avatar ?? "") : _coopAvatars.GetValueOrDefault(id, "");

    void CoopSelAvatarTick(double now)
    {
        if (_coopAvatarSent != _coopAvatar)
        {
            _coopAvatarSent = _coopAvatar;
            if (_coopClient) CoopSend(_coopLink, CoopMsg.PeerInfo, Bytes(w => w.Write(_coopAvatar ?? "")));
            else if (_coopHost) CoopSendPeerList();
        }
        if (CoopViewOnly || now - _coopSelSentAt < 0.2) return;
        var sel = CoopSelectedIds(); string sig = string.Join("|", sel);
        if (sig == _coopSelSentSig) return;
        _coopSelSentSig = sig; _coopSelSentAt = now;
        var pl = Bytes(w => { w.Write(_coopPeerId); w.Write(sel.Count); foreach (var id in sel) w.Write(id); });
        if (_coopClient) CoopSend(_coopLink, CoopMsg.Selection, pl);
        else { _coopSelCache[0] = pl; foreach (var q in _coopPeers) if (q.Authed && q.Loaded && !q.Closing) CoopSend(q, CoopMsg.Selection, pl); }
    }

    void CoopHostSelectionIn(CoopPeer p, byte[] pl)
    {
        if (pl.Length < 8 || !CoopMayEdit(p)) return;   // viewers' selections are not shown to anyone
        System.BitConverter.TryWriteBytes(new System.Span<byte>(pl, 0, 4), p.Id);
        _coopSelCache[p.Id] = pl;
        CoopClientSelection(pl);
        foreach (var q in _coopPeers) if (q.Authed && q.Loaded && q != p && !q.Closing) CoopSend(q, CoopMsg.Selection, pl);
    }

    void CoopClientSelection(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        int id = r.ReadInt32(), n = r.ReadInt32();
        if (id == _coopPeerId || n < 0 || n > 4096) return;
        var ids = new List<string>(n);
        for (int k = 0; k < n; k++) ids.Add(r.ReadString());
        _coopSelIds[id] = ids;
        if (!_coopLoading) CoopShowRemoteSelection(id, ids);
    }

    void CoopHostPeerInfo(CoopPeer p, byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        string av = r.ReadString();
        if (av.Length > 0 && !CoopAvatarOk(av)) return;   // Outfit.cs: only list suits / known wearables
        if (av == p.Avatar) return;
        p.Avatar = av;
        CoopSendPeerList();
    }

    // A joined editor finished loading the map: presence batches start, it gets everyone's selection.
    void CoopHostLoaded(CoopPeer p)
    {
        double now = CoopNow;
        p.Loaded = true; p.LoadedAt = now; p.Fwd.Clear();
        _coopJoinTimes.Add(now - p.Joined); if (_coopJoinTimes.Count > 1000) _coopJoinTimes.RemoveAt(0);
        foreach (var (id, sel) in _coopSelCache) if (id != p.Id) CoopSend(p, CoopMsg.Selection, sel);
        GD.Print($"[coop] {p.Name} is in ({now - p.Joined:F1} s after connecting)");
        RefreshCoopPanel();
    }
    readonly List<double> _coopJoinTimes = new();

    // Session panel (host): download / load state of a player.
    string CoopJoinState(int id)
    {
        string ask = _coopHost && _coopAsked.Contains(id) ? "  · asks to edit" : "";
        if (!_coopHost || id == 0) return ask;
        var p = _coopPeers.FirstOrDefault(q => q.Authed && q.Id == id);
        if (p == null || p.Loaded) return ask;
        long tot = p.SnapTo - p.SnapFrom;
        return (tot > 0 && p.BytesOut < p.SnapTo ? $"  · downloading {(int)System.Math.Clamp(100.0 * (p.BytesOut - p.SnapFrom) / tot, 0, 100)}%" : "  · loading the map") + ask;
    }

    // ---------------------------------------------------------------- snapshot cache (host)
    byte[] _coopSnapFrame, _coopSnapExtra; long _coopSnapVer = -1; double _coopSnapAt; int _coopSnapReuse;

    bool CoopSnapCacheValid() => _coopSnapFrame != null && _coopSnapVer == _coopStateVer && CoopNow - _coopSnapAt < 30.0;
    void CoopSnapCacheSet(byte[] snap, byte[] extra) { _coopSnapFrame = snap; _coopSnapExtra = extra; _coopSnapVer = _coopStateVer; _coopSnapAt = CoopNow; }

    void CoopSnapEnqueue(CoopPeer p)
    {
        if (p.Closing || _coopSnapFrame == null) return;
        long ahead = -p.OutOff; foreach (var f in p.Out) ahead += f.Length;   // bytes queued before the map
        p.SnapFrom = p.BytesOut + ahead; p.SnapTo = p.SnapFrom + _coopSnapFrame.Length; p.SnapAt = CoopNow; p.Loaded = false;
        p.Out.Enqueue(_coopSnapFrame);
        if (_coopSnapExtra != null) p.Out.Enqueue(_coopSnapExtra);
        _coopSnapReuse++;
    }

    // ---------------------------------------------------------------- abuse limits (host)
    readonly Dictionary<string, (int fails, double until)> _coopAuthFails = new();
    static string CoopAddrHost(string addr) => addr ?? "";
    bool CoopAuthBlocked(string ip, double now) => _coopAuthFails.TryGetValue(CoopAddrHost(ip), out var f) && f.until > now;
    void CoopAuthFailed(string ip, double now)
    {
        string k = CoopAddrHost(ip);
        var f = _coopAuthFails.GetValueOrDefault(k);
        if (f.until <= now && f.until > 0) f = default;
        f.fails++;
        if (f.fails >= 5) { f.until = now + 30.0; f.fails = 0; CoopStatus($"Five wrong passwords from {k}: that address is ignored for 30 seconds."); }
        _coopAuthFails[k] = f;
    }

    string CoopUniqueName(string n)
    {
        n = new string((n ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (n.Length == 0) n = "Player";
        if (n.Length > 32) n = n[..32];
        string b = n; int k = 2;
        while (_coopNames.Values.Any(v => string.Equals(v, n, System.StringComparison.OrdinalIgnoreCase))) n = $"{b} ({k++})";
        return n;
    }

    // A few lines per 10 s per player (GCRA: one line per 2 s, bursts of 5).
    bool CoopChatAllowed(CoopPeer p)
    {
        double now = CoopNow, tat = System.Math.Max(p.ChatAt, now) + 2.0;
        if (tat - now > 10.0)
        {
            if (p.ChatBurst++ % 10 == 0) CoopSend(p, CoopMsg.Chat, Bytes(w => { w.Write(0); w.Write("(chat limit: a few messages per 10 seconds — that one was not sent)"); }));
            return false;
        }
        p.ChatAt = tat;
        return true;
    }

    // ---------------------------------------------------------------- reconnect (joined editor)
    (string host, int port, string name)? _coopLastJoin; string _coopLastPass; Button _coopReconnectBtn;
    void CoopReconnect()
    {
        if (CoopActive || _coopLastJoin is not (string h, int port, string name)) return;
        _coopAutoPass = _coopLastPass;   // memory only (null: the password is asked again)
        CoopJoin(h, port, name);
    }

    // ---------------------------------------------------------------- avatars: level of detail
    double _coopLodAt;
    const int CoopMaxBodies = 12, CoopMaxNames = 16;
    void CoopUpdateLod()
    {
        var cam = _cam.GlobalPosition;
        var l = _coopViz.Values.Where(v => v.Has).Select(v => (v, d: cam.DistanceTo(v.Pos))).OrderBy(x => x.d).ToList();
        for (int i = 0; i < l.Count; i++)
        {
            var (v, d) = l[i];
            v.Dist = d; v.LodBody = i < CoopMaxBodies && d < 800f; v.LodName = i < CoopMaxNames || d < 250f;
            v.NameAlpha = Mathf.Clamp(1f - (d - 200f) / 2000f, 0.45f, 1f);
        }
        foreach (var (id, ids) in _coopSelIds) if (ids.Count > 0 && !_coopLoading) CoopShowRemoteSelection(id, ids);   // boxes follow moved prefabs (≤ 2 Hz)
    }

    // ---------------------------------------------------------------- statistics
    long _coopFrameT; double _coopFrameSum, _coopFrameMax; int _coopFrameN, _coopFrameHitch;
    double _coopNetSpan0; long _coopNetOut0, _coopNetIn0; int _coopSnapBuilds; double _coopSnapMs;

    void CoopFrameStat()
    {
        long t = Stopwatch.GetTimestamp();
        if (_coopFrameT != 0)
        {
            double ms = (t - _coopFrameT) * 1000.0 / Stopwatch.Frequency;
            _coopFrameSum += ms; _coopFrameN++; if (ms > _coopFrameMax) _coopFrameMax = ms; if (ms > 50) _coopFrameHitch++;
        }
        _coopFrameT = t;
    }

}
