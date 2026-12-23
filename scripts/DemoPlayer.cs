using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NV = System.Numerics.Vector3;
using NQ = System.Numerics.Quaternion;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GameObject = AssetStudio.GameObject;

namespace RustBuild;

// Demo playback (File ▸ Open Demo…): a Rust .dem (DemoReader.cs) replayed over the matching map. Open asks for the map
// (current map, a .map file — the one in the Rust maps folder is found by the demo's map URL — or the procedural map
// from the demo's size/seed), reads the demo on a worker thread and opens the Demo Player window (DemoUi.cs).
// Each frame the demo time picks the entities alive (keyframe index), places them (interpolated between updates, parents
// applied) as prefab models built on demand nearest first, players as the animated avatars (PlayAnim.cs) with their held
// item, bullets as tracers along their ballistic path to the impact, rockets / cannon balls with trails.
// Cameras: DemoCams.cs; overlays + line of sight: DemoOverlay.cs; MP4: DemoRecord.cs.
public partial class Main
{
    const int DemCamFree = 0, DemCamFollow = 1, DemCamFirst = 2, DemCamBarrel = 3, DemCamBullet = 4;
    static readonly string[] DemCamNames = { "Free camera", "Follow", "First person", "Barrel", "Bullet / projectile" };

    sealed class DemViz { public Node3D Node; public bool Empty, Dynamic; public List<VolSpec> Cols; public int LastSeenFrame; public string How; }
    sealed class DemAv { public AnimAvatar A; public string Wear, HeldPath = ""; public BoneAttachment3D Att; public Node3D Held; public double LastMs = -1; }

    sealed class DemSession
    {
        public DemoFile D; public string Path = "";
        public double Ms; public float Speed = 1f; public bool Playing, Loop;
        public int Watch = -1, Cam = DemCamFree;
        public int In, Out;
        public string MapNote = ""; public bool MapMatches;
        public Node3D Root, EntRoot, AvRoot;
        public readonly Dictionary<int, DemViz> Viz = new();
        public readonly Dictionary<int, DemAv> Avs = new();
        public readonly List<DemEnt> Alive = new();
        public readonly HashSet<int> AliveSet = new();
        public double LastMs = -1; public int Frame;
        public bool ShowNpcs = true, Aim = true, Labels = true, Wire = true, VisColors = true, Bullets = true, TerrainLos = true, SlowMo = true, ShowResources = true;
        public float FollowDist = 4.5f, DrawDist = 1200f;
        public int BuiltModels, BuiltAvatars;
    }
    DemSession _dem;
    bool _demOpening;   // a map is being loaded for the demo: the map reset must not close it

    static Vector3 DG(NV u) => new(u.X, u.Y, -u.Z);
    static NV DU(Vector3 g) => new(g.X, g.Y, -g.Z);
    static Godot.Quaternion DQ(NQ q) => new Godot.Quaternion(-q.X, -q.Y, q.Z, q.W).Normalized();
    static string DemTime(double ms) { if (ms < 0) ms = 0; var ts = TimeSpan.FromMilliseconds(ms); return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss\.f") : ts.ToString(@"mm\:ss\.f"); }

    // ------------------------------------------------------------------ open
    FileDialog _demOpenDlg;
    void DemoOpenFile()
    {
        if (_cinPlaying) { Notify("Stop the cinematic preview / recording first.", LogWarn); return; }
        if (_demOpenDlg == null)
        {
            _demOpenDlg = new FileDialog { ModeOverridesTitle = false, Title = "Open Rust Demo (.dem)", Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Filters = new[] { "*.dem ; Rust demo" }, OkButtonText = "Open" };
            _demOpenDlg.FileSelected += p => DemoOpen(p);
            AddChild(_demOpenDlg);
        }
        _demOpenDlg.PopupCentered(new Vector2I(900, 600));
    }

    Task<DemoFile> _demLoadTask; string _demLoadPath; CancellationTokenSource _demLoadCts; volatile float _demLoadFrac; volatile string _demLoadText = "";
    DemoHeaderInfo _demPendingHdr;

    // File chosen: read the header, start reading the whole demo in the background, ask for the map.
    public string DemoOpen(string path)
    {
        DemoHeaderInfo h;
        try { h = DemoFile.ReadHeader(path); }
        catch (Exception e) { Notify($"Cannot open {System.IO.Path.GetFileName(path)}: {e.Message}", LogError); return "FAIL " + e.Message; }
        DemoClose();
        _demPendingHdr = h;
        DemStartLoad(path);
        DemShowMapDialog(path, h);   // DemoUi.cs
        return "ok";
    }

    void DemStartLoad(string path)
    {
        _demLoadCts?.Cancel();
        _demLoadCts = new CancellationTokenSource();
        var ct = _demLoadCts.Token;
        _demLoadPath = path; _demLoadFrac = 0f; _demLoadText = "reading";
        var poolRef = pool;
        _demLoadTask = Task.Run(() => DemoFile.Load(path, id => poolRef.TryGet(id), DemProjParams, (f, s) => { _demLoadFrac = f; _demLoadText = s; }, ct));
    }

    // Projectile component of an ammo / projectile prefab (drag, gravity modifier) for the bullet paths.
    readonly Dictionary<string, (float, float)?> _demProjCache = new();
    (float drag, float grav)? DemProjParams(string path)
    {
        lock (_demProjCache)
        {
            if (_demProjCache.TryGetValue(path, out var c)) return c;
            (float, float)? r = null;
            try
            {
                var go = ResolveDataGo(path);
                go?.EnsureLinks();
                if (go != null)
                    foreach (var cp in go.m_Components)
                    {
                        if (!cp.TryGet<AssetStudio.Object>(out var o) || o is not AssetStudio.MonoBehaviour mb || !mb.m_Script.TryGet(out var ms) || ms.m_ClassName != "Projectile") continue;
                        if (mb.ToType() is System.Collections.IDictionary t) r = (Convert.ToSingle(t["drag"]), Convert.ToSingle(t["gravityModifier"]));
                        break;
                    }
            }
            catch (Exception e) { GD.Print($"[demo] projectile {path}: {e.Message}"); }
            _demProjCache[path] = r;
            return r;
        }
    }

    // Map chosen (mode 0 current, 1 .map file, 2 procedural): load it, then start playback once the demo is read.
    async Task DemoOpenWithMap(string demPath, int mode, string mapPath)
    {
        var h = _demPendingHdr;
        if (h == null) return;
        _demOpening = true;
        try
        {
            if (mode == 1 && DemMapIsOpen(mapPath)) GD.Print($"[demo] {System.IO.Path.GetFileName(mapPath)} is already open: playing over it");
            else if (mode == 1 && !string.IsNullOrEmpty(mapPath)) { _mapSizeHint = (int)System.Math.Min(h.Size, 65536u); try { await ReloadMapAsync(mapPath); } finally { _mapSizeHint = 0; } }   // a map with no size field takes the size the demo was recorded at
            else if (mode == 2)
            {
                if (_genValues.Count == 0) LoadGenSettings();
                _genValues["map.size"] = h.Size.ToString(); _genValues["map.seed"] = h.Seed.ToString();
                await RunProcGen();
            }
            if (mode != 2 && (mode == 0 || DemMapIsOpen(mapPath))) MapSizeHintApply((int)System.Math.Min(h.Size, 65536u));   // was open already
        }
        finally { _demOpening = false; }
        if (mode != 0 && LoadCancelled) { _demLoadCts?.Cancel(); GD.Print("[demo] not opened: the map load was cancelled"); return; }   // MapLoadingView.cs
        // the chosen map did not open (unreadable, password not given, out of memory): no demo over a blank world
        if (mode == 1 && !string.IsNullOrEmpty(mapPath) && !DemMapIsOpen(mapPath)) { _demLoadCts?.Cancel(); GD.Print($"[demo] not opened: {System.IO.Path.GetFileName(mapPath)} did not open"); return; }
        if (_demLoadTask == null || _demLoadPath != demPath) DemStartLoad(demPath);
        var busy = BusyBegin($"Reading demo {System.IO.Path.GetFileName(demPath)}", cancellable: true);
        DemoFile d = null; string err = null;
        try
        {
            while (!_demLoadTask.IsCompleted)
            {
                BusyReport(busy, _demLoadFrac, _demLoadText);
                if (busy.Cancelled) { _demLoadCts?.Cancel(); break; }
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            if (_demLoadTask.IsCompletedSuccessfully) d = _demLoadTask.Result;
            else err = _demLoadTask.Exception?.GetBaseException().Message ?? "cancelled";
        }
        finally { BusyEnd(busy); }
        if (d == null) { if (busy.Cancelled) { GD.Print("[demo] reading cancelled"); return; } Notify($"Could not read the demo: {err}", LogError); return; }
        DemStart(d, demPath);
    }

    // The chosen .map is the one already loaded: play over it instead of unloading and reloading it.
    bool DemMapIsOpen(string mapPath)
    {
        if (_world == null || string.IsNullOrEmpty(mapPath) || string.IsNullOrEmpty(MapFile)) return false;
        try { return string.Equals(System.IO.Path.GetFullPath(mapPath), System.IO.Path.GetFullPath(MapFile), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    void DemStart(DemoFile d, string path)
    {
        DemoClose();
        var s = new DemSession { D = d, Path = path, In = 0, Out = d.DurationMs };
        _demModelStats.Clear(); _demStandIns.Clear(); _demBlockStats.Clear(); _demLowMemTold = false;
        _demParents.Clear(); foreach (var e in d.Ents) foreach (var p in e.Xf.Par) if (p != 0) _demParents.Add(p);
        _dem = s;
        s.Root = new Node3D { Name = "DemoPlayback" };
        s.EntRoot = new Node3D { Name = "Entities" }; s.AvRoot = new Node3D { Name = "Players" };
        s.Root.AddChild(s.EntRoot); s.Root.AddChild(s.AvRoot);
        AddChild(s.Root);
        // map check: size from the header against the open map; a custom map is named by its URL
        var h = d.Header;
        int size = _heightSize;
        bool sizeOk = h.Size == 0 || size == 0 || Math.Abs(size - (int)h.Size) <= 1;
        s.MapMatches = sizeOk && _world != null;
        string mapName = string.IsNullOrEmpty(MapFile) ? "the open map" : System.IO.Path.GetFileName(MapFile);
        s.MapNote = _world == null ? "No map is open: positions are shown without terrain."
            : !sizeOk ? $"Map size differs: the demo was recorded on a {h.Size} m map, {mapName} is {size} m — positions will not line up with the terrain."
            : h.Procedural ? $"Procedural map {h.Size} m, seed {h.Seed}." : $"Recorded on {h.MapFileName}; playing over {mapName}.";
        // same size but another map: the demo's trees, rocks and ore do not stand on this ground (a blank map is flat on purpose)
        bool otherMap = false;
        if (s.MapMatches && _heightRaw != null && _world.prefabs is { Count: > 0 })
        {
            var off = d.Ents.Where(e => e.Kind == DemKind.Resource && e.Xf.Count > 0 && e.Xf.Par[0] == 0).Take(2000)
                .Select(e => Math.Abs(e.Xf.P[0].Y - SampleTerrain(e.Xf.P[0].X, -e.Xf.P[0].Z))).OrderBy(v => v).ToList();
            if (off.Count >= 50 && off[off.Count / 2] > 3f)
            {
                otherMap = true; s.MapMatches = false;
                s.MapNote = $"{mapName} is not the map of this demo: its trees and rocks are not at the height of this ground."
                    + (h.Procedural ? $" It was recorded on the procedural map {h.Size} m, seed {h.Seed}." : $" It was recorded on {h.MapFileName}.");
            }
        }
        s.TerrainLos = s.MapMatches;
        var lp = d.LocalPlayer ?? d.Players.FirstOrDefault(p => !p.Npc);
        s.Watch = lp?.Ix ?? -1;
        s.Ms = 0; s.LastMs = -1;
        foreach (var w in d.Warnings) GD.Print("[demo] warning: " + w);
        GD.Print("[demo] " + d.Summary());
        if (!sizeOk || otherMap) Notify(s.MapNote, LogWarn);
        if (d.Warnings.Count > 0) Notify($"Demo read with {d.Warnings.Count} warning(s): {d.Warnings[0]}", LogWarn);
        DemShowWindow();   // DemoUi.cs
        DemSetCam(lp != null ? DemCamFollow : DemCamFree);
        // start where the watched player first appears (nothing exists before the first snapshots)
        // and the server's first full snapshot has arrived (95 % of what is seen in the first 5 s)
        var early = d.Ents.Select(e => e.FirstSeen).Where(x => x >= 0 && x < 5000).OrderBy(x => x).ToList();
        int t0 = early.Count > 0 ? early[Math.Min(early.Count - 1, (int)(early.Count * 0.95f))] : 0;
        if (lp != null && lp.Ent.FirstSeen >= 0) t0 = Math.Max(t0, lp.Ent.FirstSeen);
        s.Ms = Math.Min(t0 + 50, d.DurationMs);
        _ = DemWarmup();
    }

    // Builds the models around the starting point before playback (behind a progress window), so players do not
    // stand on air while their boat / base is still being built a few models per frame.
    bool _demWarming;
    public bool DemWarmingUp => _demWarming;
    async Task DemWarmup()
    {
        var s = _dem;
        if (s == null || _demWarming) return;
        _demWarming = true;
        var busy = BusyBegin($"Preparing the demo {System.IO.Path.GetFileName(s.Path)}", cancellable: true);
        try
        {
            if (s.Watch >= 0 && DemCamTick(1f, null)) _demCamBlending = false;
            int total = -1;
            while (_dem == s && !busy.Cancelled)
            {
                DemCamTick(1f, null); _demCamBlending = false;
                int left = DemUpdate(0f, true, 120);
                if (total < 0) total = left + s.BuiltModels;
                BusyReport(busy, total > 0 ? 1f - left / (float)Math.Max(1, total) : 1f, $"{s.BuiltModels} models, {s.BuiltAvatars} players");
                if (left == 0) break;
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
        }
        finally { BusyEnd(busy); _demWarming = false; }
        if (_dem == s && busy.Cancelled) { DemoClose(); Notify("Demo closed: preparing it was cancelled."); GD.Print("[demo] warm-up cancelled: demo closed"); return; }   // MapLoadingView.cs: Cancel = back to the editor
        if (_dem == s) { DemSeek(s.Ms); DemUiRefresh(); GD.Print($"[demo] ready: {s.BuiltModels} models, {s.BuiltAvatars} avatars at {DemTime(s.Ms)}"); }
    }

    public void DemoClose()
    {
        _demToggles.Clear();   // DemoFlags.cs
        var s = _dem;
        if (s == null) return;
        if (_demRecActive) DemRecCancel();
        _dem = null;
        DemOverlayFree();   // DemoOverlay.cs
        if (s.Root != null && IsInstanceValid(s.Root)) s.Root.QueueFree();
        if (_demModelStats.Count > 0) GD.Print("[demo] models: " + DemModelReport());
        if (_demWin != null && IsInstanceValid(_demWin)) _demWin.Visible = false;
        _demVisDemo = _demVisDyn = null;
        if (s.Cam != DemCamFree)
        {
            var f = -_cam.GlobalTransform.Basis.Z;   // the editor camera carries on from the demo camera
            _yaw = Mathf.Atan2(-f.X, -f.Z); _pitch = Mathf.Asin(Mathf.Clamp(f.Y, -1f, 1f));
            if (_demFov0 > 1f) _cam.Fov = _demFov0;
        }
        GD.Print("[demo] closed");
    }

    // TeardownMap hook: a new map closes the demo (unless the demo itself is loading its map)
    void DemoMapReset() { if (!_demOpening) DemoClose(); _demVisMap = null; }

    // ------------------------------------------------------------------ per frame
    // Main._Process hook (after the cinema): true = the demo camera drives the view this frame.
    bool DemoTick(double delta)
    {
        DemRecCheckDone();   // DemoRecord.cs
        if (_dem == null || _demWarming) return false;
        var s = _dem;
        float real = (float)delta;
        if (s.Playing)
        {
            float sp = s.Speed * DemSlowMoFactor();   // DemoCams.cs: slow motion while the bullet camera follows a bullet
            s.Ms += real * 1000.0 * sp;
            int lo = s.In, hi = Math.Max(s.In + 1, s.Out);
            if (s.Ms >= hi) { if (s.Loop) s.Ms = lo; else { s.Ms = hi; s.Playing = false; } }
            if (s.Ms <= lo && sp < 0) { if (s.Loop) s.Ms = hi; else { s.Ms = lo; s.Playing = false; } }
        }
        float dtDemo = s.LastMs < 0 ? 0f : (float)Math.Abs(s.Ms - s.LastMs) / 1000f;
        if (dtDemo > 0.5f) dtDemo = 0f;   // a jump: no animation step
        DemUpdate(dtDemo, true);
        DemUiTick();   // DemoUi.cs
        bool drive = DemCamTick(real, null);   // DemoCams.cs
        DemFxUpdate((int)s.Ms);   // DemoOverlay.cs: after the camera (ribbons face it)
        return drive;
    }

    // returns how many models are still to build (budget: at most a few ms of building per frame, warmMs overrides it)
    int DemUpdate(float dtDemo, bool budget, int warmMs = 0)
    {
        var s = _dem; var d = s.D;
        int t = (int)Math.Clamp(s.Ms, 0, d.DurationMs);
        s.Frame++;
        d.AliveAt(t, s.Alive);
        s.AliveSet.Clear();
        foreach (var e in s.Alive) s.AliveSet.Add(e.Ix);
        var camPos = DemStreamCenter();   // DemoStream.cs: around the watched player (or the free camera)
        float dd2 = s.DrawDist * s.DrawDist;
        var want = new List<(float d2, DemEnt e)>();
        // what players stand on / next to comes first and is not held back by the frame budget (else they float until
        // their boat or floor is built)
        var feet = new List<Vector3>();
        var standOn = new HashSet<ulong>();   // what players are parented to (a ship they stand on is bigger than 30 m)
        foreach (var p in d.Players)
        {
            if (!DemPlayerShown(p, t) || p.Ent.Xf.Count == 0) continue;
            var f = DemPlayerPos(p, s.Ms, out bool okf);
            if (!okf || !(f.DistanceSquaredTo(camPos) < dd2 || p.Ix == s.Watch)) continue;
            feet.Add(f);
            d.Sample(p.Ent, t, out _, out _, out var par);
            for (int k = 0; par != 0 && k < 6 && standOn.Add(par); k++) par = d.ByUid.TryGetValue(par, out var pe) && d.Sample(pe, t, out _, out _, out var pp) ? pp : 0;
        }
        foreach (var e in s.Alive)
        {
            if (!DemRenders(e)) continue;
            if (s.Viz.TryGetValue(e.Ix, out var v))
            {
                if (v.Empty) continue;
                if (!IsInstanceValid(v.Node)) { s.Viz.Remove(e.Ix); continue; }
                if (v.Dynamic || !v.Node.Visible || v.LastSeenFrame == 0) { if (DemWorldXf(e, s.Ms, out var xf)) { v.Node.GlobalTransform = xf; v.Node.Visible = xf.Origin.DistanceSquaredTo(camPos) < dd2 * 1.2f || e.Kind == DemKind.Projectile || e.Kind == DemKind.Vehicle; } else v.Node.Visible = false; }
                else if ((s.Frame & 31) == (e.Ix & 31)) v.Node.Visible = v.Node.GlobalPosition.DistanceSquaredTo(camPos) < dd2 * 1.2f || e.Kind == DemKind.Vehicle;
                v.LastSeenFrame = s.Frame;
            }
            else if (DemWorldXf(e, s.Ms, out var xf) && (xf.Origin.DistanceSquaredTo(camPos) < dd2 || e.Kind is DemKind.Projectile or DemKind.Vehicle))
            {
                bool nearPlayer = standOn.Contains(e.Uid);
                foreach (var f in feet) if (f.DistanceSquaredTo(xf.Origin) < 30f * 30f) { nearPlayer = true; break; }
                want.Add((nearPlayer ? -1f : xf.Origin.DistanceSquaredTo(camPos) + (e.Kind == DemKind.Resource ? 1e7f : 0f), e));
            }
        }
        // models not alive any more: hidden (kept for the next time they appear / a seek back)
        foreach (var (ix, v) in s.Viz) if (!v.Empty && v.LastSeenFrame != s.Frame && IsInstanceValid(v.Node) && v.Node.Visible) v.Node.Visible = false;
        // build the nearest missing models (a few per frame while playing; all of them when recording)
        want.Sort((a, b) => a.d2.CompareTo(b.d2));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int built = 0; bool lowMem = false;
        foreach (var (pd, e) in want)
        {
            if (DemLowMem()) { lowMem = true; break; }   // LowMemGuard.cs: the PC is almost out of memory, no more models
            if (budget && sw.ElapsedMilliseconds > (warmMs > 0 ? warmMs : pd < 0f ? 40 : 6)) break;
            built++;
            var v = DemBuildViz(e);
            s.Viz[e.Ix] = v;
            if (!v.Empty && DemWorldXf(e, s.Ms, out var xf)) { v.Node.GlobalTransform = xf; v.Node.Visible = true; v.LastSeenFrame = s.Frame; }
        }
        DemUpdatePlayers(t, dtDemo, budget && warmMs == 0);
        DemFlagsApply(t);   // DemoFlags.cs: fires, lights, the cannon fuse follow the recorded flags
        s.LastMs = s.Ms;
        if (lowMem) { DemLowMemNotice(want.Count - built); return 0; }   // the warm-up ends with what is built
        return want.Count - built;
    }

    bool DemRenders(DemEnt e)
    {
        switch (e.Kind)
        {
            case DemKind.Player: case DemKind.Held: case DemKind.Marker: return false;
            case DemKind.Resource: return _dem.ShowResources;
            default: return true;   // an unknown prefab id gets a stand-in box
        }
    }

    // How each model was made (counts per result, names of the prefabs that needed a substitute / stand-in): DemModelReport.
    readonly Dictionary<string, int> _demModelStats = new();
    readonly Dictionary<string, int> _demStandIns = new();
    readonly HashSet<ulong> _demParents = new();
    readonly Dictionary<string, int> _demBlockStats = new();
    public bool DemPlainModels;   // only the prefab itself, no substitutes / stand-ins (comparison)

    DemViz DemBuildViz(DemEnt e)
    {
        var v = new DemViz { Dynamic = e.Moving || DemEverMoves(e) || e.Xf.Par.Any(p => p != 0) || e.Kind is DemKind.Projectile or DemKind.Vehicle };
        string how = "prefab";
        var go = string.IsNullOrEmpty(e.Path) ? null : bundles?.ResolveGameObject(e.Path);
        Node3D n = DemCorpseModel(e);   // DemoChecks.cs: a player / NPC corpse wears its clothes
        if (n != null) how = "dressed corpse";
        else if (go != null) { n = DemPlace(go, e.Path, e.Kind == DemKind.Building ? e.Grade : -1, out var cols); v.Cols = cols; DemLayout(e, go, n, v); }
        bool meshes = DemHasMesh(n);
        // a building block whose grade skin this client lacks shows only its grey collision placeholder: look for a skin
        bool block = go != null && BlockInfoFor(go, e.Path) != null;
        if (meshes && block && n.GetNodeOrNull("BlockSkin") == null && !DemPlainModels) { meshes = false; how = "placeholder"; }
        if (!meshes && !DemPlainModels)
        {
            // building blocks whose skin this client does not list (newer boat building pieces): the <base>.wood/.stone/.twig
            // skin by Rust's naming, else the closest core building block
            foreach (var alt in DemAltModels(e))
            {
                var ago = bundles?.ResolveGameObject(alt);
                if (ago == null) continue;
                var an = DemPlace(ago, alt, 1, out var acols);
                if (DemHasMesh(an) && (BlockInfoFor(ago, alt) == null || an.GetNodeOrNull("BlockSkin") != null))
                {
                    n?.QueueFree(); n = an; meshes = true; how = "substitute model"; v.Cols ??= acols;
                    string key = $"{e.Name} → {System.IO.Path.GetFileNameWithoutExtension(alt)}";
                    _demStandIns[key] = _demStandIns.GetValueOrDefault(key) + 1;
                    break;
                }
                an?.QueueFree();
            }
        }
        if (!meshes && how == "placeholder") { meshes = true; how = "block without skin"; }   // keep the placeholder rather than nothing
        if (!meshes)
        {
            n?.QueueFree(); n = null;
            // nothing to draw: a box stand-in for solid things (so players do not stand on air), from the entity's colliders
            // when the prefab resolved, else sized from its name
            bool solid = e.Kind == DemKind.Building;
            bool unknownSolid = e.Kind is DemKind.Building or DemKind.Vehicle or DemKind.Deployable or DemKind.Other or DemKind.Projectile;
            bool container = _demParents.Contains(e.Uid);   // holds other entities (a player boat holds its blocks): nothing of its own
            if (!DemPlainModels && !container && (go == null && unknownSolid || solid && v.Cols != null && v.Cols.Any(c => !c.Trigger)))
            {
                n = DemStandIn(e, go != null ? v.Cols : null);
                how = go == null ? "stand-in (prefab not in this Rust install)" : "stand-in (no model)";
                string key = string.IsNullOrEmpty(e.Path) ? $"prefab id {e.Prefab}" : e.Name;
                _demStandIns[key] = _demStandIns.GetValueOrDefault(key) + 1;
            }
        }
        string res = n == null ? "nothing to draw" : how;
        v.How = res;
        if (e.Kind == DemKind.Building || e.Path.Contains("/building", StringComparison.OrdinalIgnoreCase)) { string k = $"{e.Name} g{e.Grade}: {res}{(n?.GetNodeOrNull("BlockSkin") is Node bs ? " skin " + System.IO.Path.GetFileNameWithoutExtension(bs.GetMeta("rb_block_path", "").AsString()) : "")}"; _demBlockStats[k] = _demBlockStats.GetValueOrDefault(k) + 1; }
        _demModelStats[res] = _demModelStats.GetValueOrDefault(res) + 1;
        if (n == null)
        {
            if (e.Kind is DemKind.Vehicle or DemKind.Building or DemKind.Deployable) { string k = $"none: {e.Name}{(go == null ? " (not in this Rust install)" : "")}"; _demStandIns[k] = _demStandIns.GetValueOrDefault(k) + 1; }
            v.Empty = true; v.Cols = null; return v;
        }
        DemModelRanges(n);   // DemoStream.cs
        n.Name = $"{e.Name}_{e.Uid}";
        _dem.EntRoot.AddChild(n);
        v.Node = n;
        _dem.BuiltModels++;
        if (!v.Dynamic && v.Cols != null) _demVisDemo = null;   // the line-of-sight world picks the new static colliders up
        return v;
    }

    static bool DemHasMesh(Node3D n) => n != null && n.FindChildren("*", "MeshInstance3D", true, false).Any(m => m.Name != "Gizmo" && ((MeshInstance3D)m).Mesh != null);

    // PlacePrefabXf without registering anything with the editor (colliders handed back for line of sight)
    Node3D DemPlace(GameObject go, string path, int grade, out List<VolSpec> cols)
    {
        cols = null;
        int vs0 = _volSpecs.Count, ah = _animHosts.Count, ie = _ioEmb.Count;
        Node3D n = null;
        int grade0 = _blockBuildGrade;
        if (grade >= 0) _blockBuildGrade = Math.Clamp(grade, 0, 4);
        try { n = PlacePrefabXf(go, path, Transform3D.Identity); }
        catch (Exception ex) { GD.Print($"[demo] model {path}: {ex.Message}"); }
        finally { _blockBuildGrade = grade0; }
        if (_volSpecs.Count > vs0) { cols = _volSpecs.GetRange(vs0, _volSpecs.Count - vs0); _volSpecs.RemoveRange(vs0, _volSpecs.Count - vs0); }
        if (_animHosts.Count > ah) _animHosts.RemoveRange(ah, _animHosts.Count - ah);
        if (_ioEmb.Count > ie) _ioEmb.RemoveRange(ie, _ioEmb.Count - ie);
        return n;
    }

    static readonly (string key, string core)[] DemCoreBlocks =
    {
        ("floor.frame.triangle", "floor.triangle.frame/floor.triangle.frame.prefab"), ("floor.triangle.frame", "floor.triangle.frame/floor.triangle.frame.prefab"), ("floor.frame", "floor.frame/floor.frame.prefab"),
        ("floor.triangle", "floor.triangle/floor.triangle.prefab"), ("hull.triangle", "floor.triangle/floor.triangle.prefab"), ("hull_square", "floor/floor.prefab"), ("hull.square", "floor/floor.prefab"),
        ("floor", "floor/floor.prefab"), ("wall.doorway", "wall.doorway/wall.doorway.prefab"), ("wall.window", "wall.window/wall.window.prefab"),
        ("wall.low", "wall.low/wall.low.prefab"), ("wall.half", "wall.half/wall.half.prefab"), ("wall", "wall/wall.prefab"), ("pillar", "pillar/pillar.prefab"),
    };
    IEnumerable<string> DemAltModels(DemEnt e)
    {
        string p = e.Path;
        if (string.IsNullOrEmpty(p) || !p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) yield break;
        string lp = p.ToLowerInvariant();
        if (!lp.Contains("/building")) yield break;
        string stem = p[..^7];
        foreach (var g in new[] { "wood", "stone", "twig" }) if (!stem.EndsWith("." + g, StringComparison.OrdinalIgnoreCase)) yield return stem + "." + g + ".prefab";
        string f = System.IO.Path.GetFileNameWithoutExtension(lp);
        foreach (var (key, core) in DemCoreBlocks) if (f.StartsWith(key)) { yield return "assets/prefabs/building core/" + core; break; }
    }

    // Translucent box stand-in in the entity's own space (one box per collider when known), with its name.
    Node3D DemStandIn(DemEnt e, List<VolSpec> cols)
    {
        var root = new Node3D();
        var col = e.Kind switch { DemKind.Building => new Color(0.78f, 0.62f, 0.42f), DemKind.Vehicle => new Color(0.45f, 0.6f, 0.75f), _ => new Color(0.7f, 0.7f, 0.7f) };
        var mat = new StandardMaterial3D { AlbedoColor = new Color(col, 0.85f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha, Roughness = 0.9f };
        int boxes = 0;
        if (cols != null)
            foreach (var c in cols.Where(c => !c.Trigger && c.Host != null && IsInstanceValid(c.Host)).Take(24))
            {
                // the collider host's transform relative to the prefab root (the root is not in the tree yet)
                var rel = Transform3D.Identity;
                for (Node k = c.Host; k is Node3D k3 && k.GetParent() != null; k = k.GetParent()) rel = k3.Transform * rel;
                Aabb box = c.Kind switch
                {
                    0 => new Aabb(c.Center - c.Size.Abs() * 0.5f, c.Size.Abs()),
                    1 => new Aabb(c.Center - Vector3.One * c.Radius, Vector3.One * c.Radius * 2f),
                    2 => new Aabb(c.Center - new Vector3(c.Radius, Mathf.Max(c.Height * 0.5f, c.Radius), c.Radius), new Vector3(c.Radius * 2f, Mathf.Max(c.Height, c.Radius * 2f), c.Radius * 2f)),
                    _ => c.Mesh != null ? new Aabb(c.Mesh.GetAabb().Position + c.Center, c.Mesh.GetAabb().Size) : new Aabb(),
                };
                if (box.Size.LengthSquared() < 1e-4f || box.Size.Length() > 200f) continue;
                root.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = box.Size, Material = mat }, Transform = rel * new Transform3D(Basis.Identity, box.GetCenter()) });
                boxes++;
            }
        if (boxes == 0)
        {
            var (size, ctr) = DemGuessSize(e.Name);
            root.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = size, Material = mat }, Position = ctr });
        }
        root.AddChild(new Label3D
        {
            Text = DemoFile.Pretty(string.IsNullOrEmpty(e.Name) ? $"prefab {e.Prefab}" : e.Name), Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, FontSize = 24, PixelSize = 0.004f,
            OutlineSize = 6, Modulate = new Color(1f, 0.95f, 0.8f), Position = new Vector3(0, 1.2f, 0), VisibilityRangeEnd = 40f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        });
        return root;
    }

    // building-block sized boxes by name (Rust blocks: 3 m grid, walls 3 m high and 0.2 m thick, floors 0.1 m at the pivot)
    static (Vector3 size, Vector3 centre) DemGuessSize(string name)
    {
        string f = (name ?? "").ToLowerInvariant();
        float tri = f.Contains("triangle") ? 0.87f : 1f;
        if (f.Contains("foundation")) return (new Vector3(3f, 1f, 3f * tri), new Vector3(0, -0.5f, 0));
        if (f.Contains("hull")) return (new Vector3(3f, 1.5f, 3f * tri), new Vector3(0, -0.75f, 0));
        if (f.Contains("floor") || f.Contains("roof")) return (new Vector3(3f, 0.12f, 3f * tri), new Vector3(0, -0.06f, 0));
        if (f.Contains("wall.low") || f.Contains("wall.half")) return (new Vector3(3f, 1.5f, 0.2f), new Vector3(0, 0.75f, 0));
        if (f.Contains("wall") || f.Contains("door")) return (new Vector3(3f, 3f, 0.2f), new Vector3(0, 1.5f, 0));
        if (f.Contains("pillar")) return (new Vector3(0.25f, 3f, 0.25f), new Vector3(0, 1.5f, 0));
        if (f.Contains("stair") || f.Contains("ladder")) return (new Vector3(1.2f, 3f, 1.5f), new Vector3(0, 1.5f, 0));
        if (f.Contains("boat") || f.Contains("rhib") || f.Contains("tug")) return (new Vector3(3f, 1.5f, 8f), new Vector3(0, 0.5f, 0));
        return (new Vector3(1f, 1f, 1f), new Vector3(0, 0.5f, 0));
    }

    string DemModelReport() => string.Join(", ", _demModelStats.OrderByDescending(k => k.Value).Select(k => $"{k.Key} {k.Value}"))
        + (_demStandIns.Count > 0 ? " | substitutes / stand-ins: " + string.Join(", ", _demStandIns.OrderByDescending(k => k.Value).Take(30).Select(k => $"{k.Key} ×{k.Value}")) : "");

    // ------------------------------------------------------------------ transforms (Godot space)
    // Local transform at ms, interpolated between two updates (same parent, < 1.5 s apart). Players: yaw only.
    bool DemLocal(DemEnt e, double ms, out NV pos, out NQ rot, out NV ang, out ulong par)
    {
        var x = e.Xf; int k = x.Find((int)ms);
        pos = default; rot = NQ.Identity; ang = default; par = 0;
        if (k < 0) return false;
        pos = x.P[k]; ang = x.R[k]; par = x.Par[k];
        if (k + 1 < x.Count && x.Par[k + 1] == par && x.T[k + 1] > x.T[k] && x.T[k + 1] - x.T[k] < 1500)
        {
            float f = (float)Math.Clamp((ms - x.T[k]) / (x.T[k + 1] - x.T[k]), 0, 1);
            pos = NV.Lerp(pos, x.P[k + 1], f);
            var a1 = x.R[k + 1];
            ang = new NV(Mathf.RadToDeg(Mathf.LerpAngle(Mathf.DegToRad(ang.X), Mathf.DegToRad(a1.X), f)), Mathf.RadToDeg(Mathf.LerpAngle(Mathf.DegToRad(ang.Y), Mathf.DegToRad(a1.Y), f)), Mathf.RadToDeg(Mathf.LerpAngle(Mathf.DegToRad(ang.Z), Mathf.DegToRad(a1.Z), f)));
        }
        rot = e.Player != null ? NQ.CreateFromAxisAngle(NV.UnitY, ang.Y * MathF.PI / 180f) : DemoFile.UnityEuler(ang);
        return true;
    }
    // World position + rotation (Unity space)
    bool DemWorldU(DemEnt e, double ms, out NV pos, out NQ rot)
    {
        if (!DemLocal(e, ms, out pos, out rot, out _, out var par)) return false;
        int depth = 0;
        while (par != 0 && depth++ < 6 && _dem.D.ByUid.TryGetValue(par, out var pe))
        {
            if (!DemLocal(pe, ms, out var pp, out var pr, out _, out var ppar)) break;
            pos = pp + NV.Transform(pos, pr); rot = pr * rot; par = ppar;
        }
        return true;
    }
    bool DemWorldXf(DemEnt e, double ms, out Transform3D xf)
    {
        if (!DemWorldU(e, ms, out var p, out var q)) { xf = Transform3D.Identity; return false; }
        xf = new Transform3D(new Basis(DQ(q)), DG(p));
        return true;
    }
    Vector3 DemPlayerPos(DemPlayer p, double ms, out bool ok) { ok = DemWorldU(p.Ent, ms, out var u, out _); return DG(u); }
    // view angles (Rust: pitch down-positive, yaw) of a player at ms
    // (world: a player standing on a boat / ship / structure sends angles relative to it)
    NV DemViewAngles(DemPlayer p, double ms)
    {
        DemLocal(p.Ent, ms, out _, out _, out var ang, out var par);
        if (par == 0 || !_dem.D.ByUid.TryGetValue(par, out var pe) || !DemWorldU(pe, ms, out _, out var q)) return ang;
        var d = NV.Transform(DemoFile.ViewDir(ang), q);
        return new NV(-MathF.Asin(Math.Clamp(d.Y, -1f, 1f)) * 180f / MathF.PI, MathF.Atan2(d.X, d.Z) * 180f / MathF.PI, 0f);
    }
    // Godot camera basis for Rust view angles
    static Basis DemViewBasis(NV ang) => Basis.FromEuler(new Vector3(-Mathf.DegToRad(ang.X), -Mathf.DegToRad(ang.Y), 0f));
    Vector3 DemEye(DemPlayer p, double ms, out bool ok) => DemPlayerPos(p, ms, out ok) + Vector3.Up * _dem.D.EyeHeight(p, (int)ms);
    Vector3 DemViewDir(DemPlayer p, double ms) => -DemViewBasis(DemViewAngles(p, ms)).Z;

    // ------------------------------------------------------------------ players
    bool DemPlayerShown(DemPlayer p, int t) => p.Ent.Alive(t) && (_dem.ShowNpcs || !p.Npc || p.Ix == _dem.Watch);

    void DemUpdatePlayers(int t, float dt, bool budget)
    {
        var s = _dem; var d = s.D;
        int builds = 0;
        foreach (var p in d.Players)
        {
            bool shown = DemPlayerShown(p, t) && p.Ent.Xf.Count > 0;
            s.Avs.TryGetValue(p.Ix, out var av);
            if (!shown) { if (av?.A?.Root != null && IsInstanceValid(av.A.Root)) av.A.Root.Visible = false; continue; }
            var feet = DemPlayerPos(p, s.Ms, out bool ok);
            if (!ok) continue;
            if (av == null)
            {
                if (budget && builds > 0 && feet.DistanceTo(_cam.GlobalPosition) > 60f) continue;   // one suit build per frame (each hitches)
                builds++;
                av = new DemAv();
                DemSetAvatar(av, p, t);   // OutfitUses.cs: the player's worn items
                s.Avs[p.Ix] = av; s.BuiltAvatars++;
            }
            else if (!ReferenceEquals(av.Wear, DemWear(p, t)) && (!budget || builds++ == 0)) DemSetAvatar(av, p, t);   // outfit changed
            var a = av.A;
            a.Root.Visible = !(_demCamEff is DemCamFirst or DemCamBarrel && p.Ix == s.Watch && !_demCamBlending);
            var ang = DemViewAngles(p, s.Ms);
            // velocity over the last 150 ms of demo time (deterministic: same pose whatever the playback speed)
            var vel = DemRelVel(p, s.Ms);   // DemoChecks.cs: relative to the boat / ship the player stands on
            if (vel.LengthSquared() > 900f) vel = Vector3.Zero;   // teleport / respawn
            ulong mf = p.MFlags.At(t, 4);
            bool mounted = p.Mounted.At(t, 0) != 0 || (mf & 0x200) != 0;
            var inp = new AnimIn
            {
                Vel = mounted ? Vector3.Zero : vel, Yaw = -Mathf.DegToRad(ang.Y), Grounded = (mf & 4) != 0 || mounted || p.MFlags.Count == 0,
                Crouch = (mf & 1) != 0 || mounted, Ladder = (mf & 0x20) != 0, Fly = (mf & 0x40) != 0, Swim = false, Look = true, LookYaw = -Mathf.DegToRad(ang.Y), LookPitch = -Mathf.DegToRad(ang.X),
            };
            if (av.LastMs < 0 || Math.Abs(s.Ms - av.LastMs) > 500) { a.YawInit = false; a.SmVel = inp.Vel; }
            av.LastMs = s.Ms;
            AnimAvatarTick(a, inp, dt);
            bool lying = p.IsDead(t) || p.Sleeping(t) || p.Wounded(t);
            var basis = new Basis(Vector3.Up, a.BodyYaw);
            a.Root.GlobalTransform = lying ? new Transform3D(basis * new Basis(Vector3.Right, -Mathf.Pi * 0.5f), feet + Vector3.Up * 0.25f) : new Transform3D(basis, feet);
            // held item on the right hand
            ulong held = p.Held.At(t, 0);
            string hp = DemHeldPath(p, held);   // OutfitUses.cs
            if (lying) hp = "";
            if (hp != av.HeldPath) DemHeldSet(av, hp);
        }
    }

    void DemHeldSet(DemAv av, string path)
    {
        av.HeldPath = path;
        if (av.Att != null && IsInstanceValid(av.Att)) { if (_wdKeepHeld != null) { av.Att.Visible = false; _wdKeepHeld.Add(av.Att); } else av.Att.QueueFree(); }   // web view export: earlier items stay until it is written
        av.Att = null; av.Held = null;
        var a = av.A;
        if (string.IsNullOrEmpty(path) || a?.Skel == null || !IsInstanceValid(a.Skel)) return;
        int bone = a.Skel.FindBone("r_prop"); if (bone < 0) bone = a.Skel.FindBone("r_hand");
        if (bone < 0) return;
        var m = PiBuildModel(path, Transform3D.Identity);
        if (m == null) return;
        if (!m.FindChildren("*", "MeshInstance3D", true, false).Any(x => x.Name != "Gizmo")) { m.QueueFree(); return; }
        foreach (var gi in m.FindChildren("*", "GeometryInstance3D", true, false).OfType<GeometryInstance3D>()) { gi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off; gi.VisibilityRangeBegin = 0; gi.VisibilityRangeEnd = 0; gi.ExtraCullMargin = 1f; }
        var att = new BoneAttachment3D { Name = "Held", BoneName = a.Skel.GetBoneName(bone) };
        a.Skel.AddChild(att);
        att.AddChild(m);
        av.Att = att; av.Held = m;
    }

    // muzzle-ish point of the held weapon (the far end of its model along the aim), else the right hand
    Vector3? DemMuzzle(DemPlayer p)
    {
        if (_dem == null || !_dem.Avs.TryGetValue(p.Ix, out var av) || av.Att == null || !IsInstanceValid(av.Att) || !av.Att.IsInsideTree()) return null;
        return av.Att.GlobalPosition;
    }

    public static string DemItemName(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        string f = System.IO.Path.GetFileNameWithoutExtension(path);
        foreach (var suf in new[] { ".entity", ".weapon", ".deployed", ".worldmodel" }) if (f.EndsWith(suf)) f = f[..^suf.Length];
        return f.Replace('_', ' ').Replace('.', ' ');
    }
    string DemHeldName(DemPlayer p, int t) => DemItemName(DemHeldPath(p, p.Held.At(t, 0)));

    // ------------------------------------------------------------------ transport
    void DemSeek(double ms)
    {
        if (_dem == null) return;
        _dem.Ms = Math.Clamp(ms, 0, _dem.D.DurationMs);
        _dem.LastMs = -1;
        _demBulletFollow = null;
        DemUpdate(0f, false);
    }
    void DemStep(int frames) { if (_dem == null) return; _dem.Playing = false; DemSeek(_dem.Ms + frames * 1000.0 / 30.0); }
    void DemWatch(int player)
    {
        if (_dem == null) return;
        if (player == _dem.Watch) return;
        _dem.Watch = player;
        DemCamBlendStart();
        _demBulletFollow = null;
        if (_dem.Cam == DemCamFree && player >= 0) { var p = DemPlayerPos(_dem.D.Players[player], _dem.Ms, out bool ok); if (ok) FocusEntity(p, 8f); }
        DemUiRefresh();
    }
}
