using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace RustBuild;

// Minimal HTTP/1.1 server for the AI assistant (Model Context Protocol, Streamable HTTP transport). Loopback only, one
// thread per connection, keep-alive, Content-Length or chunked request bodies, plain or Server-Sent-Events responses.
// No Godot calls here: requests are handed to Handler on the connection thread (Mcp.cs marshals tool calls to the main thread).
public sealed class McpHttpServer
{
    public sealed class Ctx
    {
        public string Method, Path, Version;
        public readonly Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
        public byte[] Body;
        public string Remote;
        public bool Secure;   // arrived over TLS (RemoteControl.cs)
        public Stream In;     // buffered request stream: a handler that takes the connection over (WebSocket) reads from here
        internal Stream S;
        public Stream Out => S;
        public void TakeOver() { Sent = true; Close = true; }   // the handler owned the connection; close it when the handler returns
        internal bool Sent, Sse, Close;
        public string Header(string k) => Headers.TryGetValue(k, out var v) ? v : null;

        public void Respond(int status, string contentType, byte[] body, Dictionary<string, string> extra = null)
        {
            if (Sent) return;
            Sent = true;
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(Reason(status)).Append("\r\n");
            if (contentType != null) sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(body?.Length ?? 0).Append("\r\n");
            sb.Append("Cache-Control: no-store\r\n");
            if (extra != null) foreach (var kv in extra) sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            sb.Append(Close ? "Connection: close\r\n" : "Connection: keep-alive\r\n");
            sb.Append("\r\n");
            var h = Encoding.ASCII.GetBytes(sb.ToString());
            S.Write(h, 0, h.Length);
            if (body != null && body.Length > 0) S.Write(body, 0, body.Length);
            S.Flush();
        }
        public void Respond(int status, string contentType, string body, Dictionary<string, string> extra = null) => Respond(status, contentType, body == null ? null : Encoding.UTF8.GetBytes(body), extra);

        // text/event-stream response (chunked; the connection closes when EndSse runs)
        public void BeginSse(Dictionary<string, string> extra = null)
        {
            if (Sent) return;
            Sent = true; Sse = true; Close = true;
            var sb = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n");
            if (extra != null) foreach (var kv in extra) sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            sb.Append("\r\n");
            var h = Encoding.ASCII.GetBytes(sb.ToString());
            S.Write(h, 0, h.Length); S.Flush();
        }
        public void SseEvent(string data)
        {
            if (!Sse) return;
            var sb = new StringBuilder("event: message\n");
            foreach (var line in data.Split('\n')) sb.Append("data: ").Append(line).Append('\n');
            sb.Append('\n');
            var b = Encoding.UTF8.GetBytes(sb.ToString());
            var size = Encoding.ASCII.GetBytes(b.Length.ToString("X") + "\r\n");
            S.Write(size, 0, size.Length); S.Write(b, 0, b.Length); S.Write(new byte[] { 13, 10 }, 0, 2); S.Flush();
        }
        public void EndSse()
        {
            if (!Sse) return;
            var end = Encoding.ASCII.GetBytes("0\r\n\r\n");
            try { S.Write(end, 0, end.Length); S.Flush(); } catch { }
            Sse = false;
        }
    }

    static string Reason(int s) => s switch
    {
        200 => "OK", 202 => "Accepted", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found",
        405 => "Method Not Allowed", 406 => "Not Acceptable", 413 => "Payload Too Large", 415 => "Unsupported Media Type", 500 => "Internal Server Error", 503 => "Service Unavailable", _ => "Status",
    };

    public Action<Ctx> Handler;
    public Action<string> Log;
    public int Port { get; private set; }
    public bool Running => _run;
    const int MaxHeader = 64 * 1024, MaxBody = 32 * 1024 * 1024;
    TcpListener _listener;
    Thread _accept;
    volatile bool _run;
    readonly List<TcpClient> _clients = new();

    public bool AnyInterface { get; private set; }
    public X509Certificate2 Cert;   // set before StartOn: every connection is TLS (HTTPS); null = plain HTTP (the AI assistant server)
    public int MaxConnections;      // 0 = no limit; more connections are closed at once
    public IPAddress Bound { get; private set; }

    // Listen on one address (IPv6Any = all, dual stack when possible). Used by Remote Control (RemoteControl.cs).
    public string StartOn(IPAddress bind, int port)
    {
        Stop();
        try
        {
            if (bind.Equals(IPAddress.IPv6Any) || bind.Equals(IPAddress.Any))
            {
                try { _listener = new TcpListener(IPAddress.IPv6Any, port); _listener.Server.DualMode = true; _listener.Server.ExclusiveAddressUse = true; _listener.Start(); }
                catch { _listener = new TcpListener(IPAddress.Any, port); _listener.Server.ExclusiveAddressUse = true; _listener.Start(); }
            }
            else { _listener = new TcpListener(bind, port); _listener.Server.ExclusiveAddressUse = true; _listener.Start(); }
        }
        catch (Exception e) { _listener = null; return e.Message; }
        Port = port; Bound = bind; AnyInterface = !IPAddress.IsLoopback(bind); _run = true;
        _accept = new Thread(AcceptLoop) { IsBackground = true, Name = "http-accept" };
        _accept.Start();
        return null;
    }

    // anyInterface = false: loopback only (default, never reachable from other computers); true: all interfaces (McpRemote.cs).
    public string Start(int port, bool anyInterface = false)
    {
        Stop();
        try
        {
            if (anyInterface)
            {
                try { _listener = new TcpListener(IPAddress.IPv6Any, port); _listener.Server.DualMode = true; _listener.Server.ExclusiveAddressUse = true; _listener.Start(); }
                catch { _listener = new TcpListener(IPAddress.Any, port); _listener.Server.ExclusiveAddressUse = true; _listener.Start(); }
            }
            else
            {
                _listener = new TcpListener(IPAddress.Loopback, port);
                _listener.Server.ExclusiveAddressUse = true;
                _listener.Start();
            }
        }
        catch (Exception e) { _listener = null; return e.Message; }
        Port = port; AnyInterface = anyInterface; _run = true;
        _accept = new Thread(AcceptLoop) { IsBackground = true, Name = "mcp-accept" };
        _accept.Start();
        return null;
    }

    public void Stop()
    {
        _run = false;
        try { _listener?.Stop(); } catch { }
        _listener = null;
        lock (_clients) { foreach (var c in _clients) try { c.Close(); } catch { } _clients.Clear(); }
    }

    void AcceptLoop()
    {
        var l = _listener;
        while (_run && l != null)
        {
            TcpClient c;
            try { c = l.AcceptTcpClient(); }
            catch { if (!_run) return; Thread.Sleep(50); continue; }
            lock (_clients) { if (MaxConnections > 0 && _clients.Count >= MaxConnections) { try { c.Close(); } catch { } continue; } _clients.Add(c); }
            new Thread(() => Serve(c)) { IsBackground = true, Name = "mcp-conn" }.Start();
        }
    }

    void Serve(TcpClient c)
    {
        string remote = "?";
        try
        {
            remote = c.Client.RemoteEndPoint?.ToString() ?? "?";
            c.NoDelay = true;
            c.ReceiveTimeout = 300_000;
            Stream s = c.GetStream();
            var cert = Cert;
            if (cert != null)
            {
                c.ReceiveTimeout = 15_000;
                var ssl = new SslStream(s, false);
                ssl.AuthenticateAsServer(new SslServerAuthenticationOptions { ServerCertificate = cert, ClientCertificateRequired = false });
                c.ReceiveTimeout = 300_000;
                s = ssl;
            }
            var buf = new BufferedStream(s, 16384);
            while (_run)
            {
                var ctx = ReadRequest(buf, s, out int err);
                if (ctx == null)
                {
                    if (err != 0) { var e = new Ctx { S = s, Close = true }; e.Respond(err, "text/plain", Reason(err)); }
                    break;
                }
                ctx.Remote = remote; ctx.In = buf; ctx.Secure = cert != null;
                try { Handler?.Invoke(ctx); }
                catch (Exception e)
                {
                    Log?.Invoke("handler: " + e.Message);
                    if (!ctx.Sent) try { ctx.Respond(500, "text/plain", "internal error"); } catch { }
                }
                if (ctx.Sse) ctx.EndSse();
                if (!ctx.Sent) ctx.Respond(500, "text/plain", "no response");
                if (ctx.Close) break;
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (System.Security.Authentication.AuthenticationException e) { Log?.Invoke($"TLS {remote}: {e.Message}"); }
        catch (Exception e) { Log?.Invoke($"connection {remote}: {e.Message}"); }
        finally
        {
            try { c.Close(); } catch { }
            lock (_clients) _clients.Remove(c);
        }
    }

    static string ReadLine(Stream s, ref int budget)
    {
        var sb = new StringBuilder();
        while (true)
        {
            int b = s.ReadByte();
            if (b < 0) return sb.Length == 0 ? null : sb.ToString();
            if (--budget < 0) throw new InvalidDataException("header too large");
            if (b == '\n') { if (sb.Length > 0 && sb[^1] == '\r') sb.Length--; return sb.ToString(); }
            sb.Append((char)b);
        }
    }

    static void ReadExact(Stream s, byte[] dst, int off, int n)
    {
        while (n > 0) { int r = s.Read(dst, off, n); if (r <= 0) throw new EndOfStreamException(); off += r; n -= r; }
    }

    Ctx ReadRequest(Stream buf, Stream raw, out int err)
    {
        err = 0;
        int budget = MaxHeader;
        string line;
        try { line = ReadLine(buf, ref budget); } catch (InvalidDataException) { err = 413; return null; }
        while (line == "") line = ReadLine(buf, ref budget);   // tolerate stray CRLF between requests
        if (line == null) return null;
        var parts = line.Split(' ');
        if (parts.Length < 3) { err = 400; return null; }
        var ctx = new Ctx { Method = parts[0].ToUpperInvariant(), Path = parts[1], Version = parts[2], S = raw };
        try
        {
            while (true)
            {
                var h = ReadLine(buf, ref budget);
                if (h == null) return null;
                if (h.Length == 0) break;
                int k = h.IndexOf(':');
                if (k <= 0) continue;
                ctx.Headers[h.Substring(0, k).Trim()] = h.Substring(k + 1).Trim();
            }
        }
        catch (InvalidDataException) { err = 413; return null; }
        string conn = ctx.Header("Connection") ?? "";
        ctx.Close = ctx.Version == "HTTP/1.0" ? !conn.Equals("keep-alive", StringComparison.OrdinalIgnoreCase) : conn.Equals("close", StringComparison.OrdinalIgnoreCase);
        if ((ctx.Header("Transfer-Encoding") ?? "").Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            var ms = new MemoryStream();
            while (true)
            {
                budget = MaxHeader; var szl = ReadLine(buf, ref budget);
                if (szl == null) return null;
                int semi = szl.IndexOf(';'); if (semi >= 0) szl = szl.Substring(0, semi);
                int n = Convert.ToInt32(szl.Trim(), 16);
                if (n == 0) { budget = MaxHeader; while (!string.IsNullOrEmpty(ReadLine(buf, ref budget))) { } break; }
                if (ms.Length + n > MaxBody) { err = 413; return null; }
                var chunk = new byte[n]; ReadExact(buf, chunk, 0, n); ms.Write(chunk, 0, n);
                budget = MaxHeader; ReadLine(buf, ref budget);
            }
            ctx.Body = ms.ToArray();
        }
        else if (long.TryParse(ctx.Header("Content-Length"), out long len) && len > 0)
        {
            if (len > MaxBody) { err = 413; return null; }
            ctx.Body = new byte[len]; ReadExact(buf, ctx.Body, 0, (int)len);
        }
        else ctx.Body = Array.Empty<byte>();
        return ctx;
    }
}
