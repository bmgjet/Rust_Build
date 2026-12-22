using Godot;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Online custom prefabs (share49): the website's prefabs.php keeps custom prefabs people
// publish. Everything uploaded waits for the site owner's approval. No accounts: an upload answers a secret token, kept
// with the upload in online_prefabs.json (user data) for editing / deleting; votes (1-5 stars) carry a random voter id
// from the same file. Downloads go to <custom prefab folder>/Online/ and are armed like any custom prefab; prefab ids the
// game files don't know are listed in a warning. The window is OnlinePrefabsUi.cs. Test runs talk only to a local address
// (RUSTBUILD_PREFABS_URL, env only; the default is the Rust Build website like the update check and server list).
public partial class Main
{
    const string OnlinePrefabsDefaultUrl = "https://bmgjet.com/rustbuild/prefabs.php";
    const int OnlinePrefabsFileMax = 5 * 1024 * 1024, OnlinePrefabsThumbMax = 300 * 1024, OnlinePrefabsTitleMax = 60, OnlinePrefabsDescMax = 1000, OnlinePrefabsAuthorMax = 32;
    static string OnlinePrefabsUrlOverride = null;   // verifier: offline / local address
    static string OnlinePrefabsUrl => OnlinePrefabsUrlOverride ?? (System.Environment.GetEnvironmentVariable("RUSTBUILD_PREFABS_URL") is { Length: > 0 } e ? e.Trim() : OnlinePrefabsDefaultUrl);
    static string OnlinePrefabsStorePath => UserFile("online_prefabs.json");
    static string OnlinePrefabsDir => Path.Combine(CustomPrefabDir, "Online");

    sealed class OnlinePrefabUpload { public string Id = "", Token = "", Title = "", File = ""; public long At; }
    sealed class OnlinePrefabStore
    {
        public string Voter = "", Author = "";
        public List<OnlinePrefabUpload> Uploads = new();
        public Dictionary<string, int> Votes = new();
        public Dictionary<string, string> Downloads = new();
    }
    OnlinePrefabStore _onlinePrefabStore;
    bool _onlinePrefabsRendering;

    OnlinePrefabStore OnlinePrefabsS
    {
        get
        {
            if (_onlinePrefabStore != null) return _onlinePrefabStore;
            _onlinePrefabStore = new OnlinePrefabStore();
            try
            {
                if (File.Exists(OnlinePrefabsStorePath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(OnlinePrefabsStorePath));
                    var r = doc.RootElement;
                    _onlinePrefabStore.Voter = CoopJStr(r, "voter", 32); _onlinePrefabStore.Author = CoopJStr(r, "author", OnlinePrefabsAuthorMax);
                    if (r.TryGetProperty("uploads", out var ul) && ul.ValueKind == JsonValueKind.Array)
                        foreach (var u in ul.EnumerateArray())
                            _onlinePrefabStore.Uploads.Add(new OnlinePrefabUpload { Id = CoopJStr(u, "id", 12), Token = CoopJStr(u, "token", 32), Title = CoopJStr(u, "title", 200), File = CoopJStr(u, "file", 400), At = u.TryGetProperty("at", out var at) && at.TryGetInt64(out long a) ? a : 0 });
                    if (r.TryGetProperty("votes", out var vo) && vo.ValueKind == JsonValueKind.Object)
                        foreach (var p in vo.EnumerateObject()) if (p.Value.TryGetInt32(out int s)) _onlinePrefabStore.Votes[p.Name] = s;
                    if (r.TryGetProperty("downloads", out var dl) && dl.ValueKind == JsonValueKind.Object)
                        foreach (var p in dl.EnumerateObject()) if (p.Value.ValueKind == JsonValueKind.String) _onlinePrefabStore.Downloads[p.Name] = p.Value.GetString();
                }
            }
            catch (System.Exception ex) { GD.Print("[share] could not read online_prefabs.json: " + ex.Message); }
            _onlinePrefabStore.Uploads.RemoveAll(u => !OnlinePrefabsIsId(u.Id) || u.Token.Length != 32);
            if (!System.Text.RegularExpressions.Regex.IsMatch(_onlinePrefabStore.Voter, "^[0-9a-f]{32}$")) { _onlinePrefabStore.Voter = OnlinePrefabsHex(16); OnlinePrefabsSave(); }
            return _onlinePrefabStore;
        }
    }

    void OnlinePrefabsSave()
    {
        if (_onlinePrefabStore == null) return;
        try
        {
            var d = new Dictionary<string, object>
            {
                ["voter"] = _onlinePrefabStore.Voter, ["author"] = _onlinePrefabStore.Author,
                ["uploads"] = _onlinePrefabStore.Uploads.Select(u => new Dictionary<string, object> { ["id"] = u.Id, ["token"] = u.Token, ["title"] = u.Title, ["file"] = u.File, ["at"] = u.At }).ToList(),
                ["votes"] = _onlinePrefabStore.Votes, ["downloads"] = _onlinePrefabStore.Downloads,
            };
            string tmp = OnlinePrefabsStorePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, OnlinePrefabsStorePath, true);
        }
        catch (System.Exception ex) { GD.Print("[share] could not save online_prefabs.json: " + ex.Message); }
    }

    static string OnlinePrefabsHex(int bytes) => System.Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
    static bool OnlinePrefabsIsId(string s) => s != null && System.Text.RegularExpressions.Regex.IsMatch(s, "^[0-9a-f]{12}$");

    // null = may talk to the website at that address; else why not
    static string OnlinePrefabsBlocked(string url)
    {
        if (!UpdIsHttp(url, out _)) return "the online prefab address must start with http:// or https://";
        if (UpdTestRun && !UpdIsLocal(url)) return "online prefabs are off in test runs";
        return null;
    }

    static string OnlinePrefabsOffline(string err) => err.StartsWith("no connection") || err.StartsWith("no answer") || err.Contains("off in test runs")
        ? $"Can't reach the online prefab library ({err.TrimEnd('.')}). Check your internet connection and try again."
        : err;

    // JSON call (GET when body is null); (answer, null) or (answer, message for the user)
    static async Task<(JsonElement j, string err)> OnlinePrefabsCall(string query, Dictionary<string, object> body, int timeoutMs = 15000)
    {
        string url = OnlinePrefabsUrl, why = OnlinePrefabsBlocked(url);
        if (why != null) return (default, OnlinePrefabsOffline(why));
        string target = query == null ? url : CoopUrlQuery(url, query);
        string json = body == null ? null : JsonSerializer.Serialize(body);
        var (j, err) = await Task.Run(() => CoopWebAsync(target, json, timeoutMs));
        return (j, err == null ? null : OnlinePrefabsOffline(err));
    }

    // a file / thumbnail; the website answers JSON with the reason when it refuses
    static async Task<(byte[] data, string err)> OnlinePrefabsGetBytes(string query, int max, int timeoutMs)
    {
        string url = OnlinePrefabsUrl, why = OnlinePrefabsBlocked(url);
        if (why != null) return (null, OnlinePrefabsOffline(why));
        url = CoopUrlQuery(url, query);
        return await Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(timeoutMs);
                using var http = new System.Net.Http.HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                http.DefaultRequestHeaders.UserAgent.ParseAdd($"RustBuild/{CoopVersionNumber} ({OS.GetName()})");
                using var resp = await http.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                string ct = resp.Content.Headers.ContentType?.MediaType ?? "";
                if (resp.Content.Headers.ContentLength > max) return (null, "the file is bigger than expected");
                using var s = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                using var ms = new MemoryStream();
                var buf = new byte[81920]; int n;
                while ((n = await s.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0) { ms.Write(buf, 0, n); if (ms.Length > max) return (null, "the file is bigger than expected"); }
                var bytes = ms.ToArray();
                if (ct.Contains("json"))
                {
                    try { using var doc = JsonDocument.Parse(bytes); string e = CoopJStr(doc.RootElement, "error", 300); return (null, e.Length > 0 ? e : "the website refused the request"); }
                    catch (JsonException) { return (null, "the website refused the request"); }
                }
                if (!resp.IsSuccessStatusCode) return (null, $"the website answered {(int)resp.StatusCode} {resp.ReasonPhrase}".TrimEnd());
                return (bytes, (string)null);
            }
            catch (System.OperationCanceledException) { return (null, OnlinePrefabsOffline($"no answer within {timeoutMs / 1000.0:0.#} s")); }
            catch (System.Net.Http.HttpRequestException e) { return (null, OnlinePrefabsOffline("no connection to the website (" + (e.InnerException?.Message ?? e.Message).TrimEnd('.') + ")")); }
            catch (System.Exception e) { return (null, e.GetType().Name + ": " + e.Message); }
        });
    }

    sealed class OnlinePrefabItem
    {
        public string Id = "", Title = "", Desc = "", Author = "", Sha = "", Version = "", Status = "", Reason = "";
        public string[] Tags = System.Array.Empty<string>(), Names = System.Array.Empty<string>();
        public long Size, Downloads, Votes, Updated, Approved, Reports; public double Score;
        public int Prefabs, Types, Blocks, Paths, Io, Terrain; public bool PendingEdit;
    }

    static long OnlinePrefabsL(JsonElement j, string k) => j.ValueKind == JsonValueKind.Object && j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long x) ? x : 0;
    static string[] OnlinePrefabsArr(JsonElement j, string k, int max) => j.ValueKind == JsonValueKind.Object && j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array
        ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()).Take(max).ToArray() : System.Array.Empty<string>();

    static OnlinePrefabItem OnlinePrefabsItemOf(JsonElement j)
    {
        var it = new OnlinePrefabItem
        {
            Id = CoopJStr(j, "id", 12), Title = CoopJStr(j, "title", 200), Desc = CoopJStr(j, "desc", 4000), Author = CoopJStr(j, "author", 64), Sha = CoopJStr(j, "sha256", 64),
            Version = CoopJStr(j, "version", 20), Status = CoopJStr(j, "status", 20), Reason = CoopJStr(j, "reason", 400), Tags = OnlinePrefabsArr(j, "tags", 8), Names = OnlinePrefabsArr(j, "names", 600),
            Size = OnlinePrefabsL(j, "size"), Downloads = OnlinePrefabsL(j, "downloads"), Votes = OnlinePrefabsL(j, "votes"), Updated = OnlinePrefabsL(j, "updated"), Approved = OnlinePrefabsL(j, "approved"), Reports = OnlinePrefabsL(j, "reports"),
            Score = j.TryGetProperty("score", out var sc) && sc.ValueKind == JsonValueKind.Number ? sc.GetDouble() : 0,
            PendingEdit = j.TryGetProperty("pending_edit", out var pe) && pe.ValueKind == JsonValueKind.True,
        };
        if (j.TryGetProperty("info", out var inf))
        { it.Prefabs = (int)OnlinePrefabsL(inf, "prefabs"); it.Types = (int)OnlinePrefabsL(inf, "types"); it.Blocks = (int)OnlinePrefabsL(inf, "blocks"); it.Paths = (int)OnlinePrefabsL(inf, "paths"); it.Io = (int)OnlinePrefabsL(inf, "io"); it.Terrain = (int)OnlinePrefabsL(inf, "terrain"); }
        return it;
    }

    static string OnlinePrefabsKb(long n) => n >= 1048576 ? $"{n / 1048576.0:0.0} MB" : $"{System.Math.Max(1, (n + 512) / 1024)} KB";

    static string OnlinePrefabsContents(int prefabs, int types, int blocks, int paths, int io, bool terrain)
    {
        var p = new List<string>();
        if (prefabs > 0) p.Add($"{prefabs:N0} prefabs ({types:N0} kinds)");
        if (blocks > 0) p.Add($"{blocks:N0} building blocks");
        if (paths > 0) p.Add($"{paths:N0} paths");
        if (io > 0) p.Add($"{io:N0} wired entities");
        if (terrain) p.Add("terrain");
        return p.Count == 0 ? "empty" : string.Join(", ", p);
    }

    // ---------------------------------------------------------------- publishing
    sealed class OnlinePrefabPack
    {
        public string Path = "", Error;
        public byte[] Bytes; public string[] Names = System.Array.Empty<string>();
        public int Prefabs, Types, Blocks, Paths, Io; public bool Terrain, Resaved; public string ResaveWhy = "";
        public string Contents => OnlinePrefabsContents(Prefabs, Types, Blocks, Paths, Io, Terrain);
    }

    // ---- the website's file check (prefabs.php rb_pf_check_prefab), structure only: files it would refuse are re-saved
    static readonly int[] OnlinePrefabsLen2 = { 1, 3, 4, 5, 10, 22, 23, 25, 26, 27, 28, 29 };

    static bool OnlinePrefabsVar(byte[] s, ref int i, int end, out ulong v)
    {
        v = 0;
        for (int shift = 0; shift <= 63; shift += 7)
        {
            if (i >= end) return false;
            byte b = s[i++];
            v |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return true;
        }
        return false;
    }

    // the fields of one protobuf message in s[a..b): (field, wire, start, end) — start / end only for length-delimited; null when broken
    static List<(ulong f, int w, int a, int b)> OnlinePrefabsFields(byte[] s, int a, int b)
    {
        var o = new List<(ulong, int, int, int)>(); int i = a;
        while (i < b)
        {
            if (!OnlinePrefabsVar(s, ref i, b, out ulong key) || key < 8) return null;
            ulong f = key >> 3; int w = (int)(key & 7);
            if (w == 0) { if (!OnlinePrefabsVar(s, ref i, b, out _)) return null; o.Add((f, 0, 0, 0)); }
            else if (w == 1 || w == 5) { int n = w == 1 ? 8 : 4; if (i + n > b) return null; o.Add((f, w, 0, 0)); i += n; }
            else if (w == 2) { if (!OnlinePrefabsVar(s, ref i, b, out ulong len) || len > (ulong)(b - i)) return null; o.Add((f, 2, i, i + (int)len)); i += (int)len; }
            else return null;
        }
        return o;
    }

    // PrefabData: category ≤ 512 bytes, id a varint, position / rotation / scale messages
    static bool OnlinePrefabsPrefabOk(byte[] s, int a, int b)
    {
        var fs = OnlinePrefabsFields(s, a, b);
        if (fs == null) return false;
        foreach (var x in fs)
        {
            if (x.f == 2 && x.w != 0) return false;
            if (x.f == 1 && (x.w != 2 || x.b - x.a > 512)) return false;
            if (x.f >= 3 && x.f <= 5 && (x.w != 2 || OnlinePrefabsFields(s, x.a, x.b) == null)) return false;
        }
        return true;
    }

    // true when the website takes these bytes as they are (version 1-2, lz4net blocks ≤ 8 MB, fields 1-40 of the custom prefab layout)
    static bool OnlinePrefabsNative(byte[] raw)
    {
        try
        {
            if (raw == null || raw.Length < 8) return false;
            uint ver = System.BitConverter.ToUInt32(raw, 0);
            if (ver < 1 || ver > 2) return false;
            int i = 4;
            while (i < raw.Length)
            {
                if (!OnlinePrefabsVar(raw, ref i, raw.Length, out ulong fl) || !OnlinePrefabsVar(raw, ref i, raw.Length, out ulong ul) || fl > 3 || ul > 8388608) return false;
                ulong cl = ul;
                if ((fl & 1) != 0 && (!OnlinePrefabsVar(raw, ref i, raw.Length, out cl) || cl == 0 || cl > ul)) return false;
                if (cl > (ulong)(raw.Length - i)) return false;
                i += (int)cl;
            }
            byte[] plain;
            using (var ms = new MemoryStream(raw, 4, raw.Length - 4)) plain = Lz4NetFraming.DecompressAll(ms);
            var top = OnlinePrefabsFields(plain, 0, plain.Length);
            if (top == null) return false;
            foreach (var x in top)
            {
                if (x.f > 40 || (OnlinePrefabsLen2.Contains((int)x.f) && x.w != 2)) return false;
                if (x.f == 3 && !OnlinePrefabsPrefabOk(plain, x.a, x.b)) return false;
                if (x.f == 5 && OnlinePrefabsFields(plain, x.a, x.b) == null) return false;
                if (x.f != 10) continue;
                var bl = OnlinePrefabsFields(plain, x.a, x.b);
                if (bl == null) return false;
                foreach (var bk in bl)
                {
                    if (bk.f != 1 || bk.w != 2) continue;
                    var bd = OnlinePrefabsFields(plain, bk.a, bk.b);
                    if (bd == null) return false;
                    foreach (var p in bd) if (p.f == 1 && p.w == 2 && !OnlinePrefabsPrefabOk(plain, p.a, p.b)) return false;
                }
            }
            return true;
        }
        catch { return false; }
    }

    // the bytes to upload: the file itself, or one self-contained Rust Build copy (other editors' files with terrain pictures
    // next to them, or a layout the website does not take: other versions, extra fields other editors add)
    OnlinePrefabPack OnlinePrefabsPrepare(string path)
    {
        var pk = new OnlinePrefabPack { Path = path };
        try
        {
            if (!File.Exists(path)) { pk.Error = "The custom prefab file is missing."; return pk; }
            var f = LoadCustomFile(path);
            pk.Prefabs = f.prefabs?.Count ?? 0;
            pk.Blocks = f.serializedBlocks?.list?.Count(b => b?.prefabData != null) ?? 0;
            pk.Paths = f.paths?.Count ?? 0; pk.Io = f.ioData?.entities?.Count ?? 0; pk.Terrain = f.HasTerrain;
            var ids = (f.prefabs ?? new()).Select(p => p.id).Concat((f.serializedBlocks?.list ?? new()).Where(b => b?.prefabData != null).Select(b => b.prefabData.id)).Distinct().ToList();
            pk.Types = ids.Count;
            pk.Names = ids.Select(i => pool?.TryGet(i)).Where(n => n != null).Select(n => n.ToLowerInvariant()).Distinct().OrderBy(n => n, System.StringComparer.Ordinal).Take(600).ToArray();
            if (pk.Prefabs + pk.Blocks + pk.Paths == 0 && !pk.Terrain) { pk.Error = "This custom prefab is empty."; return pk; }
            pk.Bytes = File.ReadAllBytes(path);
            bool sidecars = CustomPrefabCreateSideExt.Any(e => File.Exists(path + e));
            if (sidecars || !OnlinePrefabsNative(pk.Bytes))
            {
                string tmp = Path.Combine(Path.GetTempPath(), $"rb_share49_{System.Environment.ProcessId}.prefab");
                try { PrefabFile.Save(tmp, f); pk.Bytes = File.ReadAllBytes(tmp); }
                finally { try { File.Delete(tmp); } catch { } }
                pk.Resaved = true;
                pk.ResaveWhy = sidecars ? "terrain pictures packed into it" : "converted to the Rust Build .prefab format for the upload; your file is not changed";
                if (!OnlinePrefabsNative(pk.Bytes)) { pk.Error = "This custom prefab could not be converted to a file the website takes."; return pk; }
                GD.Print($"[share] {Path.GetFileName(path)}: uploading a re-saved copy ({pk.ResaveWhy})");
            }
            if (pk.Bytes.Length > OnlinePrefabsFileMax) pk.Error = $"The custom prefab is {OnlinePrefabsKb(pk.Bytes.Length)}; the website takes files up to 5 MB.";
        }
        catch (System.Exception ex) { pk.Error = "The custom prefab could not be read: " + ex.Message; }
        return pk;
    }

    // picture camera sides (compass degrees clockwise from north; -1 = straight down, north up)
    static readonly (string label, float deg)[] OnlinePrefabsViews =
    {
        ("North side", 0), ("North-east corner", 45), ("East side", 90), ("South-east corner", 135), ("South side", 180),
        ("South-west corner", 225), ("West side", 270), ("North-west corner", 315), ("Top down", -1),
    };
    const int OnlinePrefabsViewDefault = 3;

    // the library preview of the custom prefab rendered at 480×320 → WebP (≤ 300 KB), seen from OnlinePrefabsViews[view]
    async Task<(byte[] webp, Image img)> OnlinePrefabsRenderThumb(string path, int view = OnlinePrefabsViewDefault)
    {
        if (_previewVp == null || bundles == null) return (null, null);
        while (_onlinePrefabsRendering) { await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); if (!IsInstanceValid(_previewVp)) return (null, null); }
        _onlinePrefabsRendering = true;
        string prevFile = _customGroupFile; bool prevMode = _customMode;
        var oldSize = _previewVp.Size; var oldMode = _previewVp.RenderTargetUpdateMode;
        _previewVp.Size = new Vector2I(480, 320);
        _previewVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Always;   // the library shows it only while its window is open
        Image img = null;
        try
        {
            if (!LoadCustomGroup(path)) return (null, null);
            OnlinePrefabsFrameThumb(view);
            for (int i = 0; i < 8; i++) await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            img = _previewVp.GetTexture().GetImage();
        }
        finally
        {
            _previewVp.Size = oldSize; _previewVp.RenderTargetUpdateMode = oldMode;
            _onlinePrefabsRendering = false;
            if (prevFile != null && prevFile != path && File.Exists(prevFile)) LoadCustomGroup(prevFile);
            _customMode = prevMode && prevFile != null;
        }
        if (img == null || img.IsEmpty()) return (null, null);
        if (img.GetWidth() != 480 || img.GetHeight() != 320) img.Resize(480, 320, Image.Interpolation.Lanczos);
        img.Convert(Image.Format.Rgb8);
        byte[] webp = null;
        foreach (float q in new[] { 0.8f, 0.65f, 0.5f, 0.35f })
        {
            webp = img.SaveWebpToBuffer(true, q);
            if (webp != null && webp.Length <= OnlinePrefabsThumbMax) break;
        }
        return (webp != null && webp.Length <= OnlinePrefabsThumbMax ? webp : null, img);
    }

    // the preview camera moved so the custom prefab fills the 3:2 picture (the library keeps a loose fit). Scene: +X east, -Z north
    void OnlinePrefabsFrameThumb(int view = OnlinePrefabsViewDefault)
    {
        if (_previewRoot == null || _previewCam == null) return;
        var pts = new List<Vector3>();
        void Collect(Node nd)
        {
            if (IsGizmoNode(nd)) return;
            if (nd is MeshInstance3D mi && mi.Mesh != null && mi.Visible && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly)
            { var b = mi.Mesh.GetAabb(); for (int k = 0; k < 8; k++) pts.Add(mi.GlobalTransform * b.GetEndpoint(k)); }
            foreach (var ch in nd.GetChildren()) Collect(ch);
        }
        Collect(_previewRoot);
        if (pts.Count == 0) return;
        var c = pts.Aggregate(Vector3.Zero, (a, p) => a + p) / pts.Count;
        var lo = pts.Aggregate((a, p) => a.Min(p)); var hi = pts.Aggregate((a, p) => a.Max(p)); c = (lo + hi) * 0.5f;
        float deg = OnlinePrefabsViews[System.Math.Clamp(view, 0, OnlinePrefabsViews.Length - 1)].deg;
        Vector3 dir; Basis basis;
        if (deg < 0) { dir = Vector3.Up; basis = Basis.LookingAt(Vector3.Down, Vector3.Forward); }   // north at the top of the picture
        else
        {
            float a = Mathf.DegToRad(deg);
            dir = new Vector3(Mathf.Sin(a) * 0.835f, 0.55f, -Mathf.Cos(a) * 0.835f).Normalized();
            basis = Basis.LookingAt(-dir, Vector3.Up);
        }
        float ty = Mathf.Tan(Mathf.DegToRad(_previewCam.Fov * 0.5f)) * 0.86f, tx = ty * 1.5f;
        float d = 0.5f;
        foreach (var p in pts)
        {
            var q = basis.Inverse() * (p - c);   // camera space: x right, y up, z towards the camera
            d = Mathf.Max(d, Mathf.Max(q.Z + Mathf.Abs(q.X) / tx, q.Z + Mathf.Abs(q.Y) / ty));
        }
        _previewCam.GlobalTransform = new Transform3D(basis, c + dir * d);
    }

    static List<string> OnlinePrefabsTags(string s) => (s ?? "").Split(',', ';').Select(t => System.Text.RegularExpressions.Regex.Replace(t.Trim().ToLowerInvariant(), @"[\s_]+", "-").Trim('-')).Where(t => t.Length > 0).Distinct().ToList();

    static string OnlinePrefabsCheckFields(string title, string desc, List<string> tags, string author)
    {
        if (title.Length < 3) return "Give it a title (at least 3 characters).";
        if (title.Length > OnlinePrefabsTitleMax) return $"The title is too long (at most {OnlinePrefabsTitleMax} characters).";
        if (desc.Length > OnlinePrefabsDescMax) return $"The description is too long (at most {OnlinePrefabsDescMax} characters).";
        if (desc.Count(c => c == '\n') > 14) return "The description has too many lines (at most 15).";
        if (tags.Count > 8) return "At most 8 tags.";
        var bad = tags.FirstOrDefault(t => !System.Text.RegularExpressions.Regex.IsMatch(t, "^[a-z0-9][a-z0-9-]{1,23}$"));
        if (bad != null) return $"Tag \"{bad}\": tags need 2–24 letters a–z, digits or dashes.";
        if (author.Length > OnlinePrefabsAuthorMax) return $"The author name is too long (at most {OnlinePrefabsAuthorMax} characters).";
        return null;
    }

    // upload (editId null) or edit; file / thumb null = keep. Returns (ok, message)
    async Task<(bool ok, string msg, string id)> OnlinePrefabsSend(string editId, string title, string desc, string tagsText, string author, OnlinePrefabPack pack, byte[] thumb)
    {
        title = CoopSrvClean(title, 200); author = CoopSrvClean(author, 200);
        desc = string.Join("\n", (desc ?? "").Replace("\r", "").Split('\n').Select(l => CoopSrvClean(l, 2000))).Trim();
        var tags = OnlinePrefabsTags(tagsText);
        string why = OnlinePrefabsCheckFields(title, desc, tags, author);
        if (why != null) return (false, why, null);
        if (pack != null && pack.Error != null) return (false, pack.Error, null);
        if (pack != null && pack.Bytes.Length > OnlinePrefabsFileMax) return (false, "The custom prefab is bigger than 5 MB.", null);
        if (thumb != null && thumb.Length > OnlinePrefabsThumbMax) return (false, "The picture is bigger than 300 KB.", null);
        var up = editId == null ? null : OnlinePrefabsS.Uploads.FirstOrDefault(u => u.Id == editId);
        if (editId != null && up == null) return (false, "This upload is not in your list.", null);
        if (editId == null && (pack == null || thumb == null)) return (false, "Pick a custom prefab and let the picture render first.", null);
        var body = new Dictionary<string, object>
        {
            ["action"] = editId == null ? "upload" : "edit", ["title"] = title, ["desc"] = desc, ["tags"] = tags, ["author"] = author, ["version"] = CoopVersionNumber,
        };
        if (up != null) { body["id"] = up.Id; body["token"] = up.Token; }
        if (pack != null) { body["file"] = System.Convert.ToBase64String(pack.Bytes); body["names"] = pack.Names; }
        if (thumb != null) body["thumb"] = System.Convert.ToBase64String(thumb);
        var (j, err) = await OnlinePrefabsCall(null, body, 180000);
        if (err != null) return (false, err, null);
        OnlinePrefabsS.Author = author;
        if (editId == null)
        {
            string id = CoopJStr(j, "id", 12), tok = CoopJStr(j, "token", 32);
            if (!OnlinePrefabsIsId(id) || tok.Length != 32) return (false, "The website gave an unexpected answer.", null);
            OnlinePrefabsS.Uploads.Insert(0, new OnlinePrefabUpload { Id = id, Token = tok, Title = title, File = pack.Path, At = UpdNowUnix });
            OnlinePrefabsSave();
            GD.Print($"[share] uploaded '{title}' as {id} ({pack.Bytes.Length} bytes, thumb {thumb.Length})");
            return (true, CoopJStr(j, "message", 300), id);
        }
        up.Title = title; if (pack != null) up.File = pack.Path;
        OnlinePrefabsSave();
        GD.Print($"[share] edited {editId}");
        return (true, CoopJStr(j, "message", 300), editId);
    }

    async Task<string> OnlinePrefabsDelete(string id)
    {
        var up = OnlinePrefabsS.Uploads.FirstOrDefault(u => u.Id == id);
        if (up == null) return "This upload is not in your list.";
        var (j, err) = await OnlinePrefabsCall(null, new Dictionary<string, object> { ["action"] = "delete", ["id"] = up.Id, ["token"] = up.Token });
        if (err != null && CoopJStr(j, "code", 20) != "gone") return err;
        OnlinePrefabsS.Uploads.Remove(up); OnlinePrefabsSave();
        GD.Print($"[share] deleted {id}");
        return null;
    }

    async Task<(List<OnlinePrefabItem> items, string err)> OnlinePrefabsMine()
    {
        var ups = OnlinePrefabsS.Uploads;
        if (ups.Count == 0) return (new List<OnlinePrefabItem>(), null);
        var (j, err) = await OnlinePrefabsCall(null, new Dictionary<string, object> { ["action"] = "mine", ["items"] = ups.Take(200).Select(u => new Dictionary<string, string> { ["id"] = u.Id, ["token"] = u.Token }).ToList() });
        if (err != null) return (null, err);
        var list = new List<OnlinePrefabItem>();
        if (j.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array) foreach (var e in arr.EnumerateArray()) list.Add(OnlinePrefabsItemOf(e));
        return (list, null);
    }

    async Task<(double score, long votes, string err)> OnlinePrefabsVote(string id, int stars)
    {
        var (j, err) = await OnlinePrefabsCall(null, new Dictionary<string, object> { ["action"] = "vote", ["id"] = id, ["voter"] = OnlinePrefabsS.Voter, ["stars"] = stars });
        if (err != null) return (0, 0, err);
        if (stars > 0) OnlinePrefabsS.Votes[id] = stars; else OnlinePrefabsS.Votes.Remove(id);
        OnlinePrefabsSave();
        return (j.TryGetProperty("score", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : 0, OnlinePrefabsL(j, "votes"), null);
    }

    async Task<string> OnlinePrefabsReport(string id, string reason, string note)
    {
        var (j, err) = await OnlinePrefabsCall(null, new Dictionary<string, object> { ["action"] = "report", ["id"] = id, ["reason"] = reason, ["note"] = CoopSrvClean(note, 200) });
        return err ?? (CoopJStr(j, "message", 200) is { Length: > 0 } m ? m : "Reported.");
    }

    // ---------------------------------------------------------------- downloading
    sealed class OnlinePrefabDownload { public string Path, Error; public int Unknown, Kinds; public List<string> UnknownIds = new(); }

    async Task<OnlinePrefabDownload> OnlinePrefabsDownload(OnlinePrefabItem it)
    {
        var g = new OnlinePrefabDownload();
        var (bytes, err) = await OnlinePrefabsGetBytes("download=" + it.Id, OnlinePrefabsFileMax + 1024, 120000);
        if (err != null) { g.Error = err; return g; }
        if (it.Sha.Length == 64 && System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant() != it.Sha) { g.Error = "The download was damaged (checksum mismatch). Try again."; return g; }
        try
        {
            Directory.CreateDirectory(OnlinePrefabsDir);
            string safe = System.Text.RegularExpressions.Regex.Replace(it.Title, @"[^A-Za-z0-9_\- ]+", "").Trim().Replace(' ', '_');
            if (safe.Length == 0) safe = "prefab"; if (safe.Length > 40) safe = safe[..40];
            string path = Path.Combine(OnlinePrefabsDir, $"{safe}_{it.Id}.prefab");
            string tmp = path + ".part";
            File.WriteAllBytes(tmp, bytes);
            PrefabBrushFile f;
            try { f = PrefabFile.Load(tmp); }
            catch (System.Exception ex) { try { File.Delete(tmp); } catch { } g.Error = "The downloaded file is not a custom prefab Rust Build can read: " + ex.Message; return g; }
            foreach (var old in Directory.GetFiles(OnlinePrefabsDir, $"*_{it.Id}.prefab")) if (old != path) try { File.Delete(old); } catch { }
            File.Move(tmp, path, true);
            var ids = (f.prefabs ?? new()).Select(p => p.id).Concat((f.serializedBlocks?.list ?? new()).Where(b => b?.prefabData != null).Select(b => b.prefabData.id)).Distinct().ToList();
            g.Kinds = ids.Count;
            if (pool != null)
                foreach (var id in ids) if (pool.TryGet(id) == null) { g.Unknown++; if (g.UnknownIds.Count < 30) g.UnknownIds.Add(id.ToString()); }
            g.Path = path;
            OnlinePrefabsS.Downloads[it.Id] = path; OnlinePrefabsSave();
            GD.Print($"[share] downloaded {it.Id} → {path} ({bytes.Length} bytes, {g.Kinds} kinds, {g.Unknown} unknown)");
            if (_tree != null) RebuildPrefabTree(_search?.Text ?? "");
        }
        catch (System.Exception ex) { g.Error = "Could not save the custom prefab: " + ex.Message; }
        return g;
    }

    bool OnlinePrefabsArm(string path)
    {
        if (world == null || bundles == null) return false;
        if (!LoadCustomGroup(path)) return false;
        CancelPlace(); _customMode = true;
        if (_status != null) _status.Text = "Custom group armed: LMB places, Insert off, Esc cancels";
        return true;
    }
}
