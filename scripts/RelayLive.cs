using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NV = System.Numerics.Vector3;

namespace RustBuild;

// Live world from the relay stream. The receiver thread decodes each packet into a small record (Decode); the main
// thread applies them (Apply, time-budgeted) to a DemoFile that only grows, so the Demo Player renderer (DemoPlayer.cs)
// draws the server live: entities as prefab models, players as avatars in their outfits. Packet bodies are the same as
// in a .dem (DemoReader.cs). Times are server time in ms since the first marker. Samples older than KeepMs are trimmed.
public sealed class RelayLive
{
    public const int KeepMs = 30000;
    public enum RK : byte { Snap, Destroy, Pos, Group, Console, Command, Effect, Flags, Rpc }
    public sealed class Rec
    {
        public RK K; public int T; public ulong Uid, Parent, Steam, Held, Mounted, Team, PFlags, MFlags, Owner, Creator, Skin, CorpseOf;
        public uint Prefab, Group, Rpc; public NV Pos, Rot; public bool HasPos, HasPlayer, HasModel; public int Grade = -1, Flags; public float Health = float.NaN;
        public string Name, CorpseName, Text, Wear; public List<(ulong uid, int item, ulong ent, ulong skin)> Belt; public byte[] Raw;
        public bool Base;   // from the save snapshot: older than anything the live stream sent
    }
    public sealed class LiveEvent { public DateTime At = DateTime.Now; public string Kind = "", Text = ""; public NV Pos; public bool HasPos; public ulong Steam; }

    public readonly DemoFile D = new();
    public Func<uint, string> Pool = _ => null;
    public readonly ConcurrentQueue<Rec> Queue = new();
    public readonly Dictionary<ulong, byte[]> Raw = new();       // last full snapshot of each entity (inspector)
    public readonly Dictionary<ulong, int> Flags = new();        // BaseEntity flags (EntityFlags messages)
    public readonly HashSet<ulong> Parents = new();              // entities something is parented to (a boat holding its blocks)
    public readonly List<LiveEvent> Events = new();               // new events since the last TakeEvents
    public readonly Queue<string> ChatLines = new(), ConsoleLines = new();
    public int NowMs; public long Applied, Dropped, BadPackets; public string FirstError;
    public readonly Dictionary<string, int> Counts = new();
    long _t0 = -1; readonly HashSet<int> _open = new(); bool _openDirty; int _lastTrim;
    readonly Dictionary<string, DateTime> _recentCmd = new();

    public void Reset()
    {
        while (Queue.TryDequeue(out _)) { }
        _t0 = -1;
    }

    // ------------------------------------------------------------------ receiver thread
    public void Decode(long ticks, byte[] p)
    {
        if (ticks == 0) { Dropped++; return; }   // nothing before the first time marker
        if (_t0 < 0) _t0 = ticks;
        int t = (int)Math.Clamp((ticks - _t0) / 10000, 0, int.MaxValue - 1);
        int mt = p[0] - 140;
        try
        {
            switch (mt)
            {
                case 5: if (p.Length > 5) { var r = Snap(p, 5, p.Length - 5); if (r != null) { r.T = t; Queue.Enqueue(r); } } break;
                case 6: if (p.Length >= 9) Queue.Enqueue(new Rec { K = RK.Destroy, T = t, Uid = BitConverter.ToUInt64(p, 1) }); break;
                case 8: case 20: if (p.Length >= 5) Queue.Enqueue(new Rec { K = RK.Group, T = t, Group = BitConverter.ToUInt32(p, 1) }); break;
                case 9: if (p.Length >= 13) Queue.Enqueue(new Rec { K = RK.Rpc, T = t, Uid = BitConverter.ToUInt64(p, 1), Rpc = BitConverter.ToUInt32(p, 9) }); break;
                case 10:
                    if (p.Length >= 1 + 32)
                        Queue.Enqueue(new Rec
                        {
                            K = RK.Pos, T = t, Uid = BitConverter.ToUInt64(p, 1),
                            Pos = new NV(BitConverter.ToSingle(p, 9), BitConverter.ToSingle(p, 13), BitConverter.ToSingle(p, 17)),
                            Rot = new NV(BitConverter.ToSingle(p, 21), BitConverter.ToSingle(p, 25), BitConverter.ToSingle(p, 29)),
                            Parent = p.Length >= 1 + 44 ? BitConverter.ToUInt64(p, 37) : 0,
                        });
                    break;
                case 11: case 12:
                    if (p.Length >= 5) { int n = (int)BitConverter.ToUInt32(p, 1); if (n >= 0 && 5 + n <= p.Length) Queue.Enqueue(new Rec { K = mt == 11 ? RK.Console : RK.Command, T = t, Text = Encoding.UTF8.GetString(p, 5, n) }); }
                    break;
                case 13: { var r = Effect(p, 1, p.Length - 1); if (r != null) { r.T = t; Queue.Enqueue(r); } break; }
                case 23: if (p.Length >= 13) Queue.Enqueue(new Rec { K = RK.Flags, T = t, Uid = BitConverter.ToUInt64(p, 1), Flags = BitConverter.ToInt32(p, 9) }); break;
            }
        }
        catch (Exception e) { BadPackets++; FirstError ??= $"{(mt >= 0 && mt < DemoFile.TypeNames.Length ? DemoFile.TypeNames[mt] : mt.ToString())}: {e.Message}"; }
    }

    // uint32 update number + ProtoBuf.Entity (the fields the Demo Player uses, as DemoReader.OnEntities)
    static Rec Snap(byte[] b, int o, int n)
    {
        var r = new DemoFile.PB(b, o, n);
        var x = new Rec { K = RK.Snap, Raw = b.AsSpan(o, n).ToArray() };
        float combatHealth = float.NaN; int combatState = -1;
        while (r.More)
        {
            var (f, w) = r.Key();
            switch (f)
            {
                case 1: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) x.Uid = s.Var(); else if (g == 2) x.Group = (uint)s.Var(); else if (g == 3) x.Prefab = (uint)s.Var(); else s.Skip(gw); } break; }
                case 2: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) { x.Pos = s.Vec(); x.HasPos = true; } else if (g == 2) x.Rot = s.Vec(); else if (g == 5) x.Skin = s.Var(); else s.Skip(gw); } break; }
                case 3:
                {
                    x.HasPlayer = true;
                    var s = r.Sub();
                    while (s.More)
                    {
                        var (g, gw) = s.Key();
                        switch (g)
                        {
                            case 1: x.Name = s.Str(); break;
                            case 2: x.Steam = s.Var(); break;
                            case 3: Inventory(x, s.Sub()); break;
                            case 6: { var m = s.Sub(); while (m.More) { var (h, hw) = m.Key(); if (h == 11) { x.MFlags = m.Var(); x.HasModel = true; } else m.Skip(hw); } break; }
                            case 7: x.PFlags = s.Var(); break;
                            case 8: x.Held = s.Var(); break;
                            case 9: x.Health = s.F32(); break;
                            case 22: x.Mounted = s.Var(); break;
                            case 23: x.Team = s.Var(); break;
                            default: s.Skip(gw); break;
                        }
                    }
                    break;
                }
                case 6: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 2) x.Grade = (int)s.Var(); else s.Skip(gw); } break; }
                case 10: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) x.Parent = s.Var(); else s.Skip(gw); } break; }
                case 22: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 2) x.CorpseOf = s.Var(); else if (g == 3) x.CorpseName = s.Str(); else s.Skip(gw); } break; }
                case 24: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) combatState = (int)s.Var(); else if (g == 2) combatHealth = s.F32(); else s.Skip(gw); } break; }
                case 35: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) x.Owner = s.Var(); else s.Skip(gw); } break; }
                case 119: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 6) x.Creator = s.Var(); else s.Skip(gw); } break; }
                default: r.Skip(w); break;
            }
        }
        if (x.Uid == 0) return null;
        if (float.IsNaN(x.Health)) x.Health = !float.IsNaN(combatHealth) ? combatHealth : combatState == 1 ? 0f : float.NaN;
        return x;
    }

    // BasePlayer.inventory: belt (uid → item, held entity, skin) and worn items in slot order ("itemid.skin,…")
    static void Inventory(Rec x, DemoFile.PB r)
    {
        while (r.More)
        {
            var (f, w) = r.Key();
            if (f != 2 && f != 3) { r.Skip(w); continue; }
            var c = r.Sub(); var worn = new List<(int slot, int item, ulong skin)>();
            while (c.More)
            {
                var (g, gw) = c.Key();
                if (g != 100) { c.Skip(gw); continue; }
                var it = c.Sub(); ulong uid = 0, ent = 0, skin = 0; int item = 0, slot = 0;
                while (it.More)
                {
                    var (h, hw) = it.Key();
                    switch (h) { case 1: uid = it.Var(); break; case 2: item = (int)(long)it.Var(); break; case 3: slot = (int)it.Var(); break; case 10: ent = it.Var(); break; case 16: skin = it.Var(); break; default: it.Skip(hw); break; }
                }
                if (f == 2 && uid != 0) (x.Belt ??= new()).Add((uid, item, ent, skin));
                if (f == 3 && item != 0) worn.Add((slot, item, skin));
            }
            if (f == 3) x.Wear = string.Join(",", worn.OrderBy(q => q.slot).Select(q => $"{q.item}.{q.skin}"));
        }
    }

    static Rec Effect(byte[] b, int o, int n)
    {
        var r = new DemoFile.PB(b, o, n);
        var x = new Rec { K = RK.Effect };
        uint type = 0;
        while (r.More)
        {
            var (f, w) = r.Key();
            switch (f) { case 1: type = (uint)r.Var(); break; case 2: x.Prefab = (uint)r.Var(); break; case 4: x.Pos = r.Vec(); break; case 9: x.Steam = r.Var(); break; default: r.Skip(w); break; }
        }
        if (type == 1) return null;   // bullets: not shown live
        return x;
    }

    // The save snapshot the server uploads when its relay starts (/api/Snapshot): the whole world as the base. The live
    // stream only carries what players can see (a network group with nobody but the relay player in it sends nothing),
    // so entities come from here and the stream updates / removes them. Each saved entity is a ProtoBuf.Entity, the same
    // message the stream sends. Worker thread.
    public int LoadBase(string savPath)
    {
        var f = RustBuild.Save.SavFile.Load(savPath);
        int t = NowMs, n = 0;
        foreach (var e in f.Entities)
        {
            var b = e.OriginalBytes.ToArray();
            Rec r;
            try { r = Snap(b, 0, b.Length); } catch { BadPackets++; continue; }
            if (r == null) continue;
            r.T = t; r.Base = true; Queue.Enqueue(r); n++;
        }
        BaseCount = n; BaseVersion = f.Version;
        return n;
    }
    public int BaseCount; public uint BaseVersion;

    // ------------------------------------------------------------------ main thread
    public int Apply(int budgetMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int n = 0;
        while ((n & 63) != 0 || sw.ElapsedMilliseconds < budgetMs)
        {
            if (!Queue.TryDequeue(out var r)) break;
            n++; Applied++;
            if (r.T > NowMs) NowMs = r.T;
            string kn = r.K.ToString(); Counts[kn] = Counts.GetValueOrDefault(kn) + 1;
            try { One(r); } catch (Exception e) { BadPackets++; FirstError ??= $"{r.K}: {e.Message}"; }
        }
        D.DurationMs = NowMs;
        if (_openDirty) { D.KeyAlive = new[] { _open.ToArray() }; _openDirty = false; }
        if (NowMs - _lastTrim > 5000) { _lastTrim = NowMs; Trim(NowMs - KeepMs); }
        return n;
    }

    DemEnt Ent(ulong uid, bool create)
    {
        if (D.ByUid.TryGetValue(uid, out var e)) return e;
        if (!create) return null;
        e = new DemEnt { Ix = D.Ents.Count, Uid = uid };
        D.Ents.Add(e); D.ByUid[uid] = e;
        return e;
    }
    void Open(DemEnt e, int t) { if (!e.Open) { e.Life.Add(t); e.Life.Add(int.MaxValue); _open.Add(e.Ix); _openDirty = true; } }
    void Close(DemEnt e, int t) { if (e.Open) { e.Life[^1] = Math.Max(t, e.Life[^2]); _open.Remove(e.Ix); _openDirty = true; } }

    void Ev(string kind, string text, NV? pos = null, ulong steam = 0) { if (Events.Count < 5000) Events.Add(new LiveEvent { Kind = kind, Text = text, Pos = pos ?? default, HasPos = pos.HasValue, Steam = steam }); }

    void One(Rec r)
    {
        int t = r.T;
        switch (r.K)
        {
            case RK.Snap:
            {
                if (r.Base && D.ByUid.TryGetValue(r.Uid, out var le) && le.Snaps > 0) break;   // the stream already sent it: newer
                var e = Ent(r.Uid, true);
                bool fresh = !e.Open;
                Open(e, t);
                if (!r.Base) e.Snaps++;
                Raw[r.Uid] = r.Raw;
                if (r.Prefab != 0 && e.Prefab != r.Prefab) { e.Prefab = r.Prefab; e.Path = Pool(r.Prefab) ?? ""; e.Name = Path.GetFileNameWithoutExtension(e.Path); e.Kind = DemoFile.Classify(e); }
                if (r.Group != 0) e.Group = r.Group;
                if (r.Grade >= 0) e.Grade = r.Grade;
                if (r.Skin != 0) e.Skin = r.Skin;
                if (r.Owner != 0) e.Owner = r.Owner;
                if (r.Creator != 0) e.Creator = r.Creator;
                if (r.CorpseOf != 0) { e.CorpseOf = r.CorpseOf; e.CorpseName = r.CorpseName; if (e.Kind != DemKind.Corpse) e.Kind = DemoFile.Classify(e); }
                if (r.HasPos)
                {
                    var rot = r.Rot;
                    if (r.HasPlayer && e.Xf.Count > 0) rot = e.Xf.R[e.Xf.Count - 1];   // a player's snapshot rotation is the body: keep the view angles
                    AddXf(e, t, r.Pos, rot, r.Parent);
                }
                if (r.HasPlayer)
                {
                    var p = e.Player;
                    if (p == null)
                    {
                        p = new DemPlayer { Ix = D.Players.Count, Ent = e, SteamId = r.Steam };
                        e.Player = p; D.Players.Add(p);
                        e.Kind = DemKind.Player;
                    }
                    if (r.Steam != 0 && p.SteamId != r.Steam) p.SteamId = r.Steam;
                    // a SteamID belongs to its newest entity (a bot or player removed and spawned again)
                    if (p.SteamId != 0 && (!D.BySteam.TryGetValue(p.SteamId, out var prev) || prev == p || !prev.Ent.Open)) D.BySteam[p.SteamId] = p;
                    if (!string.IsNullOrEmpty(r.Name)) p.Name = r.Name;
                    if (string.IsNullOrEmpty(p.Name)) p.Name = p.SteamId.ToString();
                    p.Npc = p.SteamId < 76561197960265728UL;
                    float before = p.Health.Count > 0 ? p.Health.V[^1] : float.NaN;
                    if (!float.IsNaN(r.Health)) p.Health.Add(t, r.Health);
                    ulong pf0 = p.PFlags.Count > 0 ? p.PFlags.V[^1] : 0;
                    p.Held.Add(t, r.Held); p.Team.Add(t, r.Team); p.PFlags.Add(t, r.PFlags); p.Mounted.Add(t, r.Mounted);
                    if (r.HasModel) p.MFlags.Add(t, r.MFlags);
                    if (r.Belt != null) foreach (var (uid, item, ent, skin) in r.Belt) p.Items[uid] = (item, ent, skin);
                    if (r.Wear != null) p.Wear.Add(t, r.Wear);
                    if (IsRelayBot(p)) { Close(e, t); break; }   // the server's invisible relay player
                    if (!p.Npc && !r.Base)
                    {
                        var at = WorldPos(e);
                        if (fresh) Ev("player", $"{p.Name} is in the world{((r.PFlags & 0x10) != 0 ? " (sleeping)" : "")}", at, p.SteamId);
                        if (!float.IsNaN(before) && !float.IsNaN(r.Health) && before > 0f && r.Health <= 0f) Ev("death", $"{p.Name} died", at, p.SteamId);
                        else if (!float.IsNaN(before) && before <= 0f && r.Health > 0f) Ev("respawn", $"{p.Name} respawned", at, p.SteamId);
                        bool w0 = (pf0 & (0x40 | 0x80000)) != 0, w1 = (r.PFlags & (0x40 | 0x80000)) != 0;
                        if (w1 && !w0) Ev("wounded", $"{p.Name} is wounded", at, p.SteamId);
                        bool s0 = (pf0 & 0x10) != 0, s1 = (r.PFlags & 0x10) != 0;
                        if (!fresh && s1 != s0) Ev("player", s1 ? $"{p.Name} fell asleep (disconnected)" : $"{p.Name} woke up (connected)", at, p.SteamId);
                    }
                }
                break;
            }
            case RK.Destroy:
            {
                var e = Ent(r.Uid, false);
                if (e == null || !e.Open) break;
                Close(e, t);
                Flags.Remove(r.Uid);
                if (e.Player != null && !e.Player.Npc && !IsRelayBot(e.Player)) Ev("player", $"{e.Player.Name} left the world", WorldPos(e), e.Player.SteamId);
                break;
            }
            case RK.Group:
                if (r.Group == 0) break;
                foreach (int ix in _open.ToArray()) { var e = D.Ents[ix]; if (e.Group == r.Group) Close(e, t); }
                break;
            case RK.Pos:
            {
                var e = Ent(r.Uid, false);
                if (e == null) break;
                e.PosMsgs++;
                AddXf(e, t, r.Pos, r.Rot, r.Parent);
                break;
            }
            case RK.Flags: Flags[r.Uid] = r.Flags; break;
            case RK.Rpc: { string nm = (Pool(r.Rpc) ?? $"rpc#{r.Rpc}").ToLowerInvariant(); D.RpcCounts[nm] = D.RpcCounts.GetValueOrDefault(nm) + 1; break; }
            case RK.Effect:
            {
                string path = Pool(r.Prefab) ?? "";
                string file = Path.GetFileNameWithoutExtension(path);
                if (file.Length > 0) D.EffectCounts[file] = D.EffectCounts.GetValueOrDefault(file) + 1;
                string lp = path.ToLowerInvariant();
                if (file.Contains("explosion") || lp.Contains("/explosions/"))
                {
                    string who = r.Steam != 0 && D.BySteam.TryGetValue(r.Steam, out var sp) ? $" ({sp.Name})" : "";
                    Ev("explosion", DemoFile.Pretty(file) + who, r.Pos, r.Steam);
                }
                break;
            }
            case RK.Console: Line(ConsoleLines, r.Text); break;
            case RK.Command:
            {
                // the same command to many clients (team chat, broadcasts sent one by one) is shown once
                string key = r.Text.Length > 200 ? r.Text[..200] : r.Text;
                var now = DateTime.UtcNow;
                if (_recentCmd.TryGetValue(key, out var last) && (now - last).TotalSeconds < 2) break;
                _recentCmd[key] = now;
                if (_recentCmd.Count > 400) foreach (var k in _recentCmd.Where(kv => (now - kv.Value).TotalSeconds > 5).Select(kv => kv.Key).ToList()) _recentCmd.Remove(k);
                var a = Tokens(r.Text);
                if (a.Count >= 4 && a[0] == "chat.add2") Line(ChatLines, $"{ChatChannel(a[1])}{Clean(a.Count > 4 ? a[4] : a[2])}: {Clean(a[3])}");
                else if (a.Count >= 4 && a[0] == "chat.add") Line(ChatLines, $"{ChatChannel(a[1])}{Clean(a[3])}");
                else Line(ConsoleLines, "[to clients] " + r.Text);
                break;
            }
        }
    }

    public static bool IsRelayBot(DemPlayer p) => p.Name == "RustRelay" && (p.Health.Count == 0 || p.Health.V[^1] <= 0f);
    static string ChatChannel(string c) => c switch { "1" => "[team] ", "2" => "[server] ", "3" => "[cards] ", "4" => "[local] ", "5" => "[clan] ", _ => "" };
    public static string Clean(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "", "<[^>]{1,40}>", "");
    void Line(Queue<string> q, string s) { q.Enqueue($"{DateTime.Now:HH:mm:ss}  {s}"); while (q.Count > 2000) q.Dequeue(); }

    // Rust console tokenizer: words, or "quoted" with \" escapes
    public static List<string> Tokens(string s)
    {
        var l = new List<string>(); int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;
            var sb = new StringBuilder();
            if (s[i] == '"')
            {
                i++;
                while (i < s.Length && s[i] != '"') { if (s[i] == '\\' && i + 1 < s.Length && (s[i + 1] == '"' || s[i + 1] == '\\')) i++; sb.Append(s[i++]); }
                i++;
            }
            else while (i < s.Length && !char.IsWhiteSpace(s[i])) sb.Append(s[i++]);
            l.Add(sb.ToString());
        }
        return l;
    }

    void AddXf(DemEnt e, int t, NV p, NV r, ulong par)
    {
        e.Xf.Add(t, p, r, par);
        if (par != 0) Parents.Add(par);
        if (!e.Moving && e.Xf.Count >= 2 && NV.DistanceSquared(e.Xf.P[0], p) > 0.01f)
        {
            e.Moving = true;
            if (e.Player == null) { var k = DemoFile.Classify(e); if (k != e.Kind) e.Kind = k; }
        }
    }

    public NV WorldPos(DemEnt e)
    {
        if (e.Xf.Count == 0) return default;
        return D.WorldPos(e, NowMs, out _);
    }

    // drop samples older than `before` (the last one before it stays: the state at that time)
    void Trim(int before)
    {
        if (before <= 0) return;
        foreach (var e in D.Ents)
        {
            var x = e.Xf;
            int k = x.Find(before);
            if (k > 0) { x.T.RemoveRange(0, k); x.P.RemoveRange(0, k); x.R.RemoveRange(0, k); x.Par.RemoveRange(0, k); }
            int rm = 0;
            while (rm + 2 < e.Life.Count && e.Life[rm + 1] < before) rm += 2;   // lives that ended before, except the last
            if (rm > 0) e.Life.RemoveRange(0, rm);
            if (e.Player is DemPlayer p) { TrimV(p.Health, before); TrimV(p.Held, before); TrimV(p.Team, before); TrimV(p.PFlags, before); TrimV(p.MFlags, before); TrimV(p.Mounted, before); TrimV(p.Wear, before); TrimV(p.EyeH, before); TrimV(p.Buttons, before); }
        }
    }
    static void TrimV<TV>(DemVal<TV> v, int before)
    {
        int lo = 0, hi = v.T.Count - 1, k = -1;
        while (lo <= hi) { int m = (lo + hi) >> 1; if (v.T[m] <= before) { k = m; lo = m + 1; } else hi = m - 1; }
        if (k > 0) { v.T.RemoveRange(0, k); v.V.RemoveRange(0, k); }
    }

    public List<LiveEvent> TakeEvents() { var l = new List<LiveEvent>(Events); Events.Clear(); return l; }
}
