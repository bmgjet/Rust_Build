using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RustBuild;

// Bundle Explorer preview extras (Ferrite content):
//   • 3D preview: prefabs, models (.fbx) and source-file rows are built with the editor's own prefab builder
//     (FerriteRecursePrepared: real meshes, materials and textures) into a private world shown live in the preview
//     frame. Drag to turn, wheel to zoom.
//   • Video: VideoClip webm files play in the preview frame, decoded by ffmpeg (the one set in the Cinema export
//     settings, else ffmpeg on PATH) with the sound on the explorer's audio player; with no ffmpeg the webm opens in
//     the system's video player instead.
//   • String pool / script index: listed as text (id → path) in the scrolling text box.
public partial class Main
{
    SubViewportContainer _bx3dBox; SubViewport _bx3dVp; Node3D _bx3dRoot; Camera3D _bx3dCam;
    float _bx3dYaw = 35f, _bx3dPitch = -22f, _bx3dZoom = 1f, _bx3dRadius = 1f;
    Vector3 _bx3dCenter;
    Godot.Timer _bxPrevTick;

    void BxBuildPreviewExtras(Control frame)
    {
        _bx3dBox = new SubViewportContainer { Stretch = true, Visible = false, CustomMinimumSize = new Vector2(200, 200), TooltipText = "Drag to turn, mouse wheel to zoom", MouseFilter = Control.MouseFilterEnum.Stop };
        _bx3dVp = new SubViewport { OwnWorld3D = true, Msaa3D = Viewport.Msaa.Msaa2X, RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled, HandleInputLocally = false, Size = new Vector2I(512, 400) };
        var env = new WorldEnvironment
        {
            Environment = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color(0.07f, 0.08f, 0.1f),
                AmbientLightSource = Godot.Environment.AmbientSource.Color, AmbientLightColor = new Color(0.72f, 0.75f, 0.8f), AmbientLightEnergy = 0.8f,
                TonemapMode = Godot.Environment.ToneMapper.Filmic,
            }
        };
        _bx3dVp.AddChild(env);
        _bx3dVp.AddChild(new DirectionalLight3D { Name = "Sun", RotationDegrees = new Vector3(-55f, 30f, 0f), LightEnergy = 1.0f, ShadowEnabled = true });
        _bx3dVp.AddChild(new DirectionalLight3D { Name = "Fill", RotationDegrees = new Vector3(-20f, -140f, 0f), LightEnergy = 0.4f });
        _bx3dRoot = new Node3D { Name = "PreviewRoot" };
        _bx3dVp.AddChild(_bx3dRoot);
        _bx3dCam = new Camera3D { Current = true, Near = 0.02f, Far = 20000f, Fov = 40f };
        _bx3dVp.AddChild(_bx3dCam);
        _bx3dBox.AddChild(_bx3dVp);
        _bx3dBox.GuiInput += BxPreview3DInput;
        frame.AddChild(_bx3dBox);

        // textures of a previewed prefab decode on workers; the editor swaps them in from _Process, which does not run
        // before a map exists (start screen), so the preview drains them itself while it is showing
        _bxPrevTick = new Godot.Timer { WaitTime = 0.05, Autostart = true };
        _bxPrevTick.Timeout += () => { if (_bx3dBox.Visible && _cam == null && FerriteReady) DrainFerriteTexDecodes(8); };
        frame.AddChild(_bxPrevTick);
        _bxWin.VisibilityChanged += () => { if (!_bxWin.Visible) BxPreviewReset(); };
    }

    // Back to the picture preview: stop video, drop the 3D model.
    void BxPreviewReset()
    {
        BxVideoStop();
        if (_bx3dRoot != null)
        {
            foreach (var c in _bx3dRoot.GetChildren().ToList()) { _bx3dRoot.RemoveChild(c); c.QueueFree(); }
            _bx3dBox.Visible = false;
            _bx3dVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
        }
        if (_bxPrev != null) _bxPrev.Visible = true;
        _bxText?.RemoveThemeFontOverride("font");
        if (_bxPrev?.GetParent() is Control fr) fr.Visible = true;
        if (_bxPlay != null) { _bxPlay.Text = "Play Sound"; _bxPlay.Disabled = false; }
    }

    // ------------------------------------------------------------------ 3D preview
    // A cooked GameObject asset (Prefab, Model) built like a placed prefab. Returns false when nothing visible came out.
    bool BxPreviewFerriteNode(string path, PinnedBlob pin)
    {
        if (_bx3dRoot == null) return false;
        var root = new Node3D { Name = System.IO.Path.GetFileNameWithoutExtension(path) };
        int budget = MaxPrefabGameObjects;
        try { FerriteRecursePrepared(path, pin, root, true, ref budget); }
        catch (System.Exception ex) { GD.PrintErr($"[bx] preview '{path}': {ex.Message}"); }
        HideGizmoBits(root);
        if (!BxFrameBounds(root, out var lo, out var hi)) { root.Free(); return false; }
        foreach (var c in _bx3dRoot.GetChildren().ToList()) { _bx3dRoot.RemoveChild(c); c.QueueFree(); }
        _bx3dRoot.AddChild(root);
        _bx3dCenter = (lo + hi) * 0.5f;
        _bx3dRadius = Mathf.Max(0.05f, (hi - lo).Length() * 0.5f);
        _bx3dYaw = 35f; _bx3dPitch = -22f; _bx3dZoom = 1f;
        BxPlace3DCam();
        _bxPrev.Visible = false;
        _bx3dBox.Visible = true;
        _bx3dVp.RenderTargetUpdateMode = SubViewport.UpdateMode.WhenVisible;
        return true;
    }

    static bool BxFrameBounds(Node root, out Vector3 lo, out Vector3 hi)
    {
        var l = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue); var h = -l;
        bool any = false;
        void Walk(Node n, Transform3D xf)
        {
            if (IsGizmoNode(n)) return;
            var cxf = n is Node3D n3 ? xf * n3.Transform : xf;
            if (n is MeshInstance3D mi && mi.Mesh != null && mi.Visible && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly && mi.VisibilityRangeBegin <= 0f)
            {
                var b = mi.Mesh.GetAabb();
                for (int k = 0; k < 8; k++) { var p = cxf * b.GetEndpoint(k); l = l.Min(p); h = h.Max(p); }
                any = true;
            }
            foreach (var c in n.GetChildren()) Walk(c, cxf);
        }
        Walk(root, Transform3D.Identity);
        lo = l; hi = h;
        return any;
    }

    void BxPlace3DCam()
    {
        var basis = Basis.FromEuler(new Vector3(Mathf.DegToRad(_bx3dPitch), Mathf.DegToRad(_bx3dYaw), 0f));
        float dist = _bx3dRadius / Mathf.Sin(Mathf.DegToRad(_bx3dCam.Fov * 0.5f)) * 1.05f * _bx3dZoom;
        _bx3dCam.GlobalTransform = new Transform3D(basis, _bx3dCenter + basis.Z * dist);
        _bx3dCam.Near = Mathf.Max(0.01f, dist * 0.002f);
    }

    void BxPreview3DInput(InputEvent ev)
    {
        if (ev is InputEventMouseMotion mm && (mm.ButtonMask & MouseButtonMask.Left) != 0)
        {
            _bx3dYaw -= mm.Relative.X * 0.4f;
            _bx3dPitch = Mathf.Clamp(_bx3dPitch - mm.Relative.Y * 0.4f, -89f, 89f);
            BxPlace3DCam();
            _bx3dBox.AcceptEvent();
        }
        else if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown)
        {
            _bx3dZoom = Mathf.Clamp(_bx3dZoom * (mb.ButtonIndex == MouseButton.WheelUp ? 0.9f : 1.1f), 0.05f, 20f);
            BxPlace3DCam();
            _bx3dBox.AcceptEvent();
        }
    }

    // A source-file row (several entries, e.g. an .fbx: Model + meshes): preview its Model, else its prefab.
    unsafe void BxPreviewFerriteGroup(BxItem m)
    {
        var f = m.F;
        int pick = -1;
        for (int j = m.Offset; j < m.ClassId && j < f.Order.Length; j++)
        {
            var k = BxFKindOf(f, f.Order[j]);
            if (k == CookedKind.Model || k == CookedKind.Prefab) { pick = f.Order[j]; break; }
        }
        if (pick < 0) return;
        byte[] blob = _ferrite.ReadBlob(f.Pack, pick);
        if (blob == null) return;
        using var pin = _ferrite.Pin(blob);
        BxPreviewFerriteNode(BxFPathOf(f, pick), pin);
    }

    // ------------------------------------------------------------------ video
    string _bxFfmpeg; bool _bxFfmpegLooked;   // looked up once
    string BxFfmpeg()
    {
        if (!string.IsNullOrEmpty(_ffmpegPath) && System.IO.File.Exists(_ffmpegPath)) return _ffmpegPath;   // CinemaEncode.cs setting
        if (_bxFfmpegLooked) return _bxFfmpeg;
        _bxFfmpegLooked = true;
        string exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        foreach (var d in (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator))
        {
            try { var p = System.IO.Path.Combine(d.Trim('"'), exe); if (System.IO.File.Exists(p)) return _bxFfmpeg = p; } catch { }
        }
        return null;
    }

    // Playback: ffmpeg decodes the video to raw RGBA frames (fixed 960×540, letterboxed, 30 fps) on a worker; the
    // frames are shown in the picture preview at the audio clock (or a stopwatch when there is no sound). The sound
    // track is pulled out once to a cached .ogg and played on the explorer's audio player. Godot's own video player
    // only takes Ogg Theora, and Theora re-encodes are unreliable, so this avoids re-encoding the picture at all.
    const int BxVidW = 960, BxVidH = 540, BxVidFps = 30;
    sealed class BxVidJob
    {
        public System.Diagnostics.Process Proc; public volatile bool Stop; public volatile bool Ended;
        public System.Collections.Concurrent.BlockingCollection<byte[]> Frames = new(24);
        public System.Diagnostics.Stopwatch Clock = new(); public int Shown = -1; public bool HasAudio;
        public ImageTexture Tex; public string Name;
    }
    BxVidJob _bxVid;
    Godot.Timer _bxVidTick;

    unsafe void BxPlayVideoFerrite(BxItem m)
    {
        if (_bxVid != null) { BxVideoStop(); return; }
        string ff = null;
        byte[] blob = _ferrite?.ReadBlob(m.F.Pack, m.Entry);
        if (blob == null) return;
        byte[] data; string orig;
        using (var pin = _ferrite.Pin(blob)) if (!BxFVideo(pin, out data, out _, out orig)) { BxProgress("This video cannot be read."); return; }
        string ext = BxVideoExt(data, orig);
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "RustBuild", "bxvideo");
        System.IO.Directory.CreateDirectory(dir);
        string key = BxSafe(BxFIdOf(m.F, m.Entry).ToString().Replace(':', '_'));
        string src = System.IO.Path.Combine(dir, key + ext), ogg = System.IO.Path.Combine(dir, key + ".audio.ogg"), noAudio = ogg + ".none";
        if (!System.IO.File.Exists(src)) System.IO.File.WriteAllBytes(src, data);
        ff = BxFfmpeg();
        if (ff == null)
        {
            OS.ShellOpen(src);
            BxProgress("Opened the video in your video player. To play videos here, set ffmpeg in the Cinema export settings or put it on PATH.");
            return;
        }
        var job = new BxVidJob { Name = System.IO.Path.GetFileName(m.Path) };
        _bxVid = job;
        _bxPlay.Text = "Stop Video";
        BxProgress("Starting the video…");
        System.Threading.Tasks.Task.Run(() =>
        {
            // sound track (once per video): copy-free re-encode to Vorbis, which AudioStreamOggVorbis reads
            if (!System.IO.File.Exists(ogg) && !System.IO.File.Exists(noAudio))
            {
                int rc = BxRunFfmpeg(ff, new[] { "-y", "-loglevel", "error", "-i", src, "-vn", "-c:a", "libvorbis", "-q:a", "4", ogg + ".part.ogg" }, out _);
                if (rc == 0 && System.IO.File.Exists(ogg + ".part.ogg") && new System.IO.FileInfo(ogg + ".part.ogg").Length > 0) System.IO.File.Move(ogg + ".part.ogg", ogg, true);
                else { try { System.IO.File.Delete(ogg + ".part.ogg"); System.IO.File.WriteAllText(noAudio, ""); } catch { } }
            }
            if (job.Stop) return;
            var psi = new System.Diagnostics.ProcessStartInfo(ff) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = false };
            foreach (var a in new[] { "-loglevel", "quiet", "-i", src, "-an",
                "-vf", $"fps={BxVidFps},scale={BxVidW}:{BxVidH}:force_original_aspect_ratio=decrease,pad={BxVidW}:{BxVidH}:(ow-iw)/2:(oh-ih)/2", "-f", "rawvideo", "-pix_fmt", "rgba", "-" })
                psi.ArgumentList.Add(a);
            try { job.Proc = System.Diagnostics.Process.Start(psi); }
            catch (System.Exception ex) { GD.PrintErr($"[bx] ffmpeg: {ex.Message}"); job.Ended = true; return; }
            Callable.From(() => BxVideoBegin(job, System.IO.File.Exists(ogg) ? ogg : null)).CallDeferred();
            var stdout = job.Proc.StandardOutput.BaseStream;
            int size = BxVidW * BxVidH * 4;
            try
            {
                while (!job.Stop)
                {
                    var buf = new byte[size];
                    int got = 0;
                    while (got < size) { int r = stdout.Read(buf, got, size - got); if (r <= 0) break; got += r; }
                    if (got < size) break;
                    job.Frames.Add(buf);
                }
            }
            catch (System.Exception) { }
            job.Ended = true;
            try { if (!job.Proc.HasExited) job.Proc.Kill(); } catch { }
        });
    }

    static int BxRunFfmpeg(string ff, string[] args, out string err)
    {
        err = "";
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(ff) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi);
            err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (System.Exception ex) { err = ex.Message; return -1; }
    }

    void BxVideoBegin(BxVidJob job, string ogg)
    {
        if (_bxVid != job || job.Stop) return;
        BxPreviewResetVisualsOnly();
        _bxPrev.Visible = true;
        job.Tex = ImageTexture.CreateFromImage(Image.CreateEmpty(BxVidW, BxVidH, false, Image.Format.Rgba8));
        _bxPrev.Texture = job.Tex;
        if (ogg != null)
        {
            var st = AudioStreamOggVorbis.LoadFromFile(ogg);
            if (st != null) { _bxAudio.Stream = st; _bxAudio.Play(); job.HasAudio = true; }
        }
        job.Clock.Start();
        if (_bxVidTick == null)
        {
            _bxVidTick = new Godot.Timer { WaitTime = 1.0 / 60.0 };
            _bxVidTick.Timeout += BxVideoTick;
            _bxWin.AddChild(_bxVidTick);
        }
        _bxVidTick.Start();
        BxProgress($"Playing {job.Name}.");
    }

    void BxVideoTick()
    {
        var job = _bxVid;
        if (job == null || job.Tex == null) { _bxVidTick?.Stop(); return; }
        double t = job.HasAudio && _bxAudio.Playing ? _bxAudio.GetPlaybackPosition() + AudioServer.GetTimeSinceLastMix() : job.Clock.Elapsed.TotalSeconds;
        int want = (int)(t * BxVidFps);
        byte[] frame = null;
        while (job.Shown < want && job.Frames.TryTake(out var f)) { frame = f; job.Shown++; }
        if (frame != null) job.Tex.Update(Image.CreateFromData(BxVidW, BxVidH, false, Image.Format.Rgba8, frame));
        if (job.Ended && job.Frames.Count == 0 && (!job.HasAudio || !_bxAudio.Playing))
        {
            _bxVid = null; _bxVidTick.Stop();
            if (_bxPlay != null) _bxPlay.Text = "Play Video";
            BxProgress($"Finished {job.Name}.");
        }
    }

    void BxVideoStop()
    {
        var job = _bxVid;
        _bxVid = null;
        _bxVidTick?.Stop();
        if (job == null) return;
        BxProgress("Stopped.");
        job.Stop = true;
        try { if (job.Proc != null && !job.Proc.HasExited) job.Proc.Kill(); } catch { }
        while (job.Frames.TryTake(out _)) { }
        if (job.HasAudio) _bxAudio.Stop();
        if (_bxPlay != null) _bxPlay.Text = "Play Video";
    }

    void BxPreviewResetVisualsOnly()
    {
        if (_bx3dRoot == null) return;
        foreach (var c in _bx3dRoot.GetChildren().ToList()) { _bx3dRoot.RemoveChild(c); c.QueueFree(); }
        _bx3dBox.Visible = false;
        _bx3dVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
    }

    // ------------------------------------------------------------------ engine tables as text
    SystemFont _bxMono;
    // Columns line up only in a fixed-width font; the table views switch the text box to one (reset on the next selection).
    void BxTextMono()
    {
        _bxMono ??= new SystemFont { FontNames = new[] { "Consolas", "Cascadia Mono", "DejaVu Sans Mono", "Menlo", "Courier New", "monospace" } };
        _bxText.AddThemeFontOverride("font", _bxMono);
        if (_bxPrev.GetParent() is Control fr) fr.Visible = false;   // nothing to picture: give the list the room
    }

    static unsafe string BxStringPoolText(PinnedBlob pin, out int count)
    {
        count = 0;
        if (!StringPoolView.TryOpen(pin.Pointer, pin.Length, out var sp)) return null;
        count = sp.Count;
        var rows = new List<(uint id, string s)>(sp.Count);
        for (int i = 0; i < sp.Count; i++) rows.Add((sp.IdAt(i), Encoding.UTF8.GetString(sp.StringAt(i))));
        rows.Sort((a, b) => string.CompareOrdinal(a.s, b.s));
        var sb = new StringBuilder(rows.Count * 72);
        sb.Append("id".PadRight(12)).Append("string  (").Append(rows.Count.ToString("N0")).Append(" entries, ").Append(sp.PrefabCount.ToString("N0")).Append(" prefabs)\n");
        foreach (var (id, s) in rows) sb.Append(id.ToString().PadRight(12)).Append(s).Append('\n');
        return sb.ToString();
    }

    static unsafe string BxScriptIndexText(PinnedBlob pin, out int count)
    {
        count = 0;
        if (!ScriptIndexView.TryOpen(pin.Pointer, pin.Length, out var si)) return null;
        count = si.Count;
        var sb = new StringBuilder(si.Count * 90);
        sb.Append("guid".PadRight(34)).Append("order".PadRight(8)).Append("script\n");
        for (int i = 0; i < si.Count; i++)
            sb.Append(si.GuidAt(i).ToString().PadRight(34)).Append(si.ExecutionOrderAt(i).ToString().PadRight(8)).Append(Encoding.UTF8.GetString(si.PathAt(i))).Append('\n');
        return sb.ToString();
    }
}
