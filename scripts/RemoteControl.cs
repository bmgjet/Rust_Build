using Godot;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using RandomNumberGenerator = System.Security.Cryptography.RandomNumberGenerator;

namespace RustBuild;

// Remote Control (remote26): a built-in web server so the editor can be used from a browser on a phone, tablet or another
// computer. The editor window is streamed as JPEG frames over a WebSocket and the browser sends mouse / touch / keyboard
// back (RemoteControlStream.cs), so every feature works without a second UI. This file: preferences, the server (shares
// McpHttpServer with the AI assistant, plus TLS and a bind address), password login with session cookies, failed-login
// blocking, the connection log, the WebSocket handshake and framing. Off by default: nothing listens or runs until enabled.
public partial class Main
{
    public const int RcDefaultPort = 28180;
    bool _rcOn;
    string _rcBind = "";          // "" = all network connections, else one of this computer's addresses (127.0.0.1 = this computer only)
    int _rcPort = RcDefaultPort;
    string _rcHost = "";          // optional name shown in the address (e.g. mypc.local or a DNS name matching the certificate)
    string _rcPwHash = "", _rcPwSalt = "";   // PBKDF2-SHA256 of the password; the password itself is never stored
    bool _rcHttps;
    string _rcCertFile = "", _rcKeyFile = "", _rcCertPw = "";
    int _rcMaxViewers = 3, _rcFps = 20, _rcSessionHours = 12;
    int _rcQualityPref;           // 0 auto, 1 low, 2 medium, 3 high (a viewer can pick lower from the page)
    bool _rcViewOnlyPref;         // viewers see the editor but cannot click or type

    McpHttpServer _rcSrv;
    string _rcState = "Off";
    ServerSpawnsTicker _rcTicker;
    byte[] _rcFavicon;

    sealed class RcSession { public DateTime Expires; public string Ip; }
    readonly ConcurrentDictionary<string, RcSession> _rcSessions = new();
    sealed class RcFail { public int Fails; public DateTime First, Until; public int Blocks; }
    readonly Dictionary<string, RcFail> _rcFails = new();
    const int RcFailMax = 5, RcBlockBaseMin = 15;
    static readonly TimeSpan RcFailWindow = TimeSpan.FromMinutes(1);
    readonly List<(DateTime t, string ip, string what)> _rcLog = new();
    volatile bool _rcLogDirty;

    bool RcHasPassword => !string.IsNullOrEmpty(_rcPwHash) && !string.IsNullOrEmpty(_rcPwSalt);

    // ---------------------------------------------------------------- prefs
    void RcLoadPrefs(ConfigFile cf)
    {
        _rcOn = (bool)cf.GetValue("remote", "enabled", false);
        _rcBind = (string)cf.GetValue("remote", "bind", "");
        _rcPort = Math.Clamp((int)(long)cf.GetValue("remote", "port", (long)RcDefaultPort), 1024, 65535);
        _rcHost = (string)cf.GetValue("remote", "host", "");
        _rcPwHash = (string)cf.GetValue("remote", "pwHash", "");
        _rcPwSalt = (string)cf.GetValue("remote", "pwSalt", "");
        _rcHttps = (bool)cf.GetValue("remote", "https", false);
        _rcCertFile = (string)cf.GetValue("remote", "certFile", "");
        _rcKeyFile = (string)cf.GetValue("remote", "keyFile", "");
        _rcCertPw = (string)cf.GetValue("remote", "certPassword", "");
        _rcMaxViewers = Math.Clamp((int)(long)cf.GetValue("remote", "maxViewers", 3L), 1, 10);
        _rcFps = Math.Clamp((int)(long)cf.GetValue("remote", "fps", 20L), 5, 30);
        _rcSessionHours = Math.Clamp((int)(long)cf.GetValue("remote", "sessionHours", 12L), 1, 168);
        _rcQualityPref = Math.Clamp((int)(long)cf.GetValue("remote", "quality", 0L), 0, 3);
        _rcViewOnlyPref = (bool)cf.GetValue("remote", "viewOnly", false);
    }

    void RcSavePrefs(ConfigFile cf)
    {
        cf.SetValue("remote", "enabled", _rcOn);
        cf.SetValue("remote", "bind", _rcBind ?? "");
        cf.SetValue("remote", "port", (long)_rcPort);
        cf.SetValue("remote", "host", _rcHost ?? "");
        cf.SetValue("remote", "pwHash", _rcPwHash ?? "");
        cf.SetValue("remote", "pwSalt", _rcPwSalt ?? "");
        cf.SetValue("remote", "https", _rcHttps);
        cf.SetValue("remote", "certFile", _rcCertFile ?? "");
        cf.SetValue("remote", "keyFile", _rcKeyFile ?? "");
        cf.SetValue("remote", "certPassword", _rcCertPw ?? "");
        cf.SetValue("remote", "maxViewers", (long)_rcMaxViewers);
        cf.SetValue("remote", "fps", (long)_rcFps);
        cf.SetValue("remote", "sessionHours", (long)_rcSessionHours);
        cf.SetValue("remote", "quality", (long)_rcQualityPref);
        cf.SetValue("remote", "viewOnly", _rcViewOnlyPref);
    }

    static byte[] RcHash(string pw, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pw ?? ""), salt, 120_000, HashAlgorithmName.SHA256, 32);

    void RcSetPassword(string pw)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        _rcPwSalt = Convert.ToBase64String(salt);
        _rcPwHash = Convert.ToBase64String(RcHash(pw, salt));
        RcEndAllSessions("password changed");
    }

    bool RcCheckPassword(string pw)
    {
        if (!RcHasPassword || string.IsNullOrEmpty(pw)) return false;
        try { return CryptographicOperations.FixedTimeEquals(RcHash(pw, Convert.FromBase64String(_rcPwSalt)), Convert.FromBase64String(_rcPwHash)); }
        catch { return false; }
    }

    // ---------------------------------------------------------------- lifecycle
    void RcAutoStart() { if (_rcOn) RcStart(); }   // ReadyInner (after the AI assistant)

    static IPAddress RcBindAddress(string bind) => string.IsNullOrWhiteSpace(bind) ? IPAddress.IPv6Any : IPAddress.TryParse(bind.Trim(), out var ip) ? ip : IPAddress.IPv6Any;

    // This computer's addresses for the Listen-on list and the URLs (IPv4 LAN first, then loopback).
    static string[] RcLocalAddresses() => McpLanAddresses().Append("127.0.0.1").Distinct().ToArray();

    string RcStart()
    {
        RcStop(false);
        string err = null;
        if (!RcHasPassword) err = "Set a password first.";
        else if (_rcPort == CoopDefaultPort || (_mcpSrv?.Running == true && _rcPort == _mcpSrv.Port)) err = $"Port {_rcPort} is used by co-op or the AI assistant: pick another port.";
        X509Certificate2 cert = null;
        if (err == null && _rcHttps) { cert = RcLoadCert(_rcCertFile, _rcKeyFile, _rcCertPw, out string ce); if (cert == null) err = "Could not load the certificate: " + ce; }
        if (err == null)
        {
            _rcSrv = new McpHttpServer { Handler = RcHttp, Log = s => GD.Print("[remote] " + s), Cert = cert, MaxConnections = Math.Max(10, _rcMaxViewers * 6 + 4) };
            string se = _rcSrv.StartOn(RcBindAddress(_rcBind), _rcPort);
            if (se != null) { _rcSrv = null; err = $"Could not listen on port {_rcPort}: {se}"; }
        }
        if (err != null) { _rcState = err; GD.Print("[remote] " + err); RcUiRefresh(); return err; }
        RcEnsureTicker();
        _rcFavicon ??= RcLoadFavicon();
        _rcState = "On: open " + string.Join("  or  ", RcUrls());
        RcLog("", $"server started ({(_rcHttps ? "HTTPS" : "HTTP")}, port {_rcPort}, {(string.IsNullOrWhiteSpace(_rcBind) ? "all network connections" : _rcBind)})");
        RcUiRefresh();
        return null;
    }

    void RcStop(bool log = true)
    {
        bool was = _rcSrv?.Running == true;
        RcCloseViewers("server stopped");
        _rcSrv?.Stop(); _rcSrv = null;
        _rcSessions.Clear();
        if (_rcTicker != null && GodotObject.IsInstanceValid(_rcTicker)) { _rcTicker.OnExit = null; _rcTicker.OnTick = null; _rcTicker.QueueFree(); }   // zero cost while off (OnExit cleared: it must not stop a server started right after)
        _rcTicker = null;
        RcStreamReset();
        _rcState = "Off";
        if (was && log) RcLog("", "server stopped");
        RcUiRefresh();
    }

    // Settings changed: start, stop or restart.
    void RcApply()
    {
        if (!_rcOn) { if (_rcSrv != null) RcStop(); else { _rcState = "Off"; RcUiRefresh(); } return; }
        RcStart();
    }

    void RcEnsureTicker()
    {
        if (_rcTicker != null && GodotObject.IsInstanceValid(_rcTicker)) return;
        _rcTicker = new ServerSpawnsTicker { Name = "RemoteControlTicker", OnTick = RcTick, OnExit = () => { RcCloseViewers("editor closed"); _rcSrv?.Stop(); } };
        _rcTicker.ProcessMode = ProcessModeEnum.Always;
        AddChild(_rcTicker);
    }

    IEnumerable<string> RcUrls()
    {
        string scheme = _rcHttps ? "https" : "http";
        string port = (_rcHttps && _rcPort == 443) || (!_rcHttps && _rcPort == 80) ? "" : ":" + _rcPort;
        var hosts = new List<string>();
        if (!string.IsNullOrWhiteSpace(_rcHost)) hosts.Add(_rcHost.Trim());
        if (string.IsNullOrWhiteSpace(_rcBind)) hosts.AddRange(RcLocalAddresses()); else hosts.Add(_rcBind.Trim());
        return hosts.Distinct().Select(h => $"{scheme}://{(h.Contains(':') ? "[" + h + "]" : h)}{port}/");
    }

    byte[] RcLoadFavicon()
    {
        try { var t = GD.Load<Texture2D>("res://favicon_src.png"); var img = t?.GetImage(); if (img == null) return null; if (img.GetWidth() > 128) img.Resize(128, 128); return img.SavePngToBuffer(); }
        catch { return null; }
    }

    // ---------------------------------------------------------------- certificates
    static X509Certificate2 RcLoadCert(string certFile, string keyFile, string pw, out string err)
    {
        err = null;
        try
        {
            if (string.IsNullOrWhiteSpace(certFile) || !File.Exists(certFile)) { err = "certificate file not found"; return null; }
            string ext = Path.GetExtension(certFile).ToLowerInvariant();
            X509Certificate2 c;
            if (ext is ".pfx" or ".p12")
            {
#pragma warning disable SYSLIB0057
                c = new X509Certificate2(certFile, pw ?? "", X509KeyStorageFlags.Exportable);
#pragma warning restore SYSLIB0057
            }
            else
            {
                string key = string.IsNullOrWhiteSpace(keyFile) ? null : keyFile;
                c = string.IsNullOrEmpty(pw) ? X509Certificate2.CreateFromPemFile(certFile, key) : X509Certificate2.CreateFromEncryptedPemFile(certFile, pw, key);
#pragma warning disable SYSLIB0057
                if (OperatingSystem.IsWindows()) c = new X509Certificate2(c.Export(X509ContentType.Pkcs12));   // Windows TLS needs a stored key, not an ephemeral PEM one
#pragma warning restore SYSLIB0057
            }
            if (!c.HasPrivateKey) { err = "the certificate has no private key (pick the .pfx, or the .pem together with its key file)"; return null; }
            return c;
        }
        catch (CryptographicException e) { err = e.Message.Trim() + " (wrong password?)"; return null; }
        catch (Exception e) { err = e.Message.Trim(); return null; }
    }

    // Self-signed certificate for this computer (names: host name, localhost, every local address). Browsers warn once
    // because nobody vouches for it, but the connection is encrypted.
    string RcMakeSelfSigned(string path, string pw)
    {
        try
        {
            using var rsa = RSA.Create(2048);
            string cn = string.IsNullOrWhiteSpace(_rcHost) ? System.Environment.MachineName : _rcHost.Trim();
            var req = new CertificateRequest("CN=" + cn + ", O=Rust Build Remote Control", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            foreach (var n in new[] { cn, System.Environment.MachineName, "localhost" }.Distinct(StringComparer.OrdinalIgnoreCase))
                if (!IPAddress.TryParse(n, out _)) san.AddDnsName(n);
            foreach (var a in RcLocalAddresses().Append(_rcHost ?? "")) if (IPAddress.TryParse(a, out var ip)) san.AddIpAddress(ip);
            req.CertificateExtensions.Add(san.Build());
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(800));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, cert.Export(X509ContentType.Pkcs12, pw ?? ""));
            return null;
        }
        catch (Exception e) { return e.Message; }
    }

    // ---------------------------------------------------------------- log, blocking, sessions
    static string RcLogFile => UserFile("remote_control.log");

    void RcLog(string ip, string what)
    {
        var now = DateTime.Now;
        lock (_rcLog) { _rcLog.Add((now, ip ?? "", what)); if (_rcLog.Count > 500) _rcLog.RemoveRange(0, 100); }
        _rcLogDirty = true;
        GD.Print($"[remote] {(string.IsNullOrEmpty(ip) ? "" : ip + " ")}{what}");
        try
        {
            var f = new FileInfo(RcLogFile);
            if (f.Exists && f.Length > 1_000_000) File.Move(f.FullName, f.FullName + ".old", true);
            File.AppendAllText(f.FullName, $"{now:yyyy-MM-dd HH:mm:ss}  {(string.IsNullOrEmpty(ip) ? "-" : ip)}  {what}\n");
        }
        catch { }
    }

    static string RcIp(string remote) => McpRemoteIp(remote)?.ToString() ?? remote ?? "?";

    // Minutes left when this address is blocked, else 0.
    int RcBlockedMinutes(string ip)
    {
        lock (_rcFails)
            return _rcFails.TryGetValue(ip, out var f) && f.Until > DateTime.UtcNow ? (int)Math.Ceiling((f.Until - DateTime.UtcNow).TotalMinutes) : 0;
    }

    // 5 wrong passwords within a minute block the address for 15 minutes, doubling with every new block (up to a day).
    void RcNoteFail(string ip)
    {
        var now = DateTime.UtcNow; string msg;
        lock (_rcFails)
        {
            if (!_rcFails.TryGetValue(ip, out var f)) _rcFails[ip] = f = new RcFail { First = now };
            if (now - f.First > RcFailWindow) { f.Fails = 0; f.First = now; }
            f.Fails++;
            msg = $"wrong password ({f.Fails} of {RcFailMax})";
            if (f.Fails >= RcFailMax)
            {
                f.Blocks++; f.Fails = 0;
                double min = Math.Min(24 * 60, RcBlockBaseMin * Math.Pow(2, f.Blocks - 1));
                f.Until = now.AddMinutes(min);
                msg = $"wrong password: blocked for {min:F0} minutes";
            }
        }
        RcLog(ip, msg);
        RcUiRefresh();
    }

    public void RcUnblock(string ip)
    {
        lock (_rcFails) _rcFails.Remove(ip);
        RcLog(ip, "unblocked");
        RcUiRefresh();
    }

    List<(string ip, DateTime until, int blocks)> RcBlockList()
    {
        lock (_rcFails) return _rcFails.Where(k => k.Value.Until > DateTime.UtcNow).Select(k => (k.Key, k.Value.Until.ToLocalTime(), k.Value.Blocks)).OrderBy(k => k.Key).ToList();
    }

    void RcEndAllSessions(string why)
    {
        _rcSessions.Clear();
        RcCloseViewers(why);
    }

    static string RcCookie(McpHttpServer.Ctx c, string name)
    {
        foreach (var part in (c.Header("Cookie") ?? "").Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Trim() == name) return part[(eq + 1)..].Trim();
        }
        return null;
    }

    RcSession RcSessionOf(McpHttpServer.Ctx c, out string token)
    {
        token = RcCookie(c, "rbrc");
        if (string.IsNullOrEmpty(token) || !_rcSessions.TryGetValue(token, out var s)) return null;
        if (s.Expires < DateTime.UtcNow) { _rcSessions.TryRemove(token, out _); return null; }
        return s;
    }

    // ---------------------------------------------------------------- HTTP
    static readonly Dictionary<string, string> RcSecHeaders = new()
    {
        ["X-Frame-Options"] = "DENY", ["X-Content-Type-Options"] = "nosniff", ["Referrer-Policy"] = "no-referrer",
        ["Content-Security-Policy"] = "default-src 'self'; img-src 'self' blob: data:; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; connect-src 'self' ws: wss:; frame-ancestors 'none'",
    };
    static Dictionary<string, string> RcHeaders(params (string k, string v)[] more)
    {
        var d = new Dictionary<string, string>(RcSecHeaders);
        foreach (var (k, v) in more) d[k] = v;
        return d;
    }

    void RcHttp(McpHttpServer.Ctx c)
    {
        string ip = RcIp(c.Remote);
        string path = c.Path ?? "/"; int q = path.IndexOf('?'); if (q >= 0) path = path[..q];
        int blocked = RcBlockedMinutes(ip);
        if (blocked > 0) { c.Close = true; c.Respond(429, "text/html; charset=utf-8", RcLoginPage($"Too many wrong passwords from {ip}. Try again in {blocked} minute{(blocked == 1 ? "" : "s")}."), RcHeaders(("Retry-After", (blocked * 60).ToString()))); return; }
        if (path == "/favicon.ico" || path == "/icon.png")
        {
            if (_rcFavicon == null) c.Respond(404, "text/plain", "not found", RcHeaders());
            else c.Respond(200, "image/png", _rcFavicon, RcHeaders());
            return;
        }
        if (path == "/manifest.json") { c.Respond(200, "application/manifest+json", RcManifest, RcHeaders()); return; }
        if (path == "/login" && c.Method == "POST") { RcLogin(c, ip); return; }
        var sess = RcSessionOf(c, out string token);
        if (path == "/logout")
        {
            if (token != null && _rcSessions.TryRemove(token, out _)) RcLog(ip, "logged out");
            RcCloseViewers("logged out", token);
            c.Respond(303, "text/plain", "", RcHeaders(("Location", "/"), ("Set-Cookie", RcCookieHeader("", 0, c.Secure))));
            return;
        }
        if (path == "/check") { c.Respond(sess != null ? 200 : 401, "text/plain", sess != null ? "ok" : "login", RcHeaders()); return; }
        if (path == "/ws") { RcWebSocket(c, ip, sess, token); return; }
        if (path == "/" && (c.Method == "GET" || c.Method == "HEAD"))
        {
            c.Respond(200, "text/html; charset=utf-8", sess != null ? RcAppPage() : RcLoginPage(null), RcHeaders());
            return;
        }
        c.Respond(404, "text/plain", "not found", RcHeaders());
    }

    static string RcCookieHeader(string token, int maxAge, bool secure) =>
        $"rbrc={token}; Path=/; Max-Age={maxAge}; HttpOnly; SameSite=Strict{(secure ? "; Secure" : "")}";

    void RcLogin(McpHttpServer.Ctx c, string ip)
    {
        string pw = null;
        foreach (var kv in Encoding.UTF8.GetString(c.Body ?? Array.Empty<byte>()).Split('&'))
        {
            int eq = kv.IndexOf('=');
            if (eq > 0 && kv[..eq] == "password") { try { pw = Uri.UnescapeDataString(kv[(eq + 1)..].Replace('+', ' ')); } catch { pw = null; } }
        }
        if (!RcCheckPassword(pw))
        {
            RcNoteFail(ip);
            int b = RcBlockedMinutes(ip);
            c.Respond(b > 0 ? 429 : 401, "text/html; charset=utf-8", RcLoginPage(b > 0 ? $"Too many wrong passwords. Try again in {b} minutes." : "Wrong password."), RcHeaders());
            return;
        }
        lock (_rcFails) if (_rcFails.TryGetValue(ip, out var f)) f.Fails = 0;
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        foreach (var old in _rcSessions.Where(k => k.Value.Expires < DateTime.UtcNow).Select(k => k.Key).ToList()) _rcSessions.TryRemove(old, out _);
        _rcSessions[token] = new RcSession { Expires = DateTime.UtcNow.AddHours(_rcSessionHours), Ip = ip };
        RcLog(ip, $"logged in ({RcAgent(c)})");
        c.Respond(303, "text/plain", "", RcHeaders(("Location", "/"), ("Set-Cookie", RcCookieHeader(token, _rcSessionHours * 3600, c.Secure))));
    }

    static string RcAgent(McpHttpServer.Ctx c)
    {
        string ua = c.Header("User-Agent") ?? "";
        string dev = ua.Contains("iPhone") ? "iPhone" : ua.Contains("iPad") ? "iPad" : ua.Contains("Android") ? (ua.Contains("Mobile") ? "Android phone" : "Android tablet")
            : ua.Contains("Windows") ? "Windows" : ua.Contains("Mac OS") ? "Mac" : ua.Contains("Linux") ? "Linux" : "browser";
        string br = ua.Contains("Edg/") ? "Edge" : ua.Contains("Firefox/") ? "Firefox" : ua.Contains("Chrome/") ? "Chrome" : ua.Contains("Safari/") ? "Safari" : "";
        return br.Length > 0 ? dev + ", " + br : dev;
    }

    // ---------------------------------------------------------------- WebSocket
    void RcWebSocket(McpHttpServer.Ctx c, string ip, RcSession sess, string token)
    {
        if (sess == null) { c.Respond(401, "text/plain", "login", RcHeaders()); return; }
        string origin = c.Header("Origin"), host = c.Header("Host");
        if (origin == null || host == null || !Uri.TryCreate(origin, UriKind.Absolute, out var ou) || !string.Equals(ou.Authority, host, StringComparison.OrdinalIgnoreCase))
        { RcLog(ip, $"refused: page from another site ({origin})"); c.Respond(403, "text/plain", "forbidden", RcHeaders()); return; }
        string key = c.Header("Sec-WebSocket-Key");
        if (key == null || !(c.Header("Upgrade") ?? "").Equals("websocket", StringComparison.OrdinalIgnoreCase)) { c.Respond(400, "text/plain", "websocket expected", RcHeaders()); return; }
        lock (_rcViewers)
            if (_rcViewers.Count(v => !v.Closed) >= _rcMaxViewers) { RcLog(ip, "refused: too many viewers"); c.Respond(503, "text/plain", "too many viewers", RcHeaders()); return; }
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var hs = Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
        c.TakeOver();
        c.Out.Write(hs, 0, hs.Length); c.Out.Flush();
        var v = new RcViewer { Ip = ip, Token = token, Out = c.Out, Since = DateTime.Now, Agent = RcAgent(c) };
        lock (_rcViewers) { v.Id = ++_rcViewerSeq; _rcViewers.Add(v); }
        RcLog(ip, $"viewer {v.Id} connected ({v.Agent})");
        _rcIn.Enqueue(new RcIn { V = v, T = "join" });
        try
        {
            while (!v.Closed && _rcSrv?.Running == true)
            {
                if (!_rcSessions.ContainsKey(token)) { v.SendText("{\"t\":\"bye\",\"why\":\"login\"}"); break; }
                var (op, data) = RcWsRead(c.In);
                if (op < 0 || op == 8) break;
                if (op == 9) { v.Send(10, null, data); continue; }
                if (op != 1) continue;
                RcOnMessage(v, Encoding.UTF8.GetString(data));
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (Exception e) { GD.Print($"[remote] viewer {v.Id}: {e.Message}"); }
        finally
        {
            if (!v.Closed) { v.Closed = true; try { v.Send(8, null, Array.Empty<byte>()); } catch { } }
            lock (_rcViewers) _rcViewers.Remove(v);
            _rcIn.Enqueue(new RcIn { V = v, T = "leave" });
            RcLog(ip, $"viewer {v.Id} disconnected ({v.Frames} frames, {v.Bytes / 1048576.0:F1} MB)");
        }
    }

    // One client frame (masked, possibly fragmented). (-1, null) at end of stream.
    static (int op, byte[] data) RcWsRead(Stream s)
    {
        int op0 = -1; MemoryStream acc = null;
        while (true)
        {
            int b0 = s.ReadByte(), b1 = s.ReadByte();
            if (b0 < 0 || b1 < 0) return (-1, null);
            bool fin = (b0 & 0x80) != 0; int op = b0 & 0x0f; bool masked = (b1 & 0x80) != 0; long len = b1 & 0x7f;
            var tmp = new byte[8];
            if (len == 126) { RcReadExact(s, tmp, 2); len = (tmp[0] << 8) | tmp[1]; }
            else if (len == 127) { RcReadExact(s, tmp, 8); len = 0; for (int i = 0; i < 8; i++) len = (len << 8) | tmp[i]; }
            if (len > 1 << 20) throw new InvalidDataException("message too large");
            var mask = new byte[4]; if (masked) RcReadExact(s, mask, 4);
            var data = new byte[len]; RcReadExact(s, data, (int)len);
            if (masked) for (int i = 0; i < data.Length; i++) data[i] ^= mask[i & 3];
            if (op >= 8) return (op, data);   // control frames are never fragmented
            if (op != 0) op0 = op;
            if (fin && acc == null) return (op0, data);
            acc ??= new MemoryStream(); acc.Write(data, 0, data.Length);
            if (acc.Length > 1 << 20) throw new InvalidDataException("message too large");
            if (fin) return (op0, acc.ToArray());
        }
    }
    static void RcReadExact(Stream s, byte[] b, int n) { int o = 0; while (o < n) { int r = s.Read(b, o, n - o); if (r <= 0) throw new EndOfStreamException(); o += r; } }

    sealed class RcViewer
    {
        public int Id; public string Ip, Token, Agent; public Stream Out; public DateTime Since;
        public readonly object W = new();
        public volatile bool Closed;
        public int Inflight; public readonly long[] SentAt = new long[8]; public double Rtt = 120;
        public int WantW = 1280, Quality; public bool Touch;
        public long Bytes; public int Frames;

        public void Send(int op, byte[] head, byte[] body)
        {
            if (Closed && op != 8) return;
            int len = (head?.Length ?? 0) + (body?.Length ?? 0);
            var h = new byte[10]; int hl;
            h[0] = (byte)(0x80 | op);
            if (len < 126) { h[1] = (byte)len; hl = 2; }
            else if (len < 65536) { h[1] = 126; h[2] = (byte)(len >> 8); h[3] = (byte)len; hl = 4; }
            else { h[1] = 127; for (int i = 0; i < 8; i++) h[2 + i] = (byte)((long)len >> (56 - 8 * i)); hl = 10; }
            lock (W)
            {
                try
                {
                    Out.Write(h, 0, hl);
                    if (head != null) Out.Write(head, 0, head.Length);
                    if (body != null && body.Length > 0) Out.Write(body, 0, body.Length);
                    Out.Flush();
                    Bytes += len + hl;
                }
                catch { Closed = true; try { Out.Close(); } catch { } }
            }
        }
        public void SendText(string s) => Send(1, null, Encoding.UTF8.GetBytes(s));
    }
    readonly List<RcViewer> _rcViewers = new();
    int _rcViewerSeq;

    void RcCloseViewers(string why, string token = null)
    {
        List<RcViewer> vs;
        lock (_rcViewers) vs = _rcViewers.Where(v => token == null || v.Token == token).ToList();
        foreach (var v in vs)
        {
            try { v.SendText("{\"t\":\"bye\",\"why\":" + System.Text.Json.JsonSerializer.Serialize(why) + "}"); v.Send(8, null, Array.Empty<byte>()); } catch { }
            v.Closed = true;
            try { v.Out.Close(); } catch { }
        }
    }

    int RcViewerCount() { lock (_rcViewers) return _rcViewers.Count(v => !v.Closed); }

    const string RcManifest = "{\"name\":\"Rust Build Remote Control\",\"short_name\":\"Rust Build\",\"start_url\":\"/\",\"display\":\"fullscreen\",\"background_color\":\"#15171c\",\"theme_color\":\"#1d2026\",\"icons\":[{\"src\":\"/icon.png\",\"sizes\":\"128x128\",\"type\":\"image/png\"}]}";
}
