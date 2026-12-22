using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RustBuild;

// Rust Web RCON client (Facepunch.Rcon / Fleck on the server): ws://host:port/<password>. A wrong password is not an HTTP
// error: the server completes the handshake and closes the socket, and after 5 wrong tries the address is refused for
// 5 minutes (Listener.MaxPasswordFailures / BanDuration) — so the login is confirmed with "serverinfo" and a refused
// login is never retried by itself. Commands: {"Identifier": n, "Message": cmd, "Name": "RustBuild"}; replies carry the
// same Identifier; console output / chat are broadcast with Identifier 0 or -1 (Type Generic / Warning / Error / Chat / Report).
public sealed class RelayRcon
{
    public enum St { Off, Connecting, Online, Failed }
    public sealed class Msg { public int Id; public string Type = "Generic", Text = ""; }
    public string Host = "127.0.0.1"; public int Port = 28016; public string Password = ""; public bool Secure;
    public volatile St State = St.Off; public volatile string LastError = "";
    public volatile bool AuthRefused;   // the server closed the socket on login: wrong password or a banned address
    public readonly ConcurrentQueue<Msg> Inbox = new();
    public long Sent, Received; public DateTime OnlineSince;
    ClientWebSocket _ws; CancellationTokenSource _cts; int _id = 1000;
    sealed class Pend { public readonly TaskCompletionSource<string> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously); public readonly StringBuilder Sb = new(); public bool Started; }
    readonly ConcurrentDictionary<int, Pend> _pending = new();
    readonly SemaphoreSlim _sendLock = new(1, 1);

    public bool Online => State == St.Online;

    public async Task<bool> Connect(int timeoutMs = 10000)
    {
        Close();
        State = St.Connecting; LastError = ""; AuthRefused = false;
        _cts = new CancellationTokenSource();
        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        _ws = ws;
        try
        {
            using var to = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token); to.CancelAfter(timeoutMs);
            var uri = new Uri($"{(Secure ? "wss" : "ws")}://{Host.Trim()}:{Port}/{Uri.EscapeDataString(Password ?? "")}");
            await ws.ConnectAsync(uri, to.Token);
        }
        catch (Exception e)
        {
            State = St.Failed;
            var m = e.GetBaseException().Message;
            LastError = e is OperationCanceledException || m.Contains("timed out", StringComparison.OrdinalIgnoreCase) ? $"no answer from {Host}:{Port} (is RCON on — rcon.web 1 — and the port open?)" : $"cannot reach RCON at {Host}:{Port}: {m}";
            try { ws.Dispose(); } catch { }
            _ws = null;
            return false;
        }
        var ct = _cts.Token;
        var loop = Task.Run(() => Receive(ws, ct));
        _ = loop.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);
        // login check: a refused password closes the socket instead of answering
        try
        {
            await Command("serverinfo", 8000, confirmLogin: true);
            State = St.Online; OnlineSince = DateTime.Now;
            return true;
        }
        catch (Exception e)
        {
            State = St.Failed;
            if (AuthRefused || ws.State != WebSocketState.Open) { AuthRefused = true; LastError = "the server refused the RCON password (or this address is temporarily banned after 5 wrong passwords — wait 5 minutes)"; }
            else LastError = "RCON did not answer: " + e.GetBaseException().Message;
            Close(keepState: true);
            return false;
        }
    }

    async Task Receive(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[64 * 1024]; var sb = new System.IO.MemoryStream();
        string why = "closed";
        bool gotAny = false;
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close) { why = "closed by the server"; if (!gotAny) AuthRefused = true; break; }
                sb.Write(buf, 0, r.Count);
                if (sb.Length > 32 << 20) { why = "message too large"; break; }
                if (!r.EndOfMessage) continue;
                var txt = Encoding.UTF8.GetString(sb.GetBuffer(), 0, (int)sb.Length); sb.SetLength(0);
                gotAny = true; Interlocked.Increment(ref Received);
                Msg m;
                try
                {
                    using var doc = JsonDocument.Parse(txt);
                    var e = doc.RootElement;
                    m = new Msg
                    {
                        Id = e.TryGetProperty("Identifier", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt32() : 0,
                        Type = e.TryGetProperty("Type", out var t) ? t.ToString() : "Generic",
                        Text = e.TryGetProperty("Message", out var mm) ? (mm.ValueKind == JsonValueKind.String ? mm.GetString() : mm.ToString()) : "",
                    };
                }
                catch { m = new Msg { Text = txt }; }
                if (m.Id > 0 && _pending.TryGetValue(m.Id, out var pd))
                {
                    // everything the command printed comes with its Identifier in the same server frame: gather 200 ms
                    lock (pd) { if (pd.Sb.Length > 0) pd.Sb.Append('\n'); pd.Sb.Append(m.Text); if (!pd.Started) { pd.Started = true; int id = m.Id; _ = Task.Delay(200).ContinueWith(_ => { if (_pending.TryRemove(id, out var q)) lock (q) q.Tcs.TrySetResult(q.Sb.ToString()); }); } }
                }
                else Inbox.Enqueue(m);
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { why = e.GetBaseException().Message; }
        catch { }
        foreach (var kv in _pending) if (_pending.TryRemove(kv.Key, out var pd)) { pd.Tcs.TrySetException(new WebSocketException("RCON connection " + why)); _ = pd.Tcs.Task.Exception; }   // read here: nobody may be waiting for it any more
        if (!ct.IsCancellationRequested && State == St.Online) { State = St.Failed; LastError = "RCON connection " + why; }
    }

    // sends a command; the task ends with its first reply (Identifier match)
    public async Task<string> Command(string cmd, int timeoutMs = 10000, bool confirmLogin = false)
    {
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open || (!confirmLogin && State != St.Online)) throw new InvalidOperationException("RCON is not connected");
        int id = Interlocked.Increment(ref _id);
        if (id > 2_000_000_000) Interlocked.Exchange(ref _id, 1000);
        var pend = new Pend(); var tcs = pend.Tcs;
        _pending[id] = pend;
        var json = JsonSerializer.Serialize(new { Identifier = id, Message = cmd, Name = "RustBuild" });
        await _sendLock.WaitAsync();
        try { await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, _cts?.Token ?? default); Interlocked.Increment(ref Sent); }
        finally { _sendLock.Release(); }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
        if (done != tcs.Task) { _pending.TryRemove(id, out _); throw new TimeoutException($"no reply to '{FirstWord(cmd)}' in {timeoutMs / 1000} s"); }
        return await tcs.Task;
    }
    static string FirstWord(string s) { int i = s.IndexOf(' '); return i < 0 ? s : s[..i]; }

    public void Close(bool keepState = false)
    {
        try { _cts?.Cancel(); } catch { }
        var ws = _ws; _ws = null;
        if (ws != null) { try { ws.Abort(); } catch { } try { ws.Dispose(); } catch { } }
        if (!keepState) State = St.Off;
    }

    // free text for commands that print their whole argument line (global.say): control characters removed
    public static string Plain(string s) { var sb = new StringBuilder(); foreach (var c in s ?? "") if (!char.IsControl(c)) sb.Append(c); return sb.ToString().Trim(); }

    // Rust console argument quoting (StringExtensions.QuoteSafe): control characters removed, \ and " escaped
    public static string Q(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s ?? "") if (!char.IsControl(c)) sb.Append(c);
        var v = sb.ToString().Replace("\\", "").Replace("\"", "\\\"");
        return "\"" + v + "\"";
    }
}
