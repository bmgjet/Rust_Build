using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Demo ▸ Save as MP4: the In–Out range rendered through the cinematic recorder (CinemaPlay.cs): video-sized SubViewport
// sharing the world, fixed timestep, max graphics, frames to recordings/<id> with session.cfg first (so an interrupted
// recording / failed encode shows up in Cinematic Mode ▸ Video ▸ Recordings for Encode / Retry), then CinemaEncode's
// MP4 encoder. The demo time of every video frame is worked out before recording (playback speed, slow motion of the
// bullet camera), the camera and overlays are the ones on screen.
public partial class Main
{
    bool _demRecActive; List<double> _demRecTimes; int _demRecFps; double _demRecMs0; bool _demRecPlaying0; double _demRecPrevMs;
    PanelContainer _demExpWin; Label _demExpInfo; FileDialog _demExpDlg; float _demRecSpeed = 1f;

    void DemShowExport()
    {
        if (_dem == null) return;
        if (_demExpWin == null)
        {
            var vs = GetViewport().GetVisibleRect().Size;
            _demExpWin = new PanelContainer { Name = "DemoExportWindow", Position = new Vector2(Mathf.Max(8, vs.X * 0.5f - 210), 120), Visible = false };
            var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
            _demExpWin.AddChild(vb);
            MakeFloating(_demExpWin, "Save Demo as MP4", 420, 0);
            var rh = new HBoxContainer(); rh.AddChild(new Label { Text = "Video size", CustomMinimumSize = new Vector2(110, 0) });
            var res = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None };
            foreach (var r in CinResolutions) res.AddItem(r.name);
            res.ItemSelected += ix => { _vidW = CinResolutions[ix].w; _vidH = CinResolutions[ix].h; SavePrefs(); DemExpRefresh(); };
            rh.AddChild(res); vb.AddChild(rh);
            var fh = new HBoxContainer(); fh.AddChild(new Label { Text = "Frame rate", CustomMinimumSize = new Vector2(110, 0) });
            var fps = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None };
            foreach (var f in CinFpsList) fps.AddItem($"{f} fps");
            fps.ItemSelected += ix => { _vidFps = CinFpsList[ix]; SavePrefs(); DemExpRefresh(); };
            fh.AddChild(fps); vb.AddChild(fh);
            var sh = new HBoxContainer(); sh.AddChild(new Label { Text = "Speed", CustomMinimumSize = new Vector2(110, 0) });
            var sp = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None };
            float[] speeds = { 0.25f, 0.5f, 1f, 2f, 4f, 8f };
            foreach (var x in speeds) sp.AddItem($"{x:0.##}×");
            sp.ItemSelected += ix => { _demRecSpeed = speeds[ix]; DemExpRefresh(); };
            sh.AddChild(sp); vb.AddChild(sh);
            _demExpWin.VisibilityChanged += () =>
            {
                if (!_demExpWin.Visible) return;
                res.Select(Math.Max(0, Array.FindIndex(CinResolutions, r => r.w == _vidW && r.h == _vidH)));
                fps.Select(Math.Max(0, Array.IndexOf(CinFpsList, _vidFps)));
                _demRecSpeed = _dem != null && _dem.Speed > 0 ? _dem.Speed : 1f;
                int si = Array.IndexOf(speeds, _demRecSpeed); if (si < 0) { _demRecSpeed = 1f; si = 2; }
                sp.Select(si);
                DemExpRefresh();
            };
            _demExpInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) };
            vb.AddChild(_demExpInfo);
            var bh = new HBoxContainer();
            var go = new Button { Text = "●  Record and save…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 32), FocusMode = Control.FocusModeEnum.None };
            go.AddThemeColorOverride("font_color", new Color(1f, 0.55f, 0.5f));
            go.Pressed += DemAskSaveMp4;
            var cancel = new Button { Text = "Cancel", FocusMode = Control.FocusModeEnum.None };
            cancel.Pressed += () => _demExpWin.Visible = false;
            bh.AddChild(go); bh.AddChild(cancel);
            vb.AddChild(bh);
        }
        _demExpWin.Visible = true; _demExpWin.MoveToFront();
    }

    void DemExpRefresh()
    {
        if (_demExpInfo == null || _dem == null) return;
        var times = DemRecTimeline(_dem, Math.Clamp(_vidFps, 1, 240), _demRecSpeed);
        var s = _dem;
        _demExpInfo.Text = $"Range {DemTime(s.In)} – {DemTime(s.Out)} ({(s.Out - s.In) / 1000.0:F1} s of the demo; set it with In / Out on the timeline).\n"
            + $"Camera: {DemCamNames[s.Cam]}{(s.Watch >= 0 ? $" on {s.D.Players[s.Watch].Name}" : "")}; overlays as shown now.\n"
            + $"Video: {times.Count} frames = {times.Count / (float)Math.Max(1, _vidFps):F1} s at {_vidW}×{_vidH}. Encoder, quality and frame format: Cinematic Mode ▸ Video / Preferences ▸ Recording.";
    }

    void DemAskSaveMp4()
    {
        if (_dem == null) return;
        if (_demExpDlg == null)
        {
            _demExpDlg = new FileDialog { ModeOverridesTitle = false, Title = "Save Demo Video (.mp4)", Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Filters = new[] { "*.mp4 ; MP4 video" }, OkButtonText = "Record" };
            _demExpDlg.FileSelected += p => { if (_demExpWin != null) _demExpWin.Visible = false; DemRecord(p, _vidFps, _vidW, _vidH, _demRecSpeed); };
            AddChild(_demExpDlg);
        }
        string dir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) dir = UserDataDir;
        _demExpDlg.CurrentDir = dir;
        string name = string.Concat(System.IO.Path.GetFileNameWithoutExtension(_dem.Path).Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));
        string who = _dem.Watch >= 0 ? "_" + string.Concat(_dem.D.Players[_dem.Watch].Name.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_')) : "";
        _demExpDlg.CurrentFile = $"{name}{who}_{DemTime(_dem.In).Replace(':', '-').Replace('.', '-')}.mp4";
        _demExpDlg.PopupCentered(new Vector2I(900, 600));
    }

    // demo ms of every video frame: the range at the chosen speed, slowed while the bullet camera follows a bullet
    List<double> DemRecTimeline(DemSession s, int fps, float speed)
    {
        var l = new List<double>();
        double t = s.In, step = 1000.0 / fps * Math.Max(0.05f, speed);
        int cap = fps * 3600 + 1;
        while (t <= s.Out + 1e-6 && l.Count < cap)
        {
            l.Add(t);
            float f = s.Cam == DemCamBullet && s.SlowMo ? DemSlowAt((int)t) : 1f;
            t += step * f;
        }
        if (l.Count == 0) l.Add(s.In);
        return l;
    }

    public string DemRecord(string outPath, int fps, int w, int h, float speed)
    {
        var s = _dem;
        if (s == null) return "no demo";
        if (_cinPlaying || _encBusy) { Notify("A recording or encode is already running.", LogWarn); return "busy"; }
        if (_playMode) { Notify("Leave play mode first.", LogWarn); return "busy"; }
        w = Math.Max(16, w & ~1); h = Math.Max(16, h & ~1); fps = Math.Clamp(fps, 1, 240);
        var times = DemRecTimeline(s, fps, speed);
        if (times.Count > fps * 3600) { Notify("That is more than an hour of video; shorten the range or raise the speed.", LogWarn); return "too long"; }
        string id = $"rec_{DateTime.Now:yyyyMMdd_HHmmss}_{Random.Shared.Next(1000, 9999)}";
        string dir = System.IO.Path.Combine(RecRoot, id);
        try { System.IO.Directory.CreateDirectory(System.IO.Path.Combine(dir, "frames")); }
        catch (Exception e) { Notify("Cannot create the recording folder: " + e.Message, LogError); return "no folder"; }
        _recSession = new RecSession
        {
            Dir = dir, Id = id, Map = string.IsNullOrEmpty(MapFile) ? "demo" : System.IO.Path.GetFileNameWithoutExtension(MapFile),
            PathName = "Demo " + System.IO.Path.GetFileNameWithoutExtension(s.Path), Fps = fps, W = w, H = h, Expected = times.Count,
            Ext = _vidFrameFmt == 1 ? "jpg" : "png", State = "recording", Created = DateTime.Now,
        };
        RecSaveSession(_recSession);
        _demRecTimes = times; _demRecFps = fps; _demRecMs0 = s.Ms; _demRecPlaying0 = s.Playing; _demRecPrevMs = -1;
        s.Playing = false;
        _demRecActive = true;
        // the cinema's play setup (CinPlay): camera snapshot, max graphics, every canvas layer hidden
        _cinCamXf = _cam.GlobalTransform; _cinYaw = _yaw; _cinPitch = _pitch; _cinFov0 = _cam.Fov; _cinMask0 = _cam.CullMask; _cinMouse0 = Input.MouseMode;
        if (_gzDrag != GzPart.None) GizmoCancel();
        _captured = false;
        try
        {
            if (_cinMaxGfx)
            {
                _cinGfxSnap = new ConfigFile(); SavePrefsGfx(_cinGfxSnap);
                _cinGfxSaved = (_gfxMsaa, _gfxShadows, _gfxGlow, _gfxSsao, _gfxSsil, _viewDistance, _terrainBakeRes);
                _cinGfxOn = true;
                ShotMaxSettings();
                ApplyGraphics();
            }
            _cinHiddenLayers.Clear();
            void Hide(Node n)
            {
                foreach (var c in n.GetChildren())
                {
                    if (c is CanvasLayer cl) { if (cl.Visible && cl != _uwLayer && cl != _cinHintLayer && cl != _recLayer) { cl.Visible = false; _cinHiddenLayers.Add(cl); } }
                    else if (c is not SubViewport) Hide(c);
                }
            }
            Hide(GetTree().Root);
        }
        catch (Exception e) { GD.PrintErr("[demo] record setup: " + e); }
        _cinPlaying = true; _cinRecording = true; _cinPaused = false; _cinT = 0f;
        // the cinema's recorder (CinRecord after CinPlay): video viewport sharing the world + progress screen
        _recAutoOut = outPath; _recCancelled = false; _winTitle0 = GetWindow().Title;
        _recIdx = 0; _recFrames = times.Count; _recFps = fps; _recWarm = 12; _recWarmWait = 0; _recErr = null; _recAwait = false; _recPendingSaves = 0;
        _recScaled = 0; _recEma = 1.0 / 20.0; _recPrevUs = Time.GetTicksUsec();
        _recTs0 = (float)Engine.TimeScale; _recMaxFps0 = Engine.MaxFps; _recVsync0 = DisplayServer.WindowGetVsyncMode();
        Engine.MaxFps = 0;
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
        var main = GetViewport();
        _recSv = new SubViewport
        {
            Name = "DemoRecordViewport", Size = new Vector2I(w, h), RenderTargetUpdateMode = SubViewport.UpdateMode.Always, World3D = main.World3D, TransparentBg = false,
            Msaa3D = main.Msaa3D, ScreenSpaceAA = main.ScreenSpaceAA, UseTaa = main.UseTaa, Scaling3DMode = main.Scaling3DMode, Scaling3DScale = main.Scaling3DScale,
            PositionalShadowAtlasSize = main.PositionalShadowAtlasSize, PositionalShadowAtlas16Bits = main.PositionalShadowAtlas16Bits, MeshLodThreshold = main.MeshLodThreshold,
            UseDebanding = true, HandleInputLocally = false, GuiDisableInput = true,
        };
        _recCam = new Camera3D { Name = "DemoRecordCamera", Near = _cam.Near, Far = _cam.Far, Fov = _cam.Fov, CullMask = _cam.CullMask & ~GizmoLayer & ~CinVizLayer };
        _recSv.AddChild(_recCam);
        if (_uwMat != null)
        {
            var uwl = new CanvasLayer { Layer = -1 };
            _recUw = new ColorRect { Material = _uwMat, MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
            _recUw.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            uwl.AddChild(_recUw); _recSv.AddChild(uwl);
        }
        AddChild(_recSv);
        _recCam.Current = true;
        main.Disable3D = true;
        _recLayer = new CanvasLayer { Name = "DemoRecordUi", Layer = 125 };
        var bg = new ColorRect { Color = new Color(0.05f, 0.055f, 0.07f), MouseFilter = Control.MouseFilterEnum.Ignore };
        bg.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _recLayer.AddChild(bg);
        var vb = new VBoxContainer(); vb.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        vb.OffsetLeft = 40; vb.OffsetRight = -40; vb.OffsetTop = 30; vb.OffsetBottom = -30;
        vb.AddThemeConstantOverride("separation", 10);
        _recPreview = new TextureRect { Texture = _recSv.GetTexture(), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vb.AddChild(_recPreview);
        _recBar = new ProgressBar { MinValue = 0, MaxValue = times.Count, CustomMinimumSize = new Vector2(0, 22) };
        vb.AddChild(_recBar);
        _recLabel = new Label { HorizontalAlignment = HorizontalAlignment.Center };
        _recLabel.AddThemeFontSizeOverride("font_size", 15);
        vb.AddChild(_recLabel);
        RecCancelRow(vb);   // CancelButtons.cs
        _recLayer.AddChild(vb);
        AddChild(_recLayer);
        _recSw = System.Diagnostics.Stopwatch.StartNew();
        DemCamBlendStart(); _demCamBlending = false;
        GD.Print($"[demo] recording {times.Count} frames {w}x{h} @ {fps} fps, demo {DemTime(s.In)}–{DemTime(s.Out)} at {speed:0.##}×, camera {DemCamNames[s.Cam]} → {dir}");
        return "ok";
    }

    // CinApplyFrame hook while a demo is being recorded: frame time t (video seconds) → that frame's demo time
    bool DemRecFrame(float t, Camera3D cam)
    {
        if (!_demRecActive || _dem == null || _demRecTimes == null) return false;
        int i = Math.Clamp((int)Math.Round(t * _demRecFps), 0, _demRecTimes.Count - 1);
        var s = _dem;
        s.Ms = _demRecTimes[i];
        float dt = _demRecPrevMs < 0 ? 0f : (float)Math.Abs(s.Ms - _demRecPrevMs) / 1000f;
        _demRecPrevMs = s.Ms;
        DemUpdate(dt, false);
        if (!DemCamTick(1f / _demRecFps, cam) && cam != null) { cam.GlobalTransform = _cam.GlobalTransform; cam.Fov = _cam.Fov; }
        if (cam != null) cam.CullMask = _cam.CullMask & ~GizmoLayer & ~CinVizLayer;
        DemFxUpdate((int)s.Ms);
        return true;
    }

    void DemRecCancel() { if (_cinRecording) RecCancel(); }

    // DemoTick: the recorder finished (RecFinish → CinStop): back to where the demo was
    void DemRecCheckDone()
    {
        if (!_demRecActive || _cinRecording) return;
        _demRecActive = false;
        _demRecTimes = null;
        if (_dem != null) { _dem.Playing = _demRecPlaying0; DemSeek(_demRecMs0); DemUiRefresh(); }
    }

    // pure slow-motion test (used for the recording timeline and live playback alike)
    float DemSlowAt(int t)
    {
        var s = _dem;
        if (s == null || s.Watch < 0) return 1f;
        var p = s.D.Players[s.Watch];
        for (int k = DemShotIndexAt(t); k >= 0; k--)
        {
            var sh = s.D.Shots[k];
            if (t - sh.T > 3000) break;
            if (sh.Shooter == p.Ix && t <= sh.T + DemShotFlight(sh) * 1000f) return DemBulletSlowMo;
        }
        if (p.SteamId != 0 && s.D.KeyAlive.Length > 0)
            foreach (int ix in s.D.KeyAlive[Math.Clamp(t / DemoFile.KeyMs, 0, s.D.KeyAlive.Length - 1)]) { var e = s.D.Ents[ix]; if (e.Kind == DemKind.Projectile && e.Owner == p.SteamId && e.Alive(t)) return 0.5f; }
        return 1f;
    }
}
