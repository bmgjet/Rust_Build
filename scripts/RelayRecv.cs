using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RustBuild;

// Rust Relay receiver ("recipient server"): the Rust server pushes to it (Facepunch.Network: Network.Relay.RustRelay).
// A small HTTP/1.1 + WebSocket server on a TcpListener (no URL reservation / admin rights needed, same code on Linux):
//   POST /api/auth/exchangeKey  {wipeId, clientPublicKey "rk1…"} → {serverPublicKey}; AES key = SHA256(X25519)
//   POST /api/Manifest, /api/StringPool (JSON hash → name), /api/MapSnapshot (multipart map + dat), /api/Snapshot (.sav),
//   POST /api/Packet (int32-LE length-prefixed packets), GET /ws/ingest?wipeId=&access_token=&hostname= (one packet per
//   binary message; 12-byte "RRTS" marker + int64 server ticks before packets of a new server time).
// Every request needs the bearer token (Authorization header, or access_token for the WebSocket), compared in constant
// time. Abuse limits: 8 bad tokens in 5 min from one address → that address is refused for 10 min; optional "only this
// address"; 16 connections at once; header 16 KB; JSON 64 MB, map 1 GB, save 2 GB (streamed to disk), packet 16 MB.
// Uploads are written under DataDir/<wipe id>/. Everything the editor needs goes out through Events (main thread).
public sealed class RelayReceiver
{
    public enum Ev { Log, Warn, AuthFail, Key, Manifest, StringPool, Map, Snapshot, WsOpen, WsClosed, Wipe }
    public sealed class Evt { public Ev Type; public string Text = "", Path = "", Path2 = ""; public Dictionary<uint, string> Dict; }

    public string BindAddress = "0.0.0.0"; public int Port = 28090; public string Token = ""; public string AllowFrom = "";
    public string DataDir = "";
    public long MaxJson = 64L << 20, MaxMap = 1L << 30, MaxSave = 2L << 30, MaxPacket = 16L << 20;
    public readonly ConcurrentQueue<Evt> Events = new();
    public Action<long, byte[]> OnPacket;   // (server ticks of the last marker, plaintext packet) on the socket thread

    public volatile string WipeId = "", Hostname = "", Peer = "";
    public volatile bool Listening, WsOpen, Encrypted;   // Encrypted: packets other than console ones arrive encrypted
    public long Packets, Bytes, Markers, Decrypted, DecryptFails, AuthFails, Rejected, Uploads;
    public string ListenError = "";
    public long LastTicks;

    TcpListener _tcp; CancellationTokenSource _cts; int _conns;
    byte[] _priv, _pub; byte[] _key; AesGcm _gcm; readonly object _keyLock = new();
    int _plainStreak;   // non-console packets that were not encrypted in a row (stop trying after 20)
    readonly Dictionary<string, List<DateTime>> _fails = new(); readonly Dictionary<string, DateTime> _blocked = new();
    WebSocket _ws;

    public bool HasKey { get { lock (_keyLock) return _key != null; } }

    void Post(Ev t, string text, string path = "", string path2 = "", Dictionary<uint, string> d = null) => Events.Enqueue(new Evt { Type = t, Text = text ?? "", Path = path ?? "", Path2 = path2 ?? "", Dict = d });

    public bool Start()
    {
        Stop();
        try
        {
            var ip = string.IsNullOrWhiteSpace(BindAddress) || BindAddress == "0.0.0.0" ? IPAddress.Any : BindAddress == "::" ? IPAddress.IPv6Any : IPAddress.Parse(BindAddress.Trim());
            _tcp = new TcpListener(ip, Port);
            _tcp.Start(32);
            if (Port == 0) Port = ((IPEndPoint)_tcp.LocalEndpoint).Port;
        }
        catch (Exception e) { ListenError = e.Message; _tcp = null; Listening = false; return false; }
        _cts = new CancellationTokenSource();
        Listening = true; ListenError = "";
        var ct = _cts.Token;
        var th = new Thread(() => AcceptLoop(ct)) { IsBackground = true, Name = "RelayAccept" };
        th.Start();
        Post(Ev.Log, $"relay receiver listening on {BindAddress}:{Port}");
        return true;
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _tcp?.Stop(); } catch { }
        _tcp = null; Listening = false;
        var ws = _ws; _ws = null;
        if (ws != null) try { ws.Abort(); ws.Dispose(); } catch { }
        WsOpen = false;
        lock (_keyLock) { _gcm?.Dispose(); _gcm = null; if (_key != null) CryptographicOperations.ZeroMemory(_key); _key = null; }
    }

    void AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = _tcp.AcceptTcpClient(); }
            catch { if (ct.IsCancellationRequested) break; Thread.Sleep(50); continue; }
            if (Interlocked.Increment(ref _conns) > 16) { Interlocked.Decrement(ref _conns); try { c.Close(); } catch { } Interlocked.Increment(ref Rejected); continue; }
            var t = Task.Run(async () =>
            {
                try { await Handle(c, ct); }
                catch (Exception e) { Post(Ev.Warn, "relay connection: " + e.GetBaseException().Message); }
                finally { Interlocked.Decrement(ref _conns); Linger(c); }
            });
            t.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    // close gracefully: a request refused before its body was read would otherwise end in a TCP reset instead of the reply
    static void Linger(TcpClient c)
    {
        try
        {
            if (c.Connected)
            {
                c.Client.Shutdown(SocketShutdown.Send);
                var buf = new byte[16384]; var sw = System.Diagnostics.Stopwatch.StartNew(); long n = 0;
                c.Client.ReceiveTimeout = 300;
                while (sw.ElapsedMilliseconds < 600 && n < (4 << 20)) { int k; try { k = c.Client.Receive(buf); } catch { break; } if (k <= 0) break; n += k; }
            }
        }
        catch { }
        try { c.Close(); } catch { }
    }

    // ------------------------------------------------------------------ HTTP
    sealed class Req
    {
        public string Method = "", Path = "", Query = ""; public readonly Dictionary<string, string> H = new(StringComparer.OrdinalIgnoreCase);
        public string Q(string k) { foreach (var kv in Query.Split('&', StringSplitOptions.RemoveEmptyEntries)) { int i = kv.IndexOf('='); var n = i < 0 ? kv : kv[..i]; if (n.Equals(k, StringComparison.OrdinalIgnoreCase)) return Uri.UnescapeDataString((i < 0 ? "" : kv[(i + 1)..]).Replace('+', ' ')); } return null; }
    }

    // buffered reader over the socket stream (headers, then the body through Read)
    sealed class Conn
    {
        public readonly Stream S; readonly byte[] _b = new byte[64 * 1024]; int _p, _n;
        public Conn(Stream s) { S = s; }
        public async Task<string> Line(int max, CancellationToken ct)
        {
            var sb = new StringBuilder();
            while (true)
            {
                if (_p >= _n) { _n = await S.ReadAsync(_b, ct); _p = 0; if (_n <= 0) return sb.Length > 0 ? sb.ToString() : null; }
                byte c = _b[_p++];
                if (c == '\n') return sb.ToString().TrimEnd('\r');
                sb.Append((char)c);
                if (sb.Length > max) throw new IOException("header line too long");
            }
        }
        public bool Buffered => _p < _n;
        public int Take(Span<byte> d) { int k = Math.Min(d.Length, _n - _p); _b.AsSpan(_p, k).CopyTo(d); _p += k; return k; }
        public async Task<int> Read(byte[] buf, int off, int cnt, CancellationToken ct)
        {
            if (_p < _n) { int k = Math.Min(cnt, _n - _p); Buffer.BlockCopy(_b, _p, buf, off, k); _p += k; return k; }
            return await S.ReadAsync(buf.AsMemory(off, cnt), ct);
        }
    }

    async Task Handle(TcpClient c, CancellationToken ct)
    {
        c.NoDelay = true;
        string ip = (c.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
        if (ip.StartsWith("::ffff:")) ip = ip[7..];
        var st = c.GetStream();
        var conn = new Conn(st);
        if (IsBlocked(ip)) { await Respond(st, 429, "Too many failed attempts"); Interlocked.Increment(ref Rejected); return; }
        if (!string.IsNullOrWhiteSpace(AllowFrom) && !AllowFrom.Split(',', ' ', ';').Select(x => x.Trim()).Where(x => x.Length > 0).Any(a => a == ip || (a == "127.0.0.1" && ip == "::1")))
        { await Respond(st, 403, "Forbidden"); Interlocked.Increment(ref Rejected); Post(Ev.Warn, $"relay: refused a connection from {ip} (not the allowed server address)"); return; }
        using var hcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hcts.CancelAfter(15000);
        var req = new Req();
        string first = await conn.Line(8192, hcts.Token);
        if (string.IsNullOrEmpty(first)) return;
        var parts = first.Split(' ');
        if (parts.Length < 3) { await Respond(st, 400, "Bad request"); return; }
        req.Method = parts[0].ToUpperInvariant();
        var target = parts[1]; int q = target.IndexOf('?');
        req.Path = (q < 0 ? target : target[..q]).ToLowerInvariant().Replace("//", "/");
        req.Query = q < 0 ? "" : target[(q + 1)..];
        int hb = first.Length;
        while (true)
        {
            var l = await conn.Line(8192, hcts.Token);
            if (l == null) return;
            if (l.Length == 0) break;
            hb += l.Length;
            if (hb > 16384) { await Respond(st, 431, "Headers too large"); return; }
            int i = l.IndexOf(':'); if (i > 0) req.H[l[..i].Trim()] = l[(i + 1)..].Trim();
        }
        string auth = req.H.TryGetValue("Authorization", out var a) && a.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? a[7..].Trim() : null;
        if (auth == null && req.Path == "/ws/ingest") auth = req.Q("access_token");
        if (string.IsNullOrEmpty(Token) || !RelayCrypto.SameSecret(auth, Token))
        {
            Fail(ip);
            Interlocked.Increment(ref AuthFails);
            Post(Ev.AuthFail, $"relay: request from {ip} to {req.Path} refused — {(auth == null ? "no token" : "wrong token")}");
            await Respond(st, 401, "Unauthorized");
            return;
        }
        Peer = ip;
        string wipe = req.H.TryGetValue("X-Wipe-Id", out var w) ? w : req.Q("wipeId") ?? "";
        if (!string.IsNullOrEmpty(wipe) && wipe != WipeId) { WipeId = wipe; Post(Ev.Wipe, wipe); }
        if (req.H.TryGetValue("Expect", out var ex) && ex.Contains("100-continue", StringComparison.OrdinalIgnoreCase)) await st.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"), ct);
        try
        {
            switch (req.Method, req.Path)
            {
                case ("GET", "/ws/ingest"): await Ingest(conn, req, ct); return;
                case ("POST", "/api/auth/exchangekey"): await KeyExchange(conn, st, req, ct); return;
                case ("POST", "/api/manifest"): await Dict(conn, st, req, Ev.Manifest, ct); return;
                case ("POST", "/api/stringpool"): await Dict(conn, st, req, Ev.StringPool, ct); return;
                case ("POST", "/api/mapsnapshot"): await MapUpload(conn, st, req, ct); return;
                case ("POST", "/api/snapshot"): await SaveUpload(conn, st, req, ct); return;
                case ("POST", "/api/packet"): await PacketBatch(conn, st, req, ct); return;
                default: await Respond(st, 404, "Not found"); return;
            }
        }
        catch (TooBig tb) { await Respond(st, 413, "Payload too large"); Post(Ev.Warn, $"relay: {req.Path} upload refused — {tb.Message}"); }
    }

    sealed class TooBig : Exception { public TooBig(string m) : base(m) { } }

    static async Task Respond(Stream s, int code, string body, string type = "text/plain")
    {
        string reason = code switch { 200 => "OK", 101 => "Switching Protocols", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found", 413 => "Payload Too Large", 429 => "Too Many Requests", 431 => "Request Header Fields Too Large", _ => "Error" };
        var b = Encoding.UTF8.GetBytes(body ?? "");
        var h = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {reason}\r\nContent-Type: {type}; charset=utf-8\r\nContent-Length: {b.Length}\r\nConnection: close\r\n{(code == 401 ? "WWW-Authenticate: Bearer\r\n" : "")}\r\n");
        try { await s.WriteAsync(h); await s.WriteAsync(b); await s.FlushAsync(); } catch { }
    }

    void Fail(string ip)
    {
        lock (_fails)
        {
            var now = DateTime.UtcNow;
            if (!_fails.TryGetValue(ip, out var l)) _fails[ip] = l = new List<DateTime>();
            l.RemoveAll(t => (now - t).TotalMinutes > 5);
            l.Add(now);
            if (l.Count >= 8) { _blocked[ip] = now.AddMinutes(10); l.Clear(); Post(Ev.Warn, $"relay: {ip} sent 8 wrong tokens in 5 minutes — refused for 10 minutes"); }
        }
    }
    bool IsBlocked(string ip) { lock (_fails) { if (_blocked.TryGetValue(ip, out var until)) { if (DateTime.UtcNow < until) return true; _blocked.Remove(ip); } return false; } }

    // request body → stream (Content-Length or chunked), refusing more than max bytes
    async Task Body(Conn c, Req r, Stream outS, long max, CancellationToken ct)
    {
        var buf = new byte[256 * 1024];
        async Task Copy(long n)
        {
            while (n > 0)
            {
                using var to = CancellationTokenSource.CreateLinkedTokenSource(ct); to.CancelAfter(60000);
                int k = await c.Read(buf, 0, (int)Math.Min(buf.Length, n), to.Token);
                if (k <= 0) throw new IOException("the connection closed during the upload");
                await outS.WriteAsync(buf.AsMemory(0, k), ct); n -= k;
            }
        }
        if (r.H.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            long total = 0;
            while (true)
            {
                var l = await c.Line(1024, ct) ?? throw new IOException("truncated chunked body");
                int semi = l.IndexOf(';'); if (semi >= 0) l = l[..semi];
                long n = Convert.ToInt64(l.Trim(), 16);
                if (n == 0) { while (!string.IsNullOrEmpty(await c.Line(8192, ct))) { } break; }
                total += n; if (total > max) throw new TooBig($"more than {max >> 20} MB");
                await Copy(n);
                await c.Line(16, ct);
            }
        }
        else
        {
            long len = r.H.TryGetValue("Content-Length", out var cl) && long.TryParse(cl, out var v) ? v : 0;
            if (len > max) throw new TooBig($"{len >> 20} MB is more than the {max >> 20} MB limit");
            await Copy(len);
        }
    }
    async Task<byte[]> BodyBytes(Conn c, Req r, long max, CancellationToken ct) { using var ms = new MemoryStream(); await Body(c, r, ms, max, ct); return ms.ToArray(); }

    string WipeDir()
    {
        string w = new string((WipeId ?? "").Where(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_').Take(64).ToArray());
        var d = Path.Combine(DataDir, w.Length > 0 ? w : "unknown");
        Directory.CreateDirectory(d);
        return d;
    }
    static string SafeName(string n, string def)
    {
        n = Path.GetFileName((n ?? "").Replace('\\', '/').Trim('"', ' '));
        n = new string(n.Where(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' or ' ').Take(120).ToArray()).Trim('.', ' ');
        return n.Length > 0 ? n : def;
    }

    async Task KeyExchange(Conn c, Stream st, Req r, CancellationToken ct)
    {
        var body = await BodyBytes(c, r, 64 * 1024, ct);
        string pk;
        try
        {
            using var doc = JsonDocument.Parse(body);
            pk = Prop(doc.RootElement, "clientPublicKey");
            var w = Prop(doc.RootElement, "wipeId");
            if (!string.IsNullOrEmpty(w) && w != WipeId) { WipeId = w; Post(Ev.Wipe, w); }
        }
        catch { await Respond(st, 400, "bad json"); return; }
        byte[] peer;
        try { peer = RelayCrypto.BechDecode(pk, out var hrp); if (hrp != "rk" || peer.Length != 32) throw new FormatException("not an rk key"); }
        catch (Exception e) { await Respond(st, 400, "bad key"); Post(Ev.Warn, "relay: key exchange refused — " + e.Message); return; }
        var (priv, pub) = RelayCrypto.X25519KeyPair();
        byte[] key;
        try { key = RelayCrypto.RelayKey(priv, peer); }
        catch (Exception e) { await Respond(st, 400, "bad key"); Post(Ev.Warn, "relay: key exchange refused — " + e.Message); return; }
        lock (_keyLock)
        {
            _gcm?.Dispose(); _gcm = RelayCrypto.GcmSupported ? new AesGcm(key, 16) : null;
            if (_key != null) CryptographicOperations.ZeroMemory(_key);
            _key = key; _priv = priv; _pub = pub; _plainStreak = 0; Encrypted = false;
        }
        CryptographicOperations.ZeroMemory(priv);
        await Respond(st, 200, JsonSerializer.Serialize(new Dictionary<string, string> { ["serverPublicKey"] = RelayCrypto.BechEncode("rk", pub) }), "application/json");
        Post(Ev.Key, RelayCrypto.GcmSupported ? "relay: key exchange done — console traffic will be decrypted" : "relay: key exchange done, but this system has no AES-GCM: encrypted packets cannot be read");
    }
    static string Prop(JsonElement e, string name)
    {
        foreach (var p in e.EnumerateObject()) if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString();
        return null;
    }

    async Task Dict(Conn c, Stream st, Req r, Ev kind, CancellationToken ct)
    {
        var body = await BodyBytes(c, r, MaxJson, ct);
        Dictionary<uint, string> d;
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(body) ?? new();
            d = new Dictionary<uint, string>(raw.Count);
            foreach (var kv in raw) if (uint.TryParse(kv.Key, out var k)) d[k] = kv.Value;
        }
        catch { await Respond(st, 400, "bad json"); return; }
        try { File.WriteAllBytes(Path.Combine(WipeDir(), kind == Ev.Manifest ? "manifest.json" : "stringpool.json"), body); } catch { }
        Interlocked.Increment(ref Uploads);
        await Respond(st, 200, "OK");
        Post(kind, $"relay: {(kind == Ev.Manifest ? "prefab manifest" : "string pool")} received ({d.Count} entries)", d: d);
    }

    async Task SaveUpload(Conn c, Stream st, Req r, CancellationToken ct)
    {
        string dir = WipeDir(), tmp = Path.Combine(dir, "snapshot.sav.part"), dst = Path.Combine(dir, "snapshot.sav");
        try
        {
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) await Body(c, r, f, MaxSave, ct);
            File.Move(tmp, dst, true);
        }
        catch { try { File.Delete(tmp); } catch { } throw; }
        Interlocked.Increment(ref Uploads);
        await Respond(st, 200, "OK");
        Post(Ev.Snapshot, $"relay: world save snapshot received ({new FileInfo(dst).Length / 1048576.0:F1} MB)", dst);
    }

    // multipart/form-data: the body goes to a temp file, then each part (map, dat) is cut out of it in a streaming pass
    async Task MapUpload(Conn c, Stream st, Req r, CancellationToken ct)
    {
        string ctype = r.H.TryGetValue("Content-Type", out var cty) ? cty : "";
        int bi = ctype.IndexOf("boundary=", StringComparison.OrdinalIgnoreCase);
        if (bi < 0) { await Respond(st, 400, "multipart boundary missing"); return; }
        string boundary = ctype[(bi + 9)..].Split(';')[0].Trim().Trim('"');
        string dir = WipeDir(), tmp = Path.Combine(dir, "mapupload.part");
        var saved = new Dictionary<string, string>();
        try
        {
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) await Body(c, r, f, MaxMap, ct);
            foreach (var (name, file, path) in SplitMultipart(tmp, boundary, dir)) saved[name] = path;
        }
        finally { try { File.Delete(tmp); } catch { } }
        if (!saved.TryGetValue("map", out var map)) { await Respond(st, 400, "no map part"); Post(Ev.Warn, "relay: map upload had no 'map' part"); return; }
        Interlocked.Increment(ref Uploads);
        await Respond(st, 200, "OK");
        Post(Ev.Map, $"relay: server map received — {Path.GetFileName(map)} ({new FileInfo(map).Length / 1048576.0:F1} MB)", map, saved.GetValueOrDefault("dat", ""));
    }

    public static List<(string name, string file, string path)> SplitMultipart(string src, string boundary, string outDir)
    {
        var res = new List<(string, string, string)>();
        var delim = Encoding.ASCII.GetBytes("\r\n--" + boundary);
        using var fs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        // the body starts with "--boundary\r\n" (no leading CRLF): treat it as if it had one
        var first = Encoding.ASCII.GetBytes("--" + boundary);
        var head = new byte[first.Length];
        if (fs.Read(head, 0, head.Length) != head.Length || !head.AsSpan().SequenceEqual(first)) throw new InvalidDataException("multipart body does not start with the boundary");
        while (true)
        {
            // after a delimiter: "--" = end, else CRLF + part headers
            int a = fs.ReadByte(), b = fs.ReadByte();
            if (a == '-' && b == '-') break;
            if (a != '\r' || b != '\n') throw new InvalidDataException("bad multipart delimiter");
            string name = "", file = "";
            while (true)
            {
                var line = new StringBuilder(); int ch;
                while ((ch = fs.ReadByte()) >= 0 && ch != '\n') { line.Append((char)ch); if (line.Length > 4096) throw new InvalidDataException("multipart header too long"); }
                if (ch < 0) throw new InvalidDataException("truncated multipart");
                var l = line.ToString().TrimEnd('\r');
                if (l.Length == 0) break;
                if (l.StartsWith("Content-Disposition", StringComparison.OrdinalIgnoreCase))
                    foreach (var p in l.Split(';').Select(x => x.Trim()))
                    {
                        if (p.StartsWith("name=", StringComparison.OrdinalIgnoreCase)) name = p[5..].Trim('"');
                        else if (p.StartsWith("filename=", StringComparison.OrdinalIgnoreCase)) file = p[9..].Trim('"');
                    }
            }
            string outPath = name is "map" or "dat" ? Path.Combine(outDir, SafeName(file, name == "map" ? "server.map" : "server.dat")) : null;
            if (outPath != null && name == "map" && !outPath.EndsWith(".map", StringComparison.OrdinalIgnoreCase)) outPath += ".map";
            using var o = outPath != null ? new FileStream(outPath + ".part", FileMode.Create, FileAccess.Write) : null;
            // copy until the delimiter: 1 MB blocks, the last delim-1 bytes held back in case the delimiter spans two blocks
            var buf = new byte[(1 << 20) + delim.Length]; int have = 0; bool found = false;
            while (true)
            {
                int rd = fs.Read(buf, have, buf.Length - have);
                int tot = have + rd;
                int idx = buf.AsSpan(0, tot).IndexOf(delim);
                if (idx >= 0)
                {
                    o?.Write(buf, 0, idx);
                    fs.Position -= tot - idx - delim.Length;   // back to just after the delimiter
                    found = true; break;
                }
                if (rd == 0) break;
                int keep = Math.Min(delim.Length - 1, tot);
                o?.Write(buf, 0, tot - keep);
                Buffer.BlockCopy(buf, tot - keep, buf, 0, keep); have = keep;
            }
            if (!found) throw new InvalidDataException("multipart end not found");
            if (o != null) { o.Dispose(); File.Move(outPath + ".part", outPath, true); res.Add((name, file, outPath)); }
        }
        return res;
    }

    async Task PacketBatch(Conn c, Stream st, Req r, CancellationToken ct)
    {
        var body = await BodyBytes(c, r, MaxPacket * 4, ct);
        int p = 0, n = 0;
        while (p + 4 <= body.Length)
        {
            int len = BitConverter.ToInt32(body, p); p += 4;
            if (len < 0 || p + len > body.Length) break;
            Packet(body.AsSpan(p, len).ToArray()); p += len; n++;
        }
        await Respond(st, 200, "OK");
    }

    // ------------------------------------------------------------------ WebSocket ingest
    async Task Ingest(Conn c, Req r, CancellationToken ct)
    {
        if (!r.H.TryGetValue("Sec-WebSocket-Key", out var key) || !(r.H.TryGetValue("Upgrade", out var up) && up.Contains("websocket", StringComparison.OrdinalIgnoreCase)))
        { await Respond(c.S, 400, "WebSocket upgrade expected"); return; }
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await c.S.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), ct);
        var hn = r.Q("hostname"); if (!string.IsNullOrEmpty(hn)) Hostname = hn.Length > 120 ? hn[..120] : hn;
        var ws = WebSocket.CreateFromStream(new PrefixStream(c), new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(30) });
        var old = Interlocked.Exchange(ref _ws, ws);
        if (old != null) try { old.Abort(); } catch { }
        WsOpen = true;
        string reco = r.Q("reconnectAttempt");
        Post(Ev.WsOpen, $"relay: live stream connected from {Peer}{(string.IsNullOrEmpty(Hostname) ? "" : $" ({Hostname})")}{(reco != null ? $", reconnect attempt {reco}" : "")}");
        var buf = new byte[256 * 1024]; var msg = new MemoryStream();
        string why = "closed";
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var res = await ws.ReceiveAsync(buf, ct);
                if (res.MessageType == WebSocketMessageType.Close) { why = $"closed by the server ({res.CloseStatusDescription})"; try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { } break; }
                msg.Write(buf, 0, res.Count);
                if (msg.Length > MaxPacket) { why = "packet larger than 16 MB"; break; }
                if (!res.EndOfMessage) continue;
                if (res.MessageType == WebSocketMessageType.Binary) Packet(msg.ToArray());
                msg.SetLength(0);
            }
        }
        catch (Exception e) { why = e.GetBaseException().Message; }
        finally
        {
            if (Interlocked.CompareExchange(ref _ws, null, ws) == ws) WsOpen = false;
            try { ws.Dispose(); } catch { }
            Post(Ev.WsClosed, "relay: live stream " + why);
        }
    }

    // WebSocket.CreateFromStream over the socket, first handing back bytes already buffered by the header reader
    sealed class PrefixStream : Stream
    {
        readonly Conn _c; public PrefixStream(Conn c) { _c = c; }
        public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() => _c.S.Flush();
        public override Task FlushAsync(CancellationToken ct) => _c.S.FlushAsync(ct);
        public override int Read(byte[] b, int o, int n) => _c.Read(b, o, n, CancellationToken.None).GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> m, CancellationToken ct = default)
        {
            if (_c.Buffered) return _c.Take(m.Span);
            return await _c.S.ReadAsync(m, ct);
        }
        public override Task<int> ReadAsync(byte[] b, int o, int n, CancellationToken ct) => _c.Read(b, o, n, ct);
        public override void Write(byte[] b, int o, int n) => _c.S.Write(b, o, n);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> m, CancellationToken ct = default) => _c.S.WriteAsync(m, ct);
        public override Task WriteAsync(byte[] b, int o, int n, CancellationToken ct) => _c.S.WriteAsync(b, o, n, ct);
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
    }

    // one relayed message: a time marker, or a packet (decrypted when it is encrypted)
    void Packet(byte[] p)
    {
        Interlocked.Increment(ref Packets); Interlocked.Add(ref Bytes, p.Length);
        if (p.Length == 12 && BitConverter.ToInt32(p, 0) == 0x53545252) { LastTicks = BitConverter.ToInt64(p, 4); Interlocked.Increment(ref Markers); return; }
        if (p.Length < 1) return;
        int type = p[0] - 140;
        bool console = type is 11 or 12;
        if (p.Length >= 29 && (console || Encrypted || _plainStreak < 20))
        {
            byte[] plain = null;
            lock (_keyLock)
            {
                if (_gcm != null)
                {
                    try
                    {
                        var pt = new byte[p.Length - 29 + 1];
                        _gcm.Decrypt(p.AsSpan(1, 12), p.AsSpan(13, p.Length - 29), p.AsSpan(p.Length - 16), pt.AsSpan(1));
                        pt[0] = p[0]; plain = pt;
                    }
                    catch (CryptographicException) { }
                }
            }
            if (plain != null) { Interlocked.Increment(ref Decrypted); if (!console) { Encrypted = true; _plainStreak = 0; } p = plain; }
            else if (console) { Interlocked.Increment(ref DecryptFails); return; }
            else if (!Encrypted) _plainStreak++;
        }
        else if (console) { Interlocked.Increment(ref DecryptFails); return; }
        try { OnPacket?.Invoke(LastTicks, p); } catch (Exception e) { Post(Ev.Warn, "relay packet: " + e.Message); }
    }
}
