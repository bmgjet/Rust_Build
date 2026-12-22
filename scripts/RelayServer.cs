using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;
using NV = System.Numerics.Vector3;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using RandomNumberGenerator = System.Security.Cryptography.RandomNumberGenerator;
using HttpClient = System.Net.Http.HttpClient;

namespace RustBuild;

// Relay Server (admin) mode: control a running Rust server from the editor.
//  • Rust Relay (RelayRecv.cs): the server pushes its map, a save snapshot, prefab names and the live network stream
//    (entities, positions, effects, console / chat) to a receiver this editor runs. Push only — nothing goes back.
//  • Web RCON (RelayRcon.cs): every command (kick, ban, give, teleport, convars, console…) goes over RCON; with RCON up the
//    editor can point the server's relay at itself (relay.cfg_server_url / token / fake player + relay.restart).
//  • The live world (RelayLive.cs) is drawn by the Demo Player renderer over the server's map (opened when it arrives).
// Everything that changes the server is confirmed (unless "Ask before changing the server" is off) and written to
// relay_admin.log. Secrets (RCON password, relay token) are kept encrypted in rustbuild_relay.cfg and never printed.
// UI: RelayUi.cs. Verifier: RelayVerify.cs.
public partial class Main
{
    sealed class RelayProfile
    {
        public string Name { get; set; } = "My server";
        public string RconHost { get; set; } = "127.0.0.1"; public int RconPort { get; set; } = 28016; public bool RconSecure { get; set; }
        public string RconPass { get; set; } = ""; public bool RememberPass { get; set; } = true;
        public bool UseRelay { get; set; } = true; public string Bind { get; set; } = "0.0.0.0"; public int ListenPort { get; set; } = 28090;
        public string Token { get; set; } = ""; public string PublicAddress { get; set; } = "";
        public bool OnlyServer { get; set; } = true; public bool AutoSetup { get; set; } = true; public bool EncryptAll { get; set; }
        public bool StopRelayOnDisconnect { get; set; } = true;
    }
    sealed class RelayCfg
    {
        public List<RelayProfile> Profiles { get; set; } = new();
        public string Last { get; set; } = "";
        public bool Confirm { get; set; } = true;
        public bool AutoOpenMap { get; set; } = true;
    }
    sealed class RlPlayer { public ulong Steam; public string Name = "", Address = ""; public int Ping = -1, Connected; public float Health = -1; public NV Pos; public ulong Team, Entity; public bool Muted; public float Violation; }
    sealed class RlLog { public DateTime At; public string What = "", Cmd = "", Result = ""; public bool Ok; }
    sealed class RlConvar { public string Name = "", Help = "", Value = ""; }

    static string RelayCfgPath => UserFile("rustbuild_relay.cfg");
    static string RelayKeyPath => UserFile("rustbuild_relay.key");
    static string RelayLogPath => UserFile("relay_admin.log");
    static string RelayDataDir => UserFile("relay");

    RelayCfg _rlCfg; RelayProfile _rlProf;
    RelayReceiver _rlRecv; RelayRcon _rlRcon; RelayLive _rlLive;
    string _rlPass = "", _rlToken = "";   // in memory only while connected
    bool _rlActive, _rlView = true, _rlViewOwned, _rlMapLoading, _rlWasOnline;
    Dictionary<uint, string> _rlManifest, _rlPoolStr;
    string _rlMapPath = "", _rlSavPath = "", _rlMapOpened = "", _rlStatus = "";
    readonly Dictionary<ulong, RlPlayer> _rlPlayers = new();
    Dictionary<string, string> _rlInfo = new();
    readonly List<RlConvar> _rlConvars = new();
    readonly List<RlLog> _rlLog = new();
    readonly List<string> _rlConsole = new(), _rlChat = new();
    readonly List<RelayLive.LiveEvent> _rlEvents = new();
    double _rlNextPoll, _rlNextInfo, _rlRetryAt; int _rlRetries; bool _rlPolling;
    double _rlClockOff = double.NaN; int _rlClockNow = -1;
    int _rlConsoleVer, _rlChatVer, _rlEventVer, _rlLogVer;   // bumped on change (UI redraws)

    // ------------------------------------------------------------------ profiles
    void RelayLoadCfg()
    {
        if (_rlCfg != null) return;
        try { if (File.Exists(RelayCfgPath)) _rlCfg = JsonSerializer.Deserialize<RelayCfg>(File.ReadAllText(RelayCfgPath)); } catch (Exception e) { GD.Print("[relay] settings: " + e.Message); }
        _rlCfg ??= new RelayCfg();
    }
    void RelaySaveCfg()
    {
        try { File.WriteAllText(RelayCfgPath, JsonSerializer.Serialize(_rlCfg, new JsonSerializerOptions { WriteIndented = true })); if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(RelayCfgPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception e) { GD.Print("[relay] settings not saved: " + e.Message); }
    }
    string RelaySecret(string stored) => RelayCrypto.Unprotect(stored, RelayKeyPath);
    string RelayProtect(string plain) => RelayCrypto.Protect(plain, RelayKeyPath);

    // every IPv4 address of this PC (for "the address the server uses to reach this PC")
    static List<string> RelayLocalAddresses()
    {
        var l = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var a in ni.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork) l.Add(a.Address.ToString());
            }
        }
        catch { }
        l.Add("127.0.0.1");
        return l.Distinct().ToList();
    }
    static bool RelayIsLocalHost(string h) => h is "127.0.0.1" or "localhost" or "::1";

    string RelayMask(string s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        if (_rlToken.Length > 0) s = s.Replace(_rlToken, "••••••");
        if (_rlPass.Length > 0) s = s.Replace(_rlPass, "••••••");
        return s;
    }

    // ------------------------------------------------------------------ connect / disconnect
    // prof: settings; pass / token: the secrets (plain, in memory)
    async Task<string> RelayConnect(RelayProfile prof, string pass, string token)
    {
        RelayDisconnect(false);
        _rlProf = prof; _rlPass = pass ?? ""; _rlToken = token ?? "";
        _rlActive = true; _rlStatus = "connecting";
        _rlPlayers.Clear(); _rlInfo = new(); _rlConvars.Clear(); _rlEvents.Clear(); _rlConsole.Clear(); _rlChat.Clear();
        _rlManifest = null; _rlPoolStr = null; _rlMapPath = _rlSavPath = ""; _rlClockOff = double.NaN; _rlClockNow = -1; _rlRetries = 0; _rlWasOnline = false;
        _rlLive = new RelayLive { Pool = RelayPool };
        var errors = new List<string>();
        if (prof.UseRelay)
        {
            if (_rlToken.Length < 16) errors.Add("the relay token is missing or shorter than 16 characters");
            else
            {
                _rlRecv = new RelayReceiver { BindAddress = prof.Bind, Port = prof.ListenPort, Token = _rlToken, DataDir = RelayDataDir, AllowFrom = prof.OnlyServer && !string.IsNullOrWhiteSpace(prof.RconHost) ? RelayResolve(prof.RconHost) : "" };
                var live = _rlLive;
                _rlRecv.OnPacket = (ticks, p) => live.Decode(ticks, p);
                if (!_rlRecv.Start()) { errors.Add($"cannot listen on {prof.Bind}:{prof.ListenPort} for the relay — {_rlRecv.ListenError} (another program uses the port?)"); _rlRecv = null; }
            }
        }
        if (!string.IsNullOrWhiteSpace(prof.RconHost))
        {
            _rlRcon = new RelayRcon { Host = prof.RconHost.Trim(), Port = prof.RconPort, Password = _rlPass, Secure = prof.RconSecure };
            RelayConsole($"Connecting to RCON {prof.RconHost}:{prof.RconPort}…");
            if (await _rlRcon.Connect()) { _rlWasOnline = true; RelayConsole("RCON connected."); _rlNextPoll = _rlNextInfo = 0; }
            else errors.Add(_rlRcon.LastError);
        }
        if (_rlRecv == null && (_rlRcon == null || !_rlRcon.Online)) { string e = string.Join("; ", errors); RelayDisconnect(false); _rlStatus = "failed: " + e; return e.Length > 0 ? e : "nothing to connect: give an RCON address or turn the relay receiver on"; }
        foreach (var e in errors) RelayEvent("error", e);
        GD.Print($"[relay] connected: rcon={(_rlRcon?.Online ?? false)} receiver={(_rlRecv?.Listening ?? false)} {prof.Bind}:{prof.ListenPort}");
        if (_rlRcon?.Online == true && _rlRecv != null && prof.AutoSetup) RelaySetupServerRelay(false);
        _rlStatus = "connected";
        return errors.Count == 0 ? "" : string.Join("; ", errors);
    }

    static string RelayResolve(string host)
    {
        host = host.Trim();
        if (System.Net.IPAddress.TryParse(host, out _)) return host == "localhost" ? "127.0.0.1" : host;
        try { var a = System.Net.Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork); return a?.ToString() ?? ""; } catch { return ""; }
    }

    public void RelayDisconnect(bool stopServerRelay)
    {
        if (stopServerRelay && _rlRcon?.Online == true && _rlRecv != null) { try { _ = _rlRcon.Command("relay.shutdown", 3000); RelayLogAdd("Stop the server's relay", "relay.shutdown", "sent", true); } catch { } }
        RelayViewStop();
        _rlRecv?.Stop(); _rlRecv = null;
        _rlRcon?.Close(); _rlRcon = null;
        _rlActive = false; _rlPass = ""; _rlToken = ""; _rlStatus = "disconnected";
        _rlLive = null;
    }

    // relay.* convars over RCON so the server streams to this editor
    string RelayServerUrl() { var a = string.IsNullOrWhiteSpace(_rlProf.PublicAddress) ? (RelayIsLocalHost(_rlProf.RconHost) ? "127.0.0.1" : RelayLocalAddresses().First()) : _rlProf.PublicAddress.Trim(); return $"http://{a}:{_rlRecv?.Port ?? _rlProf.ListenPort}"; }
    void RelaySetupServerRelay(bool fromButton)
    {
        if (_rlRcon?.Online != true || _rlRecv == null) { Notify("Needs both RCON and the relay receiver.", LogWarn); return; }
        string url = RelayServerUrl();
        var cmds = new List<string>
        {
            "relay.cfg_server_url " + RelayRcon.Q(url),
            "relay.cfg_server_auth_token " + RelayRcon.Q(_rlToken),
            "relay.cfg_fakeplayer true",
            "relay.cfg_sendconsoledata true",
            "relay.cfg_encryptpackets " + (_rlProf.EncryptAll ? "true" : "false"),
            "relay.restart",
        };
        RelayAdminMany($"Point the server's Rust Relay at this editor ({url}) with the invisible relay player, and restart the relay", cmds);
    }

    // ------------------------------------------------------------------ admin commands
    // what: human description; cmd: the RCON command. changes = false: read-only (no confirmation, not logged).
    void RelayAdmin(string what, string cmd, Action<string> done = null, bool changes = true)
    {
        if (_rlRcon?.Online != true) { Notify("RCON is not connected — server commands are not available.", LogWarn); return; }
        if (!changes) { _ = RelayRun(what, cmd, done, false); return; }
        RelayConfirm(what, new[] { cmd }, () => _ = RelayRun(what, cmd, done, true));
    }
    void RelayAdminMany(string what, List<string> cmds)
    {
        if (_rlRcon?.Online != true) { Notify("RCON is not connected.", LogWarn); return; }
        RelayConfirm(what, cmds.ToArray(), async () => { foreach (var c in cmds) await RelayRun(what, c, null, true); });
    }
    async Task<string> RelayRun(string what, string cmd, Action<string> done, bool log)
    {
        string res; bool ok;
        try { res = await _rlRcon.Command(cmd, 15000); ok = true; }
        catch (Exception e) { res = "failed: " + e.GetBaseException().Message; ok = false; }
        if (log)
        {
            RelayLogAdd(what, cmd, res, ok);
            RelayConsole($"> {RelayMask(cmd)}");
            if (!string.IsNullOrWhiteSpace(res)) { RelayConsole(RelayMask(res)); RelayScanLog(res); }
        }
        if (!ok) Notify($"{what}: {res}", LogWarn);
        try { done?.Invoke(res); } catch (Exception e) { GD.Print("[relay] " + e.Message); }
        return res;
    }

    ConfirmationDialog _rlConfirmDlg;
    void RelayConfirm(string what, string[] cmds, Action yes)
    {
        RelayLoadCfg();
        if (!_rlCfg.Confirm || _rlNoConfirm) { yes(); return; }
        _rlConfirmDlg?.QueueFree();
        var d = new ConfirmationDialog { Title = "Change the server?", OkButtonText = "Do it", Exclusive = true };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 10);
        vb.AddChild(new Label { Text = what, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(520, 0) });
        var cl = new Label { Text = $"Server {_rlProf?.RconHost}:{_rlProf?.RconPort}, command{(cmds.Length > 1 ? "s" : "")}:\n  " + string.Join("\n  ", cmds.Select(RelayMask)), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(520, 0) };
        cl.AddThemeColorOverride("font_color", new Color(0.75f, 0.82f, 0.92f));
        vb.AddChild(cl);
        var skip = new CheckBox { Text = "Don't ask again (the Overview tab turns it back on)" };
        vb.AddChild(skip);
        d.AddChild(vb);
        d.Confirmed += () => { if (skip.ButtonPressed) { _rlCfg.Confirm = false; RelaySaveCfg(); RelayUiRefreshAll(); } yes(); };
        d.Canceled += () => RelayLogAdd(what, string.Join(" ; ", cmds), "cancelled", false);
        AddChild(d); _rlConfirmDlg = d;
        d.PopupCentered(new Vector2I(560, 0));
    }

    void RelayLogAdd(string what, string cmd, string result, bool ok)
    {
        var e = new RlLog { At = DateTime.Now, What = what, Cmd = RelayMask(cmd), Result = RelayMask((result ?? "").Split('\n')[0]), Ok = ok };
        _rlLog.Add(e); if (_rlLog.Count > 2000) _rlLog.RemoveAt(0);
        _rlLogVer++;
        try { File.AppendAllText(RelayLogPath, $"{e.At:yyyy-MM-dd HH:mm:ss}\t{_rlProf?.RconHost}:{_rlProf?.RconPort}\t{(ok ? "ok" : "not done")}\t{e.What}\t{e.Cmd}\t{e.Result}\n"); } catch { }
    }
    void RelayConsole(string s) { foreach (var l in (s ?? "").Replace("\r", "").Split('\n')) { _rlConsole.Add(l); } while (_rlConsole.Count > 3000) _rlConsole.RemoveAt(0); _rlConsoleVer++; }
    void RelayEvent(string kind, string text, NV? pos = null) { _rlEvents.Add(new RelayLive.LiveEvent { Kind = kind, Text = text, Pos = pos ?? default, HasPos = pos.HasValue }); if (_rlEvents.Count > 3000) _rlEvents.RemoveAt(0); _rlEventVer++; }

    // read-only console commands (no confirmation): everything else may change the server
    static readonly HashSet<string> RelayReadOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "serverinfo", "global.serverinfo", "playerlist", "global.playerlist", "playerlistids", "find", "commands.find", "users", "global.users", "sleepingusers", "banlist", "banlistex", "listid", "bans", "global.bans",
        "mutelist", "teaminfo", "version", "global.version", "sysinfo", "relay.status", "print_rcon_failed_logins", "print_rcon_bans", "print_rcon_clients", "echo", "help", "global.status", "players", "global.players", "buildinfo", "stats",
    };
    static bool RelayIsReadOnly(string cmd)
    {
        var a = RelayLive.Tokens(cmd ?? "");
        if (a.Count == 0) return true;
        if (RelayReadOnly.Contains(a[0])) return true;
        return a.Count == 1 && a[0].Contains('.') && !a[0].StartsWith("relay.", StringComparison.OrdinalIgnoreCase) && !RelayLooksLikeAction(a[0]);   // "server.hostname" alone prints a convar
    }
    static bool RelayLooksLikeAction(string n) { var l = n.ToLowerInvariant(); return l.EndsWith(".save") || l.EndsWith(".restart") || l.EndsWith(".quit") || l.Contains("kill") || l.Contains("kick") || l.Contains("ban") || l.Contains("writecfg") || l.Contains("clear") || l.Contains("spawn") || l.Contains("reset") || l.Contains("wipe") || l.EndsWith(".shutdown"); }

    // ------------------------------------------------------------------ per frame (Main._Process hook)
    void RelayTick(double delta)
    {
        if (!_rlActive) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (_rlRecv != null) while (_rlRecv.Events.TryDequeue(out var ev)) RelayOnRecv(ev);
        if (_rlRcon != null)
        {
            int n = 0;
            while (n++ < 400 && _rlRcon.Inbox.TryDequeue(out var m)) RelayOnRcon(m);
            if (_rlRcon.State == RelayRcon.St.Failed && _rlWasOnline && !_rlRcon.AuthRefused && now >= _rlRetryAt && !_rlPolling) _ = RelayRconRetry();
            else if (_rlRcon.Online && !_rlPolling && now >= _rlNextPoll) _ = RelayPoll(now >= _rlNextInfo);
        }
        if (_rlLive != null)
        {
            if (_rlLive.BaseCount != _rlBaseShown) { _rlBaseShown = _rlLive.BaseCount; RelayEvent("relay", $"the world from the save snapshot: {_rlBaseShown:N0} entities (the live stream updates what players can see)"); }
            int backlog = _rlLive.Queue.Count;
            _rlLive.Apply(backlog > 20000 ? 25 : backlog > 2000 ? 12 : 5);
            foreach (var e in _rlLive.TakeEvents()) { _rlEvents.Add(e); _rlEventVer++; }
            if (_rlEvents.Count > 3000) _rlEvents.RemoveRange(0, _rlEvents.Count - 3000);
            // with RCON up its chat feed has every message (team chat once, channel, SteamID): the relay's copy is skipped
            while (_rlLive.ChatLines.Count > 0) { var l = _rlLive.ChatLines.Dequeue(); if (_rlRcon?.Online == true) continue; _rlChat.Add(l); _rlChatVer++; }
            while (_rlLive.ConsoleLines.Count > 0) { var l = _rlLive.ConsoleLines.Dequeue(); if (_rlShowRelayConsole) RelayConsole("[relay] " + l); }
            if (_rlChat.Count > 2000) _rlChat.RemoveRange(0, _rlChat.Count - 2000);
            RelayViewTick(delta);
        }
        RelayUiTick(now);
    }
    bool _rlShowRelayConsole; int _rlBaseShown;

    async Task RelayRconRetry()
    {
        _rlPolling = true;
        try
        {
            _rlRetries++;
            RelayConsole($"RCON connection lost — reconnecting (try {_rlRetries})…");
            if (await _rlRcon.Connect()) { _rlRetries = 0; RelayConsole("RCON reconnected."); RelayEvent("server", "RCON reconnected"); }
            else
            {
                _rlRetryAt = Time.GetTicksMsec() / 1000.0 + Math.Min(60, 2 << Math.Min(5, _rlRetries));
                if (_rlRcon.AuthRefused) { RelayEvent("error", "RCON refused the password on reconnect — not retrying"); Notify("RCON refused the password — reconnect from the Relay window.", LogError); }
            }
        }
        finally { _rlPolling = false; }
    }

    public async Task RelayReconnect()
    {
        if (_rlProf == null) return;
        if (_rlRcon != null && !_rlRcon.Online) { _rlRcon.Password = _rlPass; _rlRetries = 0; await RelayRconRetry(); }
        if (_rlRecv != null && !_rlRecv.Listening) _rlRecv.Start();
    }

    async Task RelayPoll(bool info)
    {
        _rlPolling = true;
        double now = Time.GetTicksMsec() / 1000.0;
        _rlNextPoll = now + 5;
        try
        {
            var pl = await _rlRcon.Command("playerlist", 8000);
            RelayParsePlayers(pl);
            if (info) { _rlNextInfo = now + 15; RelayParseInfo(await _rlRcon.Command("serverinfo", 8000)); }
        }
        catch (Exception e) { if (_rlRcon?.Online == true) RelayConsole("poll: " + e.GetBaseException().Message); }
        finally { _rlPolling = false; }
    }

    void RelayParsePlayers(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            var seen = new HashSet<ulong>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (!ulong.TryParse(JStr(e, "SteamID"), out var id)) continue;
                if (id < 10_000_000 && JStr(e, "DisplayName") == "RustRelay") continue;   // the relay's own invisible player (listed with bots shown)
                seen.Add(id);
                if (!_rlPlayers.TryGetValue(id, out var p)) { _rlPlayers[id] = p = new RlPlayer { Steam = id }; }
                p.Name = JStr(e, "DisplayName"); p.Address = JStr(e, "Address");
                p.Ping = (int)JNum(e, "Ping", -1); p.Connected = (int)JNum(e, "ConnectedSeconds", 0); p.Health = (float)JNum(e, "Health", -1);
                p.Violation = (float)JNum(e, "ViolationLevel", 0); p.Muted = e.TryGetProperty("IsMuted", out var mu) && mu.ValueKind == JsonValueKind.True;
                p.Entity = (ulong)JNum(e, "EntityId", 0); p.Team = (ulong)JNum(e, "TeamID", 0);
                if (e.TryGetProperty("Position", out var pos) && pos.ValueKind == JsonValueKind.Object) p.Pos = new NV((float)JNum(pos, "x", 0), (float)JNum(pos, "y", 0), (float)JNum(pos, "z", 0));
            }
            foreach (var k in _rlPlayers.Keys.Where(k => !seen.Contains(k)).ToList()) _rlPlayers.Remove(k);
            _rlPlayersVer++;
            RelayRconPlayersToWorld();
        }
        catch (Exception e) { RelayConsole("playerlist: " + e.Message); }
    }
    int _rlPlayersVer;

    // Online players the relay stream does not carry (RCON only, or the stream not sending them) are drawn at the position
    // RCON's playerlist reports (every 5 s); a player the stream sends keeps the stream's data.
    void RelayRconPlayersToWorld()
    {
        var lv = _rlLive;
        if (lv == null) return;
        uint prefab = RelayPrefabId("assets/prefabs/player/player.prefab");
        foreach (var p in _rlPlayers.Values)
        {
            if (p.Entity == 0 || p.Pos == default) continue;
            if (lv.D.ByUid.TryGetValue(p.Entity, out var e) && e.Snaps > 0 && e.Open && lv.NowMs - (e.Xf.Count > 0 ? e.Xf.T[^1] : 0) < 15000) continue;
            lv.Queue.Enqueue(new RelayLive.Rec { K = RelayLive.RK.Snap, Uid = p.Entity, Prefab = prefab, Pos = p.Pos, HasPos = true, HasPlayer = true, Name = p.Name, Steam = p.Steam, Health = p.Health, Base = true, T = lv.NowMs, Raw = Array.Empty<byte>() });
        }
    }
    readonly Dictionary<string, uint> _rlPrefabIds = new();
    uint RelayPrefabId(string path)
    {
        if (_rlPrefabIds.TryGetValue(path, out var id)) return id;
        id = 0;
        if (_rlManifest != null) foreach (var kv in _rlManifest) if (kv.Value == path) { id = kv.Key; break; }
        if (id == 0) id = pool?.TryGetId(path) ?? 0;
        if (id != 0) _rlPrefabIds[path] = id;
        return id;
    }
    void RelayParseInfo(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var d = new Dictionary<string, string>();
            foreach (var p in doc.RootElement.EnumerateObject()) d[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString();
            _rlInfo = d;
        }
        catch { }
    }
    static string JStr(JsonElement e, string n) => e.TryGetProperty(n, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()) : "";
    static double JNum(JsonElement e, string n, double def) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : def;

    // console "find ." → convars (" name   description (value)")
    public async Task RelayLoadConvars()
    {
        if (_rlRcon?.Online != true) return;
        string txt;
        try { txt = await _rlRcon.Command("find .", 20000); } catch (Exception e) { Notify("Could not read the convars: " + e.GetBaseException().Message, LogWarn); return; }
        _rlConvars.Clear();
        bool vars = false;
        foreach (var raw in txt.Replace("\r", "").Split('\n'))
        {
            if (raw.StartsWith("Variables:")) { vars = true; continue; }
            if (raw.StartsWith("Commands:")) { vars = false; continue; }
            if (!vars || raw.Length < 3) continue;
            var l = raw.Trim();
            int sp = l.IndexOf(' '); if (sp < 0) continue;
            string name = l[..sp], rest = l[sp..].Trim();
            int open = rest.LastIndexOf(" (");
            string val = "", help = rest;
            if (rest.EndsWith(")") && open >= 0) { val = rest[(open + 2)..^1]; help = rest[..open].Trim(); }
            else if (rest.StartsWith("(") && rest.EndsWith(")")) { val = rest[1..^1]; help = ""; }
            _rlConvars.Add(new RlConvar { Name = name, Help = help, Value = val });
        }
        _rlConvarVer++;
        GD.Print($"[relay] {_rlConvars.Count} convars");
    }
    int _rlConvarVer;

    void RelayOnRcon(RelayRcon.Msg m)
    {
        if (m.Type == "Chat")
        {
            try
            {
                using var doc = JsonDocument.Parse(m.Text);
                var e = doc.RootElement;
                int ch = (int)JNum(e, "Channel", 0);
                string chn = ch switch { 1 => "[team] ", 2 => "[server] ", 3 => "[cards] ", 4 => "[local] ", 5 => "[clan] ", _ => "" };
                _rlChat.Add($"{DateTime.Now:HH:mm:ss}  {chn}{RelayLive.Clean(JStr(e, "Username"))}: {RelayLive.Clean(JStr(e, "Message"))}"); _rlChatVer++;
            }
            catch { _rlChat.Add(m.Text); _rlChatVer++; }
            return;
        }
        var t = m.Text ?? "";
        RelayConsole((m.Type is "Error" ? "[error] " : m.Type is "Warning" ? "[warning] " : "") + RelayMask(t));
        RelayScanLog(t);
    }
    // events from the server log (broadcast lines and command replies)
    void RelayScanLog(string t)
    {
        if (t.Contains(" joined [")) RelayEvent("join", t.Trim());
        else if (t.Contains(" disconnecting: ")) RelayEvent("leave", t.Trim());
        else if (t.Contains(" was killed by ") || t.Contains(" died (")) RelayEvent("death", t.Trim(), RelayLogPos(t));
        else if (t.StartsWith("Kicked: ") || t.StartsWith("Kickbanned") || t.StartsWith("Banned User")) RelayEvent("admin", t.Trim());
        else if (t.Contains("[Rust Relay] DISABLED")) { RelayEvent("error", t.Trim()); Notify("The server stopped its relay: " + t.Trim(), LogWarn); }
    }
    // "… at (x, y, z)" in a death line
    static NV? RelayLogPos(string t)
    {
        var m = System.Text.RegularExpressions.Regex.Match(t, @"at \((-?[\d\.]+), (-?[\d\.]+), (-?[\d\.]+)\)");
        if (!m.Success) return null;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        return new NV(float.Parse(m.Groups[1].Value, ci), float.Parse(m.Groups[2].Value, ci), float.Parse(m.Groups[3].Value, ci));
    }

    void RelayOnRecv(RelayReceiver.Evt ev)
    {
        GD.Print("[relay] " + RelayMask(ev.Text));
        switch (ev.Type)
        {
            case RelayReceiver.Ev.Manifest: _rlManifest = ev.Dict; RelayEvent("relay", ev.Text); break;
            case RelayReceiver.Ev.StringPool: _rlPoolStr = ev.Dict; RelayEvent("relay", ev.Text); break;
            case RelayReceiver.Ev.Wipe:
                RelayEvent("relay", "relay session (wipe id) " + ev.Text);
                if (_rlLive != null && _rlLive.D.Ents.Count > 0)
                {
                    // a different wipe = a different world: start the live view over
                    RelayViewStop();
                    var live = new RelayLive { Pool = RelayPool };
                    _rlLive = live;
                    if (_rlRecv != null) _rlRecv.OnPacket = (ticks, p) => live.Decode(ticks, p);
                    _rlClockOff = double.NaN; _rlClockNow = -1;
                }
                break;
            case RelayReceiver.Ev.Map:
                _rlMapPath = ev.Path; RelayEvent("relay", ev.Text);
                RelayLoadCfg();
                if (_rlCfg.AutoOpenMap && (string.IsNullOrEmpty(MapFile) || MapFile == _rlMapOpened) && !string.Equals(MapFile, ev.Path, StringComparison.OrdinalIgnoreCase)) _ = RelayOpenMap(ev.Path);
                else Notify("The server's map arrived — open it from the Relay window (Overview).");
                break;
            case RelayReceiver.Ev.Snapshot:
            {
                _rlSavPath = ev.Path; RelayEvent("relay", ev.Text);
                // the whole world from the save; the stream then updates it (it only carries what players see)
                var live = _rlLive; string path = ev.Path;
                if (live == null) break;
                var t = Task.Run(() => live.LoadBase(path));
                t.ContinueWith(x =>
                {
                    if (x.IsFaulted) GD.Print("[relay] save snapshot not read: " + x.Exception?.GetBaseException().Message);
                    else GD.Print($"[relay] base world: {x.Result} entities from the save snapshot (save version {live.BaseVersion})");
                });
                break;
            }
            case RelayReceiver.Ev.AuthFail: RelayEvent("security", ev.Text); break;
            case RelayReceiver.Ev.Warn: RelayEvent("warning", ev.Text); break;
            case RelayReceiver.Ev.WsOpen: case RelayReceiver.Ev.WsClosed: case RelayReceiver.Ev.Key: RelayEvent("relay", ev.Text); break;
            default: RelayConsole(RelayMask(ev.Text)); break;
        }
    }

    // prefab / string ids: the server's own manifest and string pool first (same game version as the server), else this client's
    string RelayPool(uint id)
    {
        if (_rlManifest != null && _rlManifest.TryGetValue(id, out var s)) return s;
        if (_rlPoolStr != null && _rlPoolStr.TryGetValue(id, out s)) return s;
        return pool?.TryGet(id);
    }

    // ------------------------------------------------------------------ map
    public async Task RelayOpenMap(string path)
    {
        if (_rlMapLoading || string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        _rlMapLoading = true;
        try
        {
            RelayViewStop();
            HideStartMenu();
            int ws = 0;
            if (int.TryParse(RelayConvarValue("server.worldsize"), out var wsz)) ws = wsz;
            _mapSizeHint = ws;   // a map without a size field opens at the server's world size
            try { await ReloadMapAsync(path); } finally { _mapSizeHint = 0; }
            if (!LoadCancelled && string.Equals(MapFile, path, StringComparison.OrdinalIgnoreCase)) { _rlMapOpened = path; RelayEvent("map", "opened the server's map " + System.IO.Path.GetFileName(path)); }
        }
        finally { _rlMapLoading = false; }
    }
    string RelayConvarValue(string name) => _rlConvars.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value?.Trim('"');

    // procedural servers: server.worldsize + server.seed over RCON
    public async Task RelayProcMap()
    {
        if (_rlRcon?.Online != true) { Notify("Needs RCON (server.worldsize / server.seed).", LogWarn); return; }
        try
        {
            string a = await _rlRcon.Command("server.worldsize", 5000), b = await _rlRcon.Command("server.seed", 5000);
            var ma = System.Text.RegularExpressions.Regex.Match(a, @"(\d+)"); var mb = System.Text.RegularExpressions.Regex.Match(b, @"(-?\d+)");
            if (!ma.Success || !mb.Success) { Notify("The server did not report its world size / seed.", LogWarn); return; }
            RelayViewStop();
            HideStartMenu();
            if (_genValues.Count == 0) LoadGenSettings();
            _genValues["map.size"] = ma.Groups[1].Value; _genValues["map.seed"] = mb.Groups[1].Value;
            RelayEvent("map", $"generating the procedural map {ma.Groups[1].Value} m, seed {mb.Groups[1].Value}");
            _rlMapLoading = true;
            try { await RunProcGen(); } finally { _rlMapLoading = false; }
        }
        catch (Exception e) { Notify("Procedural map: " + e.GetBaseException().Message, LogWarn); }
    }

    // ------------------------------------------------------------------ live view (Demo Player renderer over the live DemoFile)
    void RelayViewStart()
    {
        if (_rlLive == null || _world == null || _rlMapLoading) return;
        if (_dem != null && !_rlViewOwned) return;   // a demo is open: it keeps the renderer
        if (_dem != null) return;
        var d = _rlLive.D;
        var s = new DemSession { D = d, Path = "Relay", In = 0, Out = int.MaxValue, MapMatches = true, MapNote = "", Cam = DemCamFree };
        s.Bullets = false; s.Aim = false; s.Wire = false; s.VisColors = false; s.Labels = true; s.ShowNpcs = _rlShowNpcs; s.ShowResources = _rlShowRes; s.TerrainLos = false;
        _demModelStats.Clear(); _demStandIns.Clear(); _demBlockStats.Clear(); _demParents.Clear();
        s.Root = new Node3D { Name = "RelayLive" };
        s.EntRoot = new Node3D { Name = "Entities" }; s.AvRoot = new Node3D { Name = "Players" };
        s.Root.AddChild(s.EntRoot); s.Root.AddChild(s.AvRoot);
        AddChild(s.Root);
        _dem = s; _rlViewOwned = true;
        s.Ms = Math.Max(0, d.DurationMs - 200); s.LastMs = -1;
        GD.Print("[relay] live view on");
    }
    void RelayViewStop()
    {
        if (_rlViewOwned && _dem != null) DemoClose();
        _rlViewOwned = false;
    }
    bool _rlShowNpcs = true, _rlShowRes;

    void RelayViewTick(double delta)
    {
        var live = _rlLive;
        // render time: server time follows the local clock at the smallest delay seen (relaxing 1 ms/s), 200 ms behind
        double local = Time.GetTicksMsec();
        if (live.NowMs > 0)
        {
            double off = local - live.NowMs;
            _rlClockOff = double.IsNaN(_rlClockOff) ? off : Math.Min(_rlClockOff + delta, off);
        }
        if (_rlViewOwned && (_dem == null || _dem.D != live.D)) _rlViewOwned = false;   // closed elsewhere (map change)
        bool want = _rlView && _world != null && !_rlMapLoading && !_busyExclusive && live.D.Ents.Count > 0;
        if (want && !_rlViewOwned && _dem == null) RelayViewStart();
        else if (!want && _rlViewOwned) RelayViewStop();
        if (!_rlViewOwned || _dem == null) return;
        foreach (var p in live.Parents) _demParents.Add(p);
        var s = _dem;
        double ms = double.IsNaN(_rlClockOff) ? live.NowMs : local - _rlClockOff - 200;
        s.Ms = Math.Clamp(ms, 0, Math.Max(0, live.NowMs));
        s.Playing = false;
        s.ShowNpcs = _rlShowNpcs; s.ShowResources = _rlShowRes;
    }

    bool _rlNoConfirm;
}
