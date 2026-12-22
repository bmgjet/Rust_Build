using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Co-op load test: lightweight bot players inside this editor (no rendering, no map load). Each bot opens its own TCP
// link to a host and speaks the real protocol: hello / password challenge, map download (timed, then dropped), presence
// while flying in circles (or idle), ping replies, and — for edit bots — a rock it places and then moves every second.
// A bot that is view-only still sends its edits, so the host's refusal can be counted (Denied). Bots never touch this
// editor's own map or session, so 1 editor + 30 bots runs on one machine.
public partial class Main
{
    sealed class CoopBot
    {
        public StreamPeerTcp Tcp; public string Name, Pass; public int Id = -1, Ix; public bool Edits, Moves;
        public byte[] In = new byte[64 * 1024]; public int InLen; public readonly Queue<byte[]> Out = new(); public int OutOff;
        public double T0, WelcomeAt, SnapAt, NextPres, NextPing, NextEdit, LastPresSent, LastRecv;
        public long BytesIn, BytesOut; public int Presences, PresFrames, Edits_, Denied, Acks, Seq, Moves_;
        public byte Role; public string Gone; public Vector3 Center; public float Radius, Phase, Speed;
        public double Rtt = -1; public int SpoofId = -1;
        public bool Play = false; public float Hp = 100f; public int Refused, Downs;   // play mode (CoopPlay.cs)
        public string RockId => $"{Id}:bot{Ix}.{(long)(T0 * 1000) % 1000000}";   // unique per run (a host keeps rocks of earlier sessions)
    }
    readonly List<CoopBot> _coopBots = new();
    double _coopBotTime; int _coopBotFrames;   // ms spent pumping bots (kept out of the host's own co-op cost)
    string _coopBotRock;

    void CoopBotsTick()
    {
        if (_coopBots.Count == 0) return;
        long t0 = Stopwatch.GetTimestamp();
        double now = CoopNow;
        foreach (var b in _coopBots) if (b.Gone == null) { try { CoopBotTick(b, now); } catch (System.Exception ex) { b.Gone = "error " + ex.Message; } }
        _coopBotTime += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency; _coopBotFrames++;
    }

    void CoopBotSend(CoopBot b, CoopMsg t, byte[] pl) { var f = Frame(t, pl); b.Out.Enqueue(f); }

    void CoopBotTick(CoopBot b, double now)
    {
        b.Tcp.Poll();
        var st = b.Tcp.GetStatus();
        if (st == StreamPeerTcp.Status.Error || st == StreamPeerTcp.Status.None) { b.Gone = st == StreamPeerTcp.Status.None ? "closed" : "error"; return; }
        if (st != StreamPeerTcp.Status.Connected) return;
        int avail = b.Tcp.GetAvailableBytes();
        if (avail > 0)
        {
            var r = b.Tcp.GetPartialData(avail);
            var data = (byte[])r[1];
            b.BytesIn += data.Length; b.LastRecv = now;
            if (b.InLen + data.Length > b.In.Length) System.Array.Resize(ref b.In, System.Math.Max(b.In.Length * 2, b.InLen + data.Length));
            System.Buffer.BlockCopy(data, 0, b.In, b.InLen, data.Length); b.InLen += data.Length;
            int pos = 0;
            while (b.InLen - pos >= 4)
            {
                int len = System.BitConverter.ToInt32(b.In, pos);
                if (len < 1 || b.InLen - pos - 4 < len) break;
                var t = (CoopMsg)b.In[pos + 4];
                var pl = new byte[len - 1]; System.Buffer.BlockCopy(b.In, pos + 5, pl, 0, len - 1);
                pos += 4 + len;
                CoopBotHandle(b, t, pl, now);
                if (b.Gone != null) return;
            }
            if (pos > 0) { System.Buffer.BlockCopy(b.In, pos, b.In, 0, b.InLen - pos); b.InLen -= pos; }
        }
        if (b.SnapAt > 0)
        {
            if (now >= b.NextPing) { b.NextPing = now + 1.0; CoopBotSend(b, CoopMsg.Ping, CoopPingBytes(1, now)); }
            if (now >= b.NextPres)
            {
                b.NextPres = now + 1.0 / 15.0;
                if (b.Moves || now - b.LastPresSent >= 1.0) { b.LastPresSent = now; CoopBotPresence(b, now); }
            }
            if (b.Edits && now >= b.NextEdit) { b.NextEdit = now + 1.0; CoopBotEdit(b); }
        }
        while (b.Out.Count > 0)
        {
            var f = b.Out.Peek();
            int n = f.Length - b.OutOff;
            var chunk = b.OutOff == 0 ? f : f.AsSpan(b.OutOff).ToArray();
            var r = b.Tcp.PutPartialData(chunk);
            if ((Error)(int)r[0] != Error.Ok) { b.Gone = "write error"; return; }
            int sent = (int)r[1]; b.OutOff += sent; b.BytesOut += sent;
            if (b.OutOff >= f.Length) { b.Out.Dequeue(); b.OutOff = 0; }
            if (sent < n) break;
        }
    }

    void CoopBotHandle(CoopBot b, CoopMsg t, byte[] pl, double now)
    {
        switch (t)
        {
            case CoopMsg.Challenge: CoopBotSend(b, CoopMsg.Auth, System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(b.Pass), pl)); break;
            case CoopMsg.Reject: { using var r = new BinaryReader(new MemoryStream(pl)); b.Gone = "rejected: " + r.ReadString(); break; }
            case CoopMsg.Bye: b.Gone = "bye"; break;
            case CoopMsg.Welcome: b.Id = System.BitConverter.ToInt32(pl, 0); b.WelcomeAt = now; break;
            case CoopMsg.Snapshot: if (b.SnapAt == 0) b.SnapAt = now; CoopBotSend(b, CoopMsg.Loaded, null); break;   // no map load: "loaded" at once
            case CoopMsg.Ping: if (pl.Length >= 9 && pl[0] == 1) CoopBotSend(b, CoopMsg.Ping, CoopPingBytes(2, System.BitConverter.ToDouble(pl, 1))); else if (pl.Length >= 9 && pl[0] == 2) b.Rtt = now - System.BitConverter.ToDouble(pl, 1); break;
            case CoopMsg.Presence: b.Presences++; b.PresFrames++; break;
            case CoopMsg.PresenceBatch: if (pl.Length >= 4) b.Presences += System.BitConverter.ToInt32(pl, 0); b.PresFrames++; break;
            case CoopMsg.EditAck: b.Acks++; break;
            case CoopMsg.Roles:
            {
                using var r = new BinaryReader(new MemoryStream(pl));
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++) { int id = r.ReadInt32(); byte role = r.ReadByte(); if (id == b.Id) b.Role = role; }
                break;
            }
            case CoopMsg.Denied: b.Denied++; break;
            case CoopMsg.PvpFx: case CoopMsg.PvpState: CoopBotPvpIn(b, t, pl); break;   // CoopPvp.cs
            case CoopMsg.PlayEvent:
            {
                using var r = new BinaryReader(new MemoryStream(pl));
                byte k = r.ReadByte();
                if (k == 3) b.Refused++;
                else if (k == 1) { int tg = r.ReadInt32(); float hp = r.ReadSingle(); if (tg == b.Id) { b.Hp = hp; if (hp <= 0f) { b.Downs++; CoopBotDown(b, now); } } }   // down: respawn after the delay (CoopPvp.cs)
                break;
            }
            case CoopMsg.Prefabs: case CoopMsg.Terrain: case CoopMsg.Paths: case CoopMsg.Entity: case CoopMsg.CustomTopo:
                if (pl.Length >= 8 && System.BitConverter.ToInt32(pl, 0) == b.Id) b.Acks++; else b.Edits_++;
                break;
            default: CoopAdminBotMsg(b, t, pl); break;   // CoopChat.cs: private messages a bot got (verifier)
        }
    }

    void CoopBotPresence(CoopBot b, double now)
    {
        float a = b.Phase + (b.Moves ? (float)(now * b.Speed / b.Radius) : 0f);
        var p = b.Center + new Vector3(Mathf.Cos(a) * b.Radius, 0, Mathf.Sin(a) * b.Radius);
        var pl = Bytes(w =>
        {
            w.Write(b.SpoofId >= 0 ? b.SpoofId : b.Id); w.Write(now);   // SpoofId: verifier, claims to be someone else
            CoopWV(w, p); w.Write(-a); w.Write(-0.3f);
            CoopBotTool(b, w, p, now);   // tool (CoopPvp.cs: optional planner ghost)
            w.Write((byte)(b.Play ? 1 : 0)); w.Write((byte)(b.Play ? 1 : 0)); CoopWV(w, p); CoopWV(w, b.Moves ? new Vector3(-Mathf.Sin(a), 0, Mathf.Cos(a)) * b.Speed : Vector3.Zero); w.Write(-a);
        });
        CoopBotSend(b, CoopMsg.Presence, pl);
    }

    // Edit bot: one rock of its own, placed once, then moved a little every second.
    void CoopBotEdit(CoopBot b)
    {
        if (_coopBotRock == null) return;
        b.Moves_++;
        var at = b.Center + new Vector3((b.Moves_ % 10) * 2f, SampleTerrain(b.Center.X, b.Center.Z), 0);
        var rec = new CoopPrefRec { Path = _coopBotRock, Pid = pool.TryGetId(_coopBotRock) ?? 0, Xf = new GTransform(Basis.Identity, at), Cat = "Decor" };
        var body = CoopEncodePrefabs(new List<(string, CoopPrefRec)> { (b.RockId, rec) }, new List<string>(), false);
        CoopBotSend(b, CoopMsg.Prefabs, CoopEditFrame(b.Id, ++b.Seq, body));
    }


    CoopBot CoopBotNew(string host, int port, string pass, string name, bool edits, bool moves)
    {
        _coopBotRock ??= pool?.Paths.FirstOrDefault(p => p.EndsWith("rock_formation_small_a.prefab"));
        var tcp = new StreamPeerTcp();
        if (tcp.ConnectToHost(host, port) != Error.Ok) return null;
        int ix = _coopBots.Count;
        var rnd = new System.Random(1234 + ix * 7919);
        var b = new CoopBot
        {
            Tcp = tcp, Ix = ix, Name = name ?? $"Bot {ix + 1}", Pass = pass, Edits = edits, Moves = moves,
            T0 = CoopNow, Center = new Vector3((float)(rnd.NextDouble() - 0.5) * 600f, 60f, (float)(rnd.NextDouble() - 0.5) * 600f), Radius = 20f + (float)rnd.NextDouble() * 80f,
            Phase = (float)(rnd.NextDouble() * Mathf.Tau), Speed = 6f + (float)rnd.NextDouble() * 10f,
        };
        CoopBotSend(b, CoopMsg.Hello, Bytes(w => { w.Write(CoopProtocol); w.Write(b.Name); w.Write(CoopSuits[b.Ix % CoopSuits.Length].path); }));
        _coopBots.Add(b);
        return b;
    }

    double _coopBotSpanStart; long _coopBotIn0, _coopBotOut0; int _coopBotPres0;


}
