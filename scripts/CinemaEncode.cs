using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Cinematic mode, part 3: MP4 encoding of a recorded frame folder. Preferences ▸ Recording picks the encoder:
//   • Windows built-in: Media Foundation Sink Writer (H.264, or HEVC when the HEVC extension is installed), called through
//     raw COM vtables (no extra assemblies), on a worker thread;
//   • external ffmpeg the user points to (Windows ffmpeg.exe or Linux ffmpeg; nothing is bundled), run as its own process.
// The video is written to the session folder first and copied to the chosen file; the frames are deleted only after
// that succeeded. Any failure keeps the frames: Cinematic Mode ▸ Video ▸ Recordings can retry or export them.
public partial class Main
{
    int _encKind = OperatingSystem.IsWindows() ? 0 : 1;   // 0 Media Foundation, 1 ffmpeg
    string _ffmpegPath = "";
    int _vidW = 1920, _vidH = 1080, _vidFps = 30, _vidCodec, _vidRate, _vidCrf = 18, _vidFrameFmt;   // codec 0 H.264 / 1 H.265; rate 0 quality / 1 bitrate
    float _vidMbps = 16f;
    bool _encBusy; RecSession _encSession; float _encProgress; string _encStatus = "";
    static readonly string[] EncNames = { "Windows built-in (Media Foundation)", "External ffmpeg" };

    void CinemaLoadPrefs(ConfigFile cf)
    {
        _encKind = Math.Clamp((int)(long)cf.GetValue("cinema", "encoder", (long)_encKind), 0, 1);
        if (!OperatingSystem.IsWindows()) _encKind = 1;
        _ffmpegPath = (string)cf.GetValue("cinema", "ffmpeg", _ffmpegPath);
        _vidW = (int)(long)cf.GetValue("cinema", "width", (long)_vidW); _vidH = (int)(long)cf.GetValue("cinema", "height", (long)_vidH);
        _vidFps = (int)(long)cf.GetValue("cinema", "fps", (long)_vidFps); _vidCodec = (int)(long)cf.GetValue("cinema", "codec", (long)_vidCodec);
        _vidRate = (int)(long)cf.GetValue("cinema", "rateMode", (long)_vidRate); _vidCrf = (int)(long)cf.GetValue("cinema", "crf", (long)_vidCrf);
        _vidMbps = (float)(double)cf.GetValue("cinema", "mbps", (double)_vidMbps); _vidFrameFmt = (int)(long)cf.GetValue("cinema", "frameFormat", (long)_vidFrameFmt);
        CinemaAnimLoadPrefs(cf);   // CinemaAnim.cs
        _cinMaxGfx = (bool)cf.GetValue("cinema", "maxGraphics", _cinMaxGfx);
        _cinPreviewLook = (bool)cf.GetValue("cinema", "previewLook", _cinPreviewLook);
        CinVisEnsure();
        foreach (var v in _cinVis) v.On = (bool)cf.GetValue("cinema", "show_" + v.Id, v.Def);
    }
    void CinemaSavePrefs(ConfigFile cf)
    {
        cf.SetValue("cinema", "encoder", (long)_encKind); cf.SetValue("cinema", "ffmpeg", _ffmpegPath ?? "");
        cf.SetValue("cinema", "width", (long)_vidW); cf.SetValue("cinema", "height", (long)_vidH); cf.SetValue("cinema", "fps", (long)_vidFps);
        cf.SetValue("cinema", "codec", (long)_vidCodec); cf.SetValue("cinema", "rateMode", (long)_vidRate); cf.SetValue("cinema", "crf", (long)_vidCrf);
        cf.SetValue("cinema", "mbps", (double)_vidMbps); cf.SetValue("cinema", "frameFormat", (long)_vidFrameFmt);
        CinemaAnimSavePrefs(cf);   // CinemaAnim.cs
        cf.SetValue("cinema", "maxGraphics", _cinMaxGfx); cf.SetValue("cinema", "previewLook", _cinPreviewLook);
        CinVisEnsure();
        for (int i = 0; i < _cinVis.Count; i++) cf.SetValue("cinema", "show_" + _cinVis[i].Id, _cinVisKeep != null && i < _cinVisKeep.Count ? _cinVisKeep[i] : _cinVis[i].On);
    }
    List<bool> _cinVisKeep = null;   // DebugCinema: the user's visibility choices while it flips them

    // ------------------------------------------------------------------ Preferences ▸ Recording
    Label _encTestLbl; FileDialog _ffDlg;
    void CinemaSettingsPage(TabContainer tabs)
    {
        var r = SettingsPage(tabs, "Recording");
        SHead(r, "Video encoder (Cinematic Mode ▸ Record)");
        var opt = new OptionButton();
        for (int i = 0; i < EncNames.Length; i++) { opt.AddItem(EncNames[i], i); if (i == 0 && !OperatingSystem.IsWindows()) opt.SetItemDisabled(0, true); }
        opt.ItemSelected += ix => { if (_setSync) return; _encKind = (int)ix; SavePrefs(); CinUiRefresh(); };
        _setRefresh.Add(() => opt.Selected = _encKind);
        SRow(r, "Encoder", opt, "Windows built-in needs nothing extra (H.264). ffmpeg gives H.265 and constant-quality encoding.");
        SFolder(r, "ffmpeg program (ffmpeg.exe on Windows, ffmpeg on Linux)", () => string.IsNullOrWhiteSpace(_ffmpegPath) ? "(not set — uses ffmpeg from PATH)" : _ffmpegPath, "Browse…", OpenFfmpegDialog,
            "RustBuild does not ship ffmpeg. Download it from ffmpeg.org (or your package manager) and point to the program here.");
        var hb = new HBoxContainer();
        var clear = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None, TooltipText = "Use ffmpeg from PATH" };
        clear.Pressed += () => { _ffmpegPath = ""; _ffEncCache.Clear(); SavePrefs(); RefreshSettings(); };
        var test = new Button { Text = "Test encoder", FocusMode = Control.FocusModeEnum.None, TooltipText = "Checks the selected encoder by making a tiny test video." };
        test.Pressed += () => _ = EncTestUi();
        hb.AddChild(test); hb.AddChild(clear);
        r.AddChild(hb);
        _encTestLbl = SNote(r, "");
        SNote(r, "Frames are written to a recordings folder first and encoded afterwards, so a failed encode never loses a recording: retry it or export the frames from Cinematic Mode ▸ Video ▸ Recordings.");
        SFolder(r, "Recordings folder (frames waiting to be encoded)", () => RecRoot, "Open", () => OpenFolder(RecRoot));
    }

    void OpenFfmpegDialog()
    {
        if (_ffDlg == null)
        {
            _ffDlg = new FileDialog { ModeOverridesTitle = false, Title = "Choose the ffmpeg program", Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, OkButtonText = "Use" };
            _ffDlg.Filters = OperatingSystem.IsWindows() ? new[] { "ffmpeg.exe ; ffmpeg", "*.exe ; Programs" } : new[] { "ffmpeg ; ffmpeg", "* ; All files" };
            _ffDlg.FileSelected += p => { _ffmpegPath = p; _ffEncCache.Clear(); _encKind = 1; SavePrefs(); RefreshSettings(); _ = EncTestUi(); };
            AddChild(_ffDlg);
        }
        if (!string.IsNullOrEmpty(_ffmpegPath) && System.IO.File.Exists(_ffmpegPath)) _ffDlg.CurrentDir = System.IO.Path.GetDirectoryName(_ffmpegPath);
        _ffDlg.PopupCentered(new Vector2I(900, 600));
    }

    async Task EncTestUi()
    {
        if (_encTestLbl != null) _encTestLbl.Text = "Testing…";
        string r = await EncTest();
        if (_encTestLbl != null) _encTestLbl.Text = r;
        Notify("Encoder test: " + r, r.StartsWith("OK") ? LogNotice : LogWarn);
    }

    string FfExe => string.IsNullOrWhiteSpace(_ffmpegPath) ? "ffmpeg" : _ffmpegPath.Trim().Trim('"');

    public async Task<string> EncTest()
    {
        if (_encKind == 1)
        {
            var (code, outp, err) = await RunProcess(FfExe, "-hide_banner -version", 15000);
            if (code == int.MinValue) return "FAILED: " + err;
            if (code != 0) return $"FAILED: ffmpeg exited with {code}: {Short(err)}";
            string ver = outp.Split('\n').FirstOrDefault()?.Trim() ?? "?";
            var enc = await FfEncoders();
            return $"OK {ver} · H.264: {enc.h264 ?? "none"} · H.265: {enc.h265 ?? "none"}";
        }
        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rustbuild_mftest_{System.Environment.ProcessId}.mp4");
        string res = await Task.Run(() =>
        {
            var frames = new List<byte[]>();
            for (int f = 0; f < 15; f++)
            {
                var b = new byte[64 * 48 * 4];
                for (int i = 0; i < 64 * 48; i++) { b[i * 4] = (byte)(f * 16); b[i * 4 + 1] = (byte)(i % 64 * 4); b[i * 4 + 2] = (byte)(i / 64 * 5); b[i * 4 + 3] = 255; }
                frames.Add(b);
            }
            return MfEncode(i => frames[i], frames.Count, 64, 48, 15, 1_000_000, false, tmp, () => false, _ => { });
        });
        long len = System.IO.File.Exists(tmp) ? new System.IO.FileInfo(tmp).Length : 0;
        try { System.IO.File.Delete(tmp); } catch { }
        return res == null && len > 0 ? $"OK Windows Media Foundation H.264 ({len} bytes test video)" : "FAILED: " + (res ?? "no output file");
    }

    static string Short(string s) { s = (s ?? "").Trim(); var lines = s.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList(); return lines.Count == 0 ? "(no output)" : string.Join(" | ", lines.TakeLast(3)); }

    static async Task<(int code, string stdout, string stderr)> RunProcess(string exe, string args, int timeoutMs, Action<string> onLine = null, Func<bool> cancel = null)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return (int.MinValue, "", "could not start " + exe);
            var so = new System.Text.StringBuilder(); var se = new System.Text.StringBuilder();
            p.OutputDataReceived += (_, e) => { if (e.Data == null) return; lock (so) so.AppendLine(e.Data); onLine?.Invoke(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data == null) return; lock (se) { se.AppendLine(e.Data); if (se.Length > 64000) se.Remove(0, se.Length - 32000); } };
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!p.HasExited)
            {
                await Task.Delay(50);
                if ((timeoutMs > 0 && sw.ElapsedMilliseconds > timeoutMs) || (cancel?.Invoke() ?? false)) { try { p.Kill(true); } catch { } return (int.MinValue, so.ToString(), "timed out / cancelled"); }
            }
            p.WaitForExit();
            return (p.ExitCode, so.ToString(), se.ToString());
        }
        catch (Exception e) { return (int.MinValue, "", $"could not run '{exe}': {e.Message}"); }
    }

    readonly Dictionary<string, (string h264, string h265)> _ffEncCache = new();
    async Task<(string h264, string h265)> FfEncoders()
    {
        if (_ffEncCache.TryGetValue(FfExe, out var c)) return c;
        var (code, outp, _) = await RunProcess(FfExe, "-hide_banner -encoders", 15000);
        string h264 = null, h265 = null;
        if (code == 0)
        {
            var names = new HashSet<string>(outp.Split('\n').Select(l => l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(a => a.Length >= 2 && a[0].Length == 6 && a[0][0] == 'V').Select(a => a[1]));
            h264 = new[] { "libx264", "h264_mf", "libopenh264", "h264_nvenc", "h264_amf", "h264_qsv" }.FirstOrDefault(names.Contains);
            h265 = new[] { "libx265", "hevc_mf", "hevc_nvenc", "hevc_amf", "hevc_qsv" }.FirstOrDefault(names.Contains);
            if (h264 == null && names.Contains("mpeg4")) h264 = "mpeg4";
        }
        return _ffEncCache[FfExe] = (h264, h265);
    }

    // bitrate for the quality setting where the encoder only takes a bitrate (Media Foundation, hardware ffmpeg encoders)
    long QualityBitrate(int w, int h, int fps) => (long)Math.Clamp(w * (double)h * fps * 0.1 * Math.Pow(2, (23 - _vidCrf) / 6.0), 500_000, 120_000_000);
    long TargetBitrate(RecSession s) => _vidRate == 1 ? (long)(_vidMbps * 1_000_000) : QualityBitrate(s.W, s.H, s.Fps);

    // ------------------------------------------------------------------ encode a session → outPath
    async Task<string> RecEncode(RecSession s, string outPath)
    {
        if (_encBusy) { Notify("Another video is being encoded; try again when it is done.", LogWarn); return "busy"; }
        int frames = RecCountFrames(s);
        if (frames == 0) { Notify("This recording has no frames on disk.", LogError); return "no frames"; }
        if (!outPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) outPath += ".mp4";
        _encBusy = true; _encSession = s; _encProgress = 0f; _encStatus = "Encoding…";
        EncPanel(true);   // CancelButtons.cs: progress + Cancel
        s.State = "encoding"; s.Error = ""; s.LastOut = outPath; RecSaveSession(s);
        CinUiRefresh();
        string tmp = System.IO.Path.Combine(s.Dir, "encode_tmp.mp4"), log = System.IO.Path.Combine(s.Dir, "encode.log");
        try { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); } catch { }
        string err;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string which = _encKind == 1 ? "ffmpeg" : "Media Foundation";
        Notify($"Encoding {frames} frames with {which}…");
        try
        {
            if (_encKind == 1) err = await FfEncode(s, frames, tmp, log);
            else
            {
                long br = TargetBitrate(s); bool hevc = _vidCodec == 1;
                string fdir = System.IO.Path.Combine(s.Dir, "frames");
                err = await Task.Run(() => MfEncode(i => LoadBgra(System.IO.Path.Combine(fdir, $"f_{i:D6}.{s.Ext}"), s.W, s.H), frames, s.W, s.H, s.Fps, br, hevc, tmp, () => _encCancel, i => _encProgress = i / (float)frames));
                try { System.IO.File.WriteAllText(log, $"Media Foundation {(hevc ? "HEVC" : "H.264")} {s.W}x{s.H} @ {s.Fps} fps, {br} bit/s, {frames} frames: {err ?? "ok"}\n"); } catch { }
            }
            if (_encCancel) err = "cancelled";
            if (err == null && (!System.IO.File.Exists(tmp) || new System.IO.FileInfo(tmp).Length < 256)) err = "the encoder produced no video";
            if (err == null)
            {
                var dir = System.IO.Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                System.IO.File.Copy(tmp, outPath, true);
                if (new System.IO.FileInfo(outPath).Length != new System.IO.FileInfo(tmp).Length) err = "copying the video to " + outPath + " failed";
            }
        }
        catch (Exception e) { err = e.Message; }
        _encBusy = false; _encSession = null;
        EncPanel(false);
        if (err == "cancelled")   // CancelButtons.cs: frames kept, partial video removed
        {
            try { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); } catch { }
            s.State = "recorded"; s.Error = ""; RecSaveSession(s);
            _encStatus = "Encoding cancelled";
            GD.Print($"[cinema] encoding cancelled — frames kept in {s.Dir}");
            Notify("Encoding cancelled. The frames are kept: Cinematic Mode ▸ Video ▸ Recordings ▸ Encode / Retry.");
            CinUiRefresh();
            return _cinLastEnc = "cancelled";
        }
        if (err == null)
        {
            long size = new System.IO.FileInfo(outPath).Length;
            try { System.IO.Directory.Delete(s.Dir, true); } catch (Exception e) { GD.PrintErr("[cinema] cleanup: " + e.Message); }
            _encStatus = $"Saved {System.IO.Path.GetFileName(outPath)}";
            GD.Print($"[cinema] encoded {frames} frames with {which} in {sw.Elapsed.TotalSeconds:F1} s → {outPath} ({size / 1024} KB); frames removed");
            Notify($"Video saved: {outPath} ({size / (1024f * 1024f):F1} MB).");
            CinUiRefresh();
            return _cinLastEnc = $"ok {outPath} frames={frames} {sw.Elapsed.TotalSeconds:F1}s {which}";
        }
        s.State = "failed"; s.Error = err; RecSaveSession(s);
        _encStatus = "Encoding failed";
        GD.PrintErr($"[cinema] encoding failed ({which}): {err} — frames kept in {s.Dir}");
        Notify($"Encoding failed: {err}. The frames are kept: Cinematic Mode ▸ Video ▸ Recordings ▸ Encode / Retry (or Export Frames).", LogError);
        CinUiRefresh();
        return _cinLastEnc = "FAIL " + err;
    }

    async Task<string> FfEncode(RecSession s, int frames, string tmp, string log)
    {
        var enc = await FfEncoders();
        string codec = _vidCodec == 1 ? enc.h265 : enc.h264;
        if (codec == null && _vidCodec == 1) { codec = enc.h264; }
        if (codec == null)
        {
            var (vc, _, ve) = await RunProcess(FfExe, "-hide_banner -version", 15000);
            return vc == int.MinValue ? $"ffmpeg could not be started ({ve}). Set the ffmpeg program in Preferences ▸ Recording." : "this ffmpeg has no H.264 / H.265 encoder";
        }
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string input = System.IO.Path.Combine(s.Dir, "frames", "f_%06d." + s.Ext);
        string rate;
        bool software = codec is "libx264" or "libx265";
        if (software && _vidRate == 0) rate = $"-crf {_vidCrf} -preset {(codec == "libx264" ? "slow" : "medium")}";
        else if (codec == "mpeg4") rate = $"-q:v {Math.Clamp((_vidCrf - 10) / 4, 1, 10)}";
        else { long br = TargetBitrate(s); rate = $"-b:v {br} -maxrate {br * 3 / 2} -bufsize {br * 2}" + (software ? $" -preset {(codec == "libx264" ? "slow" : "medium")}" : ""); }
        string tag = codec.StartsWith("hevc") || codec == "libx265" ? " -tag:v hvc1" : "";
        string args = $"-y -hide_banner -nostdin -loglevel error -progress pipe:1 -framerate {s.Fps} -start_number 0 -i \"{input}\" -frames:v {frames} " +
            $"-vf \"scale=out_color_matrix=bt709:out_range=tv,format=yuv420p\" -colorspace bt709 -color_primaries bt709 -color_trc bt709 -c:v {codec} {rate}{tag} -r {s.Fps} -movflags +faststart \"{tmp}\"";
        GD.Print($"[cinema] ffmpeg {args}");
        var (code, outp, err) = await RunProcess(FfExe, args, 0, line =>
        {
            if (line.StartsWith("frame=") && int.TryParse(line.AsSpan(6), System.Globalization.NumberStyles.Integer, inv, out int f)) _encProgress = f / (float)frames;
        }, () => _encCancel);   // CancelButtons.cs
        try { System.IO.File.WriteAllText(log, $"{FfExe} {args}\nexit {code}\n{err}\n"); } catch { }
        if (code == int.MinValue) return $"ffmpeg could not be started ({err}). Set the ffmpeg program in Preferences ▸ Recording.";
        if (code != 0) return $"ffmpeg failed (exit {code}): {Short(err)}";
        return null;
    }

    // a frame as top-down BGRA bytes (Media Foundation RGB32)
    static byte[] LoadBgra(string path, int w, int h)
    {
        var img = Image.LoadFromFile(path);
        if (img == null || img.IsEmpty()) throw new Exception("cannot read " + System.IO.Path.GetFileName(path));
        if (img.GetWidth() != w || img.GetHeight() != h) img.Resize(w, h, Image.Interpolation.Bilinear);
        img.Convert(Image.Format.Rgba8);
        var d = img.GetData();
        for (int i = 0; i < d.Length; i += 4) (d[i], d[i + 2]) = (d[i + 2], d[i]);
        return d;
    }

    // ------------------------------------------------------------------ save dialog / recordings actions
    FileDialog _recSaveDlg; RecSession _recSavePending; FileDialog _recExportDlg; RecSession _recExportPending;
    void RecAskSave(RecSession s)
    {
        _recSavePending = s;
        if (_recSaveDlg == null)
        {
            _recSaveDlg = new FileDialog { ModeOverridesTitle = false, Title = "Save Video", Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, OkButtonText = "Save" };
            _recSaveDlg.FileSelected += p =>
            {
                var x = _recSavePending; _recSavePending = null; if (x == null) return;
                string want = _animFmt == 1 ? ".gif" : _animFmt == 2 ? ".webp" : ".mp4";
                if (!p.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) && !p.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) && !p.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) p += want;
                if (p.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) _ = RecEncode(x, p); else _ = RecEncodeAnim(x, p);   // CinemaAnim.cs
            };
            _recSaveDlg.Canceled += () => { if (_recSavePending != null) Notify("Not saved yet — the recording is kept in Cinematic Mode ▸ Video ▸ Recordings."); _recSavePending = null; CinUiRefresh(); };
            AddChild(_recSaveDlg);
        }
        string dir = !string.IsNullOrEmpty(s.LastOut) ? System.IO.Path.GetDirectoryName(s.LastOut) : System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) dir = UserDataDir;
        _recSaveDlg.CurrentDir = dir;
        _recSaveDlg.Filters = _animFmt == 1 ? new[] { "*.gif ; Animated GIF" } : _animFmt == 2 ? new[] { "*.webp ; Animated WebP" } : new[] { "*.mp4 ; MP4 video" };
        _recSaveDlg.Title = _animFmt == 1 ? "Save Animated GIF" : _animFmt == 2 ? "Save Animated WebP" : "Save Video (.mp4)";
        string safe = string.Concat(($"{s.Map}_{s.PathName}").Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));
        _recSaveDlg.CurrentFile = $"RustBuild_{safe}_{s.Created:yyyyMMdd_HHmmss}{(_animFmt == 1 ? ".gif" : _animFmt == 2 ? ".webp" : ".mp4")}";
        _recSaveDlg.PopupCentered(new Vector2I(900, 600));
    }

    void RecAskExport(RecSession s)
    {
        _recExportPending = s;
        if (_recExportDlg == null)
        {
            _recExportDlg = new FileDialog { ModeOverridesTitle = false, Title = "Export the frames to a folder", Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenDir, OkButtonText = "Export here" };
            _recExportDlg.DirSelected += d => { var x = _recExportPending; _recExportPending = null; if (x != null) RecExportFrames(x, d); };
            AddChild(_recExportDlg);
        }
        _recExportDlg.CurrentDir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyVideos);
        _recExportDlg.PopupCentered(new Vector2I(900, 600));
    }

    string RecExportFrames(RecSession s, string destDir)
    {
        try
        {
            string dst = System.IO.Path.Combine(destDir, $"frames_{s.Id}");
            System.IO.Directory.CreateDirectory(dst);
            int n = 0;
            foreach (var f in System.IO.Directory.GetFiles(System.IO.Path.Combine(s.Dir, "frames"))) { System.IO.File.Copy(f, System.IO.Path.Combine(dst, System.IO.Path.GetFileName(f)), true); n++; }
            System.IO.File.WriteAllText(System.IO.Path.Combine(dst, "README.txt"),
                $"{n} frames, {s.W}x{s.H}, {s.Fps} frames per second (f_000000.{s.Ext} = first frame).\r\nWith ffmpeg: ffmpeg -framerate {s.Fps} -i f_%06d.{s.Ext} -c:v libx264 -crf 18 -pix_fmt yuv420p video.mp4\r\n");
            Notify($"Exported {n} frames to {dst}.");
            GD.Print($"[cinema] exported {n} frames → {dst}");
            return $"ok {n} {dst}";
        }
        catch (Exception e) { Notify("Export failed: " + e.Message, LogError); return "FAIL " + e.Message; }
    }

    // ------------------------------------------------------------------ Media Foundation (raw COM vtables)
    [DllImport("ole32.dll")] static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("mfplat.dll")] static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] static extern int MFShutdown();
    [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out IntPtr type);
    [DllImport("mfplat.dll")] static extern int MFCreateAttributes(out IntPtr attrs, uint size);
    [DllImport("mfplat.dll")] static extern int MFCreateSample(out IntPtr sample);
    [DllImport("mfplat.dll")] static extern int MFCreateMemoryBuffer(uint max, out IntPtr buffer);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] static extern int MFCreateSinkWriterFromURL(string url, IntPtr byteStream, IntPtr attrs, out IntPtr writer);

    static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"),
        MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e"), MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd"),
        MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d"), MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0"),
        MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6"), MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6"),
        MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036"), MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71"),
        MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71"), MFVideoFormat_HEVC = new("43564548-0000-0010-8000-00AA00389B71"),
        MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71"), MF_SINK_WRITER_DISABLE_THROTTLING = new("08b845d8-2b74-4afe-9d53-be16d2d5ae4f"),
        MF_TRANSCODE_CONTAINERTYPE = new("150ff23f-4abc-478b-ac4f-e1916fba1cca"), MFTranscodeContainerType_MPEG4 = new("dc6cd05d-b9d0-40ef-bd35-fa622c1ab28a");

    static unsafe void* VSlot(IntPtr o, int slot) => (*(void***)o)[slot];
    static unsafe int VRelease(IntPtr o) => o == IntPtr.Zero ? 0 : ((delegate* unmanaged[Stdcall]<IntPtr, int>)VSlot(o, 2))(o);
    static unsafe int VCall0(IntPtr o, int slot) => ((delegate* unmanaged[Stdcall]<IntPtr, int>)VSlot(o, slot))(o);
    static unsafe int SetU32(IntPtr a, Guid k, uint v) => ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, int>)VSlot(a, 21))(a, &k, v);
    static unsafe int SetU64(IntPtr a, Guid k, ulong v) => ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong, int>)VSlot(a, 22))(a, &k, v);
    static unsafe int SetGuid(IntPtr a, Guid k, Guid v) => ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)VSlot(a, 24))(a, &k, &v);

    // Encodes `count` BGRA frames (top-down, w*h*4) to an MP4. null = ok, else the error.
    static unsafe string MfEncode(Func<int, byte[]> frame, int count, int w, int h, int fps, long bitrate, bool hevc, string outPath, Func<bool> cancel, Action<int> progress)
    {
        if (!OperatingSystem.IsWindows()) return "the Windows encoder is only available on Windows — choose ffmpeg in Preferences ▸ Recording";
        if ((w & 1) != 0 || (h & 1) != 0) return "the video size must be even";
        IntPtr attrs = IntPtr.Zero, writer = IntPtr.Zero, outT = IntPtr.Zero, inT = IntPtr.Zero;
        int co = CoInitializeEx(IntPtr.Zero, 0);   // MTA; S_FALSE / RPC_E_CHANGED_MODE are fine
        int hr = MFStartup(0x00020070, 0);
        if (hr < 0) { if (co >= 0) CoUninitialize(); return $"Media Foundation is not available (0x{hr:X8}; Windows N editions need the Media Feature Pack)"; }
        string Fail(string what, int code) => $"{what} failed (0x{code:X8}){(code == unchecked((int)0xC00D36B4) || code == unchecked((int)0xC00D5212) ? (hevc ? " — no HEVC encoder installed, use H.264" : " — unsupported video format / size") : "")}";
        try
        {
            if ((hr = MFCreateAttributes(out attrs, 2)) < 0) return Fail("MFCreateAttributes", hr);
            SetU32(attrs, MF_SINK_WRITER_DISABLE_THROTTLING, 1);
            SetGuid(attrs, MF_TRANSCODE_CONTAINERTYPE, MFTranscodeContainerType_MPEG4);
            try { if (System.IO.File.Exists(outPath)) System.IO.File.Delete(outPath); } catch { }
            if ((hr = MFCreateSinkWriterFromURL(outPath, IntPtr.Zero, attrs, out writer)) < 0) return Fail("creating the MP4 writer", hr);
            ulong size = ((ulong)(uint)w << 32) | (uint)h, rate = ((ulong)(uint)fps << 32) | 1u, par = (1ul << 32) | 1u;
            if ((hr = MFCreateMediaType(out outT)) < 0) return Fail("MFCreateMediaType", hr);
            SetGuid(outT, MF_MT_MAJOR_TYPE, MFMediaType_Video); SetGuid(outT, MF_MT_SUBTYPE, hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264);
            SetU32(outT, MF_MT_AVG_BITRATE, (uint)Math.Clamp(bitrate, 100_000, 400_000_000)); SetU32(outT, MF_MT_INTERLACE_MODE, 2);
            SetU64(outT, MF_MT_FRAME_SIZE, size); SetU64(outT, MF_MT_FRAME_RATE, rate); SetU64(outT, MF_MT_PIXEL_ASPECT_RATIO, par);
            if (!hevc) SetU32(outT, MF_MT_MPEG2_PROFILE, 100);   // H.264 High
            uint stream;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint*, int>)VSlot(writer, 3))(writer, outT, &stream);
            if (hr < 0 && !hevc)
            {
                SetU32(outT, MF_MT_MPEG2_PROFILE, 77);   // Main
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint*, int>)VSlot(writer, 3))(writer, outT, &stream);
            }
            if (hr < 0) return Fail("adding the video stream", hr);
            if ((hr = MFCreateMediaType(out inT)) < 0) return Fail("MFCreateMediaType", hr);
            SetGuid(inT, MF_MT_MAJOR_TYPE, MFMediaType_Video); SetGuid(inT, MF_MT_SUBTYPE, MFVideoFormat_RGB32); SetU32(inT, MF_MT_INTERLACE_MODE, 2);
            SetU64(inT, MF_MT_FRAME_SIZE, size); SetU64(inT, MF_MT_FRAME_RATE, rate); SetU64(inT, MF_MT_PIXEL_ASPECT_RATIO, par);
            SetU32(inT, MF_MT_DEFAULT_STRIDE, (uint)(w * 4));   // positive stride: top-down rows
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, int>)VSlot(writer, 4))(writer, stream, inT, IntPtr.Zero);
            if (hr < 0) return Fail("setting the input format", hr);
            if ((hr = VCall0(writer, 5)) < 0) return Fail("BeginWriting", hr);
            uint bytes = (uint)(w * h * 4);
            for (int i = 0; i < count; i++)
            {
                if (cancel()) return "cancelled";
                byte[] px = frame(i);
                if (px == null || px.Length < bytes) return $"frame {i} has the wrong size";
                IntPtr buf = IntPtr.Zero, sample = IntPtr.Zero;
                try
                {
                    if ((hr = MFCreateMemoryBuffer(bytes, out buf)) < 0) return Fail("MFCreateMemoryBuffer", hr);
                    byte* dst; uint max, cur;
                    if ((hr = ((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)VSlot(buf, 3))(buf, &dst, &max, &cur)) < 0) return Fail("locking a buffer", hr);
                    Marshal.Copy(px, 0, (IntPtr)dst, (int)bytes);
                    VCall0(buf, 4);   // Unlock
                    ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)VSlot(buf, 6))(buf, bytes);   // SetCurrentLength
                    if ((hr = MFCreateSample(out sample)) < 0) return Fail("MFCreateSample", hr);
                    ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)VSlot(sample, 42))(sample, buf);   // AddBuffer
                    long t0 = (long)Math.Round(i * 10_000_000.0 / fps), t1 = (long)Math.Round((i + 1) * 10_000_000.0 / fps);
                    ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)VSlot(sample, 36))(sample, t0);   // SetSampleTime
                    ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)VSlot(sample, 38))(sample, t1 - t0);   // SetSampleDuration
                    if ((hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)VSlot(writer, 6))(writer, stream, sample)) < 0) return Fail($"writing frame {i}", hr);
                }
                finally { VRelease(sample); VRelease(buf); }
                progress(i + 1);
            }
            if ((hr = VCall0(writer, 11)) < 0) return Fail("finishing the MP4", hr);   // Finalize
            return null;
        }
        catch (Exception e) { return e.Message; }
        finally
        {
            VRelease(inT); VRelease(outT); VRelease(writer); VRelease(attrs);
            MFShutdown();
            if (co >= 0) CoUninitialize();
        }
    }
}
