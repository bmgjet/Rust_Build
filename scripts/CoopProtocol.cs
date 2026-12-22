using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Co-op protocol 7 (Coop.cs has the session / transport):
//  • One map load at a time. A snapshot that reaches a joined editor while it is still loading the previous one waits
//    and loads right after: two overlapping ReloadMapAsync runs used to put both prefab sets into the same world (every
//    rock twice, the older copies at the older map's heights). The host owes the map to editors that join or ask for it
//    while its own map is loading, and queues a joined editor's map upload until its load has finished.
//  • Snapshot ids: an instance that misses the exact match (same path, 5–10 cm) takes the nearest unused id of the same
//    prefab within 8 m and is put at the host's transform, so a later edit never names an id the host doesn't have
//    (the host would build a second copy).
//  • Pings: timestamped Ping request / reply every second both ways; the host shares everyone's round trip (Pings) every
//    2 s. Shown in the Co-op panel list and after each avatar's name.
//  • Presence carries the sender's clock and goes out only when something changed (15 Hz editor, 20 Hz play mode, one
//    extra sample when movement stops, 1 s keep-alive); CoopInterp.cs plays it back ~100 ms behind.
//  • Frame cost: the periodic sweep is sliced over frames (≤ 1.5 ms each), records compare without allocating, the prefab
//    hash is order-free (no sort, no text), remote selection boxes / minimap arrows update on change only, remote stroke
//    texture uploads ≤ 5 per second. DebugCoopPerf() reports the per-section cost.
public partial class Main
{
    static double CoopNow => Time.GetTicksUsec() / 1e6;

    void CoopProtocolReset()
    {
        _coopSnapQueued = null; _coopUploadQueued = null; _coopSweep = null; _coopOrphSig = null;
        _coopRtt = -1; _coopPings.Clear(); _coopSelSig.Clear(); _coopInterp.Clear(); _coopPresLast = null;
    }

    // ---------------------------------------------------------------- one map load at a time
    byte[] _coopSnapQueued; bool _coopSnapQueueOff; int _coopSnapsQueued, _coopSnapsLoaded;
    (CoopPeer p, byte[] pl)? _coopUploadQueued;

    void CoopClientSnapshot(byte[] pl)
    {
        if (!_coopSnapQueueOff && (_coopLoading || MapLoading))
        {
            _coopSnapQueued = pl; _coopPending.Clear(); _coopSnapsQueued++;   // edits that came before it are part of it
            GD.Print("[coop] snapshot arrived while a map is loading: it loads once the current load has finished");
            return;
        }
        CoopBeginSnapshot(pl, true);
    }

    void CoopBeginSnapshot(byte[] pl, bool fresh)
    {
        try { CoopBeginSnapshotInner(pl, fresh); } catch (System.Exception e) { CoopSnapshotFailed(e); }   // CoopJoinMemory.cs: a bad / unwritable map ends the join with a message
    }
    void CoopBeginSnapshotInner(byte[] pl, bool fresh)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        string name = r.ReadString();
        using var ir = new BinaryReader(new MemoryStream(Inflate(r.ReadBytes(r.ReadInt32()))));   // protocol 8: deflated id list
        int n = ir.ReadInt32(); var ids = new List<(string, string, Vector3, Basis)>(n);
        Vector3 V() => new Vector3(ir.ReadSingle(), ir.ReadSingle(), ir.ReadSingle());
        for (int i = 0; i < n; i++) { string id = ir.ReadString(), path = ir.ReadString(); var o = V(); var bx = V(); var by = V(); var bz = V(); ids.Add((id, path, o, new Basis(bx, by, bz))); }
        int len = r.ReadInt32(); int mapAt = (int)r.BaseStream.Position; if (len < 0 || mapAt + (long)len > pl.Length) throw new System.IO.InvalidDataException("the map data is incomplete"); r.BaseStream.Position += len;   // CoopJoinMemory.cs: written from the message (no copy)
        using (var tr = new BinaryReader(new MemoryStream(Inflate(r.ReadBytes(r.ReadInt32()))))) CoopReadSnapshotItemIds(tr);
        if (fresh) _coopKeepCam = _coopReady && _cam != null ? _cam.GlobalTransform : null;   // re-sync of a running session: keep the view
        string dir = CoopDir;
        System.IO.Directory.CreateDirectory(dir);
        _coopSnapPath = System.IO.Path.Combine(dir, "session_" + System.IO.Path.GetFileNameWithoutExtension(name) + ".map");
        CoopWriteSnapMap(_coopSnapPath, pl, mapAt, len);   // CoopJoinMemory.cs
        _coopSnapIds = ids; _coopLoading = true; _coopReady = false;
        if (fresh) _coopPending.Clear();
        CoopInReset();   // CoopLoadingBar.cs: queued changes came before this map, so they are in it
        _coopEchoSeq = System.Math.Max(_coopEchoSeq, _coopSentSeq);   // whatever was still in flight is in (or went with) this map
        _coopSnapsLoaded++;
        CoopStatus("Map received — loading…"); CoopMapLoadStarts(len);   // CoopJoinMemory.cs: memory check + crash marker step
        CoopBigChangesSnapshotStarts();   // CoopBigChanges.cs: the load's own loading screen takes over
        _ = ReloadMapAsync(_coopSnapPath);   // CoopOnMapLoaded finishes the join
    }

    void CoopProtocolTick(double now)
    {
        if (_coopClient && _coopSnapQueued != null && !MapLoading) { var q = _coopSnapQueued; _coopSnapQueued = null; CoopBeginSnapshot(q, false); }
        if (_coopHost && !CoopMapLoading)
        {
            foreach (var p in _coopPeers) if (p.NeedSnap && p.Authed && !p.Closing) CoopSendSnapshot(p);
            if (_coopUploadQueued is (CoopPeer up, byte[] upl)) { _coopUploadQueued = null; if (_coopPeers.Contains(up) && !up.Closing) CoopHostMapUpload(up, upl); }
        }
        CoopPingTick();
    }

    // Snapshot ids, second pass: same prefab, nearest unused host id within 8 m (any height); the instance takes the host's
    // transform. Returns how many were matched this way.
    int CoopMatchLoose(bool[] used)
    {
        if (_coopSnapIds == null) return 0;
        var free = new Dictionary<string, List<int>>();
        for (int k = 0; k < _coopSnapIds.Count; k++) if (!used[k]) { var p = _coopSnapIds[k].path; if (!free.TryGetValue(p, out var l)) free[p] = l = new List<int>(); l.Add(k); }
        if (free.Count == 0) return 0;
        int moved = 0;
        foreach (var ins in instances)
        {
            if (!CoopLive(ins) || ins.NetId == null || !ins.NetId.StartsWith(_coopPeerId + ":u")) continue;
            if (!free.TryGetValue((InstPath(ins) ?? "").ToLowerInvariant(), out var l) || l.Count == 0) continue;
            var o = ins.Node.GlobalTransform.Origin; int best = -1; float bd = 64f;
            foreach (int k in l)
            {
                var e = _coopSnapIds[k].pos;
                float d = new Vector2(e.X - o.X, e.Z - o.Z).LengthSquared() + (e.Y - o.Y) * (e.Y - o.Y) * 0.01f;
                if (d < bd) { bd = d; best = k; }
            }
            if (best < 0) continue;
            l.Remove(best); used[best] = true;
            var snap = _coopSnapIds[best];
            ins.NetId = snap.id;
            var xf = new Transform3D(snap.b, snap.pos);
            if (!ins.Node.GlobalTransform.IsEqualApprox(xf)) { ins.Node.GlobalTransform = xf; ins.Modified = true; }
            moved++;
        }
        if (moved > 0) GD.Print($"[coop] snapshot ids: {moved} instance(s) matched loosely (moved to the host's transform)");
        return moved;
    }

    // ---------------------------------------------------------------- pings
    double _coopRtt = -1, _coopNextPing, _coopNextPingTable; int _coopPingVer;
    readonly Dictionary<int, double> _coopPings = new();   // peer → round trip to the host (s)
    static double CoopEma(double old, double x) => old < 0 ? x : old * 0.7 + x * 0.3;
    static byte[] CoopPingBytes(byte kind, double t) { var b = new byte[9]; b[0] = kind; System.BitConverter.TryWriteBytes(new System.Span<byte>(b, 1, 8), t); return b; }

    // Ping payload: empty = keep-alive; [1][sender time] = request (answered with [2][same time]); [2][time] = reply.
    void CoopOnPing(CoopPeer p, byte[] pl)
    {
        if (pl == null || pl.Length < 9) return;
        double t = System.BitConverter.ToDouble(pl, 1);
        if (pl[0] == 1) { CoopSend(p, CoopMsg.Ping, CoopPingBytes(2, t)); return; }
        if (pl[0] != 2) return;
        double rtt = CoopNow - t;
        if (rtt < 0 || rtt > 120) return;
        if (_coopClient) _coopRtt = CoopEma(_coopRtt, rtt);
        else { p.Rtt = CoopEma(p.Rtt, rtt); _coopPings[p.Id] = p.Rtt; }
    }

    void CoopPingTick()
    {
        double now = CoopNow;
        if (now >= _coopNextPing)
        {
            _coopNextPing = now + 1.0;
            if (_coopClient) { if (_coopLink != null) CoopSend(_coopLink, CoopMsg.Ping, CoopPingBytes(1, now)); }
            else foreach (var q in _coopPeers) if (q.Authed && !q.Closing) CoopSend(q, CoopMsg.Ping, CoopPingBytes(1, now));
        }
        if (_coopHost && now >= _coopNextPingTable)
        {
            _coopNextPingTable = now + 2.0;
            var live = _coopPeers.Where(q => q.Authed && !q.Closing && q.Rtt >= 0).ToList();
            if (live.Count == 0) return;
            CoopBroadcast(CoopMsg.Pings, Bytes(w => { w.Write(live.Count); foreach (var q in live) { w.Write(q.Id); w.Write((float)q.Rtt); } }));
            CoopPingsChanged();
        }
    }

    void CoopClientPings(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        int n = r.ReadInt32(); if (n < 0 || n > 1024) return;
        _coopPings.Clear();
        for (int i = 0; i < n; i++) { int id = r.ReadInt32(); _coopPings[id] = r.ReadSingle(); }
        CoopPingsChanged();
    }

    void CoopPingsChanged()
    {
        if (_coopClient && _coopRtt >= 0) _coopPings[_coopPeerId] = _coopRtt;
        _coopPingVer++;
        foreach (var v in _coopViz.Values) v.NameAt = 0;
        if (_coopPanel != null && _coopPanel.Visible) RefreshCoopPanel();
    }

    // Round trip of an editor to the host (a joined editor's own and the host's entry: its measured link).
    double CoopPingOf(int id) => _coopClient && (id == 0 || id == _coopPeerId) ? _coopRtt : _coopPings.TryGetValue(id, out var r) ? r : -1;
    string CoopPingSuffix(int id)
    {
        if (!CoopActive) return "";
        if (id == 0 && _coopHost) return "  · host";
        double r = CoopPingOf(id);
        return r < 0 ? "" : $"  · {r * 1000:0} ms";
    }

    // ---------------------------------------------------------------- presence: only on change
    byte[] _coopPresLast; bool _coopPresMoving; double _coopPresLastSent; int _coopPresSent, _coopPresSkipped;

    void CoopPresenceSend(double now)
    {
        CoopSelAvatarTick(now);   // CoopScale.cs: selection / suit changes go out as their own messages
        var pl = CoopPresencePayload();   // [peer][sender time][…]: compared from byte 12
        bool same = _coopPresLast != null && pl.Length == _coopPresLast.Length && pl.AsSpan(12).SequenceEqual(_coopPresLast.AsSpan(12));
        if (same && !_coopPresMoving && now - _coopPresLastSent < 1.0) { _coopPresSkipped++; return; }
        _coopPresMoving = !same;   // after a change one identical sample follows: the receiver sees the stop (no overshoot)
        _coopPresLast = pl; _coopPresLastSent = now; _coopPresSent++;
        CoopBroadcastPresence(pl);
    }

    // ---------------------------------------------------------------- local changes: periodic sweep, sliced
    sealed class CoopSweepState { public int Next, Phase; public readonly HashSet<string> Seen = new(); public readonly List<(string id, CoopPrefRec r)> Up = new(); }
    CoopSweepState _coopSweep; string _coopOrphSig; int _coopSweeps;

    // One slice of the light sweep for changes that bypassed undo; true when the sweep is complete.
    bool CoopSweepStep()
    {
        if (!CoopActive || !_coopReady || _coopLoading || _world == null || CoopMapLoading || _coopAwaitSnap) { _coopSweep = null; return true; }
        if (_coopSweep == null)
        {
            string meta = CoopMetaSig();
            if (meta != _coopMetaSig) { CoopStructuralChange(meta); return true; }
            _coopSweep = new CoopSweepState();
        }
        var st = _coopSweep;
        if (st.Phase == 0)
        {
            long t0 = Stopwatch.GetTimestamp(), budget = Stopwatch.Frequency * 15 / 10000;   // 1.5 ms
            while (st.Next < instances.Count)
            {
                var ins = instances[st.Next++];
                if (!CoopLive(ins)) continue;
                string id = NetIdOf(ins); st.Seen.Add(id); _coopById[id] = ins;
                if (!_coopPrefShadow.TryGetValue(id, out var s) || !CoopRecUnchanged(ins, s)) { var rec = CoopRecOf(ins); st.Up.Add((id, rec)); _coopPrefShadow[id] = rec; }
                if ((st.Next & 31) == 0 && Stopwatch.GetTimestamp() - t0 > budget) return false;
            }
            // removed: in the shadow, not seen and not live (an instance the list shifted past is never reported gone)
            var rm = new List<string>();
            foreach (var id in _coopPrefShadow.Keys) if (!st.Seen.Contains(id) && !(_coopById.TryGetValue(id, out var i) && CoopLive(i))) rm.Add(id);
            foreach (var id in rm) _coopPrefShadow.Remove(id);
            if (st.Up.Count > 0 || rm.Count > 0) CoopBroadcastEdit(CoopMsg.Prefabs, CoopEncodePrefabs(st.Up, rm, false));
            st.Phase = 1;
            return false;
        }
        if (st.Phase <= CoopItemKinds.Length) { CoopScanItems(CoopItemKinds[st.Phase - 1]); st.Phase++; return false; }   // one kind per frame
        CoopScanCustomTopo();
        string osig = $"{_world.prefabs.Count}|{deletedMapIndices.Count}|{instances.Count}";
        if (osig != _coopOrphSig || ++_coopSweeps % 10 == 0)
        {
            _coopOrphSig = osig;
            var eb = CoopEntityBytes("orph"); var eh = Sha(eb);
            if (!eh.AsSpan().SequenceEqual(_coopHash.GetValueOrDefault("e:orph") ?? System.Array.Empty<byte>()))
            {
                _coopHash["e:orph"] = eh;
                CoopBroadcastEdit(CoopMsg.Entity, Bytes(w => { w.Write("orph"); var z = Deflate(eb); w.Write(z.Length); w.Write(z); }));
            }
        }
        _coopSweep = null;
        return true;
    }

    // CoopRecOf(ins).Same(s) without building the record.
    bool CoopRecUnchanged(Inst ins, CoopPrefRec s)
    {
        if (!s.Xf.IsEqualApprox(ins.Node.GlobalTransform)) return false;
        if (s.Flags != (byte)((_selHidden.Contains(ins) ? 1 : 0) | (_selLocked.Contains(ins) ? 2 : 0))) return false;
        if (s.Grade != (IsBlockInst(ins) ? BlockGrade(ins) : -1)) return false;
        if (s.Group != CoopGroupKey(ins.GroupId)) return false;
        if (s.Path != (InstPath(ins) ?? "")) return false;
        return s.Cat == CoopCatOf(ins);
    }

    // Order-free prefab state hash: sum of per-record hashes (id, path, category, grade, group, flags, transform in mm) over
    // the shadow records — the live prefabs as last scanned / applied (a sync check scans first). Records never change once
    // made, so each one's hash is computed once.
    ulong CoopPrefabsHash(out int count)
    {
        ulong sum = 0; count = 0;
        MemoryStream ms = null; BinaryWriter w = null;
        foreach (var (id, r) in _coopPrefShadow)
        {
            count++;
            if (!ReferenceEquals(r.HId, id))
            {
                if (ms == null) { ms = new MemoryStream(256); w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true); }
                ms.SetLength(0);
                w.Write(id); w.Write((r.Path ?? "").ToLowerInvariant()); w.Write(r.Cat ?? ""); w.Write(r.Grade); w.Write(r.Group ?? ""); w.Write(r.Flags);
                var xf = r.Xf;
                foreach (var v in new[] { xf.Basis.X, xf.Basis.Y, xf.Basis.Z, xf.Origin }) { w.Write((int)System.MathF.Round(v.X * 1000f)); w.Write((int)System.MathF.Round(v.Y * 1000f)); w.Write((int)System.MathF.Round(v.Z * 1000f)); }
                w.Flush();
                r.H = CoopHash64(new System.ReadOnlySpan<byte>(ms.GetBuffer(), 0, (int)ms.Length)); r.HId = id;
            }
            sum += (r.H ^ (r.H >> 31)) * 0x9E3779B97F4A7C15UL;
        }
        w?.Dispose(); ms?.Dispose();
        return sum;
    }

    // Terrain layer hashes, recomputed only after the layer's shadow changed (sent / received / re-initialised).
    readonly Dictionary<string, (int len, ulong h)> _coopLayerHashes = new();
    void CoopLayerTouched(string key) => _coopLayerHashes.Remove(key);
    ulong CoopLayerHash(string key, LayerSpan get)
    {
        var span = get();
        if (_coopLayerHashes.TryGetValue(key, out var c) && c.len == span.Length) return c.h;
        ulong h = CoopHash64(span);
        _coopLayerHashes[key] = (span.Length, h);
        return h;
    }

    // ---------------------------------------------------------------- remote selections / terrain refresh throttles
    readonly Dictionary<int, (string sig, double at)> _coopSelSig = new();
    bool CoopSelChanged(int peer, List<string> ids)
    {
        string sig = ids.Count == 0 ? "" : string.Join("|", ids);
        double now = CoopNow;
        if (_coopSelSig.TryGetValue(peer, out var o) && o.sig == sig && (sig.Length == 0 || now < o.at)) return false;
        _coopSelSig[peer] = (sig, now + 0.5);   // same list: boxes follow moved prefabs twice a second
        return true;
    }
    Dictionary<string, Inst> CoopNetIndex()
    {
        var d = new Dictionary<string, Inst>();
        foreach (var i in instances) if (i.NetId != null && InstAlive(i)) d.TryAdd(i.NetId, i);
        return d;
    }

    double _coopNextTexFlush;
    bool CoopTexFlushDue()
    {
        double now = CoopNow;
        if (now < _coopNextTexFlush) return false;
        _coopNextTexFlush = now + 0.2;
        return true;
    }

    // ---------------------------------------------------------------- frame cost
    static readonly string[] CoopPerfNames = { "network in", "local changes", "sync check", "presence out", "terrain refresh", "avatars+tools" };
    readonly double[] _coopPerfCur = new double[6], _coopPerfSum = new double[6], _coopPerfMax = new double[6];
    int _coopPerfFrames; double _coopPerfTotSum, _coopPerfTotMax;
    long CoopPerfStart() => Stopwatch.GetTimestamp();
    void CoopPerfLap(int k, ref long t) { long n = Stopwatch.GetTimestamp(); _coopPerfCur[k] += (n - t) * 1000.0 / Stopwatch.Frequency; t = n; }
    void CoopPerfEnd()
    {
        double tot = 0;
        for (int k = 0; k < 6; k++) { double c = _coopPerfCur[k]; _coopPerfSum[k] += c; if (c > _coopPerfMax[k]) _coopPerfMax[k] = c; tot += c; _coopPerfCur[k] = 0; }
        _coopPerfFrames++; _coopPerfTotSum += tot; if (tot > _coopPerfTotMax) _coopPerfTotMax = tot;
    }

    // ---------------------------------------------------------------- Server Spawns: finished
    int _spDoneNotices;
    void SpFinishedNotice()
    {
        int n = _spInst?.Length ?? 0;
        string t = $"Server Spawns finished: {n:N0} spawns ready.";
        Notify(t, LogNotice, new Color(0.55f, 0.92f, 0.55f));   // Console.cs pop-up notice + console log
        _spDoneNotices++;
    }





    async Task StreamPaintAsync(float x, float z, float dx, float seconds, int layer, float r)
    {
        _paintLayerType = 0; _paintLayer = layer; _paintRadius = r; _paintOpacity = 1f; _paintTool = 0; _paintReplace = false; _paintTouchedType = 0; _paintTouched = new(); _strokeK = 1f;
        _painting = true;
        double t0 = Time.GetTicksMsec() / 1000.0;
        while (true)
        {
            float f = (float)System.Math.Min(1.0, (Time.GetTicksMsec() / 1000.0 - t0) / System.Math.Max(0.01, seconds));
            PaintAt(x + dx * f, z);
            FlushLivePaint(false);
            if (f >= 1f) break;
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        _painting = false;
        FlushLivePaint(true);
        CommitPaint();
    }
}
