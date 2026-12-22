extern alias wg;
using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using WGen = wg::RustWorldGen;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using NVec3 = System.Numerics.Vector3;
using NQuat = System.Numerics.Quaternion;

namespace RustBuild;

// Co-op world state (batch 13): the host's Server Spawns are the session's. When the host generates them (itself, or for an
// editor who pressed Generate — host setting), every editor gets the host's exact list (prefab, category, position,
// rotation, scale; one deflated, cached message, column-packed) instead of rolling its own, so trees, ore nodes, loot,
// collectables, animals and vehicles stand in the same places for everyone. Play-mode changes are synced through the
// host: chopping (damage), felled trees (falling away from the player who felled them), mined-out nodes, broken barrels
// (gibs + the same loot bag), crates opened (the host rolls the contents, everybody sees the same items) and looted,
// picked-up collectables, hunted animals, placed barrels / crates of the map; the host respawns gone spawns after a set
// time (0 = never). Joined editors' local changes are found by diffing the play-mode tables at 10 Hz and sent as small
// action batches; the host answers with event batches. Late joiners get the spawn list + the current state once their map
// has loaded. In a session the state survives leaving play mode (it is the session's, not this editor's).
public partial class Main
{
    const byte WsSet = 1, WsClear = 2, WsGenReq = 3, WsFull = 4, WsAct = 5, WsEvents = 6, WsSettings = 7, WsRefused = 8;
    const byte WrHp = 1, WrGone = 2, WrLoot = 3, WrTake = 4, WrRespawn = 5, WrInst = 10;   // + WrInst: the same for placed map containers (net id)
    int _spawnWho = 1, _spawnWhoHost = 1; float _wsRespawnMin = 10f, _wsRespawnHost = 10f;
    int _wsVer; object _wsInstRef; byte[] _wsSetFrame; double _wsNextScan; Node3D _wsPlaySeen;
    sealed class WsLoot { public string Title = "", Source = ""; public List<(string name, int amount)> Items = new(); public double EmptyAt = -1; }
    readonly Dictionary<int, double> _wsGone = new();          // spawn → when it went (host clock; 0 on joined editors)
    readonly Dictionary<int, float> _wsHp = new();
    readonly Dictionary<int, WsLoot> _wsLoot = new();
    readonly Dictionary<string, double> _wsInstGone = new();
    readonly Dictionary<string, float> _wsInstHp = new();
    readonly Dictionary<string, WsLoot> _wsInstLoot = new();
    readonly HashSet<int> _wsAsked = new(); readonly HashSet<string> _wsInstAsked = new();
    readonly List<byte[]> _wsPending = new(); bool _wsSetPending;
    MemoryStream _wsBuf; BinaryWriter _wsW; int _wsN;
    long _wsBytesOut, _wsMsgsOut, _wsActsIn, _wsActsOut, _wsEvsIn; int _wsSetBytes, _wsSetRaw;
    readonly List<(HBoxContainer row, OptionButton opt, SpinBox resp, Label info)> _wsRows = new();

    bool WsSpawnsLive => _wsVer != 0 && _spInst != null && ReferenceEquals(_spInst, _wsInstRef);
    static double WsRespawnAt(double now) => Math.Max(now, 1e-3);   // gone time; the respawn delay is the host's current setting
    bool WsDue(double at, double now) => at > 0 && _wsRespawnMin > 0f && now >= at + _wsRespawnMin * 60.0;

    // Records of the next batch (host: events to everyone, joined editor: actions to the host).
    BinaryWriter WsRec(byte type) { if (_wsW == null) { _wsBuf = new MemoryStream(); _wsW = new BinaryWriter(_wsBuf, System.Text.Encoding.UTF8, true); _wsN = 0; } _wsN++; _wsW.Write(type); return _wsW; }
    static void WsWItems(BinaryWriter w, WsLoot l) { w.Write(l.Title ?? ""); w.Write(l.Source ?? ""); w.Write(l.Items.Count); foreach (var (n, a) in l.Items) { w.Write(n); w.Write(a); } }
    static WsLoot WsRItems(BinaryReader r) { var l = new WsLoot { Title = r.ReadString(), Source = r.ReadString() }; int n = r.ReadInt32(); for (int i = 0; i < n; i++) l.Items.Add((r.ReadString(), r.ReadInt32())); return l; }
    static bool WsSame(List<(string name, int amount)> a, List<(string name, int amount)> b) => a.Count == b.Count && a.SequenceEqual(b);

    void WsFlush()
    {
        if (_wsW == null || _wsN == 0) return;
        _wsW.Flush();
        var body = _wsBuf.ToArray(); int n = _wsN;
        _wsW.Dispose(); _wsW = null; _wsBuf = null; _wsN = 0;
        var pl = Bytes(w => { w.Write(_coopHost ? WsEvents : WsAct); w.Write(_wsVer); w.Write(n); w.Write(body); });
        if (_coopHost) CsSendAll(CoopMsg.WorldSync, pl);
        else { CoopSend(_coopLink, CoopMsg.WorldSync, pl); _wsActsOut += n; }
    }

    // ---------------------------------------------------------------- host
    void WsHostTick(double now)
    {
        if (!ReferenceEquals(_spInst, _wsInstRef))
        {
            if (_spInst != null && _spLastRun != null && _spLastRun.Spawned.Count == _spInst.Length)
            {
                _wsInstRef = _spInst; _wsVer = Random.Shared.Next(1, int.MaxValue);
                WsResetSpawnTables();
                _wsSetFrame = Frame(CoopMsg.WorldSync, WsBuildSet());
                foreach (var p in _coopPeers) if (p.Authed && p.Loaded && !p.Closing) { p.Out.Enqueue(_wsSetFrame); _wsBytesOut += _wsSetFrame.Length; _wsMsgsOut++; }
                CsSendAll(CoopMsg.WorldSync, WsFullMsg());
                GD.Print($"[coopworld] host spawns #{_wsVer}: {_spInst.Length} spawns, {_spPrefabs.Length} prefabs → {_wsSetBytes / 1024.0:F0} KB ({_wsSetRaw / 1024.0:F0} KB raw) for each editor");
            }
            else if (_spInst == null && !_spBusy && !_spQueued && _wsInstRef != null)
            {
                int old = _wsVer;
                _wsInstRef = null; _wsVer = 0; _wsSetFrame = null; WsResetSpawnTables();
                CsSendAll(CoopMsg.WorldSync, Bytes(w => { w.Write(WsClear); w.Write(old); }));
                GD.Print("[coopworld] host cleared its spawns");
            }
        }
        WsPlayEdge();
        if (now < _wsNextScan) return;
        _wsNextScan = now + 0.1;
        WsScanLocal(true, now);
        // respawns
        List<int> due = null; List<string> dueI = null;
        foreach (var (i, at) in _wsGone) if (WsDue(at, now)) (due ??= new()).Add(i);
        foreach (var (i, l) in _wsLoot) if (l.EmptyAt > 0 && _wsRespawnMin > 0 && now >= l.EmptyAt + _wsRespawnMin * 60.0 && !_wsGone.ContainsKey(i)) (due ??= new()).Add(i);
        foreach (var (id, at) in _wsInstGone) if (WsDue(at, now)) (dueI ??= new()).Add(id);
        foreach (var (id, l) in _wsInstLoot) if (l.EmptyAt > 0 && _wsRespawnMin > 0 && now >= l.EmptyAt + _wsRespawnMin * 60.0 && !_wsInstGone.ContainsKey(id)) (dueI ??= new()).Add(id);
        if (due != null) foreach (int i in due.Distinct()) { WsApplyRespawn(i); WsRec(WrRespawn).Write(i); }
        if (dueI != null) foreach (var id in dueI.Distinct()) { WsApplyInstRespawn(id); WsRec(WrInst + WrRespawn).Write(id); }
        if (due != null || dueI != null) GD.Print($"[coopworld] respawned {due?.Count ?? 0} spawn(s), {dueI?.Count ?? 0} map container(s)");
        WsFlush();
    }

    void WsResetSpawnTables() { _wsGone.Clear(); _wsHp.Clear(); _wsLoot.Clear(); _wsAsked.Clear(); }

    // Spawn list in the host's generator output (Unity space, exact floats): columns deflate far better than records.
    byte[] WsBuildSet()
    {
        var r = _spLastRun; int n = r.Spawned.Count;
        var raw = Bytes(w =>
        {
            w.Write(r.Prefabs.Count); foreach (var p in r.Prefabs) w.Write(p);
            w.Write(n); w.Write(_spGenCats);
            for (int i = 0; i < n; i++) w.Write(_spInst[i].Cat);
            for (int i = 0; i < n; i++) w.Write((ushort)r.Spawned[i].Prefab);
            var flags = new byte[n];
            for (int i = 0; i < n; i++) { var e = r.Spawned[i]; flags[i] = (byte)((e.Rotation.X == 0f && e.Rotation.Z == 0f ? 1 : 0) | (e.Scale.X == e.Scale.Y && e.Scale.Y == e.Scale.Z ? 2 : 0)); }
            w.Write(flags);
            for (int i = 0; i < n; i++) w.Write(r.Spawned[i].Position.X);
            for (int i = 0; i < n; i++) w.Write(r.Spawned[i].Position.Y);
            for (int i = 0; i < n; i++) w.Write(r.Spawned[i].Position.Z);
            for (int i = 0; i < n; i++) { var q = r.Spawned[i].Rotation; if ((flags[i] & 1) != 0) { w.Write(q.Y); w.Write(q.W); } else { w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W); } }
            for (int i = 0; i < n; i++) { var s = r.Spawned[i].Scale; w.Write(s.X); if ((flags[i] & 2) == 0) { w.Write(s.Y); w.Write(s.Z); } }
        });
        byte[] z;
        using (var ms = new MemoryStream()) { using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, true)) ds.Write(raw, 0, raw.Length); z = ms.ToArray(); }
        _wsSetRaw = raw.Length; _wsSetBytes = z.Length;
        return Bytes(w => { w.Write(WsSet); w.Write(_wsVer); w.Write(z.Length); w.Write(z); });
    }

    byte[] WsFullMsg() => Bytes(w =>
    {
        w.Write(WsFull); w.Write(_wsVer);
        var body = Deflate(Bytes(b =>
        {
            b.Write(_wsGone.Count); foreach (var i in _wsGone.Keys) b.Write(i);
            b.Write(_wsHp.Count); foreach (var (i, hp) in _wsHp) { b.Write(i); b.Write(hp); }
            b.Write(_wsLoot.Count); foreach (var (i, l) in _wsLoot) { b.Write(i); WsWItems(b, l); }
            b.Write(_wsInstGone.Count); foreach (var id in _wsInstGone.Keys) b.Write(id);
            b.Write(_wsInstHp.Count); foreach (var (id, hp) in _wsInstHp) { b.Write(id); b.Write(hp); }
            b.Write(_wsInstLoot.Count); foreach (var (id, l) in _wsInstLoot) { b.Write(id); WsWItems(b, l); }
        }));
        w.Write(body.Length); w.Write(body);
    });

    byte[] WsSettingsMsg() => Bytes(w => { w.Write(WsSettings); w.Write(_csWho); w.Write(_spawnWho); w.Write(_wsRespawnMin); });
    void WsSendSettings() { if (_coopHost) CsSendAll(CoopMsg.WorldSync, WsSettingsMsg()); }

    void WsLateJoin(CoopPeer p)
    {
        CsSendTo(p, CoopMsg.WorldSync, WsSettingsMsg());
        if (_wsSetFrame != null && WsSpawnsLive) { p.Out.Enqueue(_wsSetFrame); _wsBytesOut += _wsSetFrame.Length; _wsMsgsOut++; }
        CsSendTo(p, CoopMsg.WorldSync, WsFullMsg());
    }

    void WsHostIn(CoopPeer p, byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        byte sub = r.ReadByte();
        if (sub == WsGenReq)
        {
            bool regen = r.ReadBoolean(); int seed = r.ReadInt32(); float dens = r.ReadSingle(); int mask = r.ReadInt32();
            bool may = _spawnWho == 1 && CoopRoleOf(p.Id) != CoopRole.Viewer;
            if (regen && may && !_spBusy)
            {
                _spSeed = Math.Max(1, seed); _spDensity = Math.Clamp(dens, 0.05f, 1f);
                for (int c = 0; c < SpCats; c++) { _spCatOn[c] = (mask & (1 << c)) != 0; if (_spChecks[c] != null && GodotObject.IsInstanceValid(_spChecks[c])) _spChecks[c].SetPressedNoSignal(_spCatOn[c]); }
                if (_spSeedBox != null && GodotObject.IsInstanceValid(_spSeedBox)) _spSeedBox.SetValueNoSignal(_spSeed);
                if (_spDensSlider != null && GodotObject.IsInstanceValid(_spDensSlider)) { _spDensSlider.SetValueNoSignal(_spDensity * 100); if (_spDensLbl != null) _spDensLbl.Text = $"{_spDensity * 100:0}%"; }
                CoopNotify($"{p.Name} asked for Server Spawns (seed {_spSeed}): generating for everyone…", new Color(0.75f, 0.85f, 1f));
                _ = SpGenerateAsync();
            }
            else if (_wsSetFrame != null && WsSpawnsLive) { p.Out.Enqueue(_wsSetFrame); _wsBytesOut += _wsSetFrame.Length; CsSendTo(p, CoopMsg.WorldSync, WsFullMsg()); }
            else CsSendTo(p, CoopMsg.WorldSync, Bytes(w => { w.Write(WsRefused); w.Write(_spBusy ? "The host is generating Server Spawns right now; they show here when done." : may ? "The host has no Server Spawns yet." : "The host has no Server Spawns yet; only the host generates them in this session."); }));
            return;
        }
        if (sub != WsAct) return;
        int ver = r.ReadInt32(), n = r.ReadInt32();
        bool live = WsSpawnsLive && ver == _wsVer;
        var feet = CoopPeerFeet(p.Id); double now = CoopNow;
        _wsActsIn += n;
        for (int k = 0; k < n; k++)
        {
            byte t = r.ReadByte();
            if (t < WrInst)
            {
                int i = r.ReadInt32();
                float d = t == WrHp ? r.ReadSingle() : 0f; var from = t == WrGone ? CoopRV(r) : feet;
                if (!live || i < 0 || i >= _spInst.Length) continue;
                switch (t)
                {
                    case WrHp:
                    {
                        if (_wsGone.ContainsKey(i)) break;
                        float hp = (_wsHp.TryGetValue(i, out var h) ? h : 1f) - Math.Max(0f, d);
                        _wsHp[i] = hp; if (!_psGone.Contains(i)) _psHp[i] = hp;
                        WsRec(WrHp).Write(i); _wsW.Write(hp);
                        int kind = PsKind(i);
                        if (hp <= 0f && kind is PsTree or PsLog or PsOre or PsBarrel) WsHostGone(i, from, now);
                        break;
                    }
                    case WrGone: WsHostGone(i, from, now); break;
                    case WrLoot:
                        if (!_wsLoot.TryGetValue(i, out var kn)) { var l = PiSpawnLoot(i); kn = new WsLoot { Title = l.Title, Source = l.Source, Items = new(l.Items) }; _wsLoot[i] = kn; }
                        WsRec(WrLoot).Write(i); WsWItems(_wsW, kn);
                        break;
                    case WrTake:
                        if (_wsLoot.TryGetValue(i, out var tk) && tk.Items.Count > 0)
                        {
                            tk.Items.Clear(); tk.EmptyAt = now;
                            WsRec(WrLoot).Write(i); WsWItems(_wsW, tk);
                            if (_piLootCache.TryGetValue(("sp", i), out var hl) && hl.Items.Count > 0) { hl.Items.Clear(); if (_piLootOpen == hl) PiCloseLoot(); hl.OnEmptied?.Invoke(); }
                            else if (PsKind(i) == PsCrate && PiDestroyOnEmpty(ResolveDataGo(_spPrefabs[_spInst[i].Prefab]))) WsHostGone(i, feet, now);
                        }
                        break;
                }
            }
            else
            {
                string id = r.ReadString();
                float d = t == WrInst + WrHp ? r.ReadSingle() : 0f; var from = t == WrInst + WrGone ? CoopRV(r) : feet;
                if (!_coopById.TryGetValue(id, out var ins) || !InstAlive(ins)) continue;
                switch (t - WrInst)
                {
                    case WrHp:
                    {
                        if (_wsInstGone.ContainsKey(id)) break;
                        float hp = (_wsInstHp.TryGetValue(id, out var h) ? h : 1f) - Math.Max(0f, d);
                        _wsInstHp[id] = hp; if (_playMode) _piInstHp[ins] = hp;
                        WsRec(WrInst + WrHp).Write(id); _wsW.Write(hp);
                        if (hp <= 0f && PiIsBarrel(ins)) WsHostInstGone(id, ins, from, now);
                        break;
                    }
                    case WrGone: WsHostInstGone(id, ins, from, now); break;
                    case WrLoot:
                        if (!_wsInstLoot.TryGetValue(id, out var kn)) { var l = WsRollInstLoot(ins); kn = new WsLoot { Title = l.Title, Source = l.Source, Items = new(l.Items) }; _wsInstLoot[id] = kn; }
                        WsRec(WrInst + WrLoot).Write(id); WsWItems(_wsW, kn);
                        break;
                    case WrTake:
                        if (_wsInstLoot.TryGetValue(id, out var tk) && tk.Items.Count > 0)
                        {
                            tk.Items.Clear(); tk.EmptyAt = now;
                            WsRec(WrInst + WrLoot).Write(id); WsWItems(_wsW, tk);
                            if (_piLootCache.TryGetValue(ins, out var hl) && hl.Items.Count > 0) { hl.Items.Clear(); if (_piLootOpen == hl) PiCloseLoot(); hl.OnEmptied?.Invoke(); }
                            else if (!PiIsBarrel(ins) && PiDestroyOnEmpty(ResolveDataGo(InstPath(ins)))) WsHostInstGone(id, ins, feet, now);
                        }
                        break;
                }
            }
        }
        WsFlush();
    }

    // Loot of a placed container rolled the same way for everybody (the editor's own roll seeds by node id).
    PiLoot WsRollInstLoot(Inst ins)
    {
        if (_piLootCache.TryGetValue(ins, out var l)) return l;
        string prof = CategoryProfile(CoopCatOf(ins));
        var items = PiRollLoot(ResolveDataGo(InstPath(ins)), prof, (NetIdOf(ins) ?? "").GetHashCode() & 0x7fffffff, out var src);
        return _piLootCache[ins] = new PiLoot { Title = InstName(ins), Source = src, Items = items };
    }

    void WsHostGone(int i, Vector3 from, double now)
    {
        if (_wsGone.ContainsKey(i)) return;
        if (PsKind(i) == PsBarrel && !_wsLoot.ContainsKey(i))
        {   // the bag's contents first, so everyone drops the same items
            var l = PiSpawnLoot(i); var kn = new WsLoot { Title = l.Title, Source = l.Source, Items = new(l.Items) }; _wsLoot[i] = kn;
            WsRec(WrLoot).Write(i); WsWItems(_wsW, kn);
        }
        _wsGone[i] = WsRespawnAt(now); _wsHp.Remove(i);
        WsApplyGone(i, from);
        WsRec(WrGone).Write(i); CoopWV(_wsW, from);
    }

    void WsHostInstGone(string id, Inst ins, Vector3 from, double now)
    {
        if (_wsInstGone.ContainsKey(id)) return;
        if (PiIsBarrel(ins) && !_wsInstLoot.ContainsKey(id))
        {
            var l = WsRollInstLoot(ins); var kn = new WsLoot { Title = l.Title, Source = l.Source, Items = new(l.Items) }; _wsInstLoot[id] = kn;
            WsRec(WrInst + WrLoot).Write(id); WsWItems(_wsW, kn);
        }
        _wsInstGone[id] = WsRespawnAt(now); _wsInstHp.Remove(id);
        WsApplyInstGone(id, ins);
        WsRec(WrInst + WrGone).Write(id); CoopWV(_wsW, from);
    }

    // ---------------------------------------------------------------- both: local play-mode changes → host
    // Host: what this editor's player did becomes the session state (events). Joined editor: actions for the host, applied
    // here at once (the host's answer confirms or corrects them).
    void WsScanLocal(bool host, double now)
    {
        var me = _player?.GlobalPosition ?? _cam?.GlobalPosition ?? Vector3.Zero;
        if (WsSpawnsLive)
        {
            foreach (var (key, l) in _piLootCache)
            {
                if (key is not ValueTuple<string, int> sk || sk.Item1 != "sp") continue;
                int i = sk.Item2;
                if (!_wsLoot.TryGetValue(i, out var kn))
                {
                    if (host) { kn = new WsLoot { Title = l.Title, Source = l.Source, Items = new(l.Items) }; _wsLoot[i] = kn; WsRec(WrLoot).Write(i); WsWItems(_wsW, kn); }
                    else if (_wsAsked.Add(i)) WsRec(WrLoot).Write(i);
                }
                else if (!WsSame(l.Items, kn.Items))
                {
                    if (l.Items.Count == 0 && kn.Items.Count > 0)
                    {   // taken here
                        kn.Items.Clear(); kn.EmptyAt = now;
                        if (host) { WsRec(WrLoot).Write(i); WsWItems(_wsW, kn); } else WsRec(WrTake).Write(i);
                    }
                    else { l.Items.Clear(); l.Items.AddRange(kn.Items); if (_piLootOpen == l) PiShowLoot(l); }   // a fresh local roll: the session's contents win
                }
            }
            List<int> fix = null;
            foreach (var (i, hp) in _psHp)
            {
                if (_psGone.Contains(i)) continue;   // gone: the Gone record says it all
                float kn = _wsHp.TryGetValue(i, out var v) ? v : 1f;
                if (Math.Abs(hp - kn) < 1e-4f) continue;
                if (host) { _wsHp[i] = hp; WsRec(WrHp).Write(i); _wsW.Write(hp); }
                else if (hp < kn) { WsRec(WrHp).Write(i); _wsW.Write(kn - hp); _wsHp[i] = hp; }
                else (fix ??= new()).Add(i);
            }
            if (fix != null) foreach (int i in fix) _psHp[i] = _wsHp.TryGetValue(i, out var v) ? v : 1f;
            List<int> gone = null;
            foreach (int i in _psGone) if (!_wsGone.ContainsKey(i)) (gone ??= new()).Add(i);
            if (gone != null)
                foreach (int i in gone)
                {
                    if (host && PsKind(i) == PsBarrel && !_wsLoot.ContainsKey(i)) { var l = PiSpawnLoot(i); var kn = new WsLoot { Title = l.Title, Source = l.Source, Items = new(l.Items) }; _wsLoot[i] = kn; WsRec(WrLoot).Write(i); WsWItems(_wsW, kn); }
                    _wsGone[i] = host ? WsRespawnAt(now) : 0; _wsHp.Remove(i);
                    WsRec(WrGone).Write(i); CoopWV(_wsW, me);
                }
        }
        if (!_playMode) return;
        foreach (var (key, l) in _piLootCache)
        {
            if (key is not Inst ins || !InstAlive(ins)) continue;
            string id = NetIdOf(ins);
            if (!_wsInstLoot.TryGetValue(id, out var kn))
            {
                if (host) { var hl = WsRollInstLoot(ins); kn = new WsLoot { Title = hl.Title, Source = hl.Source, Items = new(hl.Items) }; _wsInstLoot[id] = kn; if (!WsSame(l.Items, kn.Items)) { l.Items.Clear(); l.Items.AddRange(kn.Items); } WsRec(WrInst + WrLoot).Write(id); WsWItems(_wsW, kn); }
                else if (_wsInstAsked.Add(id)) WsRec(WrInst + WrLoot).Write(id);
            }
            else if (!WsSame(l.Items, kn.Items))
            {
                if (l.Items.Count == 0 && kn.Items.Count > 0) { kn.Items.Clear(); kn.EmptyAt = now; if (host) { WsRec(WrInst + WrLoot).Write(id); WsWItems(_wsW, kn); } else WsRec(WrInst + WrTake).Write(id); }
                else { l.Items.Clear(); l.Items.AddRange(kn.Items); if (_piLootOpen == l) PiShowLoot(l); }
            }
        }
        List<Inst> ifix = null;
        foreach (var (ins, hp) in _piInstHp)
        {
            if (!InstAlive(ins)) continue;
            string id = NetIdOf(ins);
            float kn = _wsInstHp.TryGetValue(id, out var v) ? v : 1f;
            if (Math.Abs(hp - kn) < 1e-4f) continue;
            if (host) { _wsInstHp[id] = hp; WsRec(WrInst + WrHp).Write(id); _wsW.Write(hp); }
            else if (hp < kn) { WsRec(WrInst + WrHp).Write(id); _wsW.Write(kn - hp); _wsInstHp[id] = hp; }
            else (ifix ??= new()).Add(ins);
        }
        if (ifix != null) foreach (var ins in ifix) _piInstHp[ins] = _wsInstHp.TryGetValue(NetIdOf(ins), out var v) ? v : 1f;
        foreach (var ins in _piHiddenInsts)
        {
            if (!InstAlive(ins)) continue;
            string id = NetIdOf(ins);
            if (_wsInstGone.ContainsKey(id)) continue;
            if (host && PiIsBarrel(ins) && !_wsInstLoot.ContainsKey(id)) { var l = WsRollInstLoot(ins); var kn = new WsLoot { Title = l.Title, Source = l.Source, Items = new(l.Items) }; _wsInstLoot[id] = kn; WsRec(WrInst + WrLoot).Write(id); WsWItems(_wsW, kn); }
            _wsInstGone[id] = host ? WsRespawnAt(now) : 0; _wsInstHp.Remove(id);
            WsRec(WrInst + WrGone).Write(id); CoopWV(_wsW, me);
        }
    }

    // ---------------------------------------------------------------- applying the session's changes here
    PiLoot WsLootObj(int i)
    {
        if (_piLootCache.TryGetValue(("sp", i), out var l)) return l;
        if (!_wsLoot.TryGetValue(i, out var kn)) return null;
        return _piLootCache[("sp", i)] = new PiLoot { Title = kn.Title.Length > 0 ? kn.Title : PsName(i), Source = kn.Source, Items = new(kn.Items) };
    }
    PiLoot WsInstLootObj(Inst ins, string id)
    {
        if (_piLootCache.TryGetValue(ins, out var l)) return l;
        if (!_wsInstLoot.TryGetValue(id, out var kn)) return null;
        return _piLootCache[ins] = new PiLoot { Title = kn.Title, Source = kn.Source, Items = new(kn.Items) };
    }

    // A spawn gone for everybody: the effect the player who did it saw (tree falls away from them, gibs + loot bag, chips).
    void WsApplyGone(int i, Vector3 from)
    {
        if (_spInst == null || i < 0 || i >= _spInst.Length || _psGone.Contains(i)) return;
        int kind = PsKind(i); var xf = _spInst[i].Xf;
        bool play = _playMode && _playRoot != null;
        if (kind == PsTree && play) PsFell(i, from); else PsRemove(i);
        if (!play) return;
        switch (kind)
        {
            case PsLog: PsChips(xf.Origin + Vector3.Up * 0.4f, new Color(0.45f, 0.33f, 0.2f), 10); break;
            case PsOre: PsChips(xf.Origin + Vector3.Up * 0.6f, new Color(0.5f, 0.5f, 0.5f), 14); break;
            case PsAnimal: PsChips(xf.Origin + Vector3.Up * 0.5f, new Color(0.55f, 0.07f, 0.05f), 12); break;
            case PsBarrel:
                PsGibs(xf, "assets/bundled/prefabs/fx/entities/loot_barrel/gib.prefab", new Color(0.25f, 0.33f, 0.45f));
                var l = WsLootObj(i); if (l != null && l.Items.Count > 0 && !_piDrops.Any(d => d.Loot == l)) PiDropLoot(xf.Origin, l);
                break;
        }
    }

    void WsApplyInstGone(string id, Inst ins)
    {
        if (!_playMode || _playRoot == null || !InstAlive(ins) || _piHiddenInsts.Contains(ins)) return;
        var xf = ins.Node.GlobalTransform;
        PiHideInst(ins);
        if (PiIsBarrel(ins))
        {
            PsGibs(xf, "assets/bundled/prefabs/fx/entities/loot_barrel/gib.prefab", new Color(0.25f, 0.33f, 0.45f));
            var l = WsInstLootObj(ins, id); if (l != null && l.Items.Count > 0 && !_piDrops.Any(d => d.Loot == l)) PiDropLoot(xf.Origin, l);
        }
    }

    void WsDropLootObj(PiLoot l)
    {
        if (l == null) return;
        var d = _piDrops.FirstOrDefault(x => x.Loot == l);
        if (d != null) { if (GodotObject.IsInstanceValid(d.Node)) d.Node.QueueFree(); _piDrops.Remove(d); }
        if (_piLootOpen == l) PiCloseLoot();
    }

    void WsApplyRespawn(int i)
    {
        _wsGone.Remove(i); _wsHp.Remove(i); _wsLoot.Remove(i); _wsAsked.Remove(i);
        if (_spInst == null || i < 0 || i >= _spInst.Length) return;
        if (_piLootCache.Remove(("sp", i), out var l)) WsDropLootObj(l);
        _psHp.Remove(i);
        if (_psGone.Remove(i)) { SpInvalidateInst(i); _psBodyAt = new Vector3(float.NaN, 0, 0); }
    }

    void WsApplyInstRespawn(string id)
    {
        _wsInstGone.Remove(id); _wsInstHp.Remove(id); _wsInstLoot.Remove(id); _wsInstAsked.Remove(id);
        if (!_coopById.TryGetValue(id, out var ins) || !InstAlive(ins)) return;
        if (_piLootCache.Remove(ins, out var l)) WsDropLootObj(l);
        _piInstHp.Remove(ins);
        if (_piHiddenInsts.Remove(ins)) { ins.Node.Visible = true; _blockedHosts.Remove(ins.Node); PlayEnforceBlockers(); }
    }

    void WsApplyLoot(int i, WsLoot kn)
    {
        _wsLoot[i] = kn; _wsAsked.Remove(i);
        if (_piLootCache.TryGetValue(("sp", i), out var l)) WsLootInto(l, kn);
        else if (_playMode && WsSpawnsLive && i >= 0 && i < _spInst.Length) WsLootObj(i);   // opened later here: the session's contents straight away
    }
    void WsApplyInstLoot(string id, WsLoot kn)
    {
        _wsInstLoot[id] = kn; _wsInstAsked.Remove(id);
        if (!_coopById.TryGetValue(id, out var ins) || !InstAlive(ins)) return;
        if (_piLootCache.TryGetValue(ins, out var l)) WsLootInto(l, kn);
        else if (_playMode) WsInstLootObj(ins, id);
    }
    // Contents from the host into this editor's container / bag; emptied by someone else: the bag goes, the window closes.
    void WsLootInto(PiLoot l, WsLoot kn)
    {
        if (WsSame(l.Items, kn.Items)) return;
        bool had = l.Items.Count > 0;
        l.Items.Clear(); l.Items.AddRange(kn.Items);
        if (l.Items.Count == 0 && had) { if (_piLootOpen == l) PiCloseLoot(); if (_piDrops.Any(d => d.Loot == l)) l.OnEmptied?.Invoke(); }
        else if (_piLootOpen == l) PiShowLoot(l);
    }

    // PsExit hook: leaving play mode brings every spawn back — except, in a session, what is gone for everybody.
    void CoopWorldReapply()
    {
        if (!CoopActive || !WsSpawnsLive) return;
        foreach (var i in _wsGone.Keys) if (i >= 0 && i < _spInst.Length && _psGone.Add(i)) SpInvalidateInst(i);
        foreach (var (i, hp) in _wsHp) _psHp[i] = hp;
    }

    // Entering play mode (new play root): the session's loot, bags and broken map containers are set up again.
    void WsPlayEdge()
    {
        var root = _playMode ? _playRoot : null;
        if (ReferenceEquals(root, _wsPlaySeen)) return;
        _wsPlaySeen = root;
        if (root == null) return;
        if (WsSpawnsLive)
        {
            foreach (var i in _wsLoot.Keys.ToList()) WsLootObj(i);
            foreach (var i in _wsGone.Keys)
                if (i >= 0 && i < _spInst.Length && PsKind(i) == PsBarrel && WsLootObj(i) is { } l && l.Items.Count > 0 && !_piDrops.Any(d => d.Loot == l)) PiDropLoot(_spInst[i].Xf.Origin, l);
            foreach (var (i, hp) in _wsHp) if (!_psGone.Contains(i)) _psHp[i] = hp;
        }
        foreach (var id in _wsInstLoot.Keys.ToList()) if (_coopById.TryGetValue(id, out var ins) && InstAlive(ins)) WsInstLootObj(ins, id);
        foreach (var (id, hp) in _wsInstHp) if (_coopById.TryGetValue(id, out var ins) && InstAlive(ins)) _piInstHp[ins] = hp;
        foreach (var id in _wsInstGone.Keys.ToList()) if (_coopById.TryGetValue(id, out var ins)) WsApplyInstGone(id, ins);
    }

    // ---------------------------------------------------------------- joined editor
    void WsClientTick(double now)
    {
        if (_wsSetPending && !SpMapBusy && !_coopLoading)
        {
            var q = _wsPending.ToList(); _wsPending.Clear(); _wsSetPending = false;
            foreach (var pl in q) WsClientIn(pl);
        }
        WsPlayEdge();
        if (now < _wsNextScan) return;
        _wsNextScan = now + 0.1;
        WsScanLocal(false, now);
        WsFlush();
    }

    void WsClientIn(byte[] pl)
    {
        if (_wsSetPending) { _wsPending.Add(pl); return; }   // the host's spawn list waits for this map load: keep the order
        using var r = new BinaryReader(new MemoryStream(pl));
        byte sub = r.ReadByte();
        switch (sub)
        {
            case WsSettings:
                _csWhoHost = r.ReadInt32(); _spawnWhoHost = r.ReadInt32(); _wsRespawnHost = r.ReadSingle();
                CsRowsRefresh(); WsRowsRefresh();
                return;
            case WsRefused: { string s = r.ReadString(); SpMsg(s); CoopNotify(s, new Color(0.75f, 0.85f, 1f)); return; }
            case WsSet:
            {
                if (SpMapBusy || _coopLoading) { _wsSetPending = true; _wsPending.Add(pl); return; }
                int ver = r.ReadInt32(), len = r.ReadInt32();
                WsAcceptSet(ver, Inflate(r.ReadBytes(len)), len);
                return;
            }
            case WsClear:
            {
                int ver = r.ReadInt32();
                if (ver != _wsVer) return;
                _wsVer = 0; _wsInstRef = null; WsResetSpawnTables();
                SpClearAll();
                CoopNotify("The host cleared the Server Spawns", new Color(0.75f, 0.85f, 1f));
                return;
            }
            case WsFull:
            {
                int ver = r.ReadInt32(), len = r.ReadInt32();
                using var b = new BinaryReader(new MemoryStream(Inflate(r.ReadBytes(len))));
                bool live = WsSpawnsLive && ver == _wsVer;
                int n = b.ReadInt32(); var gone = new List<int>(); for (int i = 0; i < n; i++) gone.Add(b.ReadInt32());
                n = b.ReadInt32(); var hps = new List<(int, float)>(); for (int i = 0; i < n; i++) hps.Add((b.ReadInt32(), b.ReadSingle()));
                n = b.ReadInt32(); var loot = new List<(int, WsLoot)>(); for (int i = 0; i < n; i++) loot.Add((b.ReadInt32(), WsRItems(b)));
                n = b.ReadInt32(); var igone = new List<string>(); for (int i = 0; i < n; i++) igone.Add(b.ReadString());
                n = b.ReadInt32(); var ihp = new List<(string, float)>(); for (int i = 0; i < n; i++) ihp.Add((b.ReadString(), b.ReadSingle()));
                n = b.ReadInt32(); var iloot = new List<(string, WsLoot)>(); for (int i = 0; i < n; i++) iloot.Add((b.ReadString(), WsRItems(b)));
                if (live)
                {
                    foreach (var (i, l) in loot) WsApplyLoot(i, l);
                    foreach (var (i, hp) in hps) { _wsHp[i] = hp; if (!_psGone.Contains(i)) _psHp[i] = hp; }
                    foreach (int i in gone) { _wsGone[i] = 0; WsApplyGone(i, _spInst != null && i >= 0 && i < _spInst.Length ? _spInst[i].Xf.Origin + Vector3.Right : Vector3.Zero); }
                }
                foreach (var (id, l) in iloot) WsApplyInstLoot(id, l);
                foreach (var (id, hp) in ihp) { _wsInstHp[id] = hp; if (_playMode && _coopById.TryGetValue(id, out var ins) && InstAlive(ins)) _piInstHp[ins] = hp; }
                foreach (var id in igone) { _wsInstGone[id] = 0; if (_coopById.TryGetValue(id, out var ins)) WsApplyInstGone(id, ins); }
                GD.Print($"[coopworld] session state: {gone.Count} gone, {hps.Count} damaged, {loot.Count} opened containers, {igone.Count + iloot.Count} map container change(s)");
                return;
            }
            case WsEvents:
            {
                int ver = r.ReadInt32(), n = r.ReadInt32();
                bool live = WsSpawnsLive && ver == _wsVer;
                _wsEvsIn += n;
                for (int k = 0; k < n; k++)
                {
                    byte t = r.ReadByte();
                    if (t < WrInst)
                    {
                        int i = r.ReadInt32();
                        switch (t)
                        {
                            case WrHp: { float hp = r.ReadSingle(); if (live) { _wsHp[i] = hp; if (!_psGone.Contains(i) && i < _spInst.Length) _psHp[i] = hp; } break; }
                            case WrGone: { var from = CoopRV(r); if (live && i >= 0 && i < _spInst.Length) { _wsGone[i] = 0; _wsHp.Remove(i); WsApplyGone(i, from); } break; }
                            case WrLoot: { var l = WsRItems(r); if (live) WsApplyLoot(i, l); break; }
                            case WrRespawn: if (live) WsApplyRespawn(i); break;
                        }
                    }
                    else
                    {
                        string id = r.ReadString();
                        switch (t - WrInst)
                        {
                            case WrHp: { float hp = r.ReadSingle(); _wsInstHp[id] = hp; if (_playMode && _coopById.TryGetValue(id, out var ins) && InstAlive(ins)) _piInstHp[ins] = hp; break; }
                            case WrGone: { CoopRV(r); _wsInstGone[id] = 0; _wsInstHp.Remove(id); if (_coopById.TryGetValue(id, out var ins)) WsApplyInstGone(id, ins); break; }
                            case WrLoot: WsApplyInstLoot(id, WsRItems(r)); break;
                            case WrRespawn: WsApplyInstRespawn(id); break;
                        }
                    }
                }
                return;
            }
        }
    }

    // The host's spawn list → this editor's Server Spawns layer (models are built here as after a local Generate).
    void WsAcceptSet(int ver, byte[] raw, int zlen)
    {
        var pops = SpPopulations(out var err);
        if (pops == null) { SpMsg("can't show the host's Server Spawns: " + err); return; }
        using var r = new BinaryReader(new MemoryStream(raw));
        var res = new WGen.SpawnRunResult();
        int np = r.ReadInt32(); for (int i = 0; i < np; i++) res.Prefabs.Add(r.ReadString());
        int n = r.ReadInt32(), mask = r.ReadInt32();
        var cats = r.ReadBytes(n);
        var pf = new ushort[n]; for (int i = 0; i < n; i++) pf[i] = r.ReadUInt16();
        var flags = r.ReadBytes(n);
        var px = new float[n]; var py = new float[n]; var pz = new float[n];
        for (int i = 0; i < n; i++) px[i] = r.ReadSingle();
        for (int i = 0; i < n; i++) py[i] = r.ReadSingle();
        for (int i = 0; i < n; i++) pz[i] = r.ReadSingle();
        var rot = new NQuat[n];
        for (int i = 0; i < n; i++) rot[i] = (flags[i] & 1) != 0 ? new NQuat(0f, r.ReadSingle(), 0f, r.ReadSingle()) : new NQuat(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        var catPop = new int[SpCats]; for (int c = 0; c < SpCats; c++) { catPop[c] = Array.IndexOf(_spPopCat, c); if (catPop[c] < 0) catPop[c] = 0; }
        for (int i = 0; i < n; i++)
        {
            float sx = r.ReadSingle(), sy = sx, sz = sx;
            if ((flags[i] & 2) == 0) { sy = r.ReadSingle(); sz = r.ReadSingle(); }
            res.Spawned.Add(new WGen.SpawnedEntity { Population = catPop[Math.Min(cats[i], (byte)(SpCats - 1))], Prefab = pf[i], Position = new NVec3(px[i], py[i], pz[i]), Rotation = rot[i], Scale = new NVec3(sx, sy, sz) });
        }
        SpFreeAll(keepUi: true);
        _spGenSecs = 0; _spLastRun = res; _spGenCats = mask;
        SpAccept(res);
        Array.Clear(_spCatCount);
        for (int i = 0; i < n; i++) { _spInst[i].Cat = cats[i]; _spCatCount[cats[i]]++; }   // the host's categories (population lists may differ)
        _wsVer = ver; _wsInstRef = _spInst; WsResetSpawnTables();
        SpMsg($"{n} spawns from the host (session's Server Spawns) — building {_spTplTotal} models…");
        SpRefreshUi();
        CoopNotify($"Server Spawns from the host: {n} spawns (the same for everyone in the session)", new Color(0.75f, 0.85f, 1f));
        GD.Print($"[coopworld] accepted host spawns #{ver}: {n} spawns, {np} prefabs, {zlen / 1024.0:F0} KB");
    }

    // SpGenerateAsync hook: in a session the host generates (an editor's Generate asks it to, host setting); viewers get the host's.
    bool CoopSpawnGenGate(out string msg)
    {
        msg = null;
        if (!CoopActive || _coopHost) return false;
        if (!_coopReady || _coopLoading) { msg = SpMsg("wait until the session's map has loaded"); return true; }
        bool may = _spawnWhoHost == 1 && !CoopViewOnly;
        int mask = 0; for (int c = 0; c < SpCats; c++) if (_spCatOn[c]) mask |= 1 << c;
        CoopSend(_coopLink, CoopMsg.WorldSync, Bytes(w => { w.Write(WsGenReq); w.Write(may); w.Write(_spSeed); w.Write(_spDensity); w.Write(mask); }));
        msg = SpMsg(may ? "asked the host to generate Server Spawns for everyone in the session…" : "getting the host's Server Spawns (only the host generates them in this session)…");
        return true;
    }

    void WsSessionEnd()
    {
        _wsVer = 0; _wsInstRef = null; _wsSetFrame = null; _wsPending.Clear(); _wsSetPending = false; _wsPlaySeen = null;
        WsResetSpawnTables(); _wsInstGone.Clear(); _wsInstHp.Clear(); _wsInstLoot.Clear(); _wsInstAsked.Clear();
        _wsW?.Dispose(); _wsW = null; _wsBuf = null; _wsN = 0;
        _spawnWhoHost = 1; _wsRespawnHost = 10f;
    }

    // ---------------------------------------------------------------- Server Spawns window: co-op row
    void CoopSpawnUiRow(VBoxContainer box)
    {
        var row = new HBoxContainer { Visible = false };
        row.AddThemeConstantOverride("separation", 6);
        row.AddChild(new Label { Text = "Co-op" });
        var opt = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Everyone in the session sees the host's Server Spawns. Who may generate them:" };
        opt.AddItem("Only I generate"); opt.AddItem("I and editors generate");
        opt.Selected = _spawnWho;
        opt.ItemSelected += i => { _spawnWho = (int)i; WsSendSettings(); };
        var lbl = new Label { Text = "Respawn" };
        var resp = new SpinBox { MinValue = 0, MaxValue = 240, Step = 1, Value = _wsRespawnMin, Suffix = "min", CustomMinimumSize = new Vector2(92, 0), TooltipText = "Gathered, broken, looted or hunted spawns come back for everyone after this time (0 = never)" };
        resp.ValueChanged += v => { _wsRespawnMin = (float)v; WsSendSettings(); };
        var info = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Modulate = new Color(0.75f, 0.85f, 1f) };
        row.AddChild(opt); row.AddChild(lbl); row.AddChild(resp); row.AddChild(info);
        box.AddChild(row);
        _wsRows.Add((row, opt, resp, info));
        WsRowsRefresh();
    }

    void WsRowsRefresh()
    {
        _wsRows.RemoveAll(x => !GodotObject.IsInstanceValid(x.row));
        foreach (var (row, opt, resp, info) in _wsRows)
        {
            row.Visible = CoopActive;
            opt.Visible = resp.Visible = _coopHost;
            if (row.GetChildCount() > 2 && row.GetChild(2) is Label l) l.Visible = _coopHost;
            if (_coopHost) { if (opt.Selected != _spawnWho) opt.Selected = _spawnWho; if (Math.Abs(resp.Value - _wsRespawnMin) > 0.01) resp.SetValueNoSignal(_wsRespawnMin); }
            info.Visible = _coopClient;
            info.Text = !_coopClient ? "" : (_spawnWhoHost == 1 && !CoopViewOnly ? "The host's spawns, the same for everyone; Generate asks the host to make new ones." : "The host's spawns, the same for everyone; only the host generates them.")
                + (_wsRespawnHost > 0 ? $" Respawn after {_wsRespawnHost:0} min." : " No respawns.");
        }
    }
}
