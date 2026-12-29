using Godot;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace RustBuild;

// AI assistant connection.
// A Model Context Protocol server (spec 2025-06-18, JSON-RPC 2.0 over Streamable HTTP) on 127.0.0.1:<port>/mcp, off by default
// (Preferences ▸ AI Assistant). Every request needs the bearer token; read-only mode refuses edits; destructive commands
// (new / open / generate a map, deleting many prefabs) ask in the editor first unless turned off; co-op viewers can't edit.
// Requests are parsed on the connection thread (McpHttp.cs); tool handlers run on the main thread through a queue drained by
// a ticker node, so they use the same functions (and undo steps) as the menus. A call still running after a few seconds turns
// into a job the client polls with job_wait (MCP progress notifications are streamed when the client asks for them).
// Tools: McpTools*.cs. Guide / resources / prompts: McpGuide.cs. Preferences page + activity log: McpUi.cs.
public partial class Main
{
    public const int McpDefaultPort = 28160;
    static readonly string[] McpProtocols = { "2025-06-18", "2025-03-26", "2024-11-05" };
    bool _mcpEnabled, _mcpReadOnly, _mcpConfirm = true;
    bool _mcpAlwaysAllow;   // no confirmation prompts at all (off by default)
    int _mcpPort = McpDefaultPort;
    string _mcpToken = "";
    bool _mcpTokenUnsaved;   // made on this start: written once boot is done (the token must stay the same between runs)
    McpHttpServer _mcpSrv;
    string _mcpState = "Off";
    string _mcpVersion = "0";
    ServerSpawnsTicker _mcpTicker;
    readonly ConcurrentQueue<Action> _mcpMain = new();
    readonly ConcurrentDictionary<string, string> _mcpSessions = new();
    // TypeInfoResolver: a JsonValue made by the generic JsonArray.Add<T> / JsonValue.Create<T> is written through these options,
    // and options without a resolver throw "must specify a TypeInfoResolver" on MakeReadOnly (prefab_place, validate, terrain_sample grid).
    static readonly JsonSerializerOptions McpJsonOpts = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
    static readonly JsonSerializerOptions McpJsonPretty = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
    int _mcpEditRunning;          // edit commands still running (main thread)
    string _mcpEditWhat = "";
    readonly SemaphoreSlim _mcpCallGate = new(1, 1);

    // ---------------------------------------------------------------- prefs
    void McpLoadPrefs(ConfigFile cf)
    {
        _mcpEnabled = (bool)cf.GetValue("mcp", "enabled", false);
        _mcpPort = Math.Clamp((int)(long)cf.GetValue("mcp", "port", (long)McpDefaultPort), 1024, 65535);
        _mcpToken = (string)cf.GetValue("mcp", "token", "");
        _mcpReadOnly = (bool)cf.GetValue("mcp", "readOnly", false);
        _mcpConfirm = (bool)cf.GetValue("mcp", "confirm", true);
        _mcpAlwaysAllow = (bool)cf.GetValue("mcp", "alwaysAllow", false);
        McpRemoteLoadPrefs(cf);   // McpRemote.cs
        if (string.IsNullOrEmpty(_mcpToken)) { _mcpToken = McpNewToken(); _mcpTokenUnsaved = true; }
    }
    void McpSavePrefs(ConfigFile cf)
    {
        cf.SetValue("mcp", "enabled", _mcpEnabled);
        cf.SetValue("mcp", "port", (long)_mcpPort);
        cf.SetValue("mcp", "token", _mcpToken ?? "");
        cf.SetValue("mcp", "readOnly", _mcpReadOnly);
        cf.SetValue("mcp", "confirm", _mcpConfirm);
        cf.SetValue("mcp", "alwaysAllow", _mcpAlwaysAllow);
        McpRemoteSavePrefs(cf);
    }
    static string McpNewToken()
    {
        var b = System.Security.Cryptography.RandomNumberGenerator.GetBytes(24);
        return "rb_" + Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    // ---------------------------------------------------------------- lifecycle
    // ReadyInner (after Boot): ticker + tool list; listens when enabled in the preferences.
    void McpAutoStart()
    {
        McpEnsureTicker();
        if (_mcpTokenUnsaved) { _mcpTokenUnsaved = false; SavePrefs(); }
        if (_mcpEnabled) McpStart();
    }

    void McpEnsureTicker()
    {
        if (_mcpTicker != null && GodotObject.IsInstanceValid(_mcpTicker)) return;
        _mcpVersion = AppVersion;
        McpBuildTools();
        _mcpTicker = new ServerSpawnsTicker { Name = "McpTicker", OnTick = McpTick, OnExit = () => _mcpSrv?.Stop() };
        _mcpTicker.ProcessMode = ProcessModeEnum.Always;
        AddChild(_mcpTicker);
    }

    string McpStart()
    {
        McpEnsureTicker();
        _mcpSrv ??= new McpHttpServer { Handler = McpHttp, Log = s => GD.Print("[mcp] " + s) };
        string err = _mcpSrv.Start(_mcpPort, _mcpRemote);
        _mcpState = err != null ? $"Could not listen on port {_mcpPort}: {err}"
            : _mcpRemote ? $"Listening on all network connections: {string.Join(", ", McpLanAddresses().Append("127.0.0.1").Select(h => $"http://{h}:{_mcpPort}/mcp"))}"
            : $"Listening on http://127.0.0.1:{_mcpPort}/mcp";
        GD.Print("[mcp] " + _mcpState);
        McpUiRefresh();
        return err;
    }

    void McpStop()
    {
        _mcpSrv?.Stop();
        _mcpSessions.Clear();
        _mcpState = "Off";
        GD.Print("[mcp] stopped");
        McpUiRefresh();
    }

    // Settings changed: start / stop / restart on a new port.
    void McpApplyEnabled()
    {
        if (!_mcpEnabled) { if (_mcpSrv?.Running == true) McpStop(); else { _mcpState = "Off"; McpUiRefresh(); } return; }
        if (_mcpSrv?.Running == true && _mcpSrv.Port == _mcpPort && _mcpSrv.AnyInterface == _mcpRemote) return;
        McpStart();
    }

    double _mcpTickAcc;
    void McpTick(double dt)
    {
        int n = 0;
        while (n++ < 64 && _mcpMain.TryDequeue(out var a))
        {
            try { a(); } catch (Exception e) { GD.PrintErr("[mcp] " + e); }
        }
        _mcpTickAcc += dt;
        if (_mcpTickAcc > 0.25) { _mcpTickAcc = 0; McpJobsTick(); McpLogWinTick(); }
    }

    // Runs f on the main thread; the task completes when f's task does (f may await frames).
    Task<McpResult> McpOnMain(Func<Task<McpResult>> f)
    {
        var tcs = new TaskCompletionSource<McpResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mcpMain.Enqueue(() =>
        {
            Task<McpResult> t;
            try { t = f(); }
            catch (Exception e) { tcs.TrySetResult(McpResult.Err(McpErrText(e))); return; }
            t.ContinueWith(tt => tcs.TrySetResult(tt.IsFaulted ? McpResult.Err(McpErrText(tt.Exception?.InnerException ?? tt.Exception)) : tt.IsCanceled ? McpResult.Err("cancelled") : tt.Result));
        });
        return tcs.Task;
    }
    static string McpErrText(Exception e) => e is McpArgException ? e.Message : $"{e?.GetType().Name}: {e?.Message}";

    // ---------------------------------------------------------------- results
    public sealed class McpResult
    {
        public readonly List<JsonObject> Content = new();
        public bool IsError;
        public JsonObject Structured;
        public static McpResult Err(string msg) { var r = new McpResult { IsError = true }; r.Content.Add(new JsonObject { ["type"] = "text", ["text"] = msg }); return r; }
        public static McpResult Of(JsonObject o)
        {
            var r = new McpResult { Structured = o };
            r.Content.Add(new JsonObject { ["type"] = "text", ["text"] = o.ToJsonString(McpJsonOpts) });
            return r;
        }
        public static McpResult Text(string s) { var r = new McpResult(); r.Content.Add(new JsonObject { ["type"] = "text", ["text"] = s }); return r; }
        public McpResult AddText(string s) { Content.Add(new JsonObject { ["type"] = "text", ["text"] = s }); return this; }
        public McpResult AddImage(byte[] data, string mime) { Content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(data), ["mimeType"] = mime }); return this; }
        public JsonObject ToJson()
        {
            var arr = new JsonArray();
            foreach (var c in Content) arr.Add(c.DeepClone());
            var o = new JsonObject { ["content"] = arr };
            if (IsError) o["isError"] = true;
            if (Structured != null && !IsError) o["structuredContent"] = Structured.DeepClone();
            return o;
        }
        public string Summary()
        {
            var t = Content.FirstOrDefault(c => (string)c["type"] == "text");
            string s = t != null ? (string)t["text"] : "";
            int imgs = Content.Count(c => (string)c["type"] == "image");
            if (imgs > 0) s = $"[{imgs} image(s)] " + s;
            return s.Length > 600 ? s.Substring(0, 600) + "…" : s;
        }
    }
    public sealed class McpArgException : Exception { public McpArgException(string m) : base(m) { } }

    // Progress of one call (set from the main thread, read by the connection thread).
    public sealed class McpCtx
    {
        public volatile float Progress = -1f;
        public volatile string Message = "";
        public Func<(float, string)> Poll;   // main-thread progress source, polled every 0.25 s while the call runs
        public void Report(float f, string m) { Progress = f; if (m != null) Message = m; }
    }

    // ---------------------------------------------------------------- tool registry
    sealed class McpTool
    {
        public string Name, Title, Cat, Desc;
        public JsonObject Schema;
        public bool Edit, Destructive, NeedsMap, ReadOnly, OffMain;
        public Func<McpArgs, string> Confirm;              // destructive: text of the question shown in the editor
        public Func<McpCtx, McpArgs, Task<McpResult>> Run;
        public Func<McpCtx, McpArgs, McpHttpServer.Ctx, Action<JsonObject>, McpResult> RunOff;   // job_* tools (connection thread)
    }
    readonly List<McpTool> _mcpTools = new();
    Dictionary<string, McpTool> _mcpToolMap = new();

    void McpBuildTools()
    {
        if (_mcpTools.Count > 0) return;
        McpToolsMap();      // McpToolsMap.cs
        McpToolsTerrain();  // McpToolsTerrain.cs
        McpToolsPrefabs();  // McpToolsPrefabs.cs
        McpToolsPaths();    // McpToolsPaths.cs
        McpToolsMisc();     // McpToolsMisc.cs
        McpToolsEntities(); // McpToolsEntities.cs
        McpToolsRays();     // McpToolsRays.cs
        McpToolsEntityData(); // McpToolsEntityData.cs
        McpToolsExport();   // McpToolsExport.cs
        McpToolsDuplicate(); // McpToolsDuplicate.cs
        McpToolsBlockSockets(); // McpToolsBlockSockets.cs
        McpToolsMarkers();  // McpToolsMarkers.cs
        McpToolsScene();    // McpToolsScene.cs: cut scenes
        McpToolsJobs();
        _mcpToolMap = _mcpTools.ToDictionary(t => t.Name);
    }

    // flags: "edit" (changes the map), "destructive" (replaces the map / deletes a lot: may ask first), "map" (needs an open map)
    McpTool McpReg(string name, string cat, string title, string desc, JsonObject schema, string flags, Func<McpCtx, McpArgs, Task<McpResult>> run)
    {
        var t = new McpTool { Name = name, Cat = cat, Title = title, Desc = desc, Schema = schema ?? McpS.Obj(), Run = run };
        t.Edit = flags.Contains("edit"); t.Destructive = flags.Contains("destructive"); t.NeedsMap = flags.Contains("map");
        t.ReadOnly = !t.Edit;
        _mcpTools.Add(t);
        return t;
    }
    McpTool McpRegSync(string name, string cat, string title, string desc, JsonObject schema, string flags, Func<McpArgs, McpResult> run)
        => McpReg(name, cat, title, desc, schema, flags, (c, a) => Task.FromResult(run(a)));

    JsonObject McpToolJson(McpTool t) => new()
    {
        ["name"] = t.Name,
        ["title"] = t.Title,
        ["description"] = t.Desc,
        ["inputSchema"] = t.Schema.DeepClone(),
        ["annotations"] = new JsonObject
        {
            ["title"] = t.Title,
            ["readOnlyHint"] = t.ReadOnly,
            ["destructiveHint"] = t.Destructive,
            ["idempotentHint"] = t.ReadOnly,
            ["openWorldHint"] = false,
        },
    };

    // Busy reasons that block edits (reads still work).
    string McpBusy()
    {
        if (_genRunning) return "procedural generation is running";
        if (MapLoading) return "a map is loading";
        if (_mcpEditRunning > 0) return $"the previous command ({_mcpEditWhat}) is still running — wait for its job (job_wait)";
        if (BusyActive) return "the editor is busy with a progress window";
        if (_pftBusy) return "prefab terrain is being applied";
        return null;
    }

    // Main thread: checks, confirmation, run, one undo step per command.
    async Task<McpResult> McpRunTool(McpTool t, McpArgs a, McpCtx ctx)
    {
        if (t.Edit)
        {
            if (_mcpReadOnly) return McpResult.Err("The editor is in read-only mode for AI assistants (Preferences ▸ AI Assistant). Only reading tools work.");
            if (CoopViewOnly) return McpResult.Err("This editor joined a co-op session as a viewer: map edits are not allowed. Ask the host for the editor role.");
            if (t.Destructive && _coopClient) return McpResult.Err("Only the co-op host can replace the shared map.");
            string busy = McpBusy();
            if (busy != null) return McpResult.Err("Busy: " + busy + ". Try again in a moment.");
        }
        if (t.NeedsMap && !McpMapOpen) return McpResult.Err("No map is open. Create one with map_new, open one with map_open or generate one with procgen_generate.");
        if (t.Destructive && _mcpConfirm && !_mcpAlwaysAllow && t.Confirm != null)
        {
            string q = t.Confirm(a);
            if (q != null)
            {
                bool ok = await McpAsk(q);
                if (!ok) return McpResult.Err("The user declined this action in the editor (or did not answer within 2 minutes). Do not retry it unless the user asks.");
            }
        }
        else if (t.Destructive && t.Confirm != null && (_mcpAlwaysAllow || !_mcpConfirm) && t.Confirm(a) is string q2)
            McpLogAdd("ask", q2, _mcpAlwaysAllow ? "always allow: ran without asking" : "asking is off: ran without asking", 0, false);
        if (!t.Edit) return await t.Run(ctx, a);
        var anchor = _undoTop > 0 ? _undoStack[_undoTop - 1] : null;
        int stackAtStart = _undoTop;
        _mcpEditRunning++; _mcpEditWhat = t.Name;
        try { return await t.Run(ctx, a); }
        finally
        {
            _mcpEditRunning--;
            McpMergeUndo(anchor, stackAtStart, "AI: " + t.Name);
        }
    }

    // Everything one command pushed becomes a single undo step (so Ctrl+Z / undo reverts the whole command).
    void McpMergeUndo(IUndoable anchor, int depthAtStart, string label)
    {
        int start = anchor == null ? (depthAtStart == 0 ? 0 : -1) : _undoStack.IndexOf(anchor) + 1;
        if (start <= 0 && anchor != null) return;   // anchor trimmed or the stack was replaced (map reload)
        if (start < 0 || start > _undoTop) return;
        int n = _undoTop - start;
        if (n < 2) return;
        var ops = _undoStack.GetRange(start, n);
        _undoStack.RemoveRange(start, _undoStack.Count - start);   // the redo tail was already dropped by those pushes
        _undoStack.Add(new CompositeOp(label, ops));
        _undoTop = start + 1;
        if (_undoPanel != null && _undoPanel.Visible) RefreshUndoHistory();
    }

    // ---------------------------------------------------------------- confirmation in the editor
    ConfirmationDialog _mcpAskDlg;
    async Task<bool> McpAsk(string question)
    {
        if (_mcpAskDlg != null && GodotObject.IsInstanceValid(_mcpAskDlg)) { _mcpAskDlg.Hide(); _mcpAskDlg.QueueFree(); }
        var tcs = new TaskCompletionSource<bool>();
        var dlg = new ConfirmationDialog { Title = "AI assistant request", DialogText = "An AI assistant connected to Rust Build wants to:\n\n" + question + "\n\nAllow it?", OkButtonText = "Allow", Exclusive = false };
        dlg.GetCancelButton().Text = "Deny";
        dlg.GetLabel().AutowrapMode = TextServer.AutowrapMode.WordSmart;
        dlg.MinSize = new Vector2I(460, 0);
        dlg.Confirmed += () => tcs.TrySetResult(true);
        dlg.Canceled += () => tcs.TrySetResult(false);
        dlg.CloseRequested += () => tcs.TrySetResult(false);
        AddChild(dlg);
        _mcpAskDlg = dlg;
        dlg.PopupCentered();
        McpLogAdd("ask", question, "waiting for the user", 0, false);
        var timeout = GetTree().CreateTimer(120.0, true);
        timeout.Timeout += () => tcs.TrySetResult(false);
        bool ok = await tcs.Task;
        if (GodotObject.IsInstanceValid(dlg)) { dlg.Hide(); dlg.QueueFree(); }
        if (_mcpAskDlg == dlg) _mcpAskDlg = null;
        McpLogAdd("ask", question, ok ? "allowed" : "denied", 0, !ok);
        return ok;
    }

    // ---------------------------------------------------------------- jobs
    sealed class McpJob
    {
        public string Id, Tool; public Task<McpResult> Task; public McpCtx Ctx; public DateTime Start = DateTime.Now; public DateTime? End;
        public string State => Task.IsCompleted ? (Task.Result.IsError ? "failed" : "done") : "running";
    }
    readonly ConcurrentDictionary<string, McpJob> _mcpJobs = new();
    int _mcpJobN;
    readonly List<McpCtx> _mcpLiveCtx = new();   // main-thread progress polling

    McpJob McpJobAdd(string tool, Task<McpResult> t, McpCtx ctx)
    {
        var j = new McpJob { Id = "job-" + Interlocked.Increment(ref _mcpJobN), Tool = tool, Task = t, Ctx = ctx };
        _mcpJobs[j.Id] = j;
        t.ContinueWith(tt => { j.End = DateTime.Now; McpLogAdd("job " + j.Id, tool, tt.Result.Summary(), (j.End.Value - j.Start).TotalMilliseconds, tt.Result.IsError); });
        foreach (var old in _mcpJobs.Values.Where(x => x.End != null && (DateTime.Now - x.End.Value).TotalMinutes > 30).ToList()) _mcpJobs.TryRemove(old.Id, out _);
        return j;
    }

    void McpJobsTick()
    {
        lock (_mcpLiveCtx)
        {
            _mcpLiveCtx.RemoveAll(c => c.Poll == null);
            foreach (var c in _mcpLiveCtx)
                try { var (f, m) = c.Poll(); c.Progress = f; if (m != null) c.Message = m; } catch { }
        }
    }

    JsonObject McpJobJson(McpJob j)
    {
        var o = new JsonObject { ["job_id"] = j.Id, ["tool"] = j.Tool, ["state"] = j.State, ["seconds"] = Math.Round(((j.End ?? DateTime.Now) - j.Start).TotalSeconds, 1) };
        if (j.State == "running") { if (j.Ctx.Progress >= 0) o["progress"] = Math.Round(j.Ctx.Progress, 3); if (!string.IsNullOrEmpty(j.Ctx.Message)) o["message"] = j.Ctx.Message; }
        return o;
    }

    void McpToolsJobs()
    {
        var jw = McpReg("job_wait", "jobs", "Wait for a job",
            "Wait until a long-running command finishes and return its result. Commands that take longer than ~20 s (procedural generation, opening a map, checks) " +
            "return {\"job_id\": \"job-N\", \"state\": \"running\"} instead of their result; call job_wait with that id (repeat while it still says running). " +
            "Example: {\"job_id\": \"job-3\", \"timeout_seconds\": 120}.",
            McpS.Obj(new[] { "job_id" }, ("job_id", McpS.Str("Job id returned by a command, e.g. \"job-3\".")), ("timeout_seconds", McpS.Num("How long to wait before returning the current state (1-300, default 90).", 1, 300, 90))), "", null);
        jw.OffMain = true;
        jw.RunOff = (ctx, a, http, notify) =>
        {
            string id = a.Str("job_id");
            if (!_mcpJobs.TryGetValue(id, out var j)) return McpResult.Err($"Unknown job '{id}'. Jobs are kept for 30 minutes after they finish; job_list shows them.");
            double to = a.Num("timeout_seconds", 90);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!j.Task.IsCompleted && sw.Elapsed.TotalSeconds < to)
            {
                j.Task.Wait(1000);
                if (!j.Task.IsCompleted) notify?.Invoke(McpProgressNote(j.Ctx));
            }
            if (!j.Task.IsCompleted) return McpResult.Of(McpJobJson(j)).AddText("Still running: call job_wait again.");
            var r = j.Task.Result;
            var outR = new McpResult { IsError = r.IsError, Structured = r.Structured };
            outR.Content.AddRange(r.Content.Select(c => (JsonObject)c.DeepClone()));
            outR.Content.Add(new JsonObject { ["type"] = "text", ["text"] = $"({j.Id} {j.State} after {((j.End ?? DateTime.Now) - j.Start).TotalSeconds:F1} s)" });
            return outR;
        };
        var js = McpReg("job_list", "jobs", "List jobs", "List running and recently finished jobs (id, command, state, progress, seconds).", McpS.Obj(), "", null);
        js.OffMain = true;
        js.RunOff = (ctx, a, http, notify) => McpResult.Of(new JsonObject { ["jobs"] = new JsonArray(_mcpJobs.Values.OrderBy(j => j.Start).Select(j => (JsonNode)McpJobJson(j)).ToArray()) });
    }

    static JsonObject McpProgressNote(McpCtx c) => new() { ["p"] = c.Progress, ["m"] = c.Message };

    // ---------------------------------------------------------------- HTTP / JSON-RPC (connection thread)
    void McpHttp(McpHttpServer.Ctx c)
    {
        string path = c.Path; int q = path.IndexOf('?'); if (q >= 0) path = path.Substring(0, q);
        if (path != "/mcp" && path != "/mcp/") { c.Respond(404, "text/plain", "Rust Build: the MCP endpoint is /mcp"); return; }
        if (McpRemoteRefusal(c.Remote) is string why) { c.Respond(403, "text/plain", why); McpLogAdd("http", c.Method + " from " + c.Remote, "refused (" + why + ")", 0, true); return; }
        string origin = c.Header("Origin");
        if (!string.IsNullOrEmpty(origin) && !McpLocalOrigin(origin)) { c.Respond(403, "text/plain", "origin not allowed"); McpLogAdd("http", c.Method + " from origin " + origin, "refused (origin)", 0, true); return; }
        string auth = c.Header("Authorization") ?? "";
        string tok = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth.Substring(7).Trim() : "";
        if (!McpTokenOk(tok))
        {
            c.Respond(401, "application/json", "{\"error\":\"missing or wrong token: copy it from Rust Build ▸ Preferences ▸ AI Assistant\"}", new() { ["WWW-Authenticate"] = "Bearer realm=\"Rust Build\"" });
            McpRemoteNoteFail(c.Remote);
            McpLogAdd("http", c.Method + " " + c.Path + " from " + c.Remote, "refused (wrong or missing token)", 0, true);
            return;
        }
        if (c.Method == "GET") { c.Respond(405, "text/plain", "this server does not open server-to-client streams", new() { ["Allow"] = "POST, DELETE" }); return; }
        if (c.Method == "DELETE") { var sid = c.Header("Mcp-Session-Id"); if (sid != null) _mcpSessions.TryRemove(sid, out _); c.Respond(200, "text/plain", ""); return; }
        if (c.Method != "POST") { c.Respond(405, "text/plain", "use POST", new() { ["Allow"] = "POST, DELETE" }); return; }
        JsonNode msg;
        try { msg = JsonNode.Parse(c.Body.Length == 0 ? "null" : Encoding.UTF8.GetString(c.Body)); }
        catch (Exception e) { c.Respond(400, "application/json", McpRpcErr(null, -32700, "parse error: " + e.Message).ToJsonString(McpJsonOpts)); return; }
        if (msg == null) { c.Respond(400, "application/json", McpRpcErr(null, -32600, "empty request").ToJsonString(McpJsonOpts)); return; }
        string session = c.Header("Mcp-Session-Id");
        bool isInit = msg is JsonObject io && (string)io["method"] == "initialize";
        if (session != null && !isInit && !_mcpSessions.ContainsKey(session)) { c.Respond(404, "application/json", McpRpcErr(null, -32001, "unknown session (the editor was restarted?): initialize again").ToJsonString(McpJsonOpts)); return; }
        if (msg is JsonArray batch)
        {
            var outs = new JsonArray();
            foreach (var m in batch) if (m is JsonObject mo) { var r = McpRpc(mo, c, null, out _); if (r != null) outs.Add(r); }
            if (outs.Count == 0) c.Respond(202, null, (byte[])null); else c.Respond(200, "application/json", outs.ToJsonString(McpJsonOpts));
            return;
        }
        if (msg is not JsonObject req) { c.Respond(400, "application/json", McpRpcErr(null, -32600, "invalid request").ToJsonString(McpJsonOpts)); return; }
        if (req["method"] == null || req["id"] == null) { McpRpc(req, c, null, out _); c.Respond(202, null, (byte[])null); return; }   // notification or a response
        // progress streaming: the client accepts SSE and sent a progress token
        var token = req["params"]?["_meta"]?["progressToken"];
        bool sse = token != null && (c.Header("Accept") ?? "").Contains("text/event-stream") && (string)req["method"] == "tools/call";
        Action<JsonObject> notify = null;
        if (sse)
        {
            var extra = session != null ? new Dictionary<string, string> { ["Mcp-Session-Id"] = session } : null;
            c.BeginSse(extra);
            double last = -1;
            notify = p =>
            {
                double pv = (double)(float)p["p"];
                string m = (string)p["m"];
                if (pv < 0) pv = last < 0 ? 0 : last;
                last = Math.Max(last, pv);
                var n = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/progress", ["params"] = new JsonObject { ["progressToken"] = token.DeepClone(), ["progress"] = Math.Round(last * 100, 1), ["total"] = 100, ["message"] = m ?? "" } };
                try { c.SseEvent(n.ToJsonString(McpJsonOpts)); } catch { }
            };
        }
        var resp = McpRpc(req, c, notify, out string newSession);
        if (sse) { c.SseEvent(resp.ToJsonString(McpJsonOpts)); c.EndSse(); return; }
        var hdr = new Dictionary<string, string>();
        if (newSession != null) hdr["Mcp-Session-Id"] = newSession; else if (session != null) hdr["Mcp-Session-Id"] = session;
        c.Respond(200, "application/json", resp.ToJsonString(McpJsonOpts), hdr);
    }

    static bool McpLocalOrigin(string origin)
    {
        if (origin == "null") return false;
        try { var u = new Uri(origin); return u.IsLoopback || u.Host == "localhost"; } catch { return false; }
    }

    bool McpTokenOk(string tok)
    {
        var want = Encoding.UTF8.GetBytes(_mcpToken ?? "");
        var got = Encoding.UTF8.GetBytes(tok ?? "");
        return want.Length > 0 && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(want, got.Length == want.Length ? got : new byte[want.Length]) && got.Length == want.Length;
    }

    static JsonObject McpRpcErr(JsonNode id, int code, string msg) => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = msg } };
    static JsonObject McpRpcOk(JsonNode id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };

    JsonObject McpRpc(JsonObject req, McpHttpServer.Ctx http, Action<JsonObject> notify, out string newSession)
    {
        newSession = null;
        var id = req["id"];
        string method = (string)req["method"];
        var p = req["params"] as JsonObject ?? new JsonObject();
        if (method == null) return null;   // a response from the client: nothing to do
        try
        {
            switch (method)
            {
                case "initialize":
                {
                    string want = (string)p["protocolVersion"];
                    string ver = McpProtocols.Contains(want) ? want : McpProtocols[0];
                    newSession = Guid.NewGuid().ToString("N");
                    _mcpSessions[newSession] = ver;
                    string client = (string)p["clientInfo"]?["name"] ?? "client";
                    McpLogAdd("initialize", client + " " + ((string)p["clientInfo"]?["version"] ?? ""), "protocol " + ver, 0, false);
                    return McpRpcOk(id, new JsonObject
                    {
                        ["protocolVersion"] = ver,
                        ["capabilities"] = new JsonObject
                        {
                            ["tools"] = new JsonObject { ["listChanged"] = false },
                            ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false },
                            ["prompts"] = new JsonObject { ["listChanged"] = false },
                            ["logging"] = new JsonObject(),
                        },
                        ["serverInfo"] = new JsonObject { ["name"] = "rust-build", ["title"] = "Rust Build map editor", ["version"] = _mcpVersion },
                        ["instructions"] = McpInstructions(),
                    });
                }
                case "ping": return McpRpcOk(id, new JsonObject());
                case "logging/setLevel": return McpRpcOk(id, new JsonObject());
                case "notifications/initialized": case "notifications/cancelled": case "notifications/roots/list_changed": return null;
                case "tools/list":
                    return McpRpcOk(id, new JsonObject { ["tools"] = new JsonArray(_mcpTools.Select(t => (JsonNode)McpToolJson(t)).ToArray()) });
                case "tools/call":
                    return McpRpcOk(id, McpToolsCall(p, http, notify).ToJson());
                case "resources/list":
                    return McpRpcOk(id, new JsonObject { ["resources"] = McpResourceList() });
                case "resources/templates/list":
                    return McpRpcOk(id, new JsonObject { ["resourceTemplates"] = new JsonArray(new JsonObject { ["uriTemplate"] = "rustbuild://guide/{topic}", ["name"] = "guide-topic", ["title"] = "Guide topic", ["description"] = "One topic of the map-building guide: " + string.Join(", ", McpGuideTopics), ["mimeType"] = "text/markdown" }) });
                case "resources/read":
                {
                    string uri = (string)p["uri"];
                    var r = McpResourceRead(uri);
                    if (r == null) return McpRpcErr(id, -32002, "resource not found: " + uri);
                    return McpRpcOk(id, new JsonObject { ["contents"] = new JsonArray(r) });
                }
                case "prompts/list":
                    return McpRpcOk(id, new JsonObject { ["prompts"] = McpPromptList() });
                case "prompts/get":
                {
                    var r = McpPromptGet((string)p["name"], p["arguments"] as JsonObject);
                    if (r == null) return McpRpcErr(id, -32602, "unknown prompt: " + (string)p["name"]);
                    return McpRpcOk(id, r);
                }
                default:
                    if (method.StartsWith("notifications/")) return null;
                    return McpRpcErr(id, -32601, "method not found: " + method);
            }
        }
        catch (Exception e)
        {
            GD.PrintErr("[mcp] " + method + ": " + e);
            return McpRpcErr(id, -32603, "internal error: " + e.Message);
        }
    }

    // Main tool entry (connection thread): runs on the main thread, waits up to ~20 s, otherwise returns a job.
    McpResult McpToolsCall(JsonObject p, McpHttpServer.Ctx http, Action<JsonObject> notify)
    {
        string name = (string)p["name"];
        var args = p["arguments"] as JsonObject ?? new JsonObject();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string argText = args.ToJsonString(McpJsonOpts);
        if (name == null || !_mcpToolMap.TryGetValue(name, out var t))
        {
            McpLogAdd(name ?? "?", argText, "unknown tool", 0, true);
            return McpResult.Err($"Unknown tool '{name}'. Call tools/list, or get_guide with topic \"commands\" for the command reference.");
        }
        var a = new McpArgs(args);
        var ctx = new McpCtx();
        McpResult res;
        if (t.OffMain)
        {
            try { res = t.RunOff(ctx, a, http, notify); }
            catch (Exception e) { res = McpResult.Err(McpErrText(e)); }
            McpLogAdd(name, argText, res.Summary(), sw.Elapsed.TotalMilliseconds, res.IsError);
            return res;
        }
        if (!_mcpCallGate.Wait(TimeSpan.FromSeconds(60))) return McpResult.Err("Busy: another command is being started. Try again.");
        Task<McpResult> task;
        try
        {
            lock (_mcpLiveCtx) _mcpLiveCtx.Add(ctx);
            task = McpOnMain(() => McpRunTool(t, a, ctx));
            double wait = Math.Clamp(a.Has("wait_seconds") ? a.Num("wait_seconds", 20) : 20, 0, 120);
            var until = DateTime.Now.AddSeconds(wait);
            while (!task.IsCompleted && DateTime.Now < until)
            {
                task.Wait(500);
                if (!task.IsCompleted && notify != null) notify(McpProgressNote(ctx));
            }
        }
        finally { _mcpCallGate.Release(); }
        if (!task.IsCompleted)
        {
            var job = McpJobAdd(name, task, ctx);
            task.ContinueWith(_ => { lock (_mcpLiveCtx) _mcpLiveCtx.Remove(ctx); });
            McpLogAdd(name, argText, "still running → " + job.Id, sw.Elapsed.TotalMilliseconds, false);
            return McpResult.Of(McpJobJson(job)).AddText($"This takes a while. Call job_wait with job_id \"{job.Id}\" to get the result.");
        }
        lock (_mcpLiveCtx) _mcpLiveCtx.Remove(ctx);
        res = task.Result;
        McpLogAdd(name, argText, res.Summary(), sw.Elapsed.TotalMilliseconds, res.IsError);
        return res;
    }
}

// Argument reader with readable errors for the model.
public sealed class McpArgs
{
    public readonly JsonObject O;
    public McpArgs(JsonObject o) { O = o ?? new JsonObject(); }
    public bool Has(string k) => O.TryGetPropertyValue(k, out var v) && v != null;
    static Main.McpArgException E(string m) => new(m);
    public double Num(string k, double? def = null)
    {
        if (!Has(k)) return def ?? throw E($"Missing number '{k}'.");
        var v = O[k];
        try { if (v is JsonValue jv && jv.TryGetValue(out string s)) return double.Parse(s, System.Globalization.CultureInfo.InvariantCulture); return v.GetValue<double>(); }
        catch { throw E($"'{k}' must be a number (got {v.ToJsonString()})."); }
    }
    public float F(string k, double? def = null) => (float)Num(k, def);
    public int Int(string k, int? def = null) => (int)Math.Round(Num(k, def));
    public bool Bool(string k, bool def)
    {
        if (!Has(k)) return def;
        var v = O[k];
        try { if (v is JsonValue jv && jv.TryGetValue(out string s)) return s == "true" || s == "1"; return v.GetValue<bool>(); }
        catch { throw E($"'{k}' must be true or false."); }
    }
    public string Str(string k, string def = null, bool required = true)
    {
        if (!Has(k)) { if (def != null || !required) return def; throw E($"Missing text '{k}'."); }
        var v = O[k];
        if (v is JsonValue jv && jv.TryGetValue(out string s)) return s;
        return v.ToJsonString();
    }
    public string Opt(string k) => Str(k, null, false);
    public JsonArray Arr(string k, bool required = true)
    {
        if (!Has(k)) { if (required) throw E($"Missing list '{k}'."); return null; }
        return O[k] as JsonArray ?? throw E($"'{k}' must be a list.");
    }
    public JsonObject Obj(string k) => Has(k) ? O[k] as JsonObject ?? throw E($"'{k}' must be an object.") : null;
    public McpArgs Sub(JsonNode n) => new(n as JsonObject ?? throw E("each list item must be an object"));
}

// JSON-schema builders for the tool definitions.
public static class McpS
{
    static JsonObject With(JsonObject o, string d, object def)
    {
        if (d != null) o["description"] = d;
        if (def != null) o["default"] = JsonValue.Create(def);
        return o;
    }
    public static JsonObject Num(string d, double? min = null, double? max = null, double? def = null)
    {
        var o = new JsonObject { ["type"] = "number" };
        if (min != null) o["minimum"] = min; if (max != null) o["maximum"] = max;
        return With(o, d, def);
    }
    public static JsonObject Int(string d, double? min = null, double? max = null, double? def = null)
    {
        var o = new JsonObject { ["type"] = "integer" };
        if (min != null) o["minimum"] = min; if (max != null) o["maximum"] = max;
        return With(o, d, def == null ? null : (object)(long)def);
    }
    public static JsonObject Str(string d, string def = null, params string[] en)
    {
        var o = new JsonObject { ["type"] = "string" };
        if (en != null && en.Length > 0) o["enum"] = new JsonArray(en.Select(e => (JsonNode)JsonValue.Create(e)).ToArray());
        return With(o, d, def);
    }
    public static JsonObject Bool(string d, bool? def = null) => With(new JsonObject { ["type"] = "boolean" }, d, def);
    public static JsonObject Arr(JsonObject items, string d, int? minItems = null, int? maxItems = null)
    {
        var o = new JsonObject { ["type"] = "array", ["items"] = items };
        if (minItems != null) o["minItems"] = minItems; if (maxItems != null) o["maxItems"] = maxItems;
        return With(o, d, null);
    }
    public static JsonObject Obj(params (string name, JsonObject schema)[] props) => Obj(null, props);
    public static JsonObject Obj(string[] required, params (string name, JsonObject schema)[] props)
    {
        var pr = new JsonObject();
        foreach (var (n, s) in props) pr[n] = s;
        var o = new JsonObject { ["type"] = "object", ["properties"] = pr };
        if (required != null && required.Length > 0) o["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)).ToArray());
        return o;
    }
    public static JsonObject Desc(this JsonObject o, string d) { o["description"] = d; return o; }
    public static JsonObject AnyMap(string d) => new() { ["type"] = "object", ["description"] = d, ["additionalProperties"] = true };
}
