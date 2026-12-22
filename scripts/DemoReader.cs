using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NV = System.Numerics.Vector3;

namespace RustBuild;

// Rust .dem reader (server "demo.record" / client demos; Rust.Demo + Facepunch.Network framing):
//   BinaryWriter string "RUST DEMO FORMAT", int32 header length, DemoHeader protobuf, '\0';
//   packets: int32 size (-1 = end), int64 time (ms since the recording started), the packet bytes, '\0' '\0'.
//   Packet byte 0 = Network.Message.Type + 140, then the message body (NetWrite: little-endian fixed ints, EntityID = uint64).
// Read once into an in-memory model: every entity's lives (create → destroy / group leave), transform samples
// (snapshots + EntityPosition; the recorded player's own ticks), players (name, SteamID, team, health, held entity,
// flags), bullets (projectile effects: origin + velocity + shooter, matched to their impact effect), events (shots, hits,
// deaths, kills…) and 1 s keyframes (entities alive in each second, first packet of each second) so a seek is a set
// lookup + binary search per entity. Unknown message types / fields are skipped and counted, never fatal.
// Positions are kept in Unity space (z not negated); the player converts.
public sealed class DemoHeaderInfo
{
    public uint Version; public string Level = "", Checksum = "", LevelUrl = ""; public uint Seed, Size; public ulong LocalClient;
    public NV Position, Rotation; public long RecordedBinary, LengthMs; public int FileStorage; public bool Nexus; public uint ManifestCrc;
    public int HeaderBytes;
    public DateTime Recorded { get { try { return DateTime.FromBinary(RecordedBinary); } catch { return DateTime.MinValue; } } }
    public bool Procedural => string.IsNullOrEmpty(LevelUrl);
    public string MapFileName { get { if (Procedural) return ""; try { var u = LevelUrl; int q = u.IndexOfAny(new[] { '?', '#' }); if (q >= 0) u = u[..q]; return Path.GetFileName(u); } catch { return ""; } } }
}

public enum DemKind { Other, Player, Projectile, Vehicle, Building, Deployable, Resource, Held, Corpse, Marker }
public enum DemEv { Shot, Hit, Headshot, Death, Kill, Wounded, Respawn, Appear, Leave, Explosion, Attack, Damaged }

public sealed class DemTrack
{
    public readonly List<int> T = new(); public readonly List<NV> P = new(), R = new(); public readonly List<ulong> Par = new();
    public int Count => T.Count;
    public void Add(int t, NV p, NV r, ulong par)
    {
        int n = T.Count;
        if (n > 0 && T[n - 1] == t) { P[n - 1] = p; R[n - 1] = r; Par[n - 1] = par; return; }
        if (n > 0 && T[n - 1] > t) { int i = Find(t) + 1; T.Insert(i, t); P.Insert(i, p); R.Insert(i, r); Par.Insert(i, par); return; }
        T.Add(t); P.Add(p); R.Add(r); Par.Add(par);
    }
    // index of the last sample at or before t (-1: none yet)
    public int Find(int t)
    {
        int lo = 0, hi = T.Count - 1, r = -1;
        while (lo <= hi) { int m = (lo + hi) >> 1; if (T[m] <= t) { r = m; lo = m + 1; } else hi = m - 1; }
        return r;
    }
}

public sealed class DemVal<TV>
{
    public readonly List<int> T = new(); public readonly List<TV> V = new();
    public void Add(int t, TV v) { int n = T.Count; if (n > 0 && EqualityComparer<TV>.Default.Equals(V[n - 1], v)) return; if (n > 0 && T[n - 1] == t) { V[n - 1] = v; return; } T.Add(t); V.Add(v); }
    public TV At(int t, TV def)
    {
        int lo = 0, hi = T.Count - 1, r = -1;
        while (lo <= hi) { int m = (lo + hi) >> 1; if (T[m] <= t) { r = m; lo = m + 1; } else hi = m - 1; }
        return r < 0 ? def : V[r];
    }
    public int Count => T.Count;
}

public sealed class DemEnt
{
    public int Ix; public ulong Uid; public uint Prefab; public string Path = ""; public string Name = ""; public DemKind Kind;
    public readonly List<int> Life = new();   // [start, end) pairs, end = int.MaxValue while alive at the end
    public uint Group; public readonly DemTrack Xf = new(); public int Snaps, PosMsgs;
    public int Grade; public ulong Skin, Owner, Creator, CorpseOf; public string CorpseName;
    public DemPlayer Player; public bool Moving;
    public readonly DemVal<int> Flags = new();   // BaseEntity flags over time (snapshots + EntityFlags): On, fuse lit (cannon 16384), …
    public int Layout = -1; public string BoxWear;   // CargoShip.layout (deck layout the server chose); a corpse's worn items (storageBox) — DemoChecks.cs
    public bool Alive(int t) { for (int i = 0; i + 1 < Life.Count; i += 2) if (t >= Life[i] && t < Life[i + 1]) return true; return false; }
    public int FirstSeen => Life.Count > 0 ? Life[0] : -1;
    public bool Open => Life.Count > 0 && Life[^1] == int.MaxValue;
}

public sealed class DemPlayer
{
    public int Ix; public DemEnt Ent; public string Name = ""; public ulong SteamId; public bool Npc, Local;
    public readonly DemVal<float> Health = new(); public readonly DemVal<ulong> Held = new(), Team = new(), PFlags = new(), MFlags = new(), Mounted = new();
    public readonly DemVal<float> EyeH = new();   // eye height above the feet (recorded player: from the ticks)
    public readonly DemVal<ulong> Buttons = new();
    public readonly DemVal<string> Wear = new();   // worn items "itemid.skin,…" in slot order (Outfit.cs)
    public readonly Dictionary<ulong, (int item, ulong ent, ulong skin)> Items = new();   // belt items by uid: active item → held entity
    public int Shots, Hits, HitsTaken, Headshots, Deaths, Kills;
    public bool IsDead(int t) => Health.Count > 0 && Health.At(t, 100f) <= 0f;
    public bool Sleeping(int t) => (PFlags.At(t, 0) & 0x10) != 0;
    public bool Wounded(int t) => (PFlags.At(t, 0) & (0x40 | 0x80000)) != 0;
    public bool Crouched(int t) => (MFlags.At(t, 4) & 1) != 0;
}

public sealed class DemShot
{
    public int Ix, T; public int Shooter = -1; public ulong Src, Weapon; public NV O, V; public string Ammo = "", AmmoPath = ""; public bool Silenced;
    public int ImpactT = -1; public NV Impact; public string ImpactKind = ""; public int Victim = -1; public bool Headshot;
    public float Drag = 0.6f, Grav = 1f, Flight = -1f;   // Flight: seconds to the impact (−1: unknown, no impact effect)
}

public sealed class DemEvent
{
    public int T; public DemEv Type; public int Player = -1, Other = -1, Shot = -1, Ent = -1; public NV Pos; public string Text = "";
}

public sealed class DemImpact { public int T; public ulong Src; public NV Pos, Normal, Local; public string Path = "", Kind = "", Bone = ""; public ulong HitEnt; public bool Used; }

public sealed partial class DemoFile
{
    public const string Ident = "RUST DEMO FORMAT";
    public const uint KnownVersion = 3;
    public const int KeyMs = 1000;
    public string FilePath = ""; public DemoHeaderInfo Header = new();
    public int PacketCount; public int[] PacketOff = Array.Empty<int>(), PacketLen = Array.Empty<int>(), PacketT = Array.Empty<int>(); public byte[] PacketType = Array.Empty<byte>();
    public int DurationMs;
    public readonly List<DemEnt> Ents = new(); public readonly Dictionary<ulong, DemEnt> ByUid = new();
    public readonly List<DemPlayer> Players = new(); public readonly Dictionary<ulong, DemPlayer> BySteam = new();
    public readonly List<DemShot> Shots = new(); public readonly List<DemEvent> Events = new(); public readonly List<DemImpact> Impacts = new();
    public int[][] KeyAlive = Array.Empty<int[]>(); public int[] KeyPacket = Array.Empty<int>();
    public readonly SortedDictionary<string, int> MsgCounts = new(), RpcCounts = new(), EffectCounts = new();
    public readonly List<string> Warnings = new();
    public int Unknown, BadPackets; public string FirstError;
    public readonly Dictionary<uint, int> UnknownPrefabs = new();
    public DemPlayer LocalPlayer;
    byte[] _data;
    Func<uint, string> _pool; Func<string, (float drag, float grav)?> _proj; readonly Dictionary<string, (float, float)> _projCache = new();

    public static readonly string[] TypeNames = { "First", "Welcome", "Auth", "Approved", "Ready", "Entities", "EntityDestroy", "GroupChange", "GroupDestroy", "RPCMessage",
        "EntityPosition", "ConsoleMessage", "ConsoleCommand", "Effect", "DisconnectReason", "Tick", "Message", "RequestUserInformation", "GiveUserInformation", "GroupEnter",
        "GroupLeave", "VoiceData", "EAC", "EntityFlags", "World", "ConsoleReplicatedVars", "QueueUpdate", "SyncVar", "PackedSyncVar" };

    // ------------------------------------------------------------------ header only (Open Demo… dialog)
    public static DemoHeaderInfo ReadHeader(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs);
        return ReadHeader(br);
    }
    static DemoHeaderInfo ReadHeader(BinaryReader br)
    {
        string id;
        try { id = br.ReadString(); } catch { throw new InvalidDataException("not a Rust demo (no header)"); }
        if (id != Ident) throw new InvalidDataException("not a Rust demo (the file does not start with \"RUST DEMO FORMAT\")");
        int len = br.ReadInt32();
        if (len < 0 || len > 512 * 1024 * 1024 || len > br.BaseStream.Length - br.BaseStream.Position) throw new InvalidDataException($"demo header length {len} is invalid");
        var buf = br.ReadBytes(len);
        if (br.ReadByte() != 0) throw new InvalidDataException("demo header is not terminated (damaged file?)");
        var h = new DemoHeaderInfo { HeaderBytes = len };
        var r = new PB(buf, 0, buf.Length);
        while (r.More)
        {
            var (f, w) = r.Key();
            switch (f)
            {
                case 1: h.Version = (uint)r.Var(); break;
                case 2: h.Level = r.Str(); break;
                case 3: h.Seed = (uint)r.Var(); break;
                case 4: h.Size = (uint)r.Var(); break;
                case 5: h.Checksum = r.Str(); break;
                case 6: h.LocalClient = r.Var(); break;
                case 7: h.Position = r.Vec(); break;
                case 8: h.Rotation = r.Vec(); break;
                case 9: h.LevelUrl = r.Str(); break;
                case 10: h.RecordedBinary = (long)r.Var(); break;
                case 11: h.LengthMs = (long)r.Var(); break;
                case 12: r.Skip(w); h.FileStorage++; break;
                case 13: h.Nexus = r.Var() != 0; break;
                case 14: h.ManifestCrc = (uint)r.Var(); break;
                default: r.Skip(w); break;
            }
        }
        return h;
    }

    // ------------------------------------------------------------------ full read
    // projParams: ammo prefab path → (drag, gravity modifier) of its Projectile component (null: 0.6 / 1)
    public static DemoFile Load(string path, Func<uint, string> pool, Func<string, (float drag, float grav)?> projParams = null, Action<float, string> progress = null, CancellationToken ct = default)
    {
        var d = new DemoFile { FilePath = path, _pool = pool ?? (_ => null), _proj = projParams };
        d._data = File.ReadAllBytes(path);
        d.Parse(progress, ct);
        return d;
    }

    void Warn(string s) { if (Warnings.Count < 40) Warnings.Add(s); }

    void Parse(Action<float, string> progress, CancellationToken ct)
    {
        using (var ms = new MemoryStream(_data, false)) using (var br = new BinaryReader(ms))
        {
            Header = ReadHeader(br);
            if (Header.Version != KnownVersion) Warn($"recorded with demo format version {Header.Version}; this reader was written for version {KnownVersion} — unknown parts are skipped");
            int pos = (int)ms.Position;
            var off = new List<int>(1 << 16); var len = new List<int>(1 << 16); var tt = new List<int>(1 << 16); var ty = new List<byte>(1 << 16);
            while (pos + 12 <= _data.Length)
            {
                int n = BitConverter.ToInt32(_data, pos);
                if (n == -1) break;
                long t = BitConverter.ToInt64(_data, pos + 4);
                if (n < 0 || pos + 12L + n + 2 > _data.Length) { Warn($"packet {off.Count}: size {n} runs past the end of the file at offset {pos} — the rest is ignored (truncated demo?)"); break; }
                if (_data[pos + 12 + n] != 0 || _data[pos + 13 + n] != 0) { Warn($"packet {off.Count}: missing terminator at offset {pos} — the rest is ignored (damaged demo?)"); break; }
                off.Add(pos + 12); len.Add(n); tt.Add((int)Math.Clamp(t, 0, int.MaxValue - 1)); ty.Add(n > 0 ? _data[pos + 12] : (byte)0);
                pos += 14 + n;
            }
            PacketOff = off.ToArray(); PacketLen = len.ToArray(); PacketT = tt.ToArray(); PacketType = ty.ToArray(); PacketCount = PacketOff.Length;
        }
        DurationMs = PacketCount > 0 ? PacketT.Max() : 0;
        progress?.Invoke(0.05f, $"{PacketCount} packets");
        for (int i = 0; i < PacketCount; i++)
        {
            if ((i & 4095) == 0) { ct.ThrowIfCancellationRequested(); progress?.Invoke(0.05f + 0.75f * i / Math.Max(1, PacketCount), $"packet {i} / {PacketCount}"); }
            int t = PacketT[i], o = PacketOff[i], n = PacketLen[i];
            if (n == 0) continue;
            int mt = _data[o] - 140;
            string name = mt >= 0 && mt < TypeNames.Length ? TypeNames[mt] : $"unknown({_data[o]})";
            MsgCounts[name] = MsgCounts.GetValueOrDefault(name) + 1;
            try
            {
                switch (mt)
                {
                    case 5: OnEntities(t, o + 1, n - 1); break;
                    case 6: OnDestroy(t, BitConverter.ToUInt64(_data, o + 1)); break;
                    case 7: OnGroupChange(BitConverter.ToUInt64(_data, o + 1), BitConverter.ToUInt32(_data, o + 9)); break;
                    case 8: case 20: OnGroupGone(t, BitConverter.ToUInt32(_data, o + 1)); break;
                    case 9: OnRpc(t, o + 1, n - 1); break;
                    case 10: OnPosition(t, o + 1, n - 1); break;
                    case 13: OnEffect(t, o + 1, n - 1); break;
                    case 15: OnTick(t, o + 1, n - 1); break;
                    case 23: if (n >= 13) Ent(BitConverter.ToUInt64(_data, o + 1), true).Flags.Add(t, BitConverter.ToInt32(_data, o + 9)); break;   // EntityFlags: EntityID + int flags
                    case 0: case 1: case 2: case 3: case 4: case 11: case 12: case 14: case 16: case 17: case 18: case 19: case 21: case 22: case 24: case 25: case 26: case 27: case 28: break;
                    default: Unknown++; break;
                }
            }
            catch (Exception ex) { BadPackets++; FirstError ??= $"packet {i} ({name}, t={t} ms): {ex.Message}"; }
        }
        if (Unknown > 0) Warn($"{Unknown} packets of an unknown message type were skipped (newer game version?)");
        if (BadPackets > 0) Warn($"{BadPackets} packets could not be decoded and were skipped — first: {FirstError}");
        progress?.Invoke(0.82f, "players and events");
        Finish();
        progress?.Invoke(1f, "done");
    }

    DemEnt Ent(ulong uid, bool create)
    {
        if (ByUid.TryGetValue(uid, out var e)) return e;
        if (!create) return null;
        e = new DemEnt { Ix = Ents.Count, Uid = uid };
        Ents.Add(e); ByUid[uid] = e;
        return e;
    }
    static void Open(DemEnt e, int t) { if (!e.Open) { e.Life.Add(t); e.Life.Add(int.MaxValue); } }
    static void Close(DemEnt e, int t) { if (e.Open) e.Life[^1] = Math.Max(t, e.Life[^2]); }

    // ------------------------------------------------------------------ messages
    void OnEntities(int t, int o, int n)
    {
        // uint32 entity update number, then ProtoBuf.Entity
        var r = new PB(_data, o + 4, n - 4);
        ulong uid = 0, parent = 0, steam = 0, held = 0, mounted = 0, team = 0, pflags = 0, mflags = 0, corpseOf = 0, owner = 0, creator = 0, skin = 0;
        uint group = 0, prefab = 0; int grade = -1; float health = float.NaN, combatHealth = float.NaN; int combatState = -1;
        NV pos = default, rot = default; bool hasPos = false, hasPlayer = false, hasModel = false, hasFlags = false; int eflags = 0; string pname = null, cname = null;
        PB inv = default; bool hasInv = false; int layout = -1; string boxWear = null;
        while (r.More)
        {
            var (f, w) = r.Key();
            switch (f)
            {
                case 1: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) uid = s.Var(); else if (g == 2) group = (uint)s.Var(); else if (g == 3) prefab = (uint)s.Var(); else s.Skip(gw); } break; }
                case 2: { hasFlags = true; var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) { pos = s.Vec(); hasPos = true; } else if (g == 2) rot = s.Vec(); else if (g == 3) { eflags = (int)s.Var(); hasFlags = true; } else if (g == 5) skin = s.Var(); else s.Skip(gw); } break; }
                case 3:
                {
                    hasPlayer = true;
                    var s = r.Sub();
                    while (s.More)
                    {
                        var (g, gw) = s.Key();
                        switch (g)
                        {
                            case 1: pname = s.Str(); break;
                            case 2: steam = s.Var(); break;
                            case 6: { var m = s.Sub(); while (m.More) { var (h, hw) = m.Key(); if (h == 11) { mflags = m.Var(); hasModel = true; } else m.Skip(hw); } break; }
                            case 7: pflags = s.Var(); break;
                            case 8: held = s.Var(); break;
                            case 3: inv = s.Sub(); hasInv = true; break;
                            case 9: health = s.F32(); break;
                            case 22: mounted = s.Var(); break;
                            case 23: team = s.Var(); break;
                            default: s.Skip(gw); break;
                        }
                    }
                    break;
                }
                case 6: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 2) grade = (int)s.Var(); else s.Skip(gw); } break; }
                case 10: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) parent = s.Var(); else s.Skip(gw); } break; }
                case 22: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 2) corpseOf = s.Var(); else if (g == 3) cname = s.Str(); else s.Skip(gw); } break; }
                case 24: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) combatState = (int)s.Var(); else if (g == 2) combatHealth = s.F32(); else s.Skip(gw); } break; }
                case 35: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) owner = s.Var(); else s.Skip(gw); } break; }
                case 15: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) boxWear = WearOf(s.Sub()); else s.Skip(gw); } break; }
                case 165: { var s = r.Sub(); layout = 0; while (s.More) { var (g, gw) = s.Key(); if (g == 6) layout = (int)s.Var(); else s.Skip(gw); } break; }
                case 119: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 6) creator = s.Var(); else s.Skip(gw); } break; }
                default: r.Skip(w); break;
            }
        }
        if (uid == 0) return;
        var e = Ent(uid, true);
        bool fresh = !e.Open;
        Open(e, t);
        e.Snaps++;
        if (prefab != 0 && e.Prefab != prefab) { e.Prefab = prefab; e.Path = _pool(prefab) ?? ""; }
        if (group != 0) e.Group = group;
        if (grade >= 0) e.Grade = grade;
        if (skin != 0) e.Skin = skin;
        if (hasFlags) e.Flags.Add(t, eflags);
        if (owner != 0) e.Owner = owner;
        if (creator != 0) e.Creator = creator;
        if (corpseOf != 0) { e.CorpseOf = corpseOf; e.CorpseName = cname; }
        if (layout >= 0) e.Layout = layout;
        if (boxWear != null) e.BoxWear = boxWear;
        if (hasPos) DemKid(e, parent);
        if (hasPos)
        {
            // a player's snapshot rotation is the body; keep the last view angles from EntityPosition instead
            var r0 = rot;
            if (hasPlayer && e.Xf.Count > 0) { int k = e.Xf.Count - 1; r0 = e.Xf.R[k]; }
            if (!(e.Player?.Local ?? false) || e.Xf.Count == 0) e.Xf.Add(t, pos, r0, parent);
        }
        if (hasPlayer)
        {
            var p = e.Player;
            if (p == null)
            {
                p = new DemPlayer { Ix = Players.Count, Ent = e, SteamId = steam };
                e.Player = p; Players.Add(p);
                if (steam != 0) BySteam.TryAdd(steam, p);
            }
            if (steam != 0 && p.SteamId != steam) { p.SteamId = steam; BySteam.TryAdd(steam, p); }
            if (!string.IsNullOrEmpty(pname)) p.Name = pname;
            p.Npc = p.SteamId < 76561197960265728UL;
            p.Local = p.SteamId != 0 && p.SteamId == Header.LocalClient;
            float hp = !float.IsNaN(health) ? health : combatHealth;
            if (!float.IsNaN(hp)) p.Health.Add(t, hp);
            else if (combatState == 1) p.Health.Add(t, 0f);
            p.Held.Add(t, held); p.Team.Add(t, team); p.PFlags.Add(t, pflags); p.Mounted.Add(t, mounted);
            if (hasModel) p.MFlags.Add(t, mflags);
            if (hasInv) ReadInventory(p, t, inv);
            if (fresh) Events.Add(new DemEvent { T = t, Type = DemEv.Appear, Player = p.Ix, Pos = pos, Text = "in view" });
        }
    }

    // BasePlayer.inventory: belt items (uid → item id, held entity, skin) and the worn items in slot order
    static void ReadInventory(DemPlayer p, int t, PB r)
    {
        string wear = null;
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
                    switch (h)
                    {
                        case 1: uid = it.Var(); break;
                        case 2: item = (int)(long)it.Var(); break;
                        case 3: slot = (int)it.Var(); break;
                        case 10: ent = it.Var(); break;
                        case 16: skin = it.Var(); break;
                        default: it.Skip(hw); break;
                    }
                }
                if (f == 2 && uid != 0) p.Items[uid] = (item, ent, skin);
                if (f == 3 && item != 0) worn.Add((slot, item, skin));
            }
            if (f == 3) wear = string.Join(",", worn.OrderBy(x => x.slot).Select(x => $"{x.item}.{x.skin}"));
        }
        if (wear != null) p.Wear.Add(t, wear);
    }

    void OnDestroy(int t, ulong uid)
    {
        var e = Ent(uid, false);
        if (e == null || !e.Open) return;
        Close(e, t);
        if (e.Player != null) Events.Add(new DemEvent { T = t, Type = DemEv.Leave, Player = e.Player.Ix, Pos = LastPos(e), Text = "out of view" });
    }

    void OnGroupGone(int t, uint group)
    {
        if (group == 0) return;
        foreach (var e in Ents)
            if (e.Open && e.Group == group && !(e.Player?.Local ?? false))
            {
                GroupClosed++;
                if (e.Xf.Count > 0 && e.Xf.Par[^1] is ulong pu && pu != 0 && ByUid.TryGetValue(pu, out var pe) && pe.Open && pe.Group != group) GroupClosedParentKept++;
                Close(e, t);
                if (e.Player != null) Events.Add(new DemEvent { T = t, Type = DemEv.Leave, Player = e.Player.Ix, Pos = LastPos(e), Text = "out of view (area left)" });
            }
    }

    static NV LastPos(DemEnt e) => e.Xf.Count > 0 ? e.Xf.P[e.Xf.Count - 1] : default;

    void OnPosition(int t, int o, int n)
    {
        if (n < 8 + 24) return;
        ulong uid = BitConverter.ToUInt64(_data, o);
        var p = new NV(BitConverter.ToSingle(_data, o + 8), BitConverter.ToSingle(_data, o + 12), BitConverter.ToSingle(_data, o + 16));
        var r = new NV(BitConverter.ToSingle(_data, o + 20), BitConverter.ToSingle(_data, o + 24), BitConverter.ToSingle(_data, o + 28));
        ulong par = n >= 8 + 24 + 4 + 8 ? BitConverter.ToUInt64(_data, o + 36) : 0;
        var e = Ent(uid, false);
        if (e == null) return;
        e.PosMsgs++;
        e.Xf.Add(t, p, r, par);
        DemKid(e, par);
    }

    void OnTick(int t, int o, int n)
    {
        var p = LocalPlayer;
        if (p == null && Header.LocalClient != 0 && BySteam.TryGetValue(Header.LocalClient, out var lp)) { p = LocalPlayer = lp; p.Local = true; }
        if (p == null) return;
        var r = new PB(_data, o, n);
        NV pos = default, eye = default, aim = default; bool hasPos = false, hasEye = false, hasAim = false; ulong par = 0, buttons = 0, mflags = 0; bool hasM = false;
        while (r.More)
        {
            var (f, w) = r.Key();
            switch (f)
            {
                case 1: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) buttons = s.Var(); else if (g == 2) { aim = s.Vec(); hasAim = true; } else s.Skip(gw); } break; }
                case 2: pos = r.Vec(); hasPos = true; break;
                case 4: { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 11) { mflags = s.Var(); hasM = true; } else s.Skip(gw); } break; }
                case 6: eye = r.Vec(); hasEye = true; break;
                case 7: par = r.Var(); break;
                default: r.Skip(w); break;
            }
        }
        var e = p.Ent;
        if (hasPos)
        {
            var rot = hasAim ? aim : e.Xf.Count > 0 ? e.Xf.R[e.Xf.Count - 1] : default;
            e.Xf.Add(t, pos, rot, par);
            if (hasEye && par == 0) p.EyeH.Add(t, MathF.Round(Math.Clamp(eye.Y - pos.Y, 0.2f, 2f) * 20f) / 20f);
        }
        p.Buttons.Add(t, buttons);
        if (hasM) p.MFlags.Add(t, mflags);
    }

    string Rpc(uint id) { if (_rpcNames.TryGetValue(id, out var s)) return s; s = (_pool(id) ?? $"rpc#{id}").ToLowerInvariant(); _rpcNames[id] = s; return s; }
    readonly Dictionary<uint, string> _rpcNames = new();

    void OnRpc(int t, int o, int n)
    {
        if (n < 12) return;
        ulong uid = BitConverter.ToUInt64(_data, o);
        string name = Rpc(BitConverter.ToUInt32(_data, o + 8));
        RpcCounts[name] = RpcCounts.GetValueOrDefault(name) + 1;
        int a = o + 12, an = n - 12;
        var e = Ent(uid, false);
        switch (name)
        {
            case "onmodelstate":
                if (e?.Player != null) { var r = new PB(_data, a, an); while (r.More) { var (f, w) = r.Key(); if (f == 11) e.Player.MFlags.Add(t, r.Var()); else r.Skip(w); } }
                break;
            case "signalfromserverex":
            case "signalfromserver":
            {
                if (an < 4 || e == null) break;
                int sig = BitConverter.ToInt32(_data, a);
                ulong src = 0;
                if (name == "signalfromserverex") { if (an >= 8) { int sl = BitConverter.ToInt32(_data, a + 4); if (sl >= 0 && 8 + sl + 8 <= an) src = BitConverter.ToUInt64(_data, a + 8 + sl); } }
                else if (an >= 12) src = BitConverter.ToUInt64(_data, a + 4);
                if (sig != 0 && sig != 1) break;   // Attack / Alt_Attack
                var shooter = OwnerPlayer(e, t, src);
                _attacks.Add((t, e.Ix, shooter?.Ix ?? -1));
                break;
            }
            case "client_setjustattacked":
                if (e?.Player != null) _damaged.Add((t, e.Player.Ix));
                break;
            case "hitnotify":
                if (e != null && LocalPlayer != null) _hitNotify.Add((t, e.Ix));
                break;
            case "ondied":
                if (e?.Player != null) _died.Add((t, e.Player.Ix, "died"));
                break;
            case "directionaldamage":
                if (e?.Player != null && an >= 12) _dirDamage.Add((t, e.Player.Ix, new NV(BitConverter.ToSingle(_data, a), BitConverter.ToSingle(_data, a + 4), BitConverter.ToSingle(_data, a + 8)), an >= 20 ? BitConverter.ToInt32(_data, a + 16) : 0));
                break;
        }
    }
    readonly List<(int t, int ent, int player)> _attacks = new();
    readonly List<(int t, int player)> _damaged = new();
    readonly List<(int t, int ent)> _hitNotify = new();
    readonly List<(int t, int player, string why)> _died = new();
    readonly List<(int t, int player, NV from, int dmg)> _dirDamage = new();

    // the player holding a weapon entity / owning a projectile
    DemPlayer OwnerPlayer(DemEnt e, int t, ulong src)
    {
        if (src != 0 && BySteam.TryGetValue(src, out var p)) return p;
        if (e.Player != null) return e.Player;
        int k = e.Xf.Find(t);
        ulong par = k >= 0 ? e.Xf.Par[k] : 0;
        if (par != 0 && ByUid.TryGetValue(par, out var pe) && pe.Player != null) return pe.Player;
        foreach (var q in Players) { int i = q.Held.T.Count; if (i > 0 && q.Held.At(t, 0) == e.Uid) return q; }
        return null;
    }

    void OnEffect(int t, int o, int n)
    {
        var r = new PB(_data, o, n);
        uint type = 0, sid = 0, bone = 0; ulong number = 0, ent = 0, src = 0, srcEnt = 0; NV origin = default, normal = default; float scale = 1f;
        while (r.More)
        {
            var (f, w) = r.Key();
            switch (f)
            {
                case 1: type = (uint)r.Var(); break;
                case 2: sid = (uint)r.Var(); break;
                case 3: number = r.Var(); break;
                case 4: origin = r.Vec(); break;
                case 5: normal = r.Vec(); break;
                case 6: scale = r.F32(); break;
                case 7: ent = r.Var(); break;
                case 8: bone = (uint)r.Var(); break;
                case 9: src = r.Var(); break;
                case 12: srcEnt = r.Var(); break;
                default: r.Skip(w); break;
            }
        }
        string path = _pool(sid) ?? $"effect#{sid}";
        string file = Path.GetFileNameWithoutExtension(path);
        EffectCounts[file] = EffectCounts.GetValueOrDefault(file) + 1;
        if (type == 1)   // Effect.Type.Projectile: origin + velocity, number = seed, scale 0 = silenced
        {
            var s = new DemShot { Ix = Shots.Count, T = t, Src = src, Weapon = srcEnt, O = origin, V = normal, Ammo = file, AmmoPath = path, Silenced = scale == 0f };
            if (!_projCache.TryGetValue(path, out var pp)) { (float, float)? q = null; try { q = _proj?.Invoke(path); } catch { } _projCache[path] = pp = q ?? (0.6f, 1f); }
            s.Drag = pp.Item1; s.Grav = pp.Item2;
            if (src != 0 && BySteam.TryGetValue(src, out var p)) s.Shooter = p.Ix;
            else if (srcEnt != 0 && ByUid.TryGetValue(srcEnt, out var we)) s.Shooter = OwnerPlayer(we, t, 0)?.Ix ?? -1;
            Shots.Add(s);
            return;
        }
        string lp = path.ToLowerInvariant();
        if ((lp.Contains("/fx/impacts/") && !lp.Contains("/additive/")) || file == "headshot" || file == "fleshbloodimpact")
        {
            string kind = file.Contains("flesh") || lp.Contains("/flesh/") ? "flesh" : file == "headshot" ? "headshot" : ImpactMaterial(lp);
            // with an entity the origin is local to it (and to the bone when one is given): placed in Finish()
            Impacts.Add(new DemImpact { T = t, Src = src, Pos = origin, Local = origin, Normal = normal, Path = path, Kind = kind, HitEnt = ent, Bone = bone != 0 ? (_pool(bone) ?? "").ToLowerInvariant() : "" });
        }
        else if (file.Contains("explosion") || lp.Contains("/explosions/")) Events.Add(new DemEvent { T = t, Type = DemEv.Explosion, Pos = origin, Text = Pretty(file), Player = src != 0 && BySteam.TryGetValue(src, out var ep) ? ep.Ix : -1 });
        else if (file == "death") _deathFx.Add((t, origin));
    }
    readonly List<(int t, NV pos)> _deathFx = new();

    static string ImpactMaterial(string lp)
    {
        int i = lp.IndexOf("/impacts/", StringComparison.Ordinal);
        if (i < 0) return "impact";
        var parts = lp[(i + 9)..].Split('/');
        return parts.Length >= 3 ? parts[1] : parts.Length >= 2 ? parts[0] : "impact";
    }
    public static string Pretty(string s) => s.Replace(".prefab", "").Replace("_", " ").Replace(".", " ").Trim();

    // ------------------------------------------------------------------ after the pass
    void Finish()
    {
        if (LocalPlayer == null && Header.LocalClient != 0 && BySteam.TryGetValue(Header.LocalClient, out var lp)) { LocalPlayer = lp; lp.Local = true; }
        foreach (var e in Ents)
        {
            if (e.Life.Count == 0) { e.Life.Add(0); e.Life.Add(0); }
            if (e.Open) e.Life[^1] = int.MaxValue;
            e.Name = Path.GetFileNameWithoutExtension(e.Path);
            var x = e.Xf;
            if (x.Count > 2) { var a = x.P[0]; for (int i = 1; i < x.Count && !e.Moving; i++) if (NV.DistanceSquared(a, x.P[i]) > 0.01f) e.Moving = true; }
            e.Kind = Classify(e);
        }
        foreach (var g in Ents.Where(e => string.IsNullOrEmpty(e.Path) && e.Prefab != 0).GroupBy(e => e.Prefab)) UnknownPrefabs[g.Key] = g.Count();
        if (UnknownPrefabs.Count > 0) Warn($"{UnknownPrefabs.Values.Sum()} entities use {UnknownPrefabs.Count} prefab ids this Rust install does not know (newer game version?): {string.Join(", ", UnknownPrefabs.OrderByDescending(k => k.Value).Take(12).Select(k => $"{k.Key} ×{k.Value}"))} — drawn as boxes");
        foreach (var p in Players) if (string.IsNullOrEmpty(p.Name)) p.Name = p.Npc ? "NPC " + p.SteamId : p.SteamId.ToString();
        // projectile entities (rockets, cannon balls, grenades): owner from the creator or the nearest player at launch
        foreach (var e in Ents.Where(e => e.Kind == DemKind.Projectile))
        {
            int t0 = e.FirstSeen;
            DemPlayer own = e.Creator != 0 && BySteam.TryGetValue(e.Creator, out var cp) ? cp : e.Owner != 0 && BySteam.TryGetValue(e.Owner, out var op) ? op : null;
            if (own == null && e.Xf.Count > 0)
            {
                float best = 6f * 6f;
                foreach (var p in Players) { var pp = WorldPos(p.Ent, t0, out bool ok); if (!ok || !p.Ent.Alive(t0)) continue; float d = NV.DistanceSquared(pp + new NV(0, 1.2f, 0), e.Xf.P[0]); if (d < best) { best = d; own = p; } }
            }
            e.Owner = own?.SteamId ?? 0;
            if (own != null) { own.Shots++; Events.Add(new DemEvent { T = t0, Type = DemEv.Shot, Player = own.Ix, Ent = e.Ix, Pos = e.Xf.Count > 0 ? e.Xf.P[0] : default, Text = Pretty(e.Name) }); }
        }
        foreach (var im in Impacts) PlaceImpact(im);
        MatchShots();
        BuildCombatEvents();
        Events.Sort((a, b) => a.T != b.T ? a.T.CompareTo(b.T) : a.Type.CompareTo(b.Type));
        BuildKeyframes();
    }

    public static DemKind Classify(DemEnt e)
    {
        string p = e.Path.ToLowerInvariant(), f = e.Name.ToLowerInvariant();
        if (e.Player != null) return DemKind.Player;
        if (e.CorpseOf != 0 || f.EndsWith("_corpse") || f.Contains("corpse")) return DemKind.Corpse;
        if (p.Contains("/tools/map/") || f.Contains("marker") || f is "community" or "tree_manager" or "sphere" || p.Contains("/visualization/")) return DemKind.Marker;
        if (f.EndsWith(".entity") && !p.Contains("/vehicles/") || f.EndsWith(".weapon") || p.Contains("/weapon mods/")) return DemKind.Held;
        if (p.Contains("/ammo/") || f.StartsWith("rocket_") || f.Contains("cannonball") || f.Contains("grenade") && !f.Contains("launcher") || f.Contains("mlrs_rocket") || f.Contains("torpedo")
            || f.Contains("survey_charge") || f.Contains("harpoon") && !f.Contains("gun") || f.EndsWith(".projectile") || f.Contains("molotov") || f.Contains("flare") && e.Moving) return DemKind.Projectile;
        if (p.Contains("/building core/") || p.Contains("/building boat/") || p.Contains("/building/wall.") || p.Contains("/building/door") || p.Contains("/building/floor")) return DemKind.Building;
        if (p.Contains("/vehicle") || p.Contains("/boats/") || f.Contains("minicopter") || f.Contains("scraptransport") || f.Contains("ch47") || f.Contains("patrolhelicopter") || f.Contains("bradley") || f.Contains("playerboat") || f.Contains("cargoship") || f.Contains("cargo_plane")) return DemKind.Vehicle;
        if (p.Contains("/autospawn/")) return DemKind.Resource;
        if (e.Moving) return DemKind.Vehicle;
        if (p.Contains("/deployable/") || p.Contains("/locks/") || p.Contains("/building/")) return DemKind.Deployable;
        return DemKind.Other;
    }

    // ------------------------------------------------------------------ transforms (Unity space)
    // Local sample at t (no interpolation): the last update at or before t, as the client would show it.
    public bool Sample(DemEnt e, int t, out NV pos, out NV rot, out ulong par)
    {
        int k = e.Xf.Find(t);
        if (k < 0) { pos = rot = default; par = 0; return false; }
        pos = e.Xf.P[k]; rot = e.Xf.R[k]; par = e.Xf.Par[k];
        return true;
    }
    // World position (parents applied), no interpolation.
    public NV WorldPos(DemEnt e, int t, out bool ok)
    {
        ok = Sample(e, t, out var p, out var r, out var par);
        int depth = 0;
        while (ok && par != 0 && depth++ < 6 && ByUid.TryGetValue(par, out var pe))
        {
            if (!Sample(pe, t, out var pp, out var pr, out var ppar)) break;
            p = pp + NV.Transform(p, UnityEuler(pr));
            par = ppar;
        }
        return p;
    }
    public static System.Numerics.Quaternion UnityEuler(NV deg)
    {
        float d = MathF.PI / 180f;
        var qy = System.Numerics.Quaternion.CreateFromAxisAngle(NV.UnitY, deg.Y * d);
        var qx = System.Numerics.Quaternion.CreateFromAxisAngle(NV.UnitX, deg.X * d);
        var qz = System.Numerics.Quaternion.CreateFromAxisAngle(NV.UnitZ, deg.Z * d);
        return qy * qx * qz;   // Unity Quaternion.Euler: Z, then X, then Y
    }
    // view direction from Rust view angles (pitch x down-positive, yaw y), Unity space
    public static NV ViewDir(NV ang)
    {
        float p = ang.X * MathF.PI / 180f, y = ang.Y * MathF.PI / 180f;
        return new NV(MathF.Sin(y) * MathF.Cos(p), -MathF.Sin(p), MathF.Cos(y) * MathF.Cos(p));
    }
    // a player's view direction in the world: the view angles of a player standing on something (boat, ship, island
    // structure) are relative to it
    public NV WorldViewDir(DemPlayer p, int t)
    {
        if (!Sample(p.Ent, t, out _, out var ang, out var par)) return NV.UnitZ;
        var d = ViewDir(ang);
        if (par != 0 && ByUid.TryGetValue(par, out var pe)) d = NV.Transform(d, WorldRot(pe, t));
        return d;
    }
    public float EyeHeight(DemPlayer p, int t)
    {
        if (p.EyeH.Count > 0) { float h = p.EyeH.At(t, 1.5f); if (h > 0.3f) return h; }
        ulong mf = p.MFlags.At(t, 4);
        if ((mf & 0x1000) != 0 || p.Wounded(t)) return 0.5f;   // crawling / wounded
        if ((mf & 0x200) != 0) return 1.1f;   // mounted (seated)
        return (mf & 1) != 0 ? 0.9f : 1.5f;   // PlayerEyes: 1.5 m, ducked −0.6 m
    }

    // ------------------------------------------------------------------ bullets: trajectory + impact
    public static NV ShotPos(DemShot s, float tSec)
    {
        // Projectile.cs integration (velocity −= velocity·drag·dt; += gravity·gravityModifier·dt), closed form per axis
        float k = s.Drag;
        var g = new NV(0, -9.81f * s.Grav, 0);
        if (k < 1e-4f) return s.O + s.V * tSec + 0.5f * g * tSec * tSec;
        float e = MathF.Exp(-k * tSec);
        return s.O + (s.V - g / k) * ((1 - e) / k) + g / k * tSec;
    }

    // approximate bone heights on the player model (the bone frame itself is not in the demo)
    static float BoneHeight(string b)
    {
        if (b.Length == 0) return 0f;
        if (b.Contains("head") || b.Contains("eye") || b.Contains("jaw")) return 1.62f;
        if (b.Contains("neck")) return 1.5f;
        if (b.Contains("clavicle") || b.Contains("upperarm") || b.Contains("spine4")) return 1.38f;
        if (b.Contains("spine3") || b.Contains("spine2")) return 1.2f;
        if (b.Contains("forearm") || b.Contains("hand") || b.Contains("finger") || b.Contains("prop")) return 1.05f;
        if (b.Contains("spine1") || b.Contains("spine")) return 1.05f;
        if (b.Contains("pelvis") || b.Contains("hip")) return 0.92f;
        if (b.Contains("knee") || b.Contains("calf")) return 0.5f;
        if (b.Contains("thigh") || b.Contains("leg")) return 0.7f;
        if (b.Contains("foot") || b.Contains("toe") || b.Contains("ankle")) return 0.1f;
        return 1f;
    }
    void PlaceImpact(DemImpact im)
    {
        if (im.HitEnt == 0 || !ByUid.TryGetValue(im.HitEnt, out var e)) return;
        var root = WorldPos(e, im.T, out bool ok);
        if (!ok) return;
        if (e.Player != null)
        {
            Sample(e, im.T, out _, out var ang, out _);
            var yaw = System.Numerics.Quaternion.CreateFromAxisAngle(NV.UnitY, ang.Y * MathF.PI / 180f);
            im.Pos = root + new NV(0, im.Bone.Length > 0 ? BoneHeight(im.Bone) : 0f, 0) + (im.Bone.Length > 0 ? NV.Zero : NV.Transform(im.Local, yaw));
        }
        else
        {
            Sample(e, im.T, out _, out var rot, out var par);
            var q = WorldRot(e, im.T);
            im.Pos = root + NV.Transform(im.Local, q);
        }
    }
    public System.Numerics.Quaternion WorldRot(DemEnt e, int t)
    {
        var q = System.Numerics.Quaternion.Identity;
        int depth = 0;
        for (var cur = e; cur != null && depth++ < 6;)
        {
            if (!Sample(cur, t, out _, out var r, out var par)) break;
            q = UnityEuler(r) * q;
            cur = par != 0 && ByUid.TryGetValue(par, out var pe) ? pe : null;
        }
        return q;
    }

    void MatchShots()
    {
        // NPC weapons send no shooter id: the player standing at the muzzle
        foreach (var s in Shots) if (s.Shooter < 0) s.Shooter = NearestPlayer(s.O, s.T, -1, 3f);
        var bySrc = Impacts.GroupBy(i => i.Src).ToDictionary(g => g.Key, g => g.OrderBy(i => i.T).ToList());
        foreach (var s in Shots)
        {
            if (s.Shooter >= 0) Players[s.Shooter].Shots++;
            if (!bySrc.TryGetValue(s.Src, out var list)) continue;
            float speed = s.V.Length(); if (speed < 1f) continue;
            DemImpact best = null; float bestScore = float.MaxValue;
            foreach (var im in list)
            {
                if (im.Used || im.T < s.T - 30) continue;
                if (im.T > s.T + 4000) break;
                // closest approach of the trajectory to the impact point; the client reports a hit when its own copy of the
                // bullet arrives, so the effect can come a little before or after the ballistic flight time
                float dmin = float.MaxValue, at = 0f;
                for (float tt = 0f; tt <= 3f; tt += tt < 0.5f ? 0.004f : 0.01f)
                {
                    float d = NV.Distance(ShotPos(s, tt), im.Pos);
                    if (d < dmin) { dmin = d; at = tt; }
                    else if (d > dmin + 50f) break;
                }
                float lag = Math.Abs((im.T - s.T) / 1000f - at);
                if (lag > 0.6f + at) continue;
                float tol = (s.Src == 0 ? 1.0f : 1.6f) + 0.03f * NV.Distance(s.O, im.Pos);
                float score = dmin + lag * 2f;
                if (dmin < tol && score < bestScore) { bestScore = score; best = im; }
            }
            if (best == null) continue;
            best.Used = true;
            s.ImpactT = best.T; s.Impact = best.Pos; s.ImpactKind = best.Kind;
            { float dmin = float.MaxValue; for (float tt = 0f; tt <= 3f; tt += 0.002f) { float d = NV.Distance(ShotPos(s, tt), best.Pos); if (d < dmin) { dmin = d; s.Flight = tt; } else if (d > dmin + 50f) break; } }
            // a headshot effect at the same spot marks the hit as a headshot
            foreach (var im in list) if (!im.Used && im.Kind == "headshot" && Math.Abs(im.T - best.T) <= 60 && NV.Distance(im.Pos, best.Pos) < 1.5f) { im.Used = true; s.Headshot = true; }
            if (best.Kind is "flesh" or "headshot") s.Victim = NearestPlayer(best.Pos, best.T, s.Shooter, 2.2f);
        }
    }

    public int NearestPlayer(NV at, int t, int exclude, float maxD)
    {
        int bi = -1; float bd = maxD * maxD;
        foreach (var p in Players)
        {
            if (p.Ix == exclude || !p.Ent.Alive(t)) continue;
            var pp = WorldPos(p.Ent, t, out bool ok); if (!ok) continue;
            float d = Math.Min(NV.DistanceSquared(pp + new NV(0, 0.9f, 0), at), NV.DistanceSquared(pp + new NV(0, 1.5f, 0), at));
            if (d < bd) { bd = d; bi = p.Ix; }
        }
        return bi;
    }

    void BuildCombatEvents()
    {
        foreach (var s in Shots)
        {
            Events.Add(new DemEvent { T = s.T, Type = DemEv.Shot, Player = s.Shooter, Shot = s.Ix, Pos = s.O, Text = Pretty(s.Ammo) + (s.Silenced ? " (silenced)" : "") });
            if (s.Victim >= 0)
            {
                var v = Players[s.Victim];
                v.HitsTaken++;
                if (s.Shooter >= 0) { Players[s.Shooter].Hits++; if (s.Headshot) Players[s.Shooter].Headshots++; }
                Events.Add(new DemEvent { T = s.ImpactT, Type = s.Headshot ? DemEv.Headshot : DemEv.Hit, Player = s.Shooter, Other = s.Victim, Shot = s.Ix, Pos = s.Impact, Text = $"{NV.Distance(s.O, s.Impact):F0} m" });
            }
        }
        // hits the recorded player made (HitNotify on the victim) that no bullet explains (melee, arrows, missed matches)
        if (LocalPlayer != null)
            foreach (var (t, ei) in _hitNotify)
            {
                var victim = Ents[ei].Player;
                if (victim != null && Events.Any(ev => ev.Player == LocalPlayer.Ix && ev.Other == victim.Ix && (ev.Type is DemEv.Hit or DemEv.Headshot) && Math.Abs(ev.T - t) < 400)) continue;
                if (victim != null) { victim.HitsTaken++; LocalPlayer.Hits++; }
                Events.Add(new DemEvent { T = t, Type = DemEv.Hit, Player = LocalPlayer.Ix, Other = victim?.Ix ?? -1, Ent = ei, Pos = WorldPos(Ents[ei], t, out _), Text = victim == null ? Pretty(Ents[ei].Name) : "hit confirmed" });
            }
        // damage taken: Client_SetJustAttacked on a player (and DirectionalDamage for the recorded player: the attacker's position)
        foreach (var (t, pi) in _damaged)
        {
            if (Events.Any(ev => ev.Other == pi && (ev.Type is DemEv.Hit or DemEv.Headshot) && Math.Abs(ev.T - t) < 300)) continue;
            Events.Add(new DemEvent { T = t, Type = DemEv.Damaged, Player = pi, Pos = WorldPos(Players[pi].Ent, t, out _), Text = "took damage" });
        }
        foreach (var (t, pi, from, dmg) in _dirDamage)
        {
            int att = NearestPlayer(from - new NV(0, 1.5f, 0), t, pi, 3f);
            Events.Add(new DemEvent { T = t, Type = DemEv.Damaged, Player = pi, Other = att, Pos = from, Text = dmg > 0 ? $"{dmg} damage from {(att >= 0 ? Players[att].Name : "?")}" : "damage" });
        }
        // melee / weapon swings with no projectile (Attack signal on a held weapon)
        foreach (var (t, ei, pi) in _attacks)
        {
            if (pi < 0) continue;
            if (Shots.Any(s => s.Shooter == pi && Math.Abs(s.T - t) < 150)) continue;
            Events.Add(new DemEvent { T = t, Type = DemEv.Attack, Player = pi, Ent = ei, Pos = WorldPos(Ents[ei], t, out _), Text = Pretty(Ents[ei].Name) });
        }
        // deaths: health → 0, OnDied, a corpse with the player's SteamID, wounded state
        var deaths = new List<(int t, int pi, NV pos, string why)>();
        foreach (var p in Players)
        {
            for (int i = 0; i < p.Health.Count; i++)
                if (i > 0 && p.Health.V[i] <= 0f && p.Health.V[i - 1] > 0f) deaths.Add((p.Health.T[i], p.Ix, WorldPos(p.Ent, p.Health.T[i], out _), "health 0"));
            bool wounded = false;
            for (int i = 0; i < p.PFlags.Count; i++)
            {
                bool w = (p.PFlags.V[i] & (0x40 | 0x80000)) != 0;
                if (w && !wounded) Events.Add(new DemEvent { T = p.PFlags.T[i], Type = DemEv.Wounded, Player = p.Ix, Pos = WorldPos(p.Ent, p.PFlags.T[i], out _), Text = "wounded" });
                wounded = w;
            }
        }
        foreach (var (t, pi, why) in _died) deaths.Add((t, pi, WorldPos(Players[pi].Ent, t, out _), why));
        foreach (var e in Ents.Where(e => e.CorpseOf != 0 && BySteam.ContainsKey(e.CorpseOf))) deaths.Add((e.FirstSeen, BySteam[e.CorpseOf].Ix, e.Xf.Count > 0 ? e.Xf.P[0] : default, "corpse"));
        foreach (var (t, pos) in _deathFx) { int pi = NearestPlayer(pos, t, -1, 3f); if (pi >= 0) deaths.Add((t, pi, pos, "death")); }
        // only a player seen alive before (a corpse already lying there when the recording starts is not a death)
        deaths.RemoveAll(d => { var p = Players[d.pi]; return p.Health.Count == 0 ? d.t < 2 * KeyMs : !Enumerable.Range(0, p.Health.Count).Any(i => p.Health.T[i] < d.t && p.Health.V[i] > 0f); });
        deaths.Sort((a, b) => a.t.CompareTo(b.t));
        var lastDeath = new Dictionary<int, int>();
        foreach (var (t, pi, pos, why) in deaths)
        {
            if (lastDeath.TryGetValue(pi, out int lt) && t - lt < 8000) continue;   // the same death seen several ways
            lastDeath[pi] = t;
            var v = Players[pi]; v.Deaths++;
            // killer: whoever hit them last within 10 s
            var hit = Events.Where(ev => ev.Other == pi && (ev.Type is DemEv.Hit or DemEv.Headshot) && ev.Player >= 0 && ev.T <= t + 300 && ev.T >= t - 10000).OrderByDescending(ev => ev.T).FirstOrDefault();
            Events.Add(new DemEvent { T = t, Type = DemEv.Death, Player = pi, Other = hit?.Player ?? -1, Pos = pos, Text = hit != null ? $"killed by {Players[hit.Player].Name}" : "died" });
            if (hit != null) { Players[hit.Player].Kills++; Events.Add(new DemEvent { T = t, Type = DemEv.Kill, Player = hit.Player, Other = pi, Shot = hit.Shot, Pos = pos, Text = $"killed {v.Name}" + (hit.Type == DemEv.Headshot ? " (headshot)" : "") }); }
        }
        // respawns: health back above 0 after a death
        foreach (var p in Players)
            for (int i = 1; i < p.Health.Count; i++)
                if (p.Health.V[i] > 0f && p.Health.V[i - 1] <= 0f) Events.Add(new DemEvent { T = p.Health.T[i], Type = DemEv.Respawn, Player = p.Ix, Pos = WorldPos(p.Ent, p.Health.T[i], out _), Text = "respawned" });
    }

    void BuildKeyframes()
    {
        int nk = DurationMs / KeyMs + 1;
        var sets = new List<int>[nk];
        for (int k = 0; k < nk; k++) sets[k] = new List<int>();
        foreach (var e in Ents)
            for (int i = 0; i + 1 < e.Life.Count; i += 2)
            {
                int s = e.Life[i], en = e.Life[i + 1]; if (en <= s) continue;
                int k0 = Math.Clamp(s / KeyMs, 0, nk - 1), k1 = Math.Clamp((en == int.MaxValue ? DurationMs : en - 1) / KeyMs, 0, nk - 1);
                for (int k = k0; k <= k1; k++) if (sets[k].Count == 0 || sets[k][^1] != e.Ix) sets[k].Add(e.Ix);
            }
        KeyAlive = sets.Select(l => l.ToArray()).ToArray();
        KeyPacket = new int[nk];
        int pi = 0;
        for (int k = 0; k < nk; k++) { while (pi < PacketCount && PacketT[pi] < k * KeyMs) pi++; KeyPacket[k] = pi; }
    }

    // entities alive at t, via the keyframe index
    public void AliveAt(int t, List<DemEnt> outl)
    {
        outl.Clear();
        if (KeyAlive.Length == 0) return;
        int k = Math.Clamp(t / KeyMs, 0, KeyAlive.Length - 1);
        foreach (int i in KeyAlive[k]) { var e = Ents[i]; if (e.Alive(t)) outl.Add(e); }
    }

    // Reference for the seek test: replays the packets from the keyframe before t (or from the start) and returns each
    // entity's last local position. Must equal the indexed lookup (Sample) for every entity.
    public Dictionary<ulong, NV> ReplayPositions(int t, bool fromStart)
    {
        var res = new Dictionary<ulong, NV>();
        int k = Math.Clamp(t / KeyMs, 0, Math.Max(0, KeyPacket.Length - 1));
        int start = fromStart || KeyPacket.Length == 0 ? 0 : KeyPacket[k];
        if (!fromStart)   // keyframe state: the last sample before the keyframe time, then the packets after it
            foreach (int i in KeyAlive.Length > 0 ? KeyAlive[k] : Array.Empty<int>()) { var e = Ents[i]; int s = e.Xf.Find(k * KeyMs - 1); if (s >= 0) res[e.Uid] = e.Xf.P[s]; }
        for (int i = start; i < PacketCount && PacketT[i] <= t; i++)
        {
            int o = PacketOff[i], n = PacketLen[i]; if (n == 0) continue;
            int mt = _data[o] - 140;
            if (mt == 10 && n >= 33) res[BitConverter.ToUInt64(_data, o + 1)] = new NV(BitConverter.ToSingle(_data, o + 9), BitConverter.ToSingle(_data, o + 13), BitConverter.ToSingle(_data, o + 17));
            else if (mt == 5)
            {
                var r = new PB(_data, o + 5, n - 5); ulong uid = 0; NV p = default; bool hp = false, pl = false;
                while (r.More) { var (f, w) = r.Key(); if (f == 1) { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) uid = s.Var(); else s.Skip(gw); } } else if (f == 2) { var s = r.Sub(); while (s.More) { var (g, gw) = s.Key(); if (g == 1) { p = s.Vec(); hp = true; } else s.Skip(gw); } } else if (f == 3) { pl = true; r.Skip(w); } else r.Skip(w); }
                if (uid != 0 && hp && !(pl && LocalPlayer != null && LocalPlayer.Ent.Uid == uid && res.ContainsKey(uid))) res[uid] = p;
            }
            else if (mt == 15 && LocalPlayer != null)
            {
                var r = new PB(_data, o + 1, n - 1);
                while (r.More) { var (f, w) = r.Key(); if (f == 2) res[LocalPlayer.Ent.Uid] = r.Vec(); else r.Skip(w); }
            }
        }
        return res;
    }

    public string Summary()
    {
        int humans = Players.Count(p => !p.Npc);
        return $"{Path.GetFileName(FilePath)}: {PacketCount} packets, {DurationMs / 1000.0:F1} s, {Ents.Count} entities, {Players.Count} players ({humans} real, {Players.Count - humans} NPC), "
            + $"{Shots.Count} bullets ({Shots.Count(s => s.ImpactT >= 0)} with impact), {Ents.Count(e => e.Kind == DemKind.Projectile)} projectile entities, {Events.Count} events, {KeyAlive.Length} keyframes";
    }

    // ------------------------------------------------------------------ protobuf wire reader (SilentOrbit / Google wire format)
    public struct PB
    {
        readonly byte[] b; int p; readonly int end;
        public PB(byte[] buf, int off, int len) { b = buf; p = off; end = Math.Min(buf.Length, off + Math.Max(0, len)); }
        public bool More => p < end && b[p] != 0;
        public (int f, int w) Key() { ulong k = Var(); return ((int)(k >> 3), (int)(k & 7)); }
        public ulong Var()
        {
            ulong r = 0; int s = 0;
            while (true)
            {
                if (p >= end) throw new InvalidDataException("truncated varint");
                byte c = b[p++]; r |= (ulong)(c & 0x7f) << s;
                if (c < 0x80) return r;
                s += 7; if (s > 63) throw new InvalidDataException("bad varint");
            }
        }
        public float F32() { if (p + 4 > end) throw new InvalidDataException("truncated float"); float v = BitConverter.ToSingle(b, p); p += 4; return v; }
        public PB Sub() { int n = (int)Var(); if (n < 0 || p + n > end) throw new InvalidDataException("truncated message"); var s = new PB(b, p, n); p += n; return s; }
        public string Str() { int n = (int)Var(); if (n < 0 || p + n > end) throw new InvalidDataException("truncated string"); var s = Encoding.UTF8.GetString(b, p, n); p += n; return s; }
        public NV Vec()
        {
            var s = Sub(); float x = 0, y = 0, z = 0;
            while (s.More) { var (f, w) = s.Key(); if (w == 5) { float v = s.F32(); if (f == 1) x = v; else if (f == 2) y = v; else if (f == 3) z = v; } else s.Skip(w); }
            return new NV(x, y, z);
        }
        public void Skip(int w)
        {
            switch (w)
            {
                case 0: Var(); break;
                case 1: p += 8; break;
                case 2: { int n = (int)Var(); p += n; break; }
                case 5: p += 4; break;
                default: throw new InvalidDataException($"unknown wire type {w}");
            }
            if (p > end) throw new InvalidDataException("truncated field");
        }
    }
}
