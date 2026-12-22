using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Cinematic mode, part 2: Play (preview in the editor view) and Record. Both switch the graphics to the High-Quality
// Screenshot settings (Screenshot.cs ShotMaxSettings, restored afterwards), apply the path's look and the visibility
// choices, hide every window / HUD and drive the camera from the timeline. Record renders a SubViewport of the video size
// that shares the editor's World3D (the main view stops drawing 3D meanwhile and shows a preview + progress) at a fixed
// timestep: frame i shows time i/fps whatever the real frame rate, Engine.TimeScale is steered so shader / particle time
// advances by 1/fps per captured frame too. Frames go to a session folder first (PNG or JPEG, written by worker threads)
// with a session.cfg; encoding runs afterwards (CinemaEncode.cs) and the folder is removed only after a successful save,
// so a failed or crashed encode can be retried from the Recordings list.
public partial class Main
{
    const uint CinVizLayer = 1u << 17;   // camera path gizmos (cinema window); off in the video unless "Camera path" is ticked

    // ------------------------------------------------------------------ visibility
    sealed class CinVis { public string Id, Label, Tip; public bool Def, On, Own; public Func<bool> Get; public Action<bool> Set; }
    List<CinVis> _cinVis;
    readonly List<(CinVis v, bool was)> _cinVisRestore = new();
    readonly Dictionary<int, List<Inst>> _cinHidden = new();
    readonly Dictionary<string, int> _cinCatCache = new();

    void CinVisEnsure()
    {
        if (_cinVis != null) return;
        CinVis I(string id, string label, int cat, bool def, string tip) => new()
        { Id = id, Label = label, Def = def, Tip = tip, Get = () => !_cinHidden.ContainsKey(cat), Set = on => CinHideCat(cat, !on) };
        CinVis T(string id, string label, bool def, Func<bool> get, Action<bool> set, string tip) => new() { Id = id, Label = label, Def = def, Get = get, Set = set, Tip = tip };
        CinVis O(string id, string label, bool def, string tip) => new() { Id = id, Label = label, Def = def, Own = true, Tip = tip };
        _cinVis = new()
        {
            I("loot", "Loot (barrels, loot spawners)", 1, true, "Placed loot containers other than crates."),
            I("crates", "Crates", 2, true, "Placed crates (normal, military, elite, locked…)."),
            I("npcs", "NPC spawners", 3, false, "NPC spawner models placed on the map."),
            I("vehicles", "Vehicles", 4, true, "Placed vehicles."),
            T("nobuild", "No-building spheres", false, () => _vvOn[0], on => SetVolumeView(0, on), "Prevent Building volumes around monuments."),
            T("safezones", "Safe zones", false, () => _vvOn[1], on => SetVolumeView(1, on), null),
            T("triggers", "Other trigger volumes", false, () => _vvOn[2], on => SetVolumeView(2, on), null),
            T("volumes", "Volumes (Show Volumes)", false, () => _volumesVisible, on => ToggleVolumes(on), null),
            O("names", "Monument names", false, "Monument names floating above each monument."),
            T("effects", "Effects (particles)", true, () => _fxEnabled, on => SetEffectsEnabled(on), null),
            O("fxanim", "Animate effects (smoke, fire, steam)", true, "Effects near the camera play while the camera moves (power plant chimneys, fires, steam vents…) instead of standing still."),
            O("fxsound", "Sound effects (preview)", true, "Looping sounds near the camera play during Play (fires, machinery, monument ambience). Recorded videos have no sound."),
            T("spawns", "Server spawns (when generated)", true, () => _spShow, on => { _spShow = on; _spDirty = true; }, "Trees, ores, loot… from View ▸ Overlays ▸ Server Spawns."),
            T("paths", "Paths (roads, rivers, rails)", true, () => _pathsVisible, on => { if (_pathsVisible != on) OnMenuView(2); }, null),
            T("ioconn", "IO wires", false, () => _ioConnectionsVisible, on => ToggleIOConnections(on), "IO connection lines."),
            T("water", "Water", true, () => _waterNode == null || _waterNode.Visible, on => { if ((_waterNode == null || _waterNode.Visible) != on) OnMenuView(3); }, null),
            T("underwater", "Underwater effect", true, () => _underwaterFx, on => SetUnderwaterFx(on), null),
            T("envvol", "Environment volumes (dark tunnels)", true, () => _envVolFx, on => SetEnvVolumeFx(on), null),
            T("grid", "Map grid", false, () => _gridOn, on => SetGrid(on), null),
            T("labels", "Labels on prefabs without models", false, () => _gizmoLabels, on => SetGizmoLabels(on), null),
            T("origin", "World origin marker", false, () => _originMarkerOn, on => SetOriginMarker(on), null),
            T("gizmos", "Gizmos, handles and markers", false, () => _gizmosShown, on => SetGizmosShown(on), "Selection box, transform gizmo, effect handles, path / IO / NPC markers."),
            O("campath", "Camera path", false, "The camera path's nodes and line."),
        };
        foreach (var v in _cinVis) v.On = v.Def;
    }
    bool CinVisOn(string id) { CinVisEnsure(); return _cinVis.FirstOrDefault(v => v.Id == id)?.On ?? false; }

    int CinInstCat(Inst ins)
    {
        string p = InstPath(ins);
        if (string.IsNullOrEmpty(p)) return 0;
        if (_cinCatCache.TryGetValue(p, out int c)) return c;
        c = 0;
        string f = System.IO.Path.GetFileName(p).ToLowerInvariant();
        if (p == NpcSpawnerPath || p.Contains("/npc/", StringComparison.OrdinalIgnoreCase)) c = 3;
        else if (IsVehiclePath(p)) c = 4;
        else
        {
            int k = EntKind(p);
            if (k == 3) c = 4;
            else if (k == 1 || f.StartsWith("crate") || f.Contains("_crate") || f.Contains("barrel") && !p.Contains("/weapon")) c = f.Contains("crate") ? 2 : 1;
        }
        return _cinCatCache[p] = c;
    }
    void CinHideCat(int cat, bool hide)
    {
        if (hide)
        {
            if (_cinHidden.ContainsKey(cat)) return;
            var l = new List<Inst>();
            foreach (var ins in instances) if (InstAlive(ins) && ins.Node.Visible && CinInstCat(ins) == cat) { ins.Node.Visible = false; l.Add(ins); }
            _cinHidden[cat] = l;
        }
        else if (_cinHidden.Remove(cat, out var l))
            foreach (var ins in l) if (InstAlive(ins)) ins.Node.Visible = true;
    }

    void CinVisApply()
    {
        CinVisEnsure();
        _cinVisRestore.Clear();
        foreach (var v in _cinVis)
        {
            if (v.Own) continue;
            bool cur;
            try { cur = v.Get(); } catch { continue; }
            if (cur == v.On) continue;
            try { v.Set(v.On); _cinVisRestore.Add((v, cur)); } catch (Exception e) { GD.PrintErr($"[cinema] visibility {v.Id}: {e.Message}"); }
        }
    }
    void CinVisRestore()
    {
        for (int i = _cinVisRestore.Count - 1; i >= 0; i--)
            try { _cinVisRestore[i].v.Set(_cinVisRestore[i].was); } catch (Exception e) { GD.PrintErr($"[cinema] restore {_cinVisRestore[i].v.Id}: {e.Message}"); }
        _cinVisRestore.Clear();
        foreach (var cat in _cinHidden.Keys.ToList()) CinHideCat(cat, false);
    }

    // monument names in 3D (also in the recorded SubViewport, which has no editor canvas layers)
    Node3D _cinLabels;
    void CinNamesBuild()
    {
        CinNamesFree();
        if (!CinVisOn("names")) return;
        _cinLabels = new Node3D { Name = "CinemaNames" };
        AddChild(_cinLabels);
        foreach (var t in CinTargets().Where(t => t.Kind != "Custom prefab"))
        {
            var l = new Label3D
            {
                Text = t.Name, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, FixedSize = true, PixelSize = 0.0009f, FontSize = 30, OutlineSize = 10,
                Modulate = new Color(1f, 0.97f, 0.88f), OutlineModulate = new Color(0f, 0f, 0f, 0.75f), NoDepthTest = true, Shaded = false, DoubleSided = true,
                Position = t.Centre + Vector3.Up * Mathf.Clamp(t.Radius * 0.6f, 25f, 90f), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            _cinLabels.AddChild(l);
        }
    }
    void CinNamesFree() { if (_cinLabels != null && IsInstanceValid(_cinLabels)) _cinLabels.QueueFree(); _cinLabels = null; }

    // ------------------------------------------------------------------ play state
    bool _cinPlaying, _cinRecording, _cinPaused;
    float _cinT;
    CinPath _cinPlayPath; CinTimeline _cinPlayTl;
    Transform3D _cinCamXf; float _cinYaw, _cinPitch, _cinFov0; uint _cinMask0;
    ConfigFile _cinGfxSnap; (int, bool, bool, bool, bool, float, int) _cinGfxSaved; bool _cinGfxOn;
    readonly List<CanvasLayer> _cinHiddenLayers = new();
    Input.MouseModeEnum _cinMouse0;
    CanvasLayer _cinHintLayer; Label _cinHint; double _cinHintUntil;
    bool _cinMaxGfx = true;

    string CinPlay(bool record)
    {
        var p = CinCurPath;
        if (_cinPlaying) return "already playing";
        if (_busyExclusive || _playMode) return "busy";
        if (p == null || p.Nodes.Count == 0) { Notify("Add camera nodes first (Add Node at Camera).", LogWarn); return "no nodes"; }
        _cinPlayPath = p;
        _cinPlayTl = new CinTimeline(p);
        if (_cinPlayTl.Total <= 0f) { Notify("The camera path has no length: add a second node or a pause.", LogWarn); return "empty"; }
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
            CinApplyLook(p.Look);
            CinVisApply();
            FxLiveSet(CinVisOn("fxanim"), !record && CinVisOn("fxsound"));   // ParticleFx.cs / FxSound.cs
            CinNamesBuild();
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
        catch (Exception e) { GD.PrintErr("[cinema] start: " + e); }
        _cinPlaying = true; _cinRecording = record; _cinPaused = false; _cinT = 0f;
        if (!record)
        {
            Input.MouseMode = Input.MouseModeEnum.Hidden;
            CinHint("Preview — Esc stops, Space pauses", 2.5);
            CinApplyFrame(0f, _cam);
        }
        GD.Print($"[cinema] {(record ? "record" : "preview")} '{p.Name}' {p.Nodes.Count} nodes, {_cinPlayTl.Length:F0} m, {_cinPlayTl.Total:F1} s, max graphics {_cinMaxGfx}");
        return "ok";
    }

    void CinHint(string text, double secs)
    {
        if (_cinHintLayer == null || !IsInstanceValid(_cinHintLayer))
        {
            _cinHintLayer = new CanvasLayer { Name = "CinemaHint", Layer = 120 };
            _cinHint = new Label { Position = new Vector2(16, 12), MouseFilter = Control.MouseFilterEnum.Ignore };
            _cinHint.AddThemeColorOverride("font_color", new Color(1, 1, 1, 0.9f));
            _cinHint.AddThemeColorOverride("font_outline_color", Colors.Black);
            _cinHint.AddThemeConstantOverride("outline_size", 6);
            _cinHint.AddThemeFontSizeOverride("font_size", 16);
            _cinHintLayer.AddChild(_cinHint);
            AddChild(_cinHintLayer);
        }
        _cinHint.Text = text; _cinHintLayer.Visible = true;
        _cinHintUntil = Time.GetTicksMsec() / 1000.0 + secs;
    }

    void CinStop()
    {
        if (!_cinPlaying) return;
        bool rec = _cinRecording;
        _cinPlaying = false; _cinRecording = false;
        try
        {
            if (rec) RecTeardown();
            foreach (var cl in _cinHiddenLayers) if (IsInstanceValid(cl)) cl.Visible = true;
            _cinHiddenLayers.Clear();
            if (_cinHintLayer != null) _cinHintLayer.Visible = false;
            CinNamesFree();
            if (_cinPaused) FxLivePause(false);
            FxLiveSet(false, false);
            CinVisRestore();
            if (_cinGfxOn)
            {
                LoadPrefsGfx(_cinGfxSnap);
                (_gfxMsaa, _gfxShadows, _gfxGlow, _gfxSsao, _gfxSsil, _viewDistance, _terrainBakeRes) = _cinGfxSaved;
                ApplyGraphics();
                _cinGfxOn = false;
            }
            if (_cinWin != null && _cinWin.Visible && _cinPreviewLook && CinCurPath != null) { CinApplyLook(CinCurPath.Look); CinLookFrame(CinCurPath.Look, 0f); }
            else CinRestoreLook();
            _cam.GlobalTransform = _cinCamXf; _yaw = _cinYaw; _pitch = _cinPitch; _cam.Fov = _cinFov0; _cam.CullMask = _cinMask0;
            Input.MouseMode = _cinMouse0;
        }
        catch (Exception e) { GD.PrintErr("[cinema] stop: " + e); }
        _cinVizDirty = true;
        GD.Print($"[cinema] stopped at {_cinT:F2} s");
        CinUiRefresh();
    }

    void CinApplyFrame(float t, Camera3D cam)
    {
        if (DemRecFrame(t, cam)) return;   // DemoRecord.cs: a demo is being recorded
        _cinPlayTl.Eval(t, out var pos, out var basis, out float fov);
        var xf = new Transform3D(basis, pos);
        _cam.GlobalTransform = xf; _cam.Fov = fov;
        uint m = _cam.CullMask;
        m = _gizmosShown ? m | GizmoLayer : m & ~GizmoLayer;
        m = CinVisOn("campath") ? m | CinVizLayer : m & ~CinVizLayer;
        _cam.CullMask = m;
        if (cam != null && cam != _cam) { cam.GlobalTransform = xf; cam.Fov = fov; cam.CullMask = m; cam.Far = _cam.Far; cam.Near = _cam.Near; }
        CinLookFrame(_cinPlayPath.Look, t);
    }

    // Main._Process hook: true = the cinema drives the camera this frame (skip the editor camera / tools)
    bool CinemaTick(double delta)
    {
        CinUiTick();
        if (_cinHintLayer != null && _cinHintLayer.Visible && Time.GetTicksMsec() / 1000.0 > _cinHintUntil) _cinHintLayer.Visible = false;
        if (!_cinPlaying) { CinVizTick(); if (_cinLookOn && CinCurPath != null && _cinPreviewLook) CinLookFrame(CinCurPath.Look, _cinIdleT += (float)delta); return false; }
        CinVizTick();
        if (_cinRecording) { RecTick(delta); return true; }
        if (!_cinPaused) _cinT += (float)delta;
        CinApplyFrame(Mathf.Min(_cinT, _cinPlayTl.Total), _cam);
        if (_cinT >= _cinPlayTl.Total + 0.4f) CinStop();
        return true;
    }
    float _cinIdleT;

    // Main._UnhandledInput hook
    bool CinemaInput(InputEvent e)
    {
        if (_cinPlaying)
        {
            if (e is InputEventKey k && k.Pressed && !k.Echo)
            {
                if (k.Keycode == Key.Escape) { if (_cinRecording) RecCancel(); else CinStop(); }
                else if (k.Keycode == Key.Space && !_cinRecording) { _cinPaused = !_cinPaused; FxLivePause(_cinPaused); CinHint(_cinPaused ? "Paused — Space resumes, Esc stops" : "Preview — Esc stops, Space pauses", _cinPaused ? 1e9 : 1.5); }
            }
            return true;   // nothing else reaches the editor while playing
        }
        return CinVizInput(e);
    }

    // ------------------------------------------------------------------ recording
    SubViewport _recSv; Camera3D _recCam; CanvasLayer _recLayer; TextureRect _recPreview; Label _recLabel; ProgressBar _recBar; ColorRect _recUw;
    int _recIdx, _recFrames, _recFps, _recWarm, _recWarmWait, _recPendingSaves; string _recErr; bool _recAwait;
    double _recScaled, _recEma; ulong _recPrevUs; float _recTs0; int _recMaxFps0; DisplayServer.VSyncMode _recVsync0;
    RecSession _recSession; string _recAutoOut; bool _recCancelled;
    const int RecMaxPending = 6;

    string CinRecord(string autoOut)
    {
        if (_cinPlaying) return "busy";
        var p = CinCurPath;
        if (p == null || p.Nodes.Count == 0) { Notify("Add camera nodes first (Add Node at Camera).", LogWarn); return "no nodes"; }
        int w = Math.Max(16, _vidW & ~1), h = Math.Max(16, _vidH & ~1), fps = Math.Clamp(_vidFps, 1, 240);
        var tl = new CinTimeline(p);
        int frames = Math.Max(1, (int)Math.Ceiling(tl.Total * fps) + 1);
        if (frames > fps * 3600) { Notify("The camera path is longer than an hour; shorten it or raise the speed.", LogWarn); return "too long"; }
        string id = $"rec_{DateTime.Now:yyyyMMdd_HHmmss}_{Random.Shared.Next(1000, 9999)}";
        string dir = System.IO.Path.Combine(RecRoot, id);
        try { System.IO.Directory.CreateDirectory(System.IO.Path.Combine(dir, "frames")); }
        catch (Exception e) { Notify("Cannot create the recording folder: " + e.Message, LogError); return "no folder"; }
        _recSession = new RecSession
        {
            Dir = dir, Id = id, Map = string.IsNullOrEmpty(MapFile) ? "new map" : System.IO.Path.GetFileNameWithoutExtension(MapFile), PathName = p.Name,
            Fps = fps, W = w, H = h, Expected = frames, Ext = _vidFrameFmt == 1 ? "jpg" : "png", State = "recording", Created = DateTime.Now,
        };
        RecSaveSession(_recSession);
        string r = CinPlay(true);
        if (r != "ok") { _recSession.State = "failed"; _recSession.Error = r; RecSaveSession(_recSession); return r; }
        _recAutoOut = autoOut; _recCancelled = false; _winTitle0 = GetWindow().Title;
        _recIdx = 0; _recFrames = frames; _recFps = fps; _recWarm = 12; _recWarmWait = 0; _recErr = null; _recAwait = false; _recPendingSaves = 0;
        _recScaled = 0; _recEma = 1.0 / 20.0; _recPrevUs = Time.GetTicksUsec();
        _recTs0 = (float)Engine.TimeScale; _recMaxFps0 = Engine.MaxFps; _recVsync0 = DisplayServer.WindowGetVsyncMode();
        Engine.MaxFps = 0;
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
        // the video viewport: same world, its own camera, the editor's (max) render settings
        var main = GetViewport();
        _recSv = new SubViewport
        {
            Name = "CinemaRecordViewport", Size = new Vector2I(w, h), RenderTargetUpdateMode = SubViewport.UpdateMode.Always, World3D = main.World3D, TransparentBg = false,
            Msaa3D = main.Msaa3D, ScreenSpaceAA = main.ScreenSpaceAA, UseTaa = main.UseTaa, Scaling3DMode = main.Scaling3DMode, Scaling3DScale = main.Scaling3DScale,
            PositionalShadowAtlasSize = main.PositionalShadowAtlasSize, PositionalShadowAtlas16Bits = main.PositionalShadowAtlas16Bits, MeshLodThreshold = main.MeshLodThreshold,
            UseDebanding = true, HandleInputLocally = false, GuiDisableInput = true,
        };
        _recCam = new Camera3D { Name = "CinemaRecordCamera", Near = _cam.Near, Far = _cam.Far, Fov = _cam.Fov, CullMask = _cam.CullMask };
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
        // progress screen in the editor window (not part of the video)
        _recLayer = new CanvasLayer { Name = "CinemaRecordUi", Layer = 125 };
        var bg = new ColorRect { Color = new Color(0.05f, 0.055f, 0.07f), MouseFilter = Control.MouseFilterEnum.Ignore };
        bg.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _recLayer.AddChild(bg);
        var vb = new VBoxContainer(); vb.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        vb.OffsetLeft = 40; vb.OffsetRight = -40; vb.OffsetTop = 30; vb.OffsetBottom = -30;
        vb.AddThemeConstantOverride("separation", 10);
        _recPreview = new TextureRect { Texture = _recSv.GetTexture(), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vb.AddChild(_recPreview);
        _recBar = new ProgressBar { MinValue = 0, MaxValue = frames, CustomMinimumSize = new Vector2(0, 22) };
        vb.AddChild(_recBar);
        _recLabel = new Label { HorizontalAlignment = HorizontalAlignment.Center };
        _recLabel.AddThemeFontSizeOverride("font_size", 15);
        vb.AddChild(_recLabel);
        RecCancelRow(vb);   // CancelButtons.cs
        _recLayer.AddChild(vb);
        AddChild(_recLayer);
        _recSw = System.Diagnostics.Stopwatch.StartNew();
        GD.Print($"[cinema] recording {frames} frames {w}x{h} @ {fps} fps → {dir}");
        return "ok";
    }
    System.Diagnostics.Stopwatch _recSw;

    void RecTick(double delta)
    {
        _recScaled += delta;
        ulong now = Time.GetTicksUsec();
        double real = Math.Max(1e-4, (now - _recPrevUs) / 1e6); _recPrevUs = now;
        _recEma = _recEma * 0.8 + real * 0.2;
        if (_recUw != null && _uwLayer != null) _recUw.Visible = _uwLayer.Visible;
        if (_recAwait)
        {
            _recAwait = false;
            Image img = null;
            try { img = _recSv.GetTexture().GetImage(); } catch (Exception e) { _recErr = "capture failed: " + e.Message; }
            if (img == null || img.IsEmpty()) _recErr ??= "capture failed (empty image)";
            else RecQueueSave(img, _recIdx++);
            _recBar.Value = _recIdx;
            double el = _recSw.Elapsed.TotalSeconds, eta = _recIdx > 0 ? el / _recIdx * (_recFrames - _recIdx) : 0;
            _recLabel.Text = $"Recording frame {_recIdx} / {_recFrames}  ({_recSession.W}×{_recSession.H} @ {_recFps} fps, {_recFrames / (float)_recFps:F1} s of video)   elapsed {el:F0} s, about {eta:F0} s left   —   Esc cancels";
            GetWindow().Title = $"Recording {_recIdx * 100 / _recFrames}% — RustBuild";
            if (_recIdx % 30 == 0) { _recSession.Frames = _recIdx; RecSaveSession(_recSession); }
        }
        if (_recErr != null) { RecFinish(false, _recErr); return; }
        // waiting for the disk: the next captured frame is still _recIdx, so the shader clock may run up to its time
        double untilNext = Math.Clamp((_recIdx / (double)_recFps - _recScaled) / _recEma, 1e-4, 50.0);
        if (Volatile.Read(ref _recPendingSaves) >= RecMaxPending) { Engine.TimeScale = untilNext; return; }
        if (_recIdx >= _recFrames)
        {
            Engine.TimeScale = 1e-4;
            if (Volatile.Read(ref _recPendingSaves) == 0) RecFinish(true, null);
            return;
        }
        float t = _recIdx / (float)_recFps;
        CinApplyFrame(t, _recCam);
        if (_recWarm > 0)
        {
            // warm-up at time 0: shadows, sky radiance, LOD and still-decoding normal maps settle; no capture
            if (_normalPending <= 0 || _recWarm > 1 || ++_recWarmWait > 300) _recWarm--;
            _recScaled = 0; Engine.TimeScale = 1e-4;
            return;
        }
        // shader / particle time: the next frame's delta should bring the scaled clock to (i+1)/fps
        double want = (_recIdx + 1) / (double)_recFps - _recScaled;
        Engine.TimeScale = Math.Clamp(want / _recEma, 1e-4, 50.0);
        _recAwait = true;
    }

    void RecQueueSave(Image img, int idx)
    {
        string path = System.IO.Path.Combine(_recSession.Dir, "frames", $"f_{idx:D6}.{_recSession.Ext}");
        bool jpg = _recSession.Ext == "jpg";
        Interlocked.Increment(ref _recPendingSaves);
        Task.Run(() =>
        {
            try
            {
                img.Convert(Image.Format.Rgb8);
                var e = jpg ? img.SaveJpg(path, 0.94f) : img.SavePng(path);
                if (e != Error.Ok) _recErr ??= $"could not write {System.IO.Path.GetFileName(path)} ({e}) — disk full?";
            }
            catch (Exception ex) { _recErr ??= "frame write failed: " + ex.Message; }
            finally { Interlocked.Decrement(ref _recPendingSaves); }
        });
    }

    void RecCancel()
    {
        if (!_cinRecording) return;
        _recCancelled = true;
        RecFinish(false, "cancelled");
    }

    void RecFinish(bool ok, string err)
    {
        var s = _recSession;
        for (int i = 0; i < 400 && Volatile.Read(ref _recPendingSaves) > 0; i++) Thread.Sleep(10);
        s.Frames = _recIdx;
        s.State = ok ? "recorded" : _recCancelled ? "cancelled" : "failed";
        s.Error = ok ? "" : err;
        RecSaveSession(s);
        double secs = _recSw?.Elapsed.TotalSeconds ?? 0;
        CinStop();
        GD.Print($"[cinema] recording {s.State}: {s.Frames} frames in {secs:F1} s ({s.Dir}){(ok ? "" : " — " + err)}");
        if (!ok)
        {
            _cinLastEnc = "FAIL recording " + err;
            Notify(_recCancelled ? $"Recording cancelled — {s.Frames} frames kept in Cinematic Mode ▸ Video ▸ Recordings." : $"Recording failed: {err}. The frames recorded so far are kept (Recordings).", _recCancelled ? LogNotice : LogError);
            CinUiRefresh();
            return;
        }
        Notify($"Recorded {s.Frames} frames ({s.Frames / (float)s.Fps:F1} s) in {secs:F0} s. Choose where to save the MP4.");
        if (!string.IsNullOrEmpty(_recAutoOut)) _ = _recAutoOut.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? RecEncode(s, _recAutoOut) : RecEncodeAnim(s, _recAutoOut);   // CinemaAnim.cs: .gif / .webp
        else RecAskSave(s);
        CinUiRefresh();
    }

    void RecTeardown()
    {
        Engine.TimeScale = _recTs0 <= 0 ? 1.0 : _recTs0;
        Engine.MaxFps = _recMaxFps0;
        DisplayServer.WindowSetVsyncMode(_recVsync0);
        GetViewport().Disable3D = false;
        GetWindow().Title = WindowTitleBase();
        if (_recLayer != null && IsInstanceValid(_recLayer)) _recLayer.QueueFree();
        if (_recSv != null && IsInstanceValid(_recSv)) _recSv.QueueFree();
        _recLayer = null; _recSv = null; _recCam = null; _recUw = null; _recPreview = null;
        _cam.Current = true;
    }
    string _winTitle0;
    string WindowTitleBase() => _winTitle0 ?? GetWindow().Title;

    // ------------------------------------------------------------------ sessions (crash-safe frame folders)
    sealed class RecSession
    {
        public string Dir, Id, Map, PathName, State, Error = "", Ext = "png", LastOut = "";
        public int Fps, W, H, Frames, Expected;
        public DateTime Created;
    }
    static string RecRoot => System.IO.Path.Combine(UserDataDir, "recordings");

    static void RecSaveSession(RecSession s)
    {
        try
        {
            var cf = new ConfigFile();
            cf.SetValue("rec", "id", s.Id); cf.SetValue("rec", "map", s.Map ?? ""); cf.SetValue("rec", "path", s.PathName ?? "");
            cf.SetValue("rec", "state", s.State ?? ""); cf.SetValue("rec", "error", s.Error ?? ""); cf.SetValue("rec", "ext", s.Ext);
            cf.SetValue("rec", "fps", s.Fps); cf.SetValue("rec", "width", s.W); cf.SetValue("rec", "height", s.H);
            cf.SetValue("rec", "frames", s.Frames); cf.SetValue("rec", "expected", s.Expected); cf.SetValue("rec", "created", s.Created.ToString("o"));
            cf.SetValue("rec", "lastOutput", s.LastOut ?? "");
            cf.Save(System.IO.Path.Combine(s.Dir, "session.cfg"));
        }
        catch (Exception e) { GD.PrintErr("[cinema] session save: " + e.Message); }
    }
    static RecSession RecLoadSession(string dir)
    {
        var cf = new ConfigFile();
        if (cf.Load(System.IO.Path.Combine(dir, "session.cfg")) != Error.Ok) return null;
        var s = new RecSession
        {
            Dir = dir, Id = (string)cf.GetValue("rec", "id", System.IO.Path.GetFileName(dir)), Map = (string)cf.GetValue("rec", "map", ""), PathName = (string)cf.GetValue("rec", "path", ""),
            State = (string)cf.GetValue("rec", "state", ""), Error = (string)cf.GetValue("rec", "error", ""), Ext = (string)cf.GetValue("rec", "ext", "png"),
            Fps = (int)cf.GetValue("rec", "fps", 30), W = (int)cf.GetValue("rec", "width", 0), H = (int)cf.GetValue("rec", "height", 0),
            Frames = (int)cf.GetValue("rec", "frames", 0), Expected = (int)cf.GetValue("rec", "expected", 0), LastOut = (string)cf.GetValue("rec", "lastOutput", ""),
        };
        DateTime.TryParse((string)cf.GetValue("rec", "created", ""), null, System.Globalization.DateTimeStyles.RoundtripKind, out s.Created);
        return s;
    }
    // frames actually on disk, contiguous from 0 (an interrupted recording can end anywhere)
    static int RecCountFrames(RecSession s)
    {
        int n = 0;
        string fdir = System.IO.Path.Combine(s.Dir, "frames");
        while (System.IO.File.Exists(System.IO.Path.Combine(fdir, $"f_{n:D6}.{s.Ext}")) && new System.IO.FileInfo(System.IO.Path.Combine(fdir, $"f_{n:D6}.{s.Ext}")).Length > 0) n++;
        return n;
    }
    List<RecSession> RecList()
    {
        var l = new List<RecSession>();
        try
        {
            if (!System.IO.Directory.Exists(RecRoot)) return l;
            foreach (var d in System.IO.Directory.GetDirectories(RecRoot))
            {
                var s = RecLoadSession(d);
                if (s == null) continue;
                if (s.State == "recording" && !(_cinRecording && _recSession?.Dir == d)) { s.State = "interrupted"; s.Frames = RecCountFrames(s); }
                if (s.State == "encoding" && !(_encBusy && _encSession?.Dir == d)) s.State = "failed";
                l.Add(s);
            }
        }
        catch (Exception e) { GD.PrintErr("[cinema] recordings: " + e.Message); }
        return l.OrderByDescending(s => s.Created).ToList();
    }
    static long RecBytes(RecSession s)
    {
        try { return new System.IO.DirectoryInfo(System.IO.Path.Combine(s.Dir, "frames")).GetFiles().Sum(f => f.Length); } catch { return 0; }
    }
}
