using Godot;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Public co-op servers, host side (browser13):
// - Host window: Max players (host included; enforced at Hello and again at Auth → "The session is full"), Server name,
//   Description, Address (empty = the public IP the website sees; or an own IP / host name that points to it, checked by
//   the website), "Advertise this server" (off by default; with it the password may be empty = anyone joins with the
//   default role) + a status line.
// - Advertising: register at the server list (website servers.php) when hosting starts, heartbeat every 60 s with
//   players / limit / name / description / map / version / password flag, unregister on stop (best effort). Errors back off
//   30 s → 10 min; refused names / addresses stop advertising with the website's message. Nothing is sent unless ticked;
//   in test runs only a local list address is used (UpdTestRun / UpdIsLocal, UpdateCheck.cs).
// - Info query (new CoopMsg.Info, allowed before auth): the browser's ping. The host answers name / description / players /
//   limit / version / protocol / password flag / map, at most 5 per 10 s per address and 40 per second in total, request
//   ≤ 32 bytes, then closes the link.
public partial class Main
{
    const string CoopListDefaultUrl = "https://bmgjet.com/rustbuild/servers.php";
    const int CoopSrvNameMax = 40, CoopSrvDescMax = 160;
    int _coopMaxPlayers = 16;
    string _coopSrvName = "", _coopSrvDesc = "", _coopSrvAddr = "", _coopListUrl = CoopListDefaultUrl;
    bool _coopAdvertise;
    int _coopAdvGen; string _coopAdvId, _coopAdvToken, _coopAdvState = "", _coopAdvHost = "", _coopAdvIp = "";
    long _coopAdvBeats, _coopAdvLastOk; string _coopAdvLastErr = "";
    Label _coopAdvStatusLbl, _coopAdvIpLbl;
    readonly Dictionary<string, (double t0, int n)> _coopInfoRate = new(); double _coopInfoSec; int _coopInfoSecN; long _coopInfoServed, _coopInfoRefused;

    void CoopAdvLoadPrefs(ConfigFile cf)
    {
        _coopMaxPlayers = System.Math.Clamp((int)(long)cf.GetValue("coopserver", "maxPlayers", 16L), 2, 256);
        _coopSrvName = CoopSrvClean((string)cf.GetValue("coopserver", "name", ""), CoopSrvNameMax);
        _coopSrvDesc = CoopSrvClean((string)cf.GetValue("coopserver", "description", ""), CoopSrvDescMax);
        _coopSrvAddr = ((string)cf.GetValue("coopserver", "address", "")).Trim();
        _coopAdvertise = (bool)cf.GetValue("coopserver", "advertise", false);
        _coopListUrl = (string)cf.GetValue("coopserver", "listUrl", CoopListDefaultUrl);
        if (string.IsNullOrWhiteSpace(_coopListUrl)) _coopListUrl = CoopListDefaultUrl;
        CoopFavLoadPrefs(cf);   // CoopBrowser.cs
    }

    void CoopAdvSavePrefs(ConfigFile cf)
    {
        cf.SetValue("coopserver", "maxPlayers", (long)_coopMaxPlayers);
        cf.SetValue("coopserver", "name", _coopSrvName ?? "");
        cf.SetValue("coopserver", "description", _coopSrvDesc ?? "");
        cf.SetValue("coopserver", "address", _coopSrvAddr ?? "");
        cf.SetValue("coopserver", "advertise", _coopAdvertise);
        cf.SetValue("coopserver", "listUrl", _coopListUrl ?? CoopListDefaultUrl);
        CoopFavSavePrefs(cf);
    }

    // one line, no control / invisible characters, collapsed spaces, at most max characters (the website checks again)
    static string CoopSrvClean(string s, int max)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var ch in (s ?? "").Normalize(System.Text.NormalizationForm.FormKC))
        {
            var cat = char.GetUnicodeCategory(ch);
            bool bad = char.IsControl(ch) || cat is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned
                || (int)ch is 0x2028 or 0x2029 or 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x2800;
            sb.Append(bad || char.IsWhiteSpace(ch) ? ' ' : ch);
        }
        var t = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), " {2,}", " ").Trim();
        return t.Length > max ? t[..max].TrimEnd() : t;
    }

    string CoopSrvNameOrDefault => _coopSrvName.Length >= 3 ? _coopSrvName : CoopSrvClean($"{_coopName}'s server", CoopSrvNameMax);
    int CoopAdvPlayers => _coopPeers.Count(q => q.Authed && !q.Closing) + 1;
    static string CoopVersionNumber => System.Text.RegularExpressions.Regex.Match(AppVersion ?? "", @"^\d{1,3}(\.\d{1,4}){0,3}").Value is { Length: > 0 } v ? v : "0.0";
    string CoopListUrl => string.IsNullOrWhiteSpace(_coopListUrl) ? CoopListDefaultUrl : _coopListUrl.Trim();

    // null = may talk to the list at that address; else why not
    static string CoopWebBlocked(string url)
    {
        if (!UpdIsHttp(url, out _)) return "the server list address must start with http:// or https://";
        if (UpdTestRun && !UpdIsLocal(url)) return "the public server list is off in test runs";
        return null;
    }

    // ---------------------------------------------------------------- host window (Coop.cs BuildCoopPanel hooks)
    void CoopAdvHostUi(VBoxContainer hostBox)
    {
        HBoxContainer Row(string label, Control c, string tip)
        {
            var row = new HBoxContainer { TooltipText = tip };
            row.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(110, 0), TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
            c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; c.TooltipText = tip;
            row.AddChild(c); hostBox.AddChild(row);
            return row;
        }
        var max = new SpinBox { MinValue = 2, MaxValue = 256, Step = 1, Value = _coopMaxPlayers };
        max.ValueChanged += v => { _coopMaxPlayers = (int)v; SavePrefs(); };
        Row("Max players", max, "Players in the session including you. When it is full, others are refused with a message.");
        var name = new LineEdit { Text = _coopSrvName, MaxLength = CoopSrvNameMax, PlaceholderText = $"{_coopName}'s server" };
        name.TextChanged += t => { _coopSrvName = CoopSrvClean(t, CoopSrvNameMax); SavePrefs(); };
        Row("Server name", name, $"Shown in the public server list (3–{CoopSrvNameMax} characters).");
        var desc = new LineEdit { Text = _coopSrvDesc, MaxLength = CoopSrvDescMax, PlaceholderText = "optional" };
        desc.TextChanged += t => { _coopSrvDesc = CoopSrvClean(t, CoopSrvDescMax); SavePrefs(); };
        Row("Description", desc, $"One line for the public server list (up to {CoopSrvDescMax} characters).");
        var addr = new LineEdit { Text = _coopSrvAddr, PlaceholderText = "automatic (your public IP)" };
        addr.TextChanged += t => { _coopSrvAddr = t.Trim(); SavePrefs(); };
        var addrRow = Row("Address", addr, "Leave empty: the list shows the public IP address the website sees. Or enter your own IP or a host name that points to it (e.g. a dynamic DNS name).");
        var detect = new Button { Text = "Detect", TooltipText = "Ask the server list website which public IP address it sees" };
        detect.Pressed += () => _ = CoopAdvDetectIp();
        addrRow.AddChild(detect);
        _coopAdvIpLbl = new Label { Text = _coopAdvIp.Length > 0 ? $"Your public IP: {_coopAdvIp}" : "", Modulate = new Color(0.8f, 0.82f, 0.86f), Visible = _coopAdvIp.Length > 0 };
        hostBox.AddChild(_coopAdvIpLbl);
        var adv = new CheckBox { Text = "Advertise this server", ButtonPressed = _coopAdvertise,
            TooltipText = "List this session on the public server list of the Rust Build website so others can find and join it. Sent: server name, description, map name, players / limit, version, port, whether a password is needed, and your address. Updated once a minute; removed when you stop." };
        adv.Toggled += on => { _coopAdvertise = on; SavePrefs(); if (_coopHost) { if (on) CoopAdvOnHostStart(); else CoopAdvOnStop(); } CoopAdvRefresh(); };
        hostBox.AddChild(adv);
        hostBox.AddChild(new Label { Text = "With Advertise ticked the password may be left empty:\nanyone can then join with the role chosen above.", Modulate = new Color(0.8f, 0.82f, 0.86f) });
    }

    Label CoopAdvStatusLabel()
    {
        _coopAdvStatusLbl = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(380, 0), Modulate = new Color(0.75f, 0.88f, 1f) };
        CoopAdvRefresh();
        return _coopAdvStatusLbl;
    }

    void CoopAdvRefresh()
    {
        if (_coopAdvStatusLbl == null || !IsInstanceValid(_coopAdvStatusLbl)) return;
        _coopAdvStatusLbl.Text = _coopHost && _coopAdvertise ? "Public list: " + _coopAdvState : "";
        _coopAdvStatusLbl.Visible = _coopAdvStatusLbl.Text.Length > 0;
        if (_coopAdvIpLbl != null && IsInstanceValid(_coopAdvIpLbl)) { _coopAdvIpLbl.Text = _coopAdvIp.Length > 0 ? $"Your public IP: {_coopAdvIp}" : ""; _coopAdvIpLbl.Visible = _coopAdvIp.Length > 0; }
    }

    void CoopAdvSettingsRows(VBoxContainer o)
    {
        SHead(o, "Public server list");
        var url = new LineEdit { PlaceholderText = CoopListDefaultUrl };
        url.TextChanged += t => { if (_setSync) return; _coopListUrl = string.IsNullOrWhiteSpace(t) ? CoopListDefaultUrl : t.Trim(); SavePrefs(); };
        _setRefresh.Add(() => url.Text = _coopListUrl == CoopListDefaultUrl ? "" : _coopListUrl);
        SRow(o, "Server list address", url, "Leave empty for the Rust Build website.");
        SButton(o, "Open the public server list…", () => OpenCoopBrowser(0));
    }

    async Task CoopAdvDetectIp()
    {
        string url = CoopListUrl, why = CoopWebBlocked(url);
        if (why != null) { _coopAdvIp = ""; CoopStatus("Couldn't detect the public IP: " + why + "."); CoopAdvRefresh(); return; }
        var (j, err) = await Task.Run(() => CoopWebAsync(CoopUrlQuery(url, "myip=1"), null, 8000));
        if (!IsInstanceValid(this)) return;
        if (err != null) { CoopStatus("Couldn't detect the public IP: " + err + "."); return; }
        _coopAdvIp = CoopJStr(j, "ip", 64);
        CoopStatus($"The server list sees your public IP as {_coopAdvIp}.");
        CoopAdvRefresh();
    }

    // ---------------------------------------------------------------- advertising
    void CoopAdvOnHostStart()
    {
        _coopAdvGen++; _coopAdvId = null; _coopAdvToken = null; _coopAdvBeats = 0; _coopAdvLastErr = "";
        if (!_coopAdvertise) { _coopAdvState = ""; CoopAdvRefresh(); return; }
        _coopAdvState = "registering…"; CoopAdvRefresh();
        CoopAdvLoop(_coopAdvGen);
    }

    void CoopAdvOnStop()
    {
        _coopAdvGen++;
        string id = _coopAdvId, tok = _coopAdvToken, url = CoopListUrl;
        _coopAdvId = null; _coopAdvToken = null; _coopAdvState = "";
        if (id != null && CoopWebBlocked(url) == null)
        {
            string body = JsonSerializer.Serialize(new Dictionary<string, object> { ["action"] = "unregister", ["id"] = id, ["token"] = tok });
            _ = Task.Run(() => CoopWebAsync(url, body, 4000));   // best effort: the list drops it after 5 minutes anyway
            GD.Print("[coopadv] unregistered");
        }
        CoopAdvRefresh();
    }

    string CoopAdvBody(bool register)
    {
        var d = new Dictionary<string, object>
        {
            ["action"] = register ? "register" : "heartbeat",
            ["name"] = CoopSrvNameOrDefault, ["desc"] = _coopSrvDesc ?? "",
            ["map"] = CoopSrvClean(Path.GetFileName(MapFile ?? "") is { Length: > 0 } f && !IsCoopTempMap(MapFile) ? f : "", 60),
            ["players"] = System.Math.Min(CoopAdvPlayers, _coopMaxPlayers), ["max"] = _coopMaxPlayers,
            ["locked"] = !string.IsNullOrEmpty(_coopPassword),
        };
        if (register) { d["port"] = _coopPort; d["version"] = CoopVersionNumber; if (!string.IsNullOrWhiteSpace(_coopSrvAddr)) d["host"] = _coopSrvAddr.Trim(); }
        else { d["id"] = _coopAdvId; d["token"] = _coopAdvToken; }
        return JsonSerializer.Serialize(d);
    }

    async void CoopAdvLoop(int gen)
    {
        int fails = 0; double delay = 0;
        while (gen == _coopAdvGen && _coopHost && _coopAdvertise)
        {
            if (delay > 0)
            {
                await ToSignal(GetTree().CreateTimer(delay, true, false, true), SceneTreeTimer.SignalName.Timeout);
                if (!IsInstanceValid(this) || gen != _coopAdvGen || !_coopHost || !_coopAdvertise) return;
            }
            string url = CoopListUrl, why = CoopWebBlocked(url);
            if (why != null) { _coopAdvState = "not listed: " + why + "."; GD.Print("[coopadv] " + _coopAdvState); CoopAdvRefresh(); return; }
            bool reg = _coopAdvId == null;
            var (j, err) = await Task.Run(() => CoopWebAsync(url, CoopAdvBody(reg), 10000));
            if (!IsInstanceValid(this) || gen != _coopAdvGen || !_coopHost) return;
            string code = err == null ? "" : CoopJStr(j, "code", 20);
            if (err == null)
            {
                fails = 0; _coopAdvLastOk = UpdNowUnix; _coopAdvBeats++;
                int iv = j.TryGetProperty("interval", out var ive) && ive.TryGetInt32(out int ivv) ? System.Math.Clamp(ivv, 30, 600) : 60;
                if (reg)
                {
                    _coopAdvId = CoopJStr(j, "id", 32); _coopAdvToken = CoopJStr(j, "token", 64); _coopAdvHost = CoopJStr(j, "host", 253);
                    string ip = CoopJStr(j, "ip", 64); if (ip.Length > 0) _coopAdvIp = ip;
                    GD.Print($"[coopadv] registered as {_coopAdvId} ({_coopAdvHost}:{_coopPort})");
                }
                _coopAdvState = $"listed as {CoopSrvNameOrDefault} at {CoopHostPort(_coopAdvHost, _coopPort)} — last update {System.DateTime.Now:HH:mm:ss}, {System.Math.Min(CoopAdvPlayers, _coopMaxPlayers)}/{_coopMaxPlayers} players.";
                CoopAdvRefresh();
                delay = iv;
                continue;
            }
            _coopAdvLastErr = err;
            if (code == "unknown") { _coopAdvId = null; delay = 1; continue; }   // expired on the list (e.g. after a long error): register again
            if (code == "too_soon") { delay = j.TryGetProperty("retry", out var rt) && rt.TryGetInt32(out int rs) ? System.Math.Clamp(rs, 1, 120) + 1 : 30; continue; }
            if (code is "text" or "words" or "address" or "cap" or "token" or "bad" or "size")
            {
                _coopAdvState = "not listed: " + err.TrimEnd('.') + ".";
                GD.Print("[coopadv] refused: " + err);
                CoopNotify("Public server list: " + err, new Color(1f, 0.6f, 0.4f));
                CoopAdvRefresh();
                return;
            }
            fails++;
            delay = System.Math.Min(600, 30 * System.Math.Pow(2, fails - 1));
            _coopAdvState = $"couldn't reach the list ({err.TrimEnd('.')}); retrying in {(delay >= 60 ? $"{delay / 60:0.#} min" : $"{delay:0} s")}.";
            GD.Print("[coopadv] " + _coopAdvState);
            CoopAdvRefresh();
        }
    }

    static string CoopHostPort(string host, int port) => (host ?? "").Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";

    static string CoopUrlQuery(string url, string q)
    {
        int hash = url.IndexOf('#'); if (hash >= 0) url = url[..hash];
        return url + (url.Contains('?') ? (url.EndsWith("?") || url.EndsWith("&") ? "" : "&") : "?") + q;
    }

    static string CoopJStr(JsonElement j, string k, int max)
    {
        if (j.ValueKind != JsonValueKind.Object || !j.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.String) return "";
        string s = v.GetString() ?? ""; return s.Length > max ? s[..max] : s;
    }

    // GET (postJson null) or POST JSON to the server list; (answer, null) when it says ok, else (answer or default, error text)
    static async Task<(JsonElement j, string err)> CoopWebAsync(string url, string postJson, int timeoutMs)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var http = new System.Net.Http.HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"RustBuild/{CoopVersionNumber} ({OS.GetName()})");
            using var resp = postJson == null ? await http.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false)
                : await http.PostAsync(url, new System.Net.Http.StringContent(postJson, System.Text.Encoding.UTF8, "application/json"), cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (default, $"the website answered {(int)resp.StatusCode} {resp.ReasonPhrase}".TrimEnd());
            if (resp.Content.Headers.ContentLength > 512 * 1024) return (default, "the answer is too big");
            var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            if (bytes.Length > 512 * 1024) return (default, "the answer is too big");
            JsonElement j;
            try { using var doc = JsonDocument.Parse(bytes); j = doc.RootElement.Clone(); }
            catch (JsonException) { return (default, "the answer is not server list data"); }
            if (j.ValueKind != JsonValueKind.Object) return (default, "the answer is not server list data");
            if (j.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return (j, null);
            string e = CoopJStr(j, "error", 300);
            return (j, e.Length > 0 ? e : "the server list refused the request");
        }
        catch (System.OperationCanceledException) { return (default, $"no answer within {timeoutMs / 1000.0:0.#} s"); }
        catch (System.Net.Http.HttpRequestException e) { return (default, "no connection to the website (" + (e.InnerException?.Message ?? e.Message).TrimEnd('.') + ")"); }
        catch (System.Exception e) { return (default, e.GetType().Name + ": " + e.Message); }
    }

    // ---------------------------------------------------------------- host: max players, info query
    bool CoopAdvFull(CoopPeer p)
    {
        int n = CoopAdvPlayers;
        if (n < _coopMaxPlayers) return false;
        GD.Print($"[coop] refused {p.Name} from {p.Addr}: session full ({n}/{_coopMaxPlayers})");
        CoopSend(p, CoopMsg.Reject, Bytes(w => w.Write($"The session is full ({n}/{_coopMaxPlayers} players). Try again later.")));
        p.Closing = true; p.Nonce = null;
        return true;
    }

    void CoopInfoQuery(CoopPeer p, byte[] pl)
    {
        double now = CoopNow;
        string k = CoopAddrHost(p.Addr);
        var r = _coopInfoRate.GetValueOrDefault(k);
        if (now - r.t0 > 10) r = (now, 0);
        if (now - _coopInfoSec > 1) { _coopInfoSec = now; _coopInfoSecN = 0; }
        if (pl.Length > 32 || r.n >= 5 || _coopInfoSecN >= 40) { _coopInfoRefused++; p.Closing = true; return; }
        _coopInfoRate[k] = (r.t0, r.n + 1); _coopInfoSecN++;
        if (_coopInfoRate.Count > 512) foreach (var key in _coopInfoRate.Where(kv => now - kv.Value.t0 > 10).Select(kv => kv.Key).ToList()) _coopInfoRate.Remove(key);
        double echo = pl.Length >= 8 ? System.BitConverter.ToDouble(pl, 0) : 0;
        _coopInfoServed++;
        CoopSend(p, CoopMsg.Info, Bytes(w =>
        {
            w.Write((byte)1); w.Write(echo);
            w.Write(CoopSrvNameOrDefault); w.Write(_coopSrvDesc ?? "");
            w.Write(System.Math.Min(CoopAdvPlayers, _coopMaxPlayers)); w.Write(_coopMaxPlayers);
            w.Write(CoopVersionNumber); w.Write(CoopProtocol); w.Write(!string.IsNullOrEmpty(_coopPassword));
            w.Write(CoopSrvClean(Path.GetFileName(MapFile ?? "") is { Length: > 0 } f && !IsCoopTempMap(MapFile) ? f : "", 60));
        }));
        p.Closing = true;   // one answer per connection (sent before the link closes)
    }
}
