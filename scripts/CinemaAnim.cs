using Godot;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// Cinematic Mode ▸ Video ▸ Output: MP4, animated GIF or animated WebP (AnimEncode.cs). GIF / WebP are scaled to their
// own width from the recorded frames (the recording keeps the Resolution for clean edges) and play at the Frame rate.
// Estimate size renders sample frame pairs along the camera path at the output size (a viewport of its own, like the
// recording) and encodes them with the chosen settings: the first frame and the average change per frame give the size
// of the whole animation, so the speed, frame rate, width and compression can be set to fit before recording.
public partial class Main
{
    int _animGifLossy = 40, _animFmt, _animW = 640, _animColors = 256, _animDither = 1, _animLossy = 4, _animQ = 70, _animWebpMode, _animKey = 60; bool _animLoop = true;
    Label _cinAnimEst; bool _cinAnimEstBusy;
    static readonly string[] AnimFmtNames = { "MP4 video", "Animated GIF", "Animated WebP" };

    void CinemaAnimLoadPrefs(ConfigFile cf)
    {
        int I(string k, int d) => (int)(long)cf.GetValue("cinema", k, (long)d);
        _animFmt = Math.Clamp(I("animFormat", _animFmt), 0, 2); _animW = Math.Clamp(I("animWidth", _animW), 64, 3840); _animColors = Math.Clamp(I("gifColours", _animColors), 4, 256);
        _animDither = Math.Clamp(I("gifDither", _animDither), 0, 2); _animLossy = Math.Clamp(I("animLossy", _animLossy), 0, 48); _animQ = Math.Clamp(I("webpQuality", _animQ), 5, 100);
        _animGifLossy = Math.Clamp(I("gifLossy", _animGifLossy), 0, 120);
        _animWebpMode = Math.Clamp(I("webpMode", _animWebpMode), 0, 2); _animKey = Math.Clamp(I("webpKeyEvery", _animKey), 0, 600); _animLoop = (bool)cf.GetValue("cinema", "animLoop", _animLoop);
    }
    void CinemaAnimSavePrefs(ConfigFile cf)
    {
        cf.SetValue("cinema", "animFormat", (long)_animFmt); cf.SetValue("cinema", "animWidth", (long)_animW); cf.SetValue("cinema", "gifColours", (long)_animColors);
        cf.SetValue("cinema", "gifDither", (long)_animDither); cf.SetValue("cinema", "animLossy", (long)_animLossy); cf.SetValue("cinema", "webpQuality", (long)_animQ);
        cf.SetValue("cinema", "gifLossy", (long)_animGifLossy);
        cf.SetValue("cinema", "webpMode", (long)_animWebpMode); cf.SetValue("cinema", "webpKeyEvery", (long)_animKey); cf.SetValue("cinema", "animLoop", _animLoop);
    }

    (int w, int h) AnimSize(int srcW, int srcH) { int w = Math.Max(16, Math.Min(_animW, srcW)) & ~1; return (w, Math.Max(16, (int)Math.Round(w * (double)srcH / Math.Max(1, srcW))) & ~1); }

    void BuildCinOutputRow(VBoxContainer v)
    {
        CHead(v, "Output");
        COpt(v, "Save as", AnimFmtNames, () => _animFmt, ix => { _animFmt = ix; SavePrefs(); CinUiRefresh(); },
            "MP4 for video sites; GIF or WebP for a web page or chat (they play by themselves, no player). WebP is much smaller than GIF at the same quality and plays in every current browser.");
    }

    void BuildCinAnimSection(VBoxContainer v)
    {
        CHead(v, "GIF / WebP");
        CSlider(v, "Width", 160, 1920, 16, () => _animW, x => { _animW = (int)x; SavePrefs(); }, x => $"{(int)x} px", "The animation is scaled to this width (height from the Resolution's shape). Width matters most for the file size.");
        CSlider(v, "Lossy (motion)", 0, 32, 1, () => _animLossy, x => { _animLossy = (int)x; SavePrefs(); }, x => x == 0 ? "off" : $"{(int)x}",
            "Changes smaller than this count as no change, so only what really moves is stored again. Higher = smaller, but slow fades and slight camera drift can smear.");
        CCheck(v, "Loop forever", () => _animLoop, on => { _animLoop = on; SavePrefs(); });
        CSlider(v, "GIF colours", 16, 256, 8, () => _animColors, x => { _animColors = (int)x; SavePrefs(); }, x => $"{(int)x}", "Colours per frame (a palette of its own each frame). Fewer = smaller and more banding.");
        COpt(v, "GIF dither", new[] { "None (smallest, banding)", "Ordered (steady, packs well)", "Floyd–Steinberg (smoothest, biggest)" }, () => _animDither, ix => { _animDither = ix; SavePrefs(); },
            "Ordered dither stays still from frame to frame, so the unchanged parts stay transparent and the file stays small.");
        CSlider(v, "GIF lossy", 0, 120, 5, () => _animGifLossy, x => { _animGifLossy = (int)x; SavePrefs(); }, x => x == 0 ? "off" : $"{(int)x}",
            "Lossy LZW (as gifsicle --lossy): neighbouring pixels may take a slightly different palette colour so the compression finds longer runs. 30–60 is usually invisible and saves a third or more.");
        CSlider(v, "WebP quality", 5, 100, 1, () => _animQ, x => { _animQ = (int)x; SavePrefs(); }, x => $"{(int)x}", "Lossy WebP quality. 60–80 looks good for camera flights.");
        COpt(v, "WebP mode", new[] { "Lossy", "Lossless", "Smallest of both per frame (slow)" }, () => _animWebpMode, ix => { _animWebpMode = ix; SavePrefs(); },
            "Smallest of both is img2webp's -mixed: each frame is encoded both ways and the smaller one kept.");
        CSlider(v, "WebP key frame", 0, 300, 5, () => _animKey, x => { _animKey = (int)x; SavePrefs(); }, x => x == 0 ? "first only" : $"every {(int)x}",
            "A whole frame now and then, so the small errors of the changed-area frames don't build up. Fewer key frames = smaller.");
        var hb = new HBoxContainer();
        hb.AddChild(CBtn("Estimate size", () => _ = CinAnimEstimate(), "Renders a few frame pairs along the camera path at the output size and encodes them with these settings."));
        _cinAnimEst = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(300, 0), Text = "Set the camera path, then Estimate size." };
        hb.AddChild(_cinAnimEst);
        v.AddChild(hb);
    }

    static byte[] RgbOf(Image img, int w, int h)
    {
        if (img.IsCompressed()) img.Decompress();
        if (img.GetWidth() != w || img.GetHeight() != h) img.Resize(w, h, Image.Interpolation.Lanczos);
        img.Convert(Image.Format.Rgb8);
        return img.GetData();
    }

    /// <summary>Size of the GIF / WebP for the current path and settings, from rendered sample frame pairs.</summary>
    public async Task<string> CinAnimEstimate()
    {
        if (_cinAnimEstBusy || _cinPlaying) return "busy";
        var p = CinCurPath;
        if (p == null || p.Nodes.Count == 0) { if (_cinAnimEst != null) _cinAnimEst.Text = "Add camera nodes first."; return "no nodes"; }
        int fmt = _animFmt == 0 ? 2 : _animFmt;
        _cinAnimEstBusy = true;
        try
        {
            var tl = new CinTimeline(p);
            int fps = Math.Clamp(_vidFps, 1, 240), frames = Math.Max(1, (int)Math.Ceiling(tl.Total * fps) + 1);
            var (aw, ah) = AnimSize(Math.Max(16, _vidW), Math.Max(16, _vidH));
            if (_cinAnimEst != null) _cinAnimEst.Text = "Rendering sample frames…";
            var main = GetViewport();
            var sv = new SubViewport { Size = new Vector2I(aw * 2, ah * 2), RenderTargetUpdateMode = SubViewport.UpdateMode.Always, World3D = main.World3D, Msaa3D = main.Msaa3D, UseDebanding = true, HandleInputLocally = false, GuiDisableInput = true };
            var cam = new Camera3D { Near = _cam.Near, Far = _cam.Far, Fov = _cam.Fov, CullMask = _cam.CullMask & ~GizmoLayer & ~CinVizLayer };
            sv.AddChild(cam); AddChild(sv); cam.Current = true;
            const int K = 5;
            var pairs = new (byte[] a, byte[] b)[K];
            try
            {
                for (int k = 0; k < K; k++)
                {
                    float t0 = tl.Total * (k + 0.5f) / K;
                    byte[] Grab() => RgbOf(sv.GetTexture().GetImage(), aw, ah);
                    async Task At(float t) { tl.Eval(t, out var pos, out var basis, out float fov); cam.GlobalTransform = new Transform3D(basis, pos); cam.Fov = fov; for (int f = 0; f < 4; f++) await ToSignal(GetTree(), "process_frame"); await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw); }
                    await At(t0); var a = Grab();
                    await At(Math.Min(tl.Total, t0 + 1f / fps)); var b = Grab();
                    pairs[k] = (a, b);
                }
            }
            finally { sv.QueueFree(); _cam.Current = true; }
            if (_cinAnimEst != null) _cinAnimEst.Text = "Encoding sample frames…";
            var (key, delta) = await Task.Run(() =>
            {
                long ks = 0, ds = 0;
                foreach (var (a, b) in pairs)
                {
                    if (fmt == 1)
                    {
                        using var ms = new System.IO.MemoryStream();
                        var g = new AnimEncode.Gif(ms, aw, ah, _animLoop) { Colors = _animColors, Dither = _animDither, Threshold = _animLossy, Lossy = _animGifLossy };
                        long h0 = ms.Position; g.Add(a, 1.0 / fps); long h1 = ms.Position; g.Add(b, 1.0 / fps);
                        ks += h1 - h0; ds += ms.Position - h1;
                    }
                    else
                    {
                        var wa = WebpOf(aw, ah);
                        var fa = wa.Prepare(a, 1.0 / fps); wa.AddEncoded(fa, wa.Encode(fa.w, fa.h, fa.rgba, fa.key)); long h1 = wa.Bytes;
                        var fb = wa.Prepare(b, 1.0 / fps); wa.AddEncoded(fb, wa.Encode(fb.w, fb.h, fb.rgba, fb.key));
                        ks += h1; ds += wa.Bytes - h1;
                    }
                }
                return (ks / (double)K, ds / (double)K);
            });
            int keys = fmt == 2 && _animKey > 0 ? (frames + _animKey - 1) / _animKey : 1;
            double total = keys * key + (frames - keys) * delta + 1024;
            string Mb(double b) => b >= 1048576 ? $"{b / 1048576:0.0} MB" : $"{b / 1024:0} KB";
            // what would fit 5 MB: fewer frames per second (the change per frame grows about with the time step)
            double per = delta * fps;   // change bytes per second of video
            string hint = total > 5 * 1048576 && per > 0 ? $" To stay under 5 MB: about {Math.Max(1, (5 * 1048576 - keys * key) / Math.Max(1, per * 0.85) ):0.0} s at this speed, or a smaller width / fewer fps." : "";
            string r = $"About {Mb(total)} as {(fmt == 1 ? "GIF" : "WebP")}: {frames} frames ({tl.Total:0.0} s at {fps} fps), {aw}×{ah}; first frame {Mb(key)}, each next one about {Mb(delta)}.{hint}";
            if (_cinAnimEst != null) _cinAnimEst.Text = r;
            return r;
        }
        catch (Exception e) { if (_cinAnimEst != null) _cinAnimEst.Text = "Estimate failed: " + e.Message; return "FAIL " + e.Message; }
        finally { _cinAnimEstBusy = false; }
    }

    AnimEncode.WebpAnim WebpOf(int w, int h) => new(w, h, _animLoop) { Quality = _animQ / 100f, Mode = _animWebpMode, Threshold = _animLossy, KeyEvery = _animKey };

    /// <summary>Encodes a recording's frames to an animated GIF or WebP (by the file's extension).</summary>
    async Task<string> RecEncodeAnim(RecSession s, string outPath)
    {
        if (_encBusy) { Notify("Another video is being encoded; try again when it is done.", LogWarn); return "busy"; }
        int frames = RecCountFrames(s);
        if (frames == 0) { Notify("This recording has no frames on disk.", LogError); return "no frames"; }
        bool gif = outPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
        _encBusy = true; _encSession = s; _encProgress = 0f; _encStatus = gif ? "Writing GIF…" : "Writing WebP…";
        EncPanel(true);
        s.State = "encoding"; s.Error = ""; s.LastOut = outPath; RecSaveSession(s);
        CinUiRefresh();
        var (aw, ah) = AnimSize(s.W, s.H);
        string fdir = System.IO.Path.Combine(s.Dir, "frames"), tmp = System.IO.Path.Combine(s.Dir, gif ? "encode_tmp.gif" : "encode_tmp.webp");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string err = null;
        try
        {
            err = await Task.Run(() =>
            {
                byte[] Frame(int i) { using var img = Image.LoadFromFile(System.IO.Path.Combine(fdir, $"f_{i:D6}.{s.Ext}")); if (img == null || img.IsEmpty()) throw new Exception($"cannot read frame {i}"); return RgbOf(img, aw, ah); }
                double dt = 1.0 / Math.Max(1, s.Fps);
                if (gif)
                {
                    using var fs = System.IO.File.Create(tmp);
                    var g = new AnimEncode.Gif(fs, aw, ah, _animLoop) { Colors = _animColors, Dither = _animDither, Threshold = _animLossy, Lossy = _animGifLossy };
                    for (int i = 0; i < frames; i++) { if (_encCancel) return "cancelled"; g.Add(Frame(i), dt); _encProgress = (i + 1) / (float)frames; }
                    g.Finish();
                    return null;
                }
                var wa = WebpOf(aw, ah);
                const int Batch = 24;
                for (int i0 = 0; i0 < frames; i0 += Batch)
                {
                    if (_encCancel) return "cancelled";
                    int n = Math.Min(Batch, frames - i0);
                    var prep = new (int x, int y, int w, int h, int ms, bool blend, byte[] rgba, bool key)[n];
                    for (int j = 0; j < n; j++) prep[j] = wa.Prepare(Frame(i0 + j), dt);
                    var enc = new byte[n][];
                    Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, System.Environment.ProcessorCount - 1) }, j => enc[j] = wa.Encode(prep[j].w, prep[j].h, prep[j].rgba, prep[j].key));
                    for (int j = 0; j < n; j++) wa.AddEncoded(prep[j], enc[j]);
                    _encProgress = (i0 + n) / (float)frames;
                }
                System.IO.File.WriteAllBytes(tmp, wa.Build());
                return null;
            });
            if (err == null)
            {
                var dir = System.IO.Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                System.IO.File.Copy(tmp, outPath, true);
            }
        }
        catch (Exception e) { err = e.Message; }
        _encBusy = false; _encSession = null;
        EncPanel(false);
        try { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); } catch { }
        if (err == "cancelled") { s.State = "recorded"; RecSaveSession(s); _encStatus = "Cancelled"; Notify("Cancelled. The frames are kept: Cinematic Mode ▸ Video ▸ Recordings."); CinUiRefresh(); return _cinLastEnc = "cancelled"; }
        if (err == null)
        {
            long size = new System.IO.FileInfo(outPath).Length;
            try { System.IO.Directory.Delete(s.Dir, true); } catch (Exception e) { GD.PrintErr("[cinema] cleanup: " + e.Message); }
            _encStatus = $"Saved {System.IO.Path.GetFileName(outPath)}";
            GD.Print($"[cinema] {(gif ? "GIF" : "WebP")} {frames} frames {aw}x{ah} in {sw.Elapsed.TotalSeconds:F1} s → {outPath} ({size / 1024} KB)");
            Notify($"Saved {outPath} ({size / (1024f * 1024f):F1} MB).");
            CinUiRefresh();
            return _cinLastEnc = $"ok {outPath} frames={frames} size={size}";
        }
        s.State = "failed"; s.Error = err; RecSaveSession(s);
        _encStatus = "Failed";
        Notify($"Saving the animation failed: {err}. The frames are kept (Recordings ▸ Encode / Retry).", LogError);
        CinUiRefresh();
        return _cinLastEnc = "FAIL " + err;
    }
}
