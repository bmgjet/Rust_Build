using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Map loading view + Cancel.
//  - As soon as the map file is read (the password gate reads it before anything is torn down) a top-down picture of it is
//    rendered on a worker with the Render Map code (game colours, shore / depth water, roads, rails, rivers) and fills the
//    loading screen above the progress panel; monuments are dim dots that light up with their map name when placed, and
//    every placed prefab adds a dot.
//  - Preferences ▸ General ▸ Loading ▸ Map loading view: Fast (the picture stays up for the whole load and the 3-D view is
//    not drawn: bigger work slices) or Show the map as it loads (the picture until the terrain is built, then the live 3-D
//    view with the small progress window, camera flyable). Automatic = Fast on a low-end computer (integrated / < 2 GB GPU,
//    Detect & tune picked Very Low / Low, < 12 GB RAM or ≤ 4 CPU threads).
//  - Cancel (button or Esc) on the loading screen and the live-view progress window. Before the old map is torn down an
//    edited / unsaved map is written to a temporary copy; a cancel after that point frees the half-built map and loads the
//    previous one again (same file name, password state and camera; its undo history is gone), or goes back to the start
//    screen when there was none. Not offered during a co-op session (the map is shared).
public partial class Main
{
    // ---------------------------------------------------------------- preference
    int _loadView = 1;   // 0 Automatic, 1 Fast (map picture), 2 Show the map as it loads
    bool _loadViewChosen;   // the user picked one in Preferences; until then Fast is the default
    static readonly string[] LoadViewNames = { "Automatic", "Fast (map picture)", "Show the map as it loads" };

    bool LoadLowEnd()
    {
        bool gpu = _gfxIntegrated || (_gfxVram > 0 && _gfxVram < (2L << 30));
        bool tier = _gfxTunedBase >= 0 && _gfxTunedBase <= 1;
        return gpu || tier || MemTotalGb() < 12 || OS.GetProcessorCount() <= 4;
    }
    bool LoadFastView => _loadView == 1 || (_loadView == 0 && LoadLowEnd());

    void LoadViewLoadPrefs(ConfigFile cf)
    {
        _loadViewChosen = (bool)cf.GetValue("general", "loadViewChosen", false);
        _loadView = _loadViewChosen ? Math.Clamp((int)(long)cf.GetValue("general", "loadView", 1L), 0, 2) : 1;   // older prefs saved the old default without asking
    }
    void LoadViewSavePrefs(ConfigFile cf) { cf.SetValue("general", "loadView", (long)_loadView); cf.SetValue("general", "loadViewChosen", _loadViewChosen); }

    void LoadViewSettingsRows(VBoxContainer g)
    {
        SHead(g, "Loading");
        var ob = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        for (int i = 0; i < LoadViewNames.Length; i++) ob.AddItem(LoadViewNames[i], i);
        ob.ItemSelected += i => { if (_setSync) return; _loadView = (int)i; _loadViewChosen = true; SavePrefs(); RefreshSettings(); };
        Label note = null;
        _setRefresh.Add(() =>
        {
            ob.SetItemText(0, $"Automatic ({(LoadLowEnd() ? "Fast" : "show the map")} on this computer)");
            ob.Selected = _loadView;
            if (note != null) note.Text = LoadFastView
                ? "Fast: a picture of the map fills the loading screen (monuments light up as they are placed) and the 3-D view is not drawn until the map is ready, so loading is quicker."
                : "Show the map as it loads: once the terrain is built you see the map in 3-D while the prefabs appear and can fly the camera around (slower on weaker computers).";
        });
        SRow(g, "Map loading view", ob, "What the screen shows while a map opens. Esc or Cancel stops a load and brings the previous map back.");
        note = SNote(g, "");
    }

    // ---------------------------------------------------------------- session
    sealed class LoadSess
    {
        public string Path, PrevFile, Snapshot, PrevPw;
        public bool Fast, Cancellable, HadMap, Armed, Restoring, PrevPwLocked, CamSaved;
        public CancellationTokenSource Cts = new();
        public Vector3 CamPos; public float Yaw, Pitch, Speed;
        public Task<LoadPic> PicTask;
        public LoadPic Pic;
        public string PicName = "";
        public ulong StartMs = Time.GetTicksMsec();
    }
    sealed class LoadPic { public Image Img; public float Size; public string Err; }
    LoadSess _ld;
    int _ldIdle, _ldUndo0, _ldCount0; long _ldHeight0;
    bool _ldMapDiffers;   // the open map has changes its file does not have and that are not on the undo stack (restored copy, rebuilt world)
    void LoadMapDiffers() { _ldMapDiffers = true; _unsavedKept = false; }   // ReloadFromWorld hook (new map, rotate, World Creator import)
    volatile bool _ldCancelReq;   // read by the warm-up workers
    const string LoadCancelledErr = "\u0001load cancelled";
    public bool LoadCancelled { get; private set; }   // the last map open was cancelled (callers stop what they were doing)
    bool LoadCancelArmed => _ld != null && _ld.Armed;
    bool LoadWarmSkip => _loadWarmStop || _ldCancelReq;   // LoadWarm.cs / Vram.cs workers

    // ReloadMapAsync hook after the password gate and ShowLoading, before the old map is torn down. false = cancelled here
    // (nothing changed) — the caller returns.
    async Task<bool> LoadBeforeTeardownAsync(string path)
    {
        LoadCancelled = false;
        var s = new LoadSess { Path = path, Fast = LoadFastView, Cancellable = !CoopActive };
        s.PrevFile = MapFile ?? ""; s.HadMap = _world != null && !string.IsNullOrEmpty(MapFile);
        s.PrevPw = _mapPassword; s.PrevPwLocked = _mapPasswordLocked;
        if (_cam != null && s.HadMap) { s.CamPos = _cam.GlobalPosition; s.Yaw = _yaw; s.Pitch = _pitch; s.Speed = _moveSpeed; s.CamSaved = true; }
        LoadSessBegin(s);
        GD.Print($"[load] open {System.IO.Path.GetFileName(path)}: view={(s.Fast ? "fast" : "live")} cancel={s.Cancellable} previous='{s.PrevFile}'");
        LoadPicStart(s, _pwGateWorld != null && _pwGatePath == path ? _pwGateWorld : null, path);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (s.Cancellable && s.HadMap && LoadNeedsSnapshot())
        {
            SetLoading(0.05f, "Keeping a copy of the open map…", "so Cancel can bring it back");
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            string tmp = LoadSnapshotPath();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { if (SaveTo(tmp)) s.Snapshot = tmp; } catch (Exception e) { GD.PrintErr("[load] copy of the open map failed: " + e.Message); }
            try { System.IO.File.Delete(tmp + "_cctv_ids.txt"); } catch { }
            GD.Print($"[load] copy of the open map {(s.Snapshot != null ? "written" : "FAILED")} in {sw.ElapsedMilliseconds} ms");
        }
        if (_ldCancelReq)
        {
            GD.Print("[load] cancelled before the open map was touched");
            LoadCancelled = true;
            bool differs = _ldMapDiffers;
            LoadSessDone();
            _ldMapDiffers = differs;
            HideLoading();
            if (!s.HadMap) ShowStartMenu();
            return false;
        }
        return true;
    }

    // Edits that only a fresh copy keeps: anything on the undo stack, map data edited in its windows, or no file yet.
    bool LoadNeedsSnapshot() =>
        _ldMapDiffers || !System.IO.File.Exists(MapFile) || _undoStack.Count > 0 || _vendingDirty || _lootDirty || _npcDirty || _vehicleDirty || _ioDirty || _oceanDirty || _apcDirty || _customTopoDirty;

    static string LoadSnapshotPath()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "RustBuild");
        System.IO.Directory.CreateDirectory(dir);
        return System.IO.Path.Combine(dir, $"cancel_restore_{System.Environment.ProcessId}.map");
    }

    void LoadSessBegin(LoadSess s)
    {
        _ld = s; _ldCancelReq = false; _ldIdle = 0;
        EnsureLoadingOverlay();
        LoadOverlayRefresh();
        Load3DOff(true);
        if (!_ldTickOn) { GetTree().ProcessFrame += LoadSessTick; _ldTickOn = true; }
    }
    bool _ldTickOn;

    // ReloadMapAsync hook at the end of a load (success or error) and every way out of a session.
    void LoadSessDone()
    {
        var s = _ld;
        if (s == null) return;
        _ld = null; _ldCancelReq = false;
        if (!s.Restoring) _ldMapDiffers = false;   // a fresh map (or the blank one after an error)
        if (_ldTickOn) { GetTree().ProcessFrame -= LoadSessTick; _ldTickOn = false; }
        if (s.Snapshot != null) { try { System.IO.File.Delete(s.Snapshot); } catch { } }
        Load3DOff(false);
        LoadPicClear();
        LoadOverlayRefresh();
    }

    // LoadSoftBegin hook: the old map is gone, from here Cancel means "restore".
    void LoadArm() { if (_ld != null) { _ld.Armed = true; _ldPicFrom = 0; } }

    public void LoadCancelRequest()
    {
        var s = _ld;
        if (s == null || !s.Cancellable || _ldCancelReq) return;
        _ldCancelReq = true;
        s.Cts.Cancel();
        GD.Print($"[load] cancel requested ({(s.Restoring ? "restore" : s.Armed ? "building" : "before teardown / teardown")}) at {LoadProgress():0.00}");
        LoadOverlayRefresh();
    }

    // Cancel points (Pump, placement slices, prefab preparation): main thread, between whole steps.
    void LoadCheckCancel()
    {
        LowMemLoadCheck();   // LowMemGuard.cs: the PC is about to run out of memory → cancel
        VkLoadCheck();   // LowMemGuard.cs: Vulkan refused objects → cancel
        if (_ld != null && _ld.Armed && (_ldCancelReq || _ld.Cts.IsCancellationRequested)) throw new OperationCanceledException("map load cancelled");
    }

    // LoadSliceDue hook (after each placed prefab).
    void LoadSliceHook()
    {
        LoadCheckCancel();
        LoadPicProgress();
        GeneratorMemoryLoadGcTick();   // GeneratorMemory.cs: collect the placement garbage while the map builds
    }

    // LoadGoSoft hook: the soft (live) progress window shares the session's Cancel.
    void LoadBusyShare(Busy b)
    {
        if (b == null || _ld == null || !_ld.Cancellable || b.Cts != null || _busyDepth > 0) return;
        b.Cts = _ld.Cts;
    }

    // Fast view keeps the full-screen picture up for the whole load (LoadGoSoft).
    bool LoadKeepsOverlay => _ld != null && _ld.Fast;
    double LoadSliceBudget => _ld != null && _ld.Fast ? 60.0 : LoadSliceMs;

    // ReloadMapAsync: the cancelled load is freed and the previous map comes back (or the start screen).
    async Task LoadRestoreAsync()
    {
        var s = _ld;
        LoadCancelled = true;
        if (s == null) { await ResetToBlankWorldAsync(); HideLoading(); ShowStartMenu(); return; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        PerfWarmDone();   // pre-built resources of the cancelled load
        s.Restoring = true; s.Armed = false; s.Fast = true; s.StartMs = Time.GetTicksMsec(); _ldCancelReq = false; s.Cts = new CancellationTokenSource();   // bringing it back: always the quick view
        string src = s.Snapshot ?? (s.HadMap && System.IO.File.Exists(s.PrevFile) ? s.PrevFile : null);
        string prevName = string.IsNullOrEmpty(s.PrevFile) ? "the previous map" : System.IO.Path.GetFileName(s.PrevFile);
        ShowLoading(src != null ? "Load cancelled — bringing back the previous map…" : "Load cancelled…", src != null ? prevName : "");
        LoadPicClear(); LoadOverlayRefresh();
        Load3DOff(true);
        // the copy is read while the cancelled map is freed; its picture comes up as soon as it is read
        Task<(WorldData w, uint ver, long ts)> read = src == null ? null : Task.Run(() => { var rw = WorldFile.Load(src, out uint v, out long t); return (rw, v, t); });
        async void PicWhenRead() { try { var r = await read; if (_ld == s && !s.Armed && s.Pic == null && s.PicTask == null) LoadPicStart(s, r.w, s.PrevFile); } catch { } }
        if (read != null) PicWhenRead();
        await TeardownMapAsync();
        string fail = null;
        if (src != null && !_ldCancelReq)
        {
            world = new Node3D { Name = "World" };
            AddChild(world);
            WorldData w = null; uint ver = 0; long ts = 0;
            try { (w, ver, ts) = await read; } catch (Exception e) { fail = e.Message; }
            if (w != null)
            {
                _pwGateWorld = w; _pwGatePath = src; _pwGatePw = WorldPassword(w); _pwGateVer = ver; _pwGateTs = ts;   // no password prompt for our own copy
                s.Path = src;
                if (s.Pic == null && s.PicTask == null) LoadPicStart(s, w, s.PrevFile);
                bool ok = false, cancelled = false;
                LoadSoftBegin(src);
                try { ok = await LoadAndBuildMapAsync(src, true); }
                catch (OperationCanceledException) when (LoadCancelArmed) { cancelled = true; }
                catch (Exception ex) { WriteCrashLog("LoadRestoreAsync", ex); fail = ex.Message; }
                LoadSoftEnd();
                if (ok && !cancelled)
                {
                    MapFile = s.PrevFile;
                    _mapPassword = s.PrevPw; _mapPasswordLocked = s.PrevPwLocked; RefreshMapPasswordWindow();
                    if (s.CamSaved && _cam != null) { _cam.GlobalPosition = s.CamPos; _yaw = s.Yaw; _pitch = s.Pitch; _moveSpeed = s.Speed; }
                    _loadFramed = false;
                    RefreshHierarchy(_hierSearch?.Text);
                    LoadSessDone();
                    _ldMapDiffers = s.Snapshot != null;
                    HideLoading();
                    GroupCustomPrefabsOnLoad();
                    GD.Print($"[load] restored {prevName} in {sw.ElapsedMilliseconds} ms (placed={placed})");
                    Notify($"Loading cancelled — {prevName} is open again{(s.Snapshot != null ? " with your changes (the undo history starts fresh)" : "")}.");
                    return;
                }
                if (!ok && !cancelled && fail == null) fail = "the copy could not be read";
                if (cancelled) fail = null;
            }
        }
        await ResetToBlankWorldAsync();
        LoadSessDone();
        _ldMapDiffers = false;
        HideLoading();
        GD.Print($"[load] cancelled → start screen ({(fail ?? "no previous map")})");
        ShowStartMenu(fail != null ? $"Loading was cancelled, and {prevName} could not be opened again:\n{fail}" : null);
    }

    void LoadSessTick()
    {
        var s = _ld;
        if (s == null) return;
        if (s.Cts.IsCancellationRequested && !_ldCancelReq) { _ldCancelReq = true; GD.Print($"[load] cancel requested from the progress window at {LoadProgress():0.00}"); }   // Esc / Cancel of the live-view window
        // safety net: a load that left without closing its session (exception past ReloadMapAsync) must not keep the 3-D view off
        if (!s.Restoring && !MapLoading && _loadBusy == null && (_loadLayer == null || !_loadLayer.Visible)) { if (++_ldIdle > 120) { GD.PrintErr("[load] stale load session closed"); LoadSessDone(); return; } }
        else _ldIdle = 0;
        if (s.Pic == null && s.PicTask != null && s.PicTask.IsCompleted)
        {
            var t = s.PicTask; s.PicTask = null;
            if (t.IsCompletedSuccessfully && t.Result?.Img != null) LoadPicShow(s, t.Result);
            else GD.Print($"[load] map picture not made: {(t.Exception?.GetBaseException().Message ?? t.Result?.Err ?? "?")}");
        }
        LoadOverlayRefresh();
        LoadAutoCancelTick();
        if (_ldDotsDirty && Time.GetTicksMsec() - _ldDotsMs > 200) { _ldDotsDirty = false; _ldDotsMs = Time.GetTicksMsec(); _ldDotsTex?.Update(_ldDotsImg); _ldView?.QueueRedraw(); }
    }

    // Overall load progress 0..1 (loading screen bar, or the live-view window mapped back onto it).
    float LoadProgress()
    {
        if (_loadBusy != null && _loadBusy.Frac >= 0f) return 0.36f + 0.6f * _loadBusy.Frac;
        if (_loadLayer != null && _loadLayer.Visible && _loadBar != null) return (float)(_loadBar.Value / 100.0);
        return 0f;
    }

    // ---------------------------------------------------------------- 3-D view off while the loading screen covers it
    bool _ld3DOff;
    void Load3DOff(bool off)
    {
        var vp = GetViewport();
        if (off && !_ld3DOff && !vp.Disable3D) { vp.Disable3D = true; _ld3DOff = true; }
        else if (!off && _ld3DOff) { vp.Disable3D = false; _ld3DOff = false; }
    }

    // ---------------------------------------------------------------- overlay: Cancel, Esc, picture
    Button _ldCancelBtn; LoadMapView _ldView; Control _ldSplashRoot;

    // LoadingBackdrop hook (LoadingArt.cs): picture layer above the splash art, Cancel row in the progress panel, Esc.
    void LoadOverlayExtras(ColorRect bg, CenterContainer center)
    {
        _ldSplashRoot = _loadLayer.GetChildCount() > 1 ? _loadLayer.GetChild(1) as Control : null;
        _ldView = new LoadMapView { Name = "LoadMapPicture", Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore };
        _ldView.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        bg.AddChild(_ldView);   // on the background: under the splash art and the progress panel (the layer's child order is kept)
        if (center.GetChildCount() > 0 && center.GetChild(0) is PanelContainer panel && panel.GetChildCount() > 0 && panel.GetChild(0) is VBoxContainer vb)
        {
            var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
            _ldCancelBtn = new Button { Text = "Cancel", FocusMode = Control.FocusModeEnum.None, Visible = false, CustomMinimumSize = new Vector2(96, 0), TooltipText = "Stop loading (Esc) and go back to the map that was open before" };
            _ldCancelBtn.Pressed += LoadCancelRequest;
            row.AddChild(_ldCancelBtn);
            vb.AddChild(row);
        }
        var keys = new LoadKeyNode { Name = "LoadCancelKey", M = this };
        _loadLayer.AddChild(keys);
    }

    // Esc on the loading screen (LoadKeyNode).
    internal bool LoadEscape()
    {
        if (_ld == null || !_ld.Cancellable || _loadLayer == null || !_loadLayer.Visible) return false;
        LoadCancelRequest();
        return true;
    }

    void LoadOverlayRefresh()
    {
        var s = _ld;
        if (_ldCancelBtn != null)
        {
            _ldCancelBtn.Visible = s != null && s.Cancellable;
            _ldCancelBtn.Disabled = _ldCancelReq;
            _ldCancelBtn.Text = _ldCancelReq ? "Cancelling…" : s != null && s.Restoring ? "Cancel (start screen)" : "Cancel";
        }
        bool pic = s != null && s.Pic != null && _ldView != null;
        if (_ldView != null) _ldView.Visible = pic;
        if (_ldSplashRoot != null) _ldSplashRoot.Visible = !pic;
        if (pic && _loadLayer != null && _loadLayer.Visible && _loadSub != null && _ldCancelReq) _loadSub.Text = "cancelling…";
    }

    // ---------------------------------------------------------------- picture
    Image _ldDotsImg; ImageTexture _ldDotsTex; bool _ldDotsDirty; ulong _ldDotsMs; int _ldPicFrom;
    const int LoadDotsRes = 512;

    // Main thread: what the worker needs, copied where the load later changes it in place (topology / biome rows are
    // reversed in the blobs by BuildTerrain).
    void LoadPicStart(LoadSess s, WorldData w, string nameFrom)
    {
        LoadPicClear();
        if (w?.maps == null) return;
        s.PicName = System.IO.Path.GetFileNameWithoutExtension(nameFrom ?? "");
        var mons = new List<(Vector2 u, string name)>();
        if (w.prefabs != null && pool != null)
            foreach (var p in w.prefabs)
            {
                if (p?.position == null) continue;
                string path = pool.TryGet(p.id);
                if (path == null || !LoadMonumentCandidate(path)) continue;
                var u = new Vector2(p.position.x, p.position.z);
                if (mons.Any(m => m.u.DistanceSquaredTo(u) < 900f)) continue;
                mons.Add((u, null));
            }
        var src = LoadPicSrcFrom(w, 1024, _mapSizeHint);
        if (src == null) return;
        _ldViewPending = (mons, w.prefabs?.Count ?? 0);
        s.PicTask = Task.Run(() => LoadPicBuild(src));
    }
    // The picture's inputs from a read map (any thread; topology / biome copied: the load reverses their rows in place).
    static LoadPicSrc LoadPicSrcFrom(WorldData w, int px, int sizeHint = 0)
    {
        if (w?.maps == null) return null;
        var src = new LoadPicSrc { Px = px };
        foreach (var m in w.maps)
        {
            if (m?.data == null) continue;
            switch (m.name) { case "height": src.H = m.data; break; case "splat": src.Splat = m.data; break; case "topology": src.Topo = (byte[])m.data.Clone(); break; case "biome": src.Biome = (byte[])m.data.Clone(); break; case "water": src.Water = m.data; break; }
        }
        if (src.H == null) return null;
        int hres = (int)Math.Round(Math.Sqrt(src.H.Length / 2.0));
        if (hres * hres * 2 != src.H.Length) hres = (int)Math.Round(Math.Sqrt(src.H.Length));
        src.Size = LoadPicMapSize(w, hres, sizeHint);
        if (w.paths != null)
            foreach (var p in w.paths)
            {
                if (p?.nodes == null || p.nodes.Length < 2) continue;
                string nm = (p.name ?? "").ToLowerInvariant();
                int kind = nm.Contains("rail") ? 1 : nm.Contains("river") ? 2 : nm.Contains("power") ? 3 : nm.Contains("road") ? 0 : -1;
                if (kind < 0) continue;
                var xz = new float[p.nodes.Length * 2];
                for (int i = 0; i < p.nodes.Length; i++) { xz[i * 2] = p.nodes[i].x; xz[i * 2 + 1] = p.nodes[i].z; }
                src.Paths.Add(new RmPath { Kind = kind, Width = p.width, XZ = xz });
            }
        return src;
    }

    sealed class LoadPicSrc { public byte[] H, Splat, Topo, Biome, Water; public int Size, Px; public List<RmPath> Paths = new(); }
    (List<(Vector2 u, string name)> mons, int prefabs) _ldViewPending;

    static bool LoadMonumentCandidate(string path)
    {
        if (!path.Contains("/monument/", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var skip in new[] { "/tiny/", "/roadside/", "/cave/", "/underwater_lab/", "/power_sub", "water_well", "/swamp/", "/railside/" })
            if (path.Contains(skip, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    void LoadPicShow(LoadSess s, LoadPic pic)
    {
        s.Pic = pic;
        var tex = ImageTexture.CreateFromImage(pic.Img);
        _ldDotsImg = Image.CreateEmpty(LoadDotsRes, LoadDotsRes, false, Image.Format.Rgba8);
        _ldDotsTex = ImageTexture.CreateFromImage(_ldDotsImg);
        _ldPicFrom = 0;
        var (mons, prefabs) = _ldViewPending;
        _ldView.Setup(tex, _ldDotsTex, pic.Size, mons, s.PicName, prefabs);
        LoadPicProgress();
        GD.Print($"[load] map picture {pic.Img.GetWidth()} px shown after {Time.GetTicksMsec() - s.StartMs} ms ({mons.Count} monument markers)");
        LoadOverlayRefresh();
    }

    void LoadPicClear()
    {
        _ldView?.Clear();
        _ldDotsImg = null; _ldDotsTex = null; _ldDotsDirty = false;
        if (_ld != null) { _ld.Pic = null; }
        LoadOverlayRefresh();
    }

    // Placed prefabs → dots; monuments → lit marker with their map name.
    void LoadPicProgress()
    {
        var s = _ld;
        if (s?.Pic == null || !s.Armed || _ldDotsImg == null || _ldView == null) return;   // only the map being built
        float size = s.Pic.Size, half = size * 0.5f;
        if (_ldPicFrom > instances.Count) _ldPicFrom = 0;
        var col = new Color(1f, 0.62f, 0.25f, 0.85f);
        for (int k = _ldPicFrom; k < instances.Count; k++)
        {
            var ins = instances[k];
            if (ins?.Node == null || !GodotObject.IsInstanceValid(ins.Node) || !ins.Node.IsInsideTree()) continue;
            var gp = ins.Node.GlobalPosition;
            float u = (gp.X + half) / size, v = (gp.Z + half) / size;
            int x = (int)(u * LoadDotsRes), y = (int)(v * LoadDotsRes);
            if (x >= 0 && y >= 0 && x < LoadDotsRes && y < LoadDotsRes) { _ldDotsImg.SetPixel(x, y, col); _ldDotsDirty = true; }
            string path = PathOf(ins);
            if (path != null && LoadMonumentCandidate(path))
            {
                string name = null;
                try { name = MonumentMapName(path); } catch { }
                _ldView.MonumentPlaced(new Vector2(gp.X, -gp.Z), name);
            }
        }
        _ldPicFrom = instances.Count;
    }

    // Worker: the map's terrain blobs (Unity orientation) → the Render Map snapshot (runtime orientation) → picture.
    static LoadPic LoadPicBuild(LoadPicSrc src)
    {
        byte[] hb = src.H, sb = src.Splat, tb = src.Topo, bb = src.Biome, wb = src.Water;
        int res = (int)Math.Round(Math.Sqrt(hb.Length / 2.0));
        short[] h;
        if (res * res * 2 == hb.Length) { h = new short[res * res]; Buffer.BlockCopy(hb, 0, h, 0, res * res * 2); }
        else
        {
            res = (int)Math.Round(Math.Sqrt(hb.Length));
            if (res * res != hb.Length) return new LoadPic { Err = "height map size" };
            h = new short[res * res];
            for (int i = 0; i < h.Length; i++) h[i] = (short)Math.Round(hb[i] / 255f * 32766);
        }
        if (res < 2) return new LoadPic { Err = "height map size" };
        ReverseRowsInPlace(h, res, 1);
        var s = new RmSnap { Size = src.Size, H = h, HRes = res, Paths = src.Paths };
        if (sb != null && sb.Length % 8 == 0) { int sr = (int)Math.Round(Math.Sqrt(sb.Length / 8.0)); if (sr * sr * 8 == sb.Length) { s.Splat = ReversedRows(sb, sr, 8); s.SRes = sr; } }
        if (tb != null && tb.Length % 4 == 0)
        {
            int tr = (int)Math.Round(Math.Sqrt(tb.Length / 4.0));
            if (tr * tr * 4 == tb.Length) { var t = new int[tr * tr]; Buffer.BlockCopy(tb, 0, t, 0, tb.Length); ReverseRowsInPlace(t, tr, 1); s.Topo = t; s.TRes = tr; }
        }
        if (bb != null)
            foreach (int ch in new[] { 5, 4 })
            {
                int br = (int)Math.Round(Math.Sqrt(bb.Length / (double)ch));
                if (br * br * ch == bb.Length) { ReverseRowsInPlace(bb, br, ch); s.Biome = bb; s.BRes = br; s.BCh = ch; break; }
            }
        if (wb != null) { int wr = (int)Math.Round(Math.Sqrt(wb.Length / 2)); if (wr * wr * 2 == wb.Length) { s.Water = wb; s.WRes = wr; } }
        var o = new RmOpts { Res = src.Px, Prefabs = false, Monuments = false, Names = false, Grid = false, GridLabels = false, Border = false, Tunnels = false, Power = false };
        return new LoadPic { Img = RmRender(s, o), Size = src.Size };
    }

    // Same rule as BuildTerrain: the size field when sane, else the smallest power of two holding every prefab.
    static int LoadPicMapSize(WorldData w, int res, int hint)
    {
        float maxAbs = 0;
        if (w.prefabs != null)
            foreach (var p in w.prefabs)
                if (p?.position != null) maxAbs = Math.Max(maxAbs, Math.Max(Math.Abs(p.position.x), Math.Abs(p.position.z)));
        if (w.size >= 512 && w.size <= MapSizeUnlockedMax && w.size != 0xFFFFFFFF && MapSizeFits(w, w.size)) return (int)w.size;
        if (hint >= 512 && MapSizeFits(w, hint)) return hint;   // MapSizeHint.cs
        int size = res - 1;
        while (size < maxAbs * 2f) size *= 2;
        return size;
    }

    // ---------------------------------------------------------------- callers of a map open
    // ProcGen / demo / benchmark: the map open they started was cancelled (or the generation was).
    void LoadMarkCancelled() => LoadCancelled = true;

    // ---------------------------------------------------------------- verifier
    // DebugLoad(op, a, b, f, n) — from GDScript pass every argument:
    //   "view", mode,_,_,_           set the loading view (0 auto, 1 fast, 2 live; not saved) → resolved view
    //   "open", path,_,cancelAt,_    open a map; cancelAt in 0..1 cancels when the load reaches it (< 0 = never)
    //   "busycancel", title,_,frac,_ cancel the next progress window whose title contains it when its bar reaches frac
    //   "procgen", _,_,frac,size     generate a size m map and cancel the generation at frac
    //   "state"                      phase + map facts; poll it
    //   "result"                     outcome of the last open/cancel (ok … / FAIL …)
    float _ldAutoAt = -1f, _ldBusyAt = -1f; string _ldBusyTitle = ""; int _ldBusyDelay; string _ldVerify = "", _ldVerifyPrev = ""; int _ldVerifyPrevCount; float _ldVerifySize; bool _ldVerifyRunning;

    async Task DebugLoadOpen(string path)
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await ReloadMapAsync(path);
            int now = instances.Count(i => InstAlive(i));
            if (_ldAutoAt >= 0f)
            {
                bool backPrev = !string.IsNullOrEmpty(_ldVerifyPrev) ? MapFile == _ldVerifyPrev && now == _ldVerifyPrevCount && Math.Abs(_heightSize - _ldVerifySize) < 0.5f && !StartMenuVisible : StartMenuVisible;
                bool clean = !MapLoading && _ld == null && !BusyActive && !GetViewport().Disable3D;
                _ldVerify = (LoadCancelled && backPrev && clean ? "ok " : "FAIL ") + $"cancelled={LoadCancelled} back={backPrev} clean={clean} map='{System.IO.Path.GetFileName(MapFile ?? "")}' prefabs={now}/{_ldVerifyPrevCount} start={StartMenuVisible} {sw.ElapsedMilliseconds} ms";
            }
            else
                _ldVerify = (MapFile == path && !LoadCancelled && !MapLoading && !GetViewport().Disable3D ? "ok " : "FAIL ") + $"opened map='{System.IO.Path.GetFileName(MapFile ?? "")}' prefabs={now} {sw.ElapsedMilliseconds} ms";
        }
        catch (Exception e) { _ldVerify = "FAIL " + e; }
        finally { _ldAutoAt = -1f; _ldVerifyRunning = false; GD.Print("[load] verify " + _ldVerify); }
    }

    async Task DebugLoadBlank() { await ResetToBlankWorldAsync(); ShowStartMenu(); }

    async Task DebugLoadGen()
    {
        _ldVerify = "running";
        await RunProcGen();
        int now = instances.Count(i => InstAlive(i));
        bool same = MapFile == _ldVerifyPrev && now == _ldVerifyPrevCount && !BusyActive && !MapLoading;
        _ldVerify = (same ? "ok " : "FAIL ") + $"procgen cancel: map='{System.IO.Path.GetFileName(MapFile ?? "")}' prefabs={now}/{_ldVerifyPrevCount} status='{_genLastStatus}'";
        _ldBusyAt = -1f;
        GD.Print("[load] verify " + _ldVerify);
    }

    // LoadSessTick + the busy window tick: the verifier's scheduled cancels.
    void LoadAutoCancelTick()
    {
        if (_ldAutoAt >= 0f && _ld != null && !_ld.Restoring && !_ldCancelReq && LoadProgress() >= _ldAutoAt) { GD.Print($"[load] verifier cancels at {LoadProgress():0.00}"); LoadCancelRequest(); }
    }
    void BusyAutoCancelTick()
    {
        if (_ldBusyAt < 0f || _busy == null || _busy.Cts == null || _busy.Cancelled || _busy.Soft || (_ldBusyTitle.Length > 0 && !_busy.Title.Contains(_ldBusyTitle))) return;
        if (Time.GetTicksMsec() - _busy.StartMs < (ulong)Math.Max(0, _ldBusyDelay)) return;
        if (_busy.Frac >= _ldBusyAt || (_busy.Frac < 0f && _ldBusyAt == 0f)) { GD.Print($"[load] verifier cancels '{_busy.Title}' at {_busy.Frac:0.00}"); _busy.Cts.Cancel(); _ldBusyAt = -1f; }
    }
}

// Esc on the loading screen cancels the load (the editor's own input handlers are inert while it is up).
public partial class LoadKeyNode : Node
{
    internal Main M;
    public override void _Ready() => ProcessMode = ProcessModeEnum.Always;
    public override void _Input(InputEvent e)
    {
        if (M == null || e is not InputEventKey k || !k.Pressed || k.Echo || k.Keycode != Key.Escape) return;
        if (M.LoadEscape()) GetViewport().SetInputAsHandled();
    }
}

// The full-screen map picture behind the loading panel: the map fitted above the panel, placed prefabs as dots, monuments
// as dim markers that light up with their name when placed, the map name and size at the top.
public partial class LoadMapView : Control
{
    Texture2D _pic, _dots;
    float _size;
    string _title = "";
    readonly List<(Vector2 u, string name, int state)> _mons = new();   // state 0 waiting, 1 placed (named), 2 placed (not shown on maps)
    static readonly Color Bg = new(0.055f, 0.065f, 0.08f), Frame = new(0.86f, 0.27f, 0.15f, 0.55f);
    public float PanelSpace = 190f;

    public void Setup(Texture2D pic, Texture2D dots, float size, List<(Vector2 u, string name)> mons, string name, int prefabs)
    {
        _pic = pic; _dots = dots; _size = size;
        _mons.Clear(); foreach (var m in mons) _mons.Add((m.u, null, 0));
        _title = $"{name}   ·   {size:0} m   ·   {prefabs:N0} prefabs";
        QueueRedraw();
    }
    public void Clear() { _pic = null; _dots = null; _mons.Clear(); _title = ""; QueueRedraw(); }

    public void MonumentPlaced(Vector2 u, string name)
    {
        int best = -1; float bd = 900f;
        for (int i = 0; i < _mons.Count; i++) { float d = _mons[i].u.DistanceSquaredTo(u); if (d < bd) { bd = d; best = i; } }
        if (best < 0) { if (name != null) _mons.Add((u, name, 1)); }
        else if (_mons[best].state == 0) _mons[best] = (_mons[best].u, name, name != null ? 1 : 2);
        else return;
        QueueRedraw();
    }

    Rect2 MapRect()
    {
        var sz = Size;
        float avail = Mathf.Max(64f, sz.Y - PanelSpace - 56f), side = Mathf.Min(avail, sz.X - 48f);
        return new Rect2((sz.X - side) * 0.5f, 44f + (avail - side) * 0.5f, side, side);
    }

    public override void _Notification(int what) { if (what == NotificationResized) QueueRedraw(); }

    public override void _Draw()
    {
        DrawRect(new Rect2(Vector2.Zero, Size), Bg);
        if (_pic == null) return;
        var r = MapRect();
        DrawRect(r.Grow(3f), Frame, false, 2f);
        DrawTextureRect(_pic, r, false);
        if (_dots != null) DrawTextureRect(_dots, r, false);
        var font = ThemeDB.FallbackFont;
        float half = _size * 0.5f;
        Vector2 P(Vector2 u) => r.Position + new Vector2((u.X + half) / _size, (half - u.Y) / _size) * r.Size.X;
        foreach (var m in _mons)
        {
            if (m.state == 2) continue;
            var p = P(m.u);
            if (!r.HasPoint(p)) continue;   // offshore rigs past the map edge
            if (m.state == 0) { DrawCircle(p, 3.5f, new Color(0f, 0f, 0f, 0.45f)); DrawCircle(p, 2.2f, new Color(0.85f, 0.85f, 0.85f, 0.45f)); continue; }
            DrawCircle(p, 5.5f, new Color(0.1f, 0.1f, 0.1f, 0.9f)); DrawCircle(p, 4f, new Color(1f, 0.85f, 0.45f));
        }
        int fs = (int)Mathf.Clamp(r.Size.X / 75f, 11f, 16f);
        foreach (var m in _mons)
        {
            if (m.state != 1 || string.IsNullOrEmpty(m.name)) continue;
            string t = m.name.ToUpperInvariant();
            var p = P(m.u);
            if (!r.HasPoint(p)) continue;
            float w = font.GetStringSize(t, HorizontalAlignment.Left, -1, fs).X;
            var at = new Vector2(p.X - w * 0.5f, p.Y + 8f + fs);
            DrawStringOutline(font, at, t, HorizontalAlignment.Left, -1, fs, 4, new Color(0f, 0f, 0f, 0.8f));
            DrawString(font, at, t, HorizontalAlignment.Left, -1, fs, new Color(1f, 0.95f, 0.85f));
        }
        if (!string.IsNullOrEmpty(_title))
        {
            float tw = font.GetStringSize(_title, HorizontalAlignment.Left, -1, 18).X;
            var at = new Vector2((Size.X - tw) * 0.5f, 30f);
            DrawStringOutline(font, at, _title, HorizontalAlignment.Left, -1, 18, 5, new Color(0f, 0f, 0f, 0.85f));
            DrawString(font, at, _title, HorizontalAlignment.Left, -1, 18, new Color(0.95f, 0.95f, 0.95f));
        }
    }
}
