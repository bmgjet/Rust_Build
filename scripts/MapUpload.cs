using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Net;

namespace RustBuild;

// Help ▸ Upload Map…: uploads a .map to Facepunch's map hosting exactly like the game server does when it hosts a procedural
// map (MapUploader.UploadMapImpl: PUT the bytes to api.facepunch.com/api/public/rust-map-upload/<file name>, the body of a
// 2xx answer is the download URL; 4xx = refused, anything else retried 10 times with 1 s + 5 s·n back-off). Runs on a worker
// thread with progress. Every URL is remembered in map_uploads.json (user data folder) with name, date and size; per entry
// Copy / Test (download it again, nothing kept) / Open (download into downloaded_maps\ and open) / Forget, plus Clear All.
public partial class Main
{
    const string UpEndpointGame = "https://api.facepunch.com/api/public/rust-map-upload/";
    string _upEndpoint = UpEndpointGame;   // the verifier points this at a local test server
    static readonly System.Net.Http.HttpClient UpHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    sealed class UpRec
    {
        public string Name { get; set; } = "";
        public string File { get; set; } = "";
        public string Url { get; set; } = "";
        public string Date { get; set; } = "";
        public long Size { get; set; }
        public string Test { get; set; } = "";
        public string TestDate { get; set; } = "";
    }

    sealed class UpJob
    {
        public string Kind;            // upload / test / open
        public UpRec Rec;
        public long Done, Total;
        public readonly object Lk = new();
        string _status = "";
        public string Status { get { lock (Lk) return _status; } set { lock (Lk) _status = value; } }
        public CancellationTokenSource Cts = new();
        public volatile bool Finished;
        public string Url, Error, Path, Outcome;   // read on the main thread after Finished
        public string TempFile;
    }

    List<UpRec> _upRecs;
    UpJob _upJob;
    string _upLastUrl = "";
    string UpListPath => _upListOverride ?? UserFile("map_uploads.json");
    static readonly System.Text.Json.JsonSerializerOptions UpJsonOpt = new() { WriteIndented = true };

    List<UpRec> UpRecs
    {
        get
        {
            if (_upRecs != null) return _upRecs;
            _upRecs = new List<UpRec>();
            try { if (System.IO.File.Exists(UpListPath)) _upRecs = System.Text.Json.JsonSerializer.Deserialize<List<UpRec>>(System.IO.File.ReadAllText(UpListPath)) ?? new(); }
            catch (Exception e) { GD.PrintErr("[upload] could not read the upload list: " + e.Message); }
            _upRecs.RemoveAll(r => r == null || string.IsNullOrWhiteSpace(r.Url));
            return _upRecs;
        }
    }

    void UpSaveList()
    {
        try
        {
            string tmp = UpListPath + ".tmp";
            System.IO.File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(UpRecs, UpJsonOpt));
            System.IO.File.Move(tmp, UpListPath, true);
        }
        catch (Exception e) { GD.PrintErr("[upload] could not save the upload list: " + e.Message); }
    }

    static string UpCleanName(string name)
    {
        var s = new string((name ?? "").ToLowerInvariant().Where(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_').ToArray());
        return s.Length == 0 ? "map" : s.Length > 60 ? s[..60] : s;
    }

    // name.size.timestamp.map like the game's own upload name (seedless map file name), so names never collide
    static string UpRemoteName(string name, int worldSize) =>
        UpCleanName(name) + (worldSize > 0 ? "." + worldSize : "") + "." + DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ".map";

    static bool UpLooksLikeMap(byte[] head) => head != null && head.Length >= 8 && (BitConverter.ToUInt32(head, 0) is 9u or 10u);

    static string UpSize(long b) => b >= 1 << 20 ? $"{b / 1048576.0:F1} MB" : b >= 1024 ? $"{b / 1024.0:F0} KB" : $"{b} B";

    bool UpBusy => _upJob != null;   // cleared by UpPoll once the result is shown

    // ---------------- upload ----------------
    // fromFile = null: the open map (its file when unchanged, else written to a temporary .map first)
    async Task<string> UpStartUpload(string fromFile)
    {
        if (UpBusy) return "busy";
        string path, name, temp = null; int wsize = 0;
        if (fromFile == null)
        {
            if (_world == null) return "No map is open.";
            name = string.IsNullOrEmpty(MapFile) ? "map" : System.IO.Path.GetFileNameWithoutExtension(MapFile).Replace("_edited", "");
            wsize = (int)_world.size;
            if (!LoadNeedsSnapshot() && System.IO.File.Exists(MapFile)) path = MapFile;
            else
            {
                Directory.CreateDirectory(UserFile("upload_tmp"));
                temp = path = System.IO.Path.Combine(UserFile("upload_tmp"), UpCleanName(name) + ".map");
                UpSetStatus("Writing the open map…");
                bool ok = await SlowStep("Preparing the map for upload", () => SaveTo(temp), name);
                try { System.IO.File.Delete(temp + "_cctv_ids.txt"); } catch { }
                if (!ok) { try { System.IO.File.Delete(temp); } catch { } return "The open map could not be written."; }
            }
        }
        else
        {
            if (!System.IO.File.Exists(fromFile)) return "File not found: " + fromFile;
            path = fromFile; name = System.IO.Path.GetFileNameWithoutExtension(fromFile).Replace("_edited", "");
        }
        var job = new UpJob { Kind = "upload", Path = path, TempFile = temp };
        job.Rec = new UpRec { Name = name, File = UpRemoteName(name, wsize) };
        _upJob = job;
        job.Status = "Uploading…";
        GD.Print($"[upload] {System.IO.Path.GetFileName(path)} as {job.Rec.File}");
        string endpoint = _upEndpoint;
        _ = Task.Run(() => UpUploadWorker(job, endpoint));
        UpUiRefresh();
        return null;
    }

    sealed class UpProgressContent : HttpContent
    {
        readonly byte[] _data; readonly UpJob _job;
        public UpProgressContent(byte[] data, UpJob job) { _data = data; _job = job; }
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext context)
        {
            const int Chunk = 64 * 1024;
            for (int o = 0; o < _data.Length; o += Chunk)
            {
                _job.Cts.Token.ThrowIfCancellationRequested();
                int n = Math.Min(Chunk, _data.Length - o);
                await stream.WriteAsync(_data.AsMemory(o, n), _job.Cts.Token);
                Interlocked.Exchange(ref _job.Done, o + n);
            }
        }
        protected override bool TryComputeLength(out long length) { length = _data.Length; return true; }
    }

    static async Task UpUploadWorker(UpJob job, string endpoint)
    {
        try
        {
            byte[] data = await System.IO.File.ReadAllBytesAsync(job.Path, job.Cts.Token);
            if (!UpLooksLikeMap(data)) { job.Error = "This file is not a Rust map (.map)."; return; }
            job.Rec.Size = data.Length; Interlocked.Exchange(ref job.Total, data.Length);
            string uri = endpoint + job.Rec.File;
            for (int i = 0; i < 10; i++)
            {
                job.Cts.Token.ThrowIfCancellationRequested();
                Interlocked.Exchange(ref job.Done, 0);
                job.Status = i == 0 ? "Uploading…" : $"Uploading… (try {i + 1} of 10)";
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Put, uri) { Content = new UpProgressContent(data, job) };
                    using var resp = await UpHttp.SendAsync(req, job.Cts.Token);
                    string body = await resp.Content.ReadAsStringAsync(job.Cts.Token);
                    if (resp.IsSuccessStatusCode)
                    {
                        body = body?.Trim() ?? "";
                        if (body.Length == 0 || !body.StartsWith("http")) throw new Exception("the map hosting sent an invalid answer");
                        job.Url = body; return;
                    }
                    int code = (int)resp.StatusCode;
                    if (code >= 400 && code <= 499) { job.Error = $"The map hosting refused the upload ({code}): " + (body.Length > 300 ? body[..300] : body); return; }
                    throw new Exception($"server answered {code}");
                }
                catch (OperationCanceledException) when (job.Cts.IsCancellationRequested) { throw; }
                catch (Exception e)
                {
                    GD.Print($"[upload] try {i + 1} failed: {e.Message}");
                    if (i == 9) { job.Error = "The upload failed: " + e.Message; return; }
                    int wait = 1000 + i * 5000;
                    job.Status = $"Upload failed ({e.Message}), trying again in {wait / 1000} s…";
                    await Task.Delay(wait, job.Cts.Token);
                }
            }
        }
        catch (OperationCanceledException) { job.Error = "Cancelled."; }
        catch (Exception e) { job.Error = e.Message; }
        finally { job.Finished = true; }
    }

    // ---------------- test / open (download) ----------------
    string UpStartDownload(UpRec rec, bool open)
    {
        if (UpBusy) return "busy";
        var job = new UpJob { Kind = open ? "open" : "test", Rec = rec };
        if (open)
        {
            Directory.CreateDirectory(UserFile("downloaded_maps"));
            string fn = rec.File;
            try { fn = System.IO.Path.GetFileName(new Uri(rec.Url).AbsolutePath); } catch { }
            fn = string.IsNullOrWhiteSpace(fn) || !fn.EndsWith(".map", StringComparison.OrdinalIgnoreCase) ? UpCleanName(rec.Name) + ".map" : fn;
            job.Path = System.IO.Path.Combine(UserFile("downloaded_maps"), string.Concat(fn.Split(System.IO.Path.GetInvalidFileNameChars())));
        }
        _upJob = job;
        job.Status = open ? "Downloading…" : "Testing…";
        _ = Task.Run(() => UpDownloadWorker(job));
        UpUiRefresh();
        return null;
    }

    static async Task UpDownloadWorker(UpJob job)
    {
        string part = job.Path != null ? job.Path + ".part" : null;
        try
        {
            using var resp = await UpHttp.GetAsync(job.Rec.Url, HttpCompletionOption.ResponseHeadersRead, job.Cts.Token);
            int code = (int)resp.StatusCode;
            if (code is 403 or 404 or 410) { job.Outcome = "gone"; job.Error = $"The map is gone (the hosting answered {code})."; return; }
            if (!resp.IsSuccessStatusCode) { job.Outcome = "error"; job.Error = $"The hosting answered {code} {resp.ReasonPhrase}."; return; }
            long total = resp.Content.Headers.ContentLength ?? (job.Rec.Size > 0 ? job.Rec.Size : 0);
            Interlocked.Exchange(ref job.Total, total);
            using var src = await resp.Content.ReadAsStreamAsync(job.Cts.Token);
            using var dst = part != null ? (Stream)System.IO.File.Create(part) : Stream.Null;
            var buf = new byte[64 * 1024]; var head = new byte[8]; long got = 0; int n;
            while ((n = await src.ReadAsync(buf, job.Cts.Token)) > 0)
            {
                for (int k = 0; k < n && got + k < 8; k++) head[got + k] = buf[k];
                await dst.WriteAsync(buf.AsMemory(0, n), job.Cts.Token);
                got += n; Interlocked.Exchange(ref job.Done, got);
            }
            dst.Dispose();
            if (got < 8 || !UpLooksLikeMap(head)) { job.Outcome = "error"; job.Error = "The download is not a Rust map."; return; }
            if (job.Rec.Size > 0 && got != job.Rec.Size) { job.Outcome = "error"; job.Error = $"The download is {UpSize(got)}, the uploaded map was {UpSize(job.Rec.Size)}."; return; }
            if (part != null) System.IO.File.Move(part, job.Path, true);
            job.Outcome = "ok"; job.Status = $"ok ({UpSize(got)})";
        }
        catch (OperationCanceledException) { job.Outcome = "cancelled"; job.Error = "Cancelled."; }
        catch (Exception e) { job.Outcome = "error"; job.Error = "Could not download: " + (e.InnerException?.Message ?? e.Message); }
        finally
        {
            if (part != null) try { System.IO.File.Delete(part); } catch { }
            job.Finished = true;
        }
    }

    // ---------------- main-thread completion ----------------
    void UpPoll()
    {
        var job = _upJob;
        if (job == null) return;
        if (!job.Finished) { UpUiProgress(job); return; }
        _upJob = null;
        string date = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        if (job.Kind == "upload")
        {
            if (job.TempFile != null) try { System.IO.File.Delete(job.TempFile); } catch { }
            if (job.Url != null)
            {
                job.Rec.Url = job.Url; job.Rec.Date = date; job.Rec.Test = "ok"; job.Rec.TestDate = date;
                UpRecs.Insert(0, job.Rec); UpSaveList();
                _upLastUrl = job.Url;
                UpSetStatus($"Uploaded {job.Rec.Name} ({UpSize(job.Rec.Size)}). The download URL is below.");
                GD.Print($"[upload] done {job.Rec.File} {job.Rec.Size} B → {job.Url}");
            }
            else { UpSetStatus(job.Error ?? "The upload failed."); GD.Print("[upload] failed: " + job.Error); }
        }
        else
        {
            if (job.Outcome != "cancelled")
            {
                job.Rec.Test = job.Outcome == "ok" ? "ok" : job.Outcome == "gone" ? "gone" : "error";
                job.Rec.TestDate = date; UpSaveList();
            }
            string what = job.Outcome == "ok" ? (job.Kind == "test" ? $"{job.Rec.Name}: still online ({UpSize(job.Done)})." : $"Downloaded {job.Rec.Name} ({UpSize(job.Done)}), opening it…") : $"{job.Rec.Name}: {job.Error}";
            UpSetStatus(what);
            GD.Print($"[upload] {job.Kind} {job.Rec.Url}: {job.Outcome} {job.Error}");
            if (job.Kind == "open" && job.Outcome == "ok") _ = ReloadMapAsync(job.Path);
        }
        UpUiRefresh();
    }

    void UpForget(UpRec r) { UpRecs.Remove(r); UpSaveList(); UpUiRefresh(); }
    void UpClearAll() { UpRecs.Clear(); UpSaveList(); UpUiRefresh(); }

    string _upListOverride;
}
