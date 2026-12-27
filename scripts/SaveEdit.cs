using Godot;
using AssetStudio;
using System;
using System.Collections.Generic;
using System.Linq;
using RustBuild.Save;
using GameObject = AssetStudio.GameObject;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;
using SVec = System.Numerics.Vector3;

namespace RustBuild;

// File ▸ Server Save: a Rust server's .sav (libs/RustSave) shown over the open map so a running server can keep its save
// after map edits. Every saved entity is drawn with its prefab:
//  - view layer: one RenderingServer MultiMesh per (prefab part, LOD) per 64 m cell near the camera / 256 m block further
//    out (the Server Spawns renderer, ServerSpawns.cs; models harvested with its SpWalk), so 150k+ entities stay cheap;
//    building blocks use their grade's skin + conditional models (BuildingBlocks.cs);
//  - an entity the user picks (and its children) is promoted to a real prefab node with a proxy Inst in EntProxySet
//    (never a world prefab, never sent to co-op) so the normal selection, outline, gizmo, undo and delete work on it;
//    players / sleepers are always nodes (player model in their worn clothes, lying when asleep).
// Parented entities sit under their parent's node (bone offsets are not resolved: drawn relative to the parent root).
// Saving writes moved / edited / deleted / copied entities back; untouched entities keep their exact bytes.
public partial class Main
{
    sealed class SavView
    {
        public SaveEntity E; public int Tpl = -1; public byte Cat; public byte Biome;
        public bool Promoted; public Inst Ins; public Node3D Pivot;
        public GTransform World;   // loaded world transform (Godot space)
        public GTransform Local;   // loaded local transform (relative to the parent entity)
        public Aabb Box; public bool HasBox;
    }
    sealed class SavTpl { public readonly List<SpPart>[] Lod = { new(), new(), new() }; public bool BiomeDep, Marker; public Aabb Box; public bool HasBox; public bool Empty => Lod[0].Count == 0 && Lod[1].Count == 0 && Lod[2].Count == 0; }

    static readonly HashSet<Inst> SavProxySet = new();
    SavFile _sav; string _savPath; SaveServerData _savSrv;   // _savSrv: the server's side databases next to the .sav (read-only)
    readonly List<SavView> _savV = new();
    readonly Dictionary<SaveEntity, SavView> _savOf = new();
    readonly Dictionary<Inst, SavView> _savByIns = new();
    readonly List<SavView> _savPromoted = new();
    Node3D _savRoot;
    readonly bool[] _savCatOn = Enumerable.Repeat(true, SaveClassify.CategoryCount).ToArray();
    bool _savShow = true, _savHarvesting, _savReady, _savDirtyView;
    readonly List<SavTpl> _savTpls = new();
    readonly Dictionary<(uint, int, int), int> _savTplOf = new();     // (prefab id, grade, biome) → template
    readonly Queue<(uint pid, int grade)> _savTplQueue = new(); int _savTplTotal;
    readonly Dictionary<(uint, int), List<SavView>> _savByKey = new();
    readonly Dictionary<(ulong, string), Rid> _savMeshRids = new();
    readonly List<Rid> _savCopied = new();
    readonly List<GodotObject> _savKeep = new();
    int[][] _savCell; int _savSide;
    readonly Dictionary<int, SpBuilt> _savBuiltCells = new(), _savBuiltBlocks = new();
    readonly HashSet<int> _savDirtyCells = new();
    Vector3 _savLastCam = new(float.NaN, 0, 0);
    int _savRidLive; ServerSpawnsTicker _savTicker;
    string _savLastMsg = ""; string _savMatchInfo = "";
    // × the graphics preset's vegetation draw distance (trees have no impostors here: far ones cost real vertices)
    static readonly float[] SavCatDist = { 1f, 0.6f, 0.6f, 1.1f, 0.6f, 0.6f, 0.6f, 0.9f, 0.4f, 0.45f, 0.25f, 0.5f, 0.3f, 0.2f, 0.3f, 0.5f, 0.25f, 0.25f, 0.7f, 0.4f, 0.4f };
    static readonly Color[] SavCatColor =
    {
        new(1f, 0.85f, 0.2f), new(1f, 0.4f, 0.3f), new(1f, 0.55f, 0.1f), new(0.7f, 0.7f, 0.75f), new(0.4f, 0.7f, 1f), new(0.55f, 0.4f, 0.25f), new(0.2f, 0.6f, 1f),
        new(0.2f, 0.9f, 0.9f), new(1f, 0.9f, 0.3f), new(0.2f, 0.8f, 0.2f), new(0.4f, 0.9f, 0.3f), new(0.7f, 0.7f, 0.7f), new(0.6f, 0.4f, 0.2f), new(0.9f, 0.8f, 0.2f),
        new(0.5f, 1f, 0.4f), new(0.8f, 0.2f, 0.2f), new(0.9f, 0.9f, 0.9f), new(0.8f, 0.6f, 1f), new(0.6f, 0.6f, 0.9f), new(0.95f, 0.3f, 0.85f), new(0.95f, 0.3f, 0.85f),
    };

    bool SavOpen => _sav != null;
    string SavMsg(string s) { _savLastMsg = s; if (_status != null) _status.Text = s; GD.Print("[sav] " + s); SavPanelRefresh(); return s; }

    static GTransform SavLocalXf(SaveEntity e)
    {
        var b = new Basis(UnityEulerToGodot(e.Rot.X, e.Rot.Y, e.Rot.Z));
        if (e.Scale is SVec s && s != SVec.One && s != SVec.Zero) b = b.ScaledLocal(new Vector3(s.X, s.Y, s.Z));
        return new GTransform(b, new Vector3(e.Pos.X, e.Pos.Y, -e.Pos.Z));
    }

    // ---------------------------------------------------------------- open / close / save
    FileDialog _savOpenDlg, _savSaveDlg;

    public void SavOpenDialog()
    {
        if (_world == null) { ShowNotice("Server Save", "Open the map this server uses first, then open its .sav file."); return; }
        if (_savOpenDlg == null)
        {
            _savOpenDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Open server save (.sav)", OkButtonText = "Open" };
            _savOpenDlg.AddFilter("*.sav", "Rust server save");
            _savOpenDlg.FileSelected += f => { _savOpenDlg.Hide(); SavOpenFileUi(f); };   // CancelButtons.cs: progress window with Cancel
            AddChild(_savOpenDlg);
        }
        _savOpenDlg.PopupCenteredRatio(0.7f);
    }

    public string SavOpenFile(string path)
    {
        string pre = SavOpenPre();
        if (pre != null) return pre;
        SavFile f; SaveServerData srv;
        try { (f, srv) = SavOpenRead(path); }
        catch (Exception ex) { ShowNotice("Server Save", "This file could not be read as a Rust server save:\n" + ex.Message); return SavMsg("could not read " + System.IO.Path.GetFileName(path) + ": " + ex.Message); }
        return SavOpenAttach(path, f, srv);
    }

    // Checks before a save is opened (null = go ahead).
    string SavOpenPre()
    {
        if (_world == null || world == null) return SavMsg("open a map first");
        if (_coopHost || _coopClient) return SavMsg("server saves can't be edited during a co-op session");
        if (SavOpen && SavIsDirty()) { ShowNotice("Server Save", "The open server save has unsaved changes. Save or close it first."); return SavMsg("unsaved changes in the open save"); }
        return null;
    }

    // The file and the server databases next to it: pure data, also run on a worker (SavOpenFileUi, CancelButtons.cs).
    (SavFile f, SaveServerData srv) SavOpenRead(string path)
    {
        var f = SavFile.Load(path);
        var p = pool;
        f.PrefabPath = id => p?.TryGet(id);
        f.Classify();
        SaveServerData srv = null;
        try { srv = SaveServerData.Load(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))); } catch (Exception ex) { GD.PrintErr("[sav] server databases: " + ex.Message); }
        return (f, srv);
    }

    string SavOpenAttach(string path, SavFile f, SaveServerData srv)
    {
        SavCloseNow();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _sav = f; _savPath = path;
        _savSrv = srv;
        if (_savSrv != null && (_savSrv.Found.Count > 0 || _savSrv.Errors.Count > 0)) GD.Print($"[sav] server databases: {string.Join(", ", _savSrv.Found)} — {_savSrv.Names.Count} names, {_savSrv.States.Count} player states, {_savSrv.Files.Count} files{(_savSrv.Errors.Count > 0 ? " | " + string.Join("; ", _savSrv.Errors) : "")}");
        var warn = SavMapMatch(f, path);
        _savRoot = new Node3D { Name = "ServerSave" };
        world.AddChild(_savRoot);
        foreach (var e in f.Entities) SavAddView(e);
        foreach (var v in _savV) SavComputeWorld(v);
        foreach (var v in _savV) if (v.E.IsPlayer) SavPromote(v);
        foreach (var kv in _savByKey) _savTplQueue.Enqueue(kv.Key);
        _savTplTotal = _savTplQueue.Count;
        SavEnsureTicker();
        int errs = f.Entities.Count(e => e.ParseError != null);
        var cc = f.CategoryCounts();
        SavMsg($"{System.IO.Path.GetFileName(path)}: {f.Entities.Count} entities ({string.Join(", ", Enumerable.Range(0, cc.Length).Where(i => cc[i] > 0).OrderByDescending(i => cc[i]).Take(6).Select(i => $"{cc[i]} {SaveClassify.CategoryNames[i].ToLowerInvariant()}"))}…) in {sw.ElapsedMilliseconds} ms — building {_savTplTotal} models…" + (errs > 0 ? $" ({errs} unreadable, kept as they are)" : ""));
        SavShowPanel();
        if (warn.Count > 0) ShowNotice("Server Save — check the map", string.Join("\n\n", warn));
        return _savLastMsg;
    }

    // The .sav names no map: compare the file names (server: <map>.<protocol>.sav next to <map>_<hash>.map or
    // <name>.<size>.<seed>.<protocol>.sav), the save version and where the entities are.
    List<string> SavMapMatch(SavFile f, string path)
    {
        var w = new List<string>();
        string sav = System.IO.Path.GetFileNameWithoutExtension(path);
        string map = string.IsNullOrEmpty(MapFile) ? "" : System.IO.Path.GetFileNameWithoutExtension(MapFile);
        string savStem = System.Text.RegularExpressions.Regex.Replace(sav, @"\.\d+$", "");
        string mapStem = System.Text.RegularExpressions.Regex.Replace(map, @"(_edited)+$", "");
        mapStem = System.Text.RegularExpressions.Regex.Replace(mapStem, @"_\d+$", "");
        mapStem = System.Text.RegularExpressions.Regex.Replace(mapStem, @"\.\d+$", "");
        bool nameOk = map == "" || string.Equals(savStem, mapStem, StringComparison.OrdinalIgnoreCase) || map.StartsWith(savStem, StringComparison.OrdinalIgnoreCase);
        var pm = System.Text.RegularExpressions.Regex.Match(sav, @"\.(\d{3,5})\.(\d+)\.\d+$");
        if (pm.Success && int.TryParse(pm.Groups[1].Value, out int psize) && psize != _heightSize) w.Add($"The save file name says a {psize} m map, but the open map is {_heightSize} m.");
        else if (!nameOk) w.Add($"The save ({sav}.sav) does not look like it belongs to the open map ({map}.map). Check you opened the right files.");
        if (f.Version != SavFile.CurrentSaveVersion) w.Add($"Save version {f.Version}; the current server writes {SavFile.CurrentSaveVersion}. The server still loads it (with a warning) — the version is kept as it is.");
        float half = _heightSize * 0.5f;
        int outside = f.Entities.Count(e => e.Parent == null && e.ParentUid == 0 && e.Category != SaveCategory.System && (Math.Abs(e.Pos.X) > half + 50 || Math.Abs(e.Pos.Z) > half + 50));
        int roots = Math.Max(1, f.Entities.Count(e => e.ParentUid == 0 && e.Category != SaveCategory.System));
        if (outside > roots / 20) w.Add($"{outside} entities lie outside this {_heightSize} m map — the save is probably for a different (bigger) map.");
        _savMatchInfo = $"Wipe {f.WipeId ?? "?"}, save version {f.Version}" + (f.HasDate ? $", saved {DateTimeOffset.FromUnixTimeSeconds(f.Date).UtcDateTime:yyyy-MM-dd HH:mm} UTC" : "");
        return w;
    }

    SavView SavAddView(SaveEntity e)
    {
        var v = new SavView { E = e, Cat = (byte)e.Category };
        _savV.Add(v); _savOf[e] = v;
        if (!e.IsPlayer)
        {
            var key = (e.PrefabId, e.IsBlock ? e.Grade : SavItemKey(e));
            if (!_savByKey.TryGetValue(key, out var l)) _savByKey[key] = l = new List<SavView>();
            l.Add(v);
        }
        return v;
    }

    // Dropped items share one prefab (generic_world: a sack, nothing at all on Ferrite), the game draws the item's own world model.
    // Their models are kept per item: the grade part of the key is -2 - index into this list (-1 = no block, no item).
    readonly List<int> _savItemIds = new(); readonly Dictionary<int, int> _savItemIx = new(); readonly Dictionary<int, string> _savItemModels = new();

    static int SavDroppedItemId(SaveEntity e)
    {
        if (e.Category != SaveCategory.DroppedItem) return 0;
        try
        {
            var t = e.HasTree ? e.Tree : PbMessage.Parse(e.OriginalBytes.ToArray(), 0, e.OriginalBytes.Length, SaveSchema.Entity);   // not kept: thousands of them
            return (int)(t.Sub("worldItem")?.Sub("item")?.GetInt("itemid") ?? 0);
        }
        catch { return 0; }
    }

    int SavItemKey(SaveEntity e)
    {
        int id = SavDroppedItemId(e);
        if (id == 0) return -1;
        if (!_savItemIx.TryGetValue(id, out int ix)) { _savItemIx[id] = ix = _savItemIds.Count; _savItemIds.Add(id); }
        return -2 - ix;
    }

    // The world model of an item, else the game's sack (null = the dropped item's prefab is drawn: on Unity it is that sack)
    const string SavSackPath = "assets/prefabs/misc/burlap sack/burlap sack.prefab";
    string SavItemModel(int id)
    {
        if (id == 0) return null;
        if (_savItemModels.TryGetValue(id, out var m)) return m;
        try
        {
            if (SavItemDef(id) is { } d && ResolveDataGo(d.Path) is GameObject go)
                foreach (var (cls, mb) in RootBehaviours(go))
                    if (cls == "ItemDefinition" && mb.ToType() is System.Collections.IDictionary f && RefPath(f["worldModelPrefab"]) is string p && ResolveDataGo(p) != null) { m = p; break; }
        }
        catch (Exception ex) { GD.Print($"[sav] item {id}: {ex.Message}"); }
        if (m == null && FerriteReady && ResolveDataGo(SavSackPath) != null) m = SavSackPath;
        return _savItemModels[id] = m;
    }

    void SavComputeWorld(SavView v)
    {
        v.Local = SavLocalXf(v.E);
        var w = v.Local; int guard = 0;
        for (var p = v.E.Parent; p != null && guard++ < 32; p = p.Parent) w = SavLocalXf(p) * w;
        v.World = w;
        v.Biome = (byte)BiomeAt(w.Origin.X, w.Origin.Z);
    }

    IUndoable _savSavedTop; bool _savSaved;   // written to disk: the newest undo step at that moment
    bool SavIsDirty()
    {
        if (_sav == null) return false;
        if (_savSaved) return _savSavedTop != (_undoTop > 0 ? _undoStack[_undoTop - 1] : null);
        if (_sav.IsDirty) return true;
        foreach (var v in _savPromoted) if (!v.E.Deleted && SavMovedLocal(v, out _)) return true;
        return false;
    }

    // Current local transform of a promoted entity (relative to its parent entity) and whether it moved since loading.
    bool SavMovedLocal(SavView v, out GTransform local)
    {
        local = v.Local;
        if (v.Pivot == null || !GodotObject.IsInstanceValid(v.Pivot)) return false;
        var pv = v.E.Parent != null && _savOf.TryGetValue(v.E.Parent, out var p) ? p : null;
        if (pv != null && pv.Promoted && v.Pivot.GetParent() == pv.Pivot) local = v.Pivot.Transform;
        else if (pv != null) local = pv.World.AffineInverse() * v.Pivot.GlobalTransform;
        else local = v.Pivot.GlobalTransform;
        // a child nobody touched: float noise of parent^-1 * world grows with the distance from the map centre
        float tol = pv != null ? 1e-4f + v.Pivot.GlobalPosition.Length() * 1e-6f : 1e-4f;
        return !SavXfNear(local, v.Local, tol);
    }

    static bool SavXfNear(GTransform a, GTransform b, float tol) =>
        a.Origin.DistanceTo(b.Origin) < tol && (a.Basis.X - b.Basis.X).Length() < 1e-4f && (a.Basis.Y - b.Basis.Y).Length() < 1e-4f && (a.Basis.Z - b.Basis.Z).Length() < 1e-4f;

    // Moved nodes → entity pos/rot (an entity moved back to where it was keeps its original values).
    int SavSyncTransforms()
    {
        int n = 0;
        foreach (var v in _savPromoted)
        {
            if (v.E.Deleted) continue;
            if (!SavMovedLocal(v, out var local)) { SavRestoreTransform(v); continue; }
            // components that did not change keep their exact original value (a pure move leaves the rotation alone)
            var o = _savOrigXf.TryGetValue(v.E, out var ox) ? ox : (v.E.Pos, v.E.Rot);
            static float Keep(float now, float was) => Math.Abs(now - was) < 1e-4f ? was : now;
            var pos = new SVec(Keep(local.Origin.X, o.Item1.X), Keep(local.Origin.Y, o.Item1.Y), Keep(-local.Origin.Z, o.Item1.Z));
            var rot = o.Item2;
            var lb = local.Basis; var ob = v.Local.Basis;
            if ((lb.X - ob.X).Length() > 1e-4f || (lb.Y - ob.Y).Length() > 1e-4f || (lb.Z - ob.Z).Length() > 1e-4f)
            {
                var eu = GodotQuatToUnityEuler(lb.Orthonormalized().GetRotationQuaternion());
                rot = new SVec(eu.X, eu.Y, eu.Z);
            }
            v.E.SetTransform(pos, rot);
            n++;
        }
        return n;
    }
    Dictionary<SaveEntity, (SVec pos, SVec rot)> _savOrigXf = new();
    void SavRestoreTransform(SavView v)
    {
        if (_savOrigXf.TryGetValue(v.E, out var o) && (v.E.Pos != o.pos || v.E.Rot != o.rot)) { v.E.SetTransform(o.pos, o.rot); v.E.CleanIfUnchanged(); }
    }

    public void SavSaveMenu(bool saveAs)
    {
        if (!SavOpen) { ShowNotice("Server Save", "No server save is open."); return; }
        if (!saveAs) { SlowOp("Saving server save", () => SavSaveTo(_savPath), System.IO.Path.GetFileName(_savPath)); return; }
        if (_savSaveDlg == null)
        {
            _savSaveDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Save server save as", OkButtonText = "Save" };
            _savSaveDlg.AddFilter("*.sav", "Rust server save");
            _savSaveDlg.FileSelected += f => { _savSaveDlg.Hide(); if (!f.EndsWith(".sav", StringComparison.OrdinalIgnoreCase)) f += ".sav"; SlowOp("Saving server save", () => SavSaveTo(f), System.IO.Path.GetFileName(f)); };
            AddChild(_savSaveDlg);
        }
        _savSaveDlg.CurrentFile = System.IO.Path.GetFileName(_savPath);
        _savSaveDlg.CurrentDir = System.IO.Path.GetDirectoryName(_savPath);
        _savSaveDlg.PopupCenteredRatio(0.7f);
    }

    // Saving over the file it was opened from keeps one <name>.sav.bak of the original first.
    public string SavSaveTo(string path)
    {
        if (!SavOpen) return SavMsg("no server save open");
        int moved = SavSyncTransforms();
        try
        {
            if (System.IO.Path.GetFullPath(path) == System.IO.Path.GetFullPath(_savPath) && System.IO.File.Exists(path) && !System.IO.File.Exists(path + ".bak"))
                System.IO.File.Copy(path, path + ".bak");
            _sav.Save(path);
        }
        catch (Exception ex) { ShowNotice("Server Save", "Could not save:\n" + ex.Message); return SavMsg("save failed: " + ex.Message); }
        _savPath = path;
        _savSaved = true; _savSavedTop = _undoTop > 0 ? _undoStack[_undoTop - 1] : null;
        int edited = _sav.Entities.Count(e => e.IsDirty && !e.IsNew), del = _sav.Entities.Count(e => e.Deleted), added = _sav.Entities.Count(e => e.IsNew && !e.Deleted);
        return SavMsg($"saved {System.IO.Path.GetFileName(path)}: {_sav.Count} entities ({edited} edited incl. {moved} moved, {added} added, {del} deleted)");
    }

    public void SavCloseMenu()
    {
        if (!SavOpen) return;
        if (SavIsDirty())
        {
            var d = new ConfirmationDialog { Title = "Close server save", DialogText = "The server save has unsaved changes. Close it anyway (changes are lost)?", OkButtonText = "Close without saving" };
            AddChild(d); d.Confirmed += () => { SavCloseNow(); d.QueueFree(); }; d.Canceled += d.QueueFree;
            d.PopupCentered();
            return;
        }
        SavCloseNow();
    }

    // Map teardown: the save belongs to the old map; unsaved edits go to a recovery copy in the user data folder.
    void SavCloseForTeardown()
    {
        if (!SavOpen) return;
        if (SavIsDirty())
        {
            try
            {
                string dir = UserFile("sav_recovery");
                System.IO.Directory.CreateDirectory(dir);
                SavSyncTransforms();
                string p = System.IO.Path.Combine(dir, System.IO.Path.GetFileNameWithoutExtension(_savPath) + $".unsaved-{DateTime.Now:yyyyMMdd-HHmmss}.sav");
                using (var fs = System.IO.File.Create(p)) _sav.WriteTo(fs);
                GD.Print($"[sav] map closed with unsaved save edits: kept in {p}");
            }
            catch (Exception ex) { GD.PrintErr("[sav] recovery copy failed: " + ex.Message); }
        }
        SavCloseNow();
    }

    public void SavCloseNow()
    {
        SavDropUndoSteps();
        SavFreeBuilt();
        foreach (var r in _savCopied) RenderingServer.FreeRid(r);
        _savCopied.Clear(); _savMeshRids.Clear(); _savKeep.Clear(); _savTpls.Clear(); _savTplOf.Clear(); _savTplQueue.Clear(); _savByKey.Clear();
        foreach (var ins in SavProxySet) { EntProxySet.Remove(ins); _selection.Remove(ins); }
        if (_selected != null && SavProxySet.Contains(_selected)) SetPrimaryBox(_selection.Count > 0 ? _selection[^1] : null);
        SavProxySet.Clear(); _savByIns.Clear(); _savPromoted.Clear(); _savV.Clear(); _savOf.Clear(); _savOrigXf.Clear();
        if (_savRoot != null && GodotObject.IsInstanceValid(_savRoot)) _savRoot.QueueFree();
        _savRoot = null; _savCell = null; _savReady = false; _savDirtyCells.Clear();
        SavNpcStandins();
        if (_savTicker != null && GodotObject.IsInstanceValid(_savTicker)) { _savTicker.OnTick = null; _savTicker.OnExit = null; _savTicker.QueueFree(); }
        _savTicker = null;
        bool had = _sav != null;
        _savSaved = false; _savSavedTop = null; _sav = null; _savPath = null; _savSrv = null;
        if (had) { SavMsg("server save closed"); SavInspHide(); SavCheckHide(); }
        SavPanelRefresh();
    }

    // Undo steps that touch the closed save (its edits, moves of its nodes) are dropped from the history.
    void SavDropUndoSteps()
    {
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        bool Touches(object op, int depth)
        {
            if (op is SavOp) return true;
            if (op == null || depth > 6) return false;
            foreach (var f in op.GetType().GetFields(flags))
            {
                var val = f.GetValue(op);
                if (val is Inst i && SavProxySet.Contains(i)) return true;
                if (val is System.Collections.IEnumerable en && val is not string)
                    foreach (var x in en) { if (x is Inst xi && SavProxySet.Contains(xi)) return true; if (x is IUndoable u && Touches(u, depth + 1)) return true; }
            }
            return false;
        }
        int before = _undoStack.Count;
        for (int i = _undoStack.Count - 1; i >= 0; i--)
            if (Touches(_undoStack[i], 0)) { _undoStack.RemoveAt(i); if (i < _undoTop) _undoTop--; }
        _undoTop = Math.Clamp(_undoTop, 0, _undoStack.Count);
        if (before != _undoStack.Count) GD.Print($"[sav] dropped {before - _undoStack.Count} undo step(s) of the closed save");
    }

    void SavEnsureTicker()
    {
        if (_savTicker != null && GodotObject.IsInstanceValid(_savTicker)) return;
        _savTicker = new ServerSpawnsTicker { Name = "SaveEditTicker", OnTick = SavTick, OnExit = () => { SavFreeBuilt(); foreach (var r in _savCopied) RenderingServer.FreeRid(r); _savCopied.Clear(); } };
        AddChild(_savTicker);
    }

    // ---------------------------------------------------------------- per frame: models, then cells
    double _savUi;
    void SavTick(double dt)
    {
        if (_sav == null || SpMapBusy) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double budget = SpPreset <= 1 ? 6 : 10;
        if (_savTplQueue.Count > 0)
        {
            while (_savTplQueue.Count > 0 && sw.Elapsed.TotalMilliseconds < 90) SavBuildTemplates(_savTplQueue.Dequeue());   // one-off: ~10 fps while the models load
            if (_savTplQueue.Count > 0) { if ((_savUi += dt) > 0.25) { _savUi = 0; SavMsg($"building models {_savTplTotal - _savTplQueue.Count}/{_savTplTotal}…"); } return; }
            SavIndexCells();
            _savReady = true; _savDirtyView = true;
            SavNpcStandins();
            var cc = _sav.CategoryCounts();
            SavMsg($"server save ready: {_sav.Count} entities, {_savTpls.Count} models ({string.Join(", ", Enumerable.Range(0, cc.Length).Where(i => cc[i] > 0).OrderByDescending(i => cc[i]).Select(i => $"{cc[i]} {SaveClassify.CategoryNames[i].ToLowerInvariant()}"))})");
        }
        if (!_savReady || _cam == null) return;
        if (!_savShow) { if (_savBuiltCells.Count + _savBuiltBlocks.Count > 0) SavFreeBuilt(); return; }
        var cp = _cam.GlobalPosition;
        if (!_savDirtyView && _savDirtyCells.Count == 0 && cp.DistanceTo(_savLastCam) < 4f) return;
        _savLastCam = cp;
        _savDirtyView = !SavStream(cp, sw, budget);
    }

    void SavBuildTemplates((uint pid, int grade) key)
    {
        if (!_savByKey.TryGetValue(key, out var list) || list.Count == 0) return;
        string path = pool?.TryGet(key.pid);
        var biomes = list.GroupBy(v => v.Biome).OrderByDescending(g => g.Count()).Select(g => (int)g.Key).ToList();
        int cat = list[0].Cat;
        string item = key.grade <= -2 ? SavItemModel(_savItemIds[-2 - key.grade]) : null;
        var first = item != null ? SavHarvest(item, -1, biomes[0], cat) : null;
        if (first != null && !first.Marker) path = item; else first = SavHarvest(path, key.grade, biomes[0], cat);
        int t0 = _savTpls.Count; _savTpls.Add(first);
        _savTplOf[(key.pid, key.grade, biomes[0])] = t0;
        if (first.BiomeDep) foreach (int b in biomes.Skip(1)) { _savTplOf[(key.pid, key.grade, b)] = _savTpls.Count; _savTpls.Add(SavHarvest(path, key.grade, b, cat)); }
        foreach (var v in list)
        {
            v.Tpl = first.BiomeDep && _savTplOf.TryGetValue((key.pid, key.grade, v.Biome), out int t) ? t : t0;
            var tp = _savTpls[v.Tpl];
            if (tp.HasBox) { v.Box = v.World * tp.Box; v.HasBox = true; }
        }
    }

    SavTpl SavHarvest(string path, int grade, int biome, int cat)
    {
        var tpl = new SavTpl();
        int keepBiome = _curBiome;
        _savHarvesting = true;
        try
        {
            var go = path != null ? ResolveDataGo(path) : null;
            if (go != null)
            {
                var rs = PrefabRootScale(go);
                var rootXf = rs == Vector3.One ? GTransform.Identity : new GTransform(Basis.Identity.ScaledLocal(rs), Vector3.Zero);
                var bi = grade >= 0 ? BlockInfoFor(go, path) : null;
                string sp = bi != null ? BlockSkinPath(bi, path, grade) : null;
                var sgo = sp != null ? ResolveDataGo(sp) : null;
                if (sgo != null)
                {
                    var scan = FerriteReady && FerriteHasPrefab(sp) ? ScanSkinFerrite(sp) : ScanSkin(sgo, sp);
                    bool skinBuild = _blockSkinBuild; _blockSkinBuild = true;   // as AddBlockSkin (BuildingBlocks.cs)
                    var names = scan.SkipNames.Where(n => _ferriteSkinSkip.Add(n)).ToList();
                    try
                    {
                        SavHarvestInto(sgo, tpl, biome, rootXf, scan.Skip);
                        foreach (var (cp, cxf) in scan.Conds) if (ResolveDataGo(cp) is GameObject cgo) SavHarvestInto(cgo, tpl, biome, rootXf * cxf, null);
                    }
                    finally { _blockSkinBuild = skinBuild; foreach (var n in names) _ferriteSkinSkip.Remove(n); }
                }
                else
                {
                    SavHarvestInto(go, tpl, biome, rootXf, null);
                    if (tpl.Empty && VisualProxyPath(go, path) is string proxy && ResolveDataGo(proxy) is GameObject pgo) SavHarvestInto(pgo, tpl, biome, rootXf, null);
                }
            }
        }
        catch (Exception ex) { GD.Print($"[sav] model {path}: {ex.Message}"); }
        finally { _savHarvesting = false; _curBiome = keepBiome; _biomeVisSkip.Clear(); _biomeVisKeep.Clear(); }
        if (tpl.Empty) SavMarker(tpl, cat);
        return tpl;
    }

    void SavHarvestInto(GameObject root, SavTpl tpl, int biome, GTransform rootXf, HashSet<long> skip)
    {
        _curBiome = biome; _biomeVisSkip.Clear(); _biomeVisKeep.Clear();
        if (skip != null) foreach (var p in skip) _biomeVisSkip.Add(p);
        var raw = new List<SpRaw>();
        bool dep = false; int budget = 4000;
        if (FShimPrefabPathOf(root) is string fpath)   // Ferrite: the shim has no meshes (ServerSpawns.cs SpHarvestInto)
        {
            SpWalkFerrite(fpath, raw, ref dep);
            for (int i = 0; i < raw.Count; i++) { var rp = raw[i]; rp.Xf = rootXf * rp.Xf; raw[i] = rp; }
        }
        else SpWalk(root, rootXf, true, -1, false, raw, ref dep, ref budget, new HashSet<long>());
        tpl.BiomeDep |= dep;
        static long Q(float v) => (long)Math.Round(v * 100f);
        var seen = new HashSet<(ulong, int, long, long, long, long, long)>();
        raw.RemoveAll(rp => !seen.Add((rp.Am.GetInstanceId(), rp.Level, Q(rp.Xf.Origin.X), Q(rp.Xf.Origin.Y), Q(rp.Xf.Origin.Z), Q(rp.Xf.Basis.X.X + rp.Xf.Basis.Y.Y * 3f), Q(rp.Xf.Basis.Z.X - rp.Xf.Basis.X.Z))));
        var levels = raw.Where(r => r.Level >= 0).Select(r => r.Level).Distinct().OrderBy(x => x).ToList();
        int n = levels.Count;
        int[] pick = n == 0 ? new[] { -1, -1, -1 } : new[] { levels[0], levels[Math.Min(1, n - 1)], levels[n - 1] };
        for (int r = 0; r < 3; r++)
            foreach (var rp in raw)
                if (rp.Level < 0 || rp.Level == pick[r])
                {
                    var mr = SavMeshRid(rp);
                    int verts = 0; for (int si = 0; si < rp.Am.GetSurfaceCount(); si++) verts += rp.Am.SurfaceGetArrayLen(si);
                    tpl.Lod[r].Add(new SpPart { Mesh = mr.mesh, Override = mr.over, Local = rp.Xf, Shadow = rp.Shadow, Verts = verts });
                    if (r == 0) { var bb = rp.Xf * rp.Am.GetAabb(); tpl.Box = tpl.HasBox ? tpl.Box.Merge(bb) : bb; tpl.HasBox = true; }
                }
    }

    (Rid mesh, Rid over) SavMeshRid(SpRaw r)
    {
        _savKeep.Add(r.Am); foreach (var m in r.Mats) _savKeep.Add(m);
        if (r.Mats.Length == 1) return (r.Am.GetRid(), r.Mats[0].GetRid());
        var key = (r.Am.GetInstanceId(), string.Join(",", r.Mats.Select(m => m.GetInstanceId())));
        if (_savMeshRids.TryGetValue(key, out var rid)) return (rid, default);
        rid = RenderingServer.MeshCreate();
        for (int i = 0; i < r.Mats.Length; i++)
        {
            RenderingServer.MeshAddSurface(rid, RenderingServer.MeshGetSurface(r.Am.GetRid(), i));
            RenderingServer.MeshSurfaceSetMaterial(rid, i, r.Mats[i].GetRid());
        }
        _savCopied.Add(rid);
        _savMeshRids[key] = rid;
        return (rid, default);
    }

    // Nothing renderable (server-only entity, empty prefab): a small capsule in the category colour.
    void SavMarker(SavTpl tpl, int cat)
    {
        tpl.Marker = true;
        var key = ((ulong)cat, "savmarker");
        if (!_savMeshRids.TryGetValue(key, out var rid))
        {
            var mat = new StandardMaterial3D { AlbedoColor = SavCatColor[cat], ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded };
            var cm = new CapsuleMesh { Radius = 0.3f, Height = 1.2f, RadialSegments = 8, Rings = 2, Material = mat };
            _savKeep.Add(cm); _savKeep.Add(mat);
            rid = _savMeshRids[key] = cm.GetRid();
        }
        var part = new SpPart { Mesh = rid, Local = new GTransform(Basis.Identity, new Vector3(0, 0.6f, 0)), Shadow = false };
        for (int r = 0; r < 3; r++) tpl.Lod[r].Add(part);
        tpl.Box = new Aabb(new Vector3(-0.3f, 0f, -0.3f), new Vector3(0.6f, 1.2f, 0.6f)); tpl.HasBox = true;
    }

    int SavCellOf(Vector3 o)
    {
        float half = _heightSize * 0.5f;
        int cx = Math.Clamp((int)((o.X + half) / SpCellSize), 0, _savSide - 1), cz = Math.Clamp((int)((o.Z + half) / SpCellSize), 0, _savSide - 1);
        return cz * _savSide + cx;
    }

    void SavIndexCells()
    {
        _savSide = Math.Max(1, (int)Math.Ceiling(_heightSize / SpCellSize));
        var lists = new List<int>[_savSide * _savSide];
        for (int i = 0; i < _savV.Count; i++)
        {
            var v = _savV[i];
            if (v.Tpl < 0 || v.E.Category == SaveCategory.System) continue;
            (lists[SavCellOf(v.World.Origin)] ??= new List<int>()).Add(i);
        }
        _savCell = new int[lists.Length][];
        for (int c = 0; c < lists.Length; c++) _savCell[c] = lists[c] == null ? Array.Empty<int>() : lists[c].OrderBy(i => _savV[i].Tpl).ToArray();
    }

    // The view of one entity changed (promoted / deleted / restored): its cell and block are rebuilt.
    void SavTouch(SavView v) { if (_savCell != null) _savDirtyCells.Add(SavCellOf(v.World.Origin)); }

    bool SavDrawn(SavView v) => !v.E.Deleted && !v.Promoted && v.Tpl >= 0 && _savCatOn[v.Cat];

    bool SavStream(Vector3 cp, System.Diagnostics.Stopwatch sw, double budget)
    {
        float half = _heightSize * 0.5f, maxD = SpDrawDist, l0 = SpLod0, l1 = SpLod1, nearR = l1 + SpCellSize;
        float dy = Math.Max(0f, cp.Y - SampleTerrain(cp.X, cp.Z));
        int bSide = (_savSide + SpBlockCells - 1) / SpBlockCells; float bSize = SpCellSize * SpBlockCells;
        int Mask(float d) { int m = 0; for (int c = 0; c < SaveClassify.CategoryCount; c++) if (_savCatOn[c] && d < SavCatDist[c] * maxD) m |= 1 << c; return m; }
        var dirtyBlocks = new HashSet<int>(_savDirtyCells.Select(k => (k / _savSide / SpBlockCells) * bSide + (k % _savSide) / SpBlockCells));
        var want = new List<(float d, bool block, int key, int lod, int mask)>();
        var wantCells = new HashSet<int>(); var wantBlocks = new HashSet<int>();
        for (int bz = 0; bz < bSide; bz++)
            for (int bx = 0; bx < bSide; bx++)
            {
                float x0 = -half + bx * bSize, z0 = -half + bz * bSize;
                float d = SpRectDist(cp, dy, x0, z0, bSize);
                if (d > maxD * 1.1f) continue;
                if (d > nearR)
                {
                    int m = Mask(d); if (m == 0) continue;
                    int key = bz * bSide + bx; wantBlocks.Add(key);
                    if (!_savBuiltBlocks.TryGetValue(key, out var bb) || bb.Mask != m || dirtyBlocks.Contains(key)) want.Add((d, true, key, 2, m));
                    continue;
                }
                for (int cz = bz * SpBlockCells; cz < Math.Min(_savSide, (bz + 1) * SpBlockCells); cz++)
                    for (int cx = bx * SpBlockCells; cx < Math.Min(_savSide, (bx + 1) * SpBlockCells); cx++)
                    {
                        int key = cz * _savSide + cx;
                        if (_savCell[key].Length == 0) continue;
                        float dc = SpRectDist(cp, dy, -half + cx * SpCellSize, -half + cz * SpCellSize, SpCellSize);
                        int m = Mask(dc);
                        if (dc > maxD || m == 0) continue;
                        int lod = dc < l1 ? -1 : 2;
                        wantCells.Add(key);
                        if (!_savBuiltCells.TryGetValue(key, out var bc) || bc.Lod != lod || bc.Mask != m || (lod == -1 && bc.Cam.DistanceTo(cp) > 5f) || _savDirtyCells.Contains(key)) want.Add((dc, false, key, lod, m));
                    }
            }
        foreach (var k in _savBuiltCells.Keys.Where(k => !wantCells.Contains(k)).ToList()) { SpFreeBuiltSav(_savBuiltCells[k]); _savBuiltCells.Remove(k); }
        foreach (var k in _savBuiltBlocks.Keys.Where(k => !wantBlocks.Contains(k)).ToList()) { SpFreeBuiltSav(_savBuiltBlocks[k]); _savBuiltBlocks.Remove(k); }
        want.Sort((a, b) => a.d.CompareTo(b.d));
        var scenario = GetWorld3D().Scenario; bool shadows = SpShadows;
        foreach (var w in want)
        {
            if (sw.Elapsed.TotalMilliseconds > budget) return false;   // dirty cells stay dirty: rebuilt next frame
            IEnumerable<int> idx;
            if (w.block)
            {
                int bx = w.key % bSide, bz = w.key / bSide; var l = new List<int>();
                for (int cz = bz * SpBlockCells; cz < Math.Min(_savSide, (bz + 1) * SpBlockCells); cz++)
                    for (int cx = bx * SpBlockCells; cx < Math.Min(_savSide, (bx + 1) * SpBlockCells); cx++) l.AddRange(_savCell[cz * _savSide + cx]);
                idx = l;
            }
            else idx = _savCell[w.key];
            var dict = w.block ? _savBuiltBlocks : _savBuiltCells;
            if (dict.TryGetValue(w.key, out var old)) SpFreeBuiltSav(old);
            var built = new SpBuilt { Lod = w.lod, Mask = w.mask, Cam = cp };
            SavBuildMultimeshes(idx, w.lod, w.mask, scenario, shadows, built, cp, l0, l1);
            dict[w.key] = built;
        }
        _savDirtyCells.Clear();
        return true;
    }

    void SavBuildMultimeshes(IEnumerable<int> idx, int lod, int mask, Rid scenario, bool shadows, SpBuilt built, Vector3 cp, float l0, float l1)
    {
        int InstLod(int i) { if (lod >= 0) return lod; float d = _savV[i].World.Origin.DistanceTo(cp); return d < l0 ? 0 : d < l1 ? 1 : 2; }
        foreach (var grp in idx.Where(i => (mask & (1 << _savV[i].Cat)) != 0 && SavDrawn(_savV[i])).GroupBy(i => (_savV[i].Tpl, InstLod(i))))
        {
            var tpl = _savTpls[grp.Key.Item1];
            int lv = grp.Key.Item2;
            bool sh = shadows && (lv == 0 || (lv == 1 && SpPreset >= 3));
            var ids = grp.ToArray();
            built.Objects += ids.Length;
            foreach (var part in tpl.Lod[lv])
            {
                var buf = new float[ids.Length * 12];
                for (int k = 0; k < ids.Length; k++)
                {
                    var t = _savV[ids[k]].World * part.Local;
                    var b = t.Basis; int o = k * 12;
                    buf[o] = b.Row0.X; buf[o + 1] = b.Row0.Y; buf[o + 2] = b.Row0.Z; buf[o + 3] = t.Origin.X;
                    buf[o + 4] = b.Row1.X; buf[o + 5] = b.Row1.Y; buf[o + 6] = b.Row1.Z; buf[o + 7] = t.Origin.Y;
                    buf[o + 8] = b.Row2.X; buf[o + 9] = b.Row2.Y; buf[o + 10] = b.Row2.Z; buf[o + 11] = t.Origin.Z;
                }
                var mm = RenderingServer.MultimeshCreate();
                RenderingServer.MultimeshAllocateData(mm, ids.Length, RenderingServer.MultimeshTransformFormat.Transform3D);
                RenderingServer.MultimeshSetMesh(mm, part.Mesh);
                RenderingServer.MultimeshSetBuffer(mm, buf);
                var inst = RenderingServer.InstanceCreate2(mm, scenario);
                RenderingServer.InstanceGeometrySetCastShadowsSetting(inst, sh && part.Shadow ? RenderingServer.ShadowCastingSetting.On : RenderingServer.ShadowCastingSetting.Off);
                if (part.Override.IsValid) RenderingServer.InstanceGeometrySetMaterialOverride(inst, part.Override);
                built.Rids.Add(inst); built.Rids.Add(mm); built.Verts += (long)part.Verts * ids.Length;
                _savRidLive += 2;
            }
        }
    }

    void SpFreeBuiltSav(SpBuilt b) { foreach (var r in b.Rids) RenderingServer.FreeRid(r); _savRidLive -= b.Rids.Count; b.Rids.Clear(); }

    void SavFreeBuilt()
    {
        foreach (var b in _savBuiltCells.Values) SpFreeBuiltSav(b);
        foreach (var b in _savBuiltBlocks.Values) SpFreeBuiltSav(b);
        _savBuiltCells.Clear(); _savBuiltBlocks.Clear();
        _savLastCam = new Vector3(float.NaN, 0, 0);
    }

    // ---------------------------------------------------------------- promotion to real nodes (selection / gizmo / undo)
    Node3D SavBuildVisual(SavView v)
    {
        var e = v.E; string path = e.Path;
        Node3D node = null;
        try
        {
            if (e.IsPlayer)
            {
                node = SavPlayerModel(e);   // OutfitUses.cs: player body + worn items
                if (SavPlayerSleeping(e))
                    node.Transform = new GTransform(new Basis(Vector3.Right, -Mathf.Pi * 0.5f), new Vector3(0, 0.25f, 0));
                var lbl = new Label3D { Name = "SavLabel", Text = (e.PlayerName ?? "player") + (SavPlayerSleeping(e) ? " (sleeping)" : ""), Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, FixedSize = true, PixelSize = 0.0012f, FontSize = 22, OutlineSize = 6, Position = new Vector3(0, 2.1f, 0), Modulate = new Color(1f, 0.9f, 0.5f), NoDepthTest = true };
                var holder = new Node3D { Name = "Player" }; holder.AddChild(node); holder.AddChild(lbl);
                return holder;
            }
            GameObject go = null;
            if (SavItemModel(SavDroppedItemId(e)) is string item)   // a dropped item: its own model, else its prefab
            {
                var igo = ResolveDataGo(item); var irs = PrefabRootScale(igo);
                node = PlacePrefabXf(igo, item, new GTransform(irs == Vector3.One ? Basis.Identity : Basis.Identity.ScaledLocal(irs), Vector3.Zero));
                if (node != null && CountMeshes(node) == 0) { node.Free(); node = null; }
            }
            if (node == null) go = path != null ? ResolveDataGo(path) : null;
            if (go != null)
            {
                var rs = PrefabRootScale(go);
                _blockBuildGrade = e.IsBlock ? e.Grade : 0;
                try { node = PlacePrefabXf(go, path, new GTransform(rs == Vector3.One ? Basis.Identity : Basis.Identity.ScaledLocal(rs), Vector3.Zero)); }
                finally { _blockBuildGrade = 0; }
            }
        }
        catch (Exception ex) { GD.PrintErr($"[sav] model {path}: {ex.Message}"); node = null; }
        if (node == null || CountMeshes(node) == 0)
        {
            node?.QueueFree();
            node = new Node3D { Name = "SavMarker" };
            node.AddChild(new MeshInstance3D { Mesh = new CapsuleMesh { Radius = 0.3f, Height = 1.2f }, Position = new Vector3(0, 0.6f, 0), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = new StandardMaterial3D { AlbedoColor = SavCatColor[v.Cat], ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded } });
        }
        return node;
    }

    static bool SavPlayerSleeping(SaveEntity e) { try { return ((e.Tree.Sub("basePlayer")?.GetInt("playerFlags") ?? 0) & 0x10) != 0; } catch { return false; } }

    void SavPromote(SavView v)
    {
        if (v.Promoted || v.E.Deleted || _savRoot == null) return;
        var e = v.E;
        if (!_savOrigXf.ContainsKey(e)) _savOrigXf[e] = (e.Pos, e.Rot);
        var pv = e.Parent != null && _savOf.TryGetValue(e.Parent, out var p) ? p : null;
        var pivot = new Node3D { Name = $"sav_{e.Uid}" };
        if (pv != null && pv.Promoted && pv.Pivot != null) { pv.Pivot.AddChild(pivot); pivot.Transform = v.Local; }
        else { _savRoot.AddChild(pivot); pivot.GlobalTransform = pv != null ? pv.World * v.Local : v.World; }
        var vis = SavBuildVisual(v); vis.SetMeta("sav_grade", e.Grade);
        pivot.AddChild(vis);
        string path = e.Path;
        var ins = new Inst { Node = pivot, Id = e.PrefabId, MapIndex = -1, IsNew = true, NewPath = path ?? $"prefab#{e.PrefabId}" };
        EntProxySet.Add(ins); SavProxySet.Add(ins); _savByIns[ins] = v;
        v.Promoted = true; v.Ins = ins; v.Pivot = pivot;
        _savPromoted.Add(v);
        pivot.Visible = _savShow && _savCatOn[v.Cat];
        SavTouch(v);
        foreach (var c in e.Children)
        {
            if (!_savOf.TryGetValue(c, out var cv) || c.Deleted) continue;
            if (cv.Promoted && cv.Pivot != null && cv.Pivot.GetParent() == _savRoot) cv.Pivot.Reparent(pivot, true);
            else SavPromote(cv);
        }
    }

    SavView SavViewOf(Inst ins) => ins != null && _savByIns.TryGetValue(ins, out var v) ? v : null;

    List<SavView> SavSelected()
    {
        var l = new List<SavView>();
        foreach (var i in _selection) if (SavViewOf(i) is SavView v && !v.E.Deleted && !l.Contains(v)) l.Add(v);
        if (SavViewOf(_selected) is SavView s && !s.E.Deleted && !l.Contains(s)) l.Add(s);
        return l;
    }

    // Selected entities without their selected ancestors (moving / deleting a parent takes its children along).
    List<SavView> SavSelectedRoots()
    {
        var sel = SavSelected(); var set = new HashSet<SaveEntity>(sel.Select(v => v.E));
        return sel.Where(v => { for (var p = v.E.Parent; p != null; p = p.Parent) if (set.Contains(p)) return false; return true; }).ToList();
    }

    void SavSelectViews(List<SavView> vs)
    {
        foreach (var v in vs) SavPromote(v);
        _selection.RemoveAll(i => SavProxySet.Contains(i));
        foreach (var v in vs) if (v.Ins != null && !v.E.Deleted) _selection.Add(v.Ins);
        SetPrimaryBox(vs.Count > 0 ? vs[^1].Ins : null);
    }

    // ---------------------------------------------------------------- picking
    void SavAddPickHits(Vector3 from, Vector3 dir, List<(Inst ins, float t)> hits)
    {
        if (_sav == null || !_savShow) return;
        foreach (var v in _savPromoted)
        {
            if (v.E.Deleted || !_savCatOn[v.Cat] || v.Ins == null || _selHidden.Contains(v.Ins) || v.Pivot == null || !v.Pivot.IsInsideTree()) continue;
            if (!InstanceAabb(v.Ins, out var bb)) continue;
            if (RayAabb(from, dir, bb, out float t)) hits.Add((v.Ins, Mathf.Max(t, 0f)));
        }
        if (!_savReady) return;
        float maxD = SpDrawDist * 1.1f, best = float.MaxValue; SavView bv = null;
        foreach (var v in _savV)
        {
            if (!v.HasBox || !SavDrawn(v)) continue;
            var bb = v.Box;
            if (v.E.Category is SaveCategory.Tree or SaveCategory.Bush)   // trunk, not the whole crown
            {
                var c = bb.GetCenter(); var s = bb.Size; bb = new Aabb(new Vector3(c.X - s.X * 0.15f, bb.Position.Y, c.Z - s.Z * 0.15f), new Vector3(s.X * 0.3f, s.Y, s.Z * 0.3f));
            }
            if (bb.GetCenter().DistanceSquaredTo(from) > maxD * maxD) continue;
            if (RayAabb(from, dir, bb, out float t) && t > 0f && t < best) { best = t; bv = v; }
        }
        if (bv == null) return;
        if (RayTerrain(from, dir, out var th) && th.DistanceTo(from) < best - 1f) return;   // behind a hill
        if (hits.Count > 0 && hits.Min(h => h.t) < best - 0.5f && !hits.Any(h => SavProxySet.Contains(h.ins))) return;   // something of the map is in front
        SavPromote(bv);
        if (bv.Ins != null) hits.Add((bv.Ins, best));
    }

    // ---------------------------------------------------------------- undo
    sealed class SavOp : IUndoable
    {
        readonly Action undo, redo; readonly string label;
        public SavOp(string label, Action undo, Action redo) { this.label = label; this.undo = undo; this.redo = redo; }
        public string Label => label;
        public void DoUndo() => undo();
        public void DoRedo() => redo();
    }

    void SavSetVisible(SavView v, bool on)
    {
        if (v.Pivot != null && GodotObject.IsInstanceValid(v.Pivot)) v.Pivot.Visible = on && _savShow && _savCatOn[v.Cat];
    }

    // Edit one or more entities' trees with undo (each entity's bytes before / after).
    void SavEdit(List<SavView> vs, string label, Action<SaveEntity> edit)
    {
        var steps = new List<(SavView v, byte[] before, byte[] after)>();
        foreach (var v in vs)
        {
            if (v.E.ParseError != null) continue;
            var before = v.E.CurrentBytes();
            try { edit(v.E); } catch (Exception ex) { GD.PrintErr($"[sav] {label}: {ex.Message}"); }
            var after = v.E.CurrentBytes();
            if (!before.AsSpan().SequenceEqual(after)) steps.Add((v, before, after));
        }
        if (steps.Count == 0) return;
        foreach (var s in steps) SavAfterEdit(s.v);
        Push(new SavOp(label, () => { foreach (var s in steps) { s.v.E.RestoreBytes(s.before); SavAfterEdit(s.v); } SavInspRefresh(); },
                              () => { foreach (var s in steps) { s.v.E.RestoreBytes(s.after); SavAfterEdit(s.v); } SavInspRefresh(); }));
        SavInspRefresh();
    }

    // After a tree edit: the summary and anything drawn from it (grade skin, player label, category) follow.
    void SavAfterEdit(SavView v)
    {
        v.E.CleanIfUnchanged();
        v.E.RefreshSummary();
        int oldGrade = -2;
        if (v.Promoted && v.Pivot != null && GodotObject.IsInstanceValid(v.Pivot) && v.Pivot.GetChildCount() > 0)
        {
            var vis = v.Pivot.GetChild(0);
            if (vis.GetMeta("sav_grade", -1).AsInt32() != v.E.Grade || v.E.IsPlayer)
            {
                oldGrade = vis.GetMeta("sav_grade", -1).AsInt32();
                var nv = SavBuildVisual(v); nv.SetMeta("sav_grade", v.E.Grade);
                v.Pivot.RemoveChild(vis); vis.QueueFree(); v.Pivot.AddChild(nv); v.Pivot.MoveChild(nv, 0);
                InstGeoDirty(v.Ins);
                if (_selected == v.Ins) SetPrimaryBox(v.Ins);
            }
        }
    }

    // Delete key: selected save entities and their children leave the save (one undo step).
    void SavDeleteSelected()
    {
        if (_sav == null) return;
        var roots = SavSelectedRoots();
        if (roots.Count == 0) return;
        var lists = roots.Select(v => _sav.Delete(v.E)).ToList();
        var all = lists.SelectMany(l => l).Select(e => _savOf.TryGetValue(e, out var v) ? v : null).Where(v => v != null).ToList();
        void Apply(bool del)
        {
            foreach (var v in all) { v.E.Deleted = del; SavSetVisible(v, !del); SavTouch(v); }
            if (del) { _selection.RemoveAll(i => SavProxySet.Contains(i) && SavViewOf(i)?.E.Deleted == true); if (SavViewOf(_selected)?.E.Deleted == true) SetPrimaryBox(_selection.Count > 0 ? _selection[^1] : null); }
            SavInspRefresh(); SavPanelRefresh();
        }
        Apply(true);
        Push(new SavOp("delete save entities", () => Apply(false), () => Apply(true)));
        SavMsg($"deleted {roots.Count} entit{(roots.Count == 1 ? "y" : "ies")} ({all.Count} with children)");
    }

    // Ctrl+D: copies (new uids) 5 m beside the originals, selected afterwards.
    void SavDuplicateSelected()
    {
        if (_sav == null) return;
        var roots = SavSelectedRoots();
        if (roots.Count == 0) return;
        SavSyncTransforms();
        var made = new List<SaveEntity>(); var newRoots = new List<SavView>();
        foreach (var r in roots)
        {
            var m = _sav.Duplicate(r.E);
            if (m.Count == 0) continue;
            var root = m[0];
            root.SetTransform(root.Pos + new SVec(5f, 0f, 5f), root.Rot);
            foreach (var e in m) { e.Category = SaveClassify.Category(e, e.Path); e.Ownership = r.E.Ownership; var v = SavAddView(e); }
            foreach (var e in m) SavComputeWorld(_savOf[e]);
            made.AddRange(m);
            var rv = _savOf[root]; SavPromote(rv); newRoots.Add(rv);
        }
        if (made.Count == 0) return;
        var views = made.Select(e => _savOf[e]).ToList();
        void Apply(bool on)
        {
            if (on) _sav.ReAdd(made); else _sav.RemoveNew(made);
            foreach (var v in views) { v.E.Deleted = !on; SavSetVisible(v, on); }
            if (!on) { _selection.RemoveAll(i => views.Any(v => v.Ins == i)); if (views.Any(v => v.Ins == _selected)) SetPrimaryBox(_selection.Count > 0 ? _selection[^1] : null); }
            SavPanelRefresh();
        }
        Push(new SavOp("duplicate save entities", () => Apply(false), () => Apply(true)));
        SavSelectViews(newRoots);
        SavMsg($"duplicated {roots.Count} entit{(roots.Count == 1 ? "y" : "ies")} ({made.Count} with children, new ids)");
    }

    // Everything of one building: blocks and deployables with the same building id (+ their children).
    List<SavView> SavBuildingOf(SavView v)
    {
        uint id = v.E.BuildingId;
        if (id == 0) return new List<SavView> { v };
        return _savV.Where(x => !x.E.Deleted && x.E.BuildingId == id && x.E.Parent == null).ToList();
    }

    public void SavSetCategoryVisible(int cat, bool on)
    {
        _savCatOn[cat] = on; _savDirtyView = true;
        foreach (var v in _savPromoted) if (v.Cat == cat) SavSetVisible(v, !v.E.Deleted);
        if (!on) { _selection.RemoveAll(i => SavViewOf(i)?.Cat == cat); if (SavViewOf(_selected)?.Cat == cat) SetPrimaryBox(_selection.Count > 0 ? _selection[^1] : null); }
        foreach (var k in _savBuiltCells.Keys) _savDirtyCells.Add(k);
    }

    // the save brings the monuments' vendors itself: the map's stand-ins (ServerEntities.cs) hide while it is shown
    bool SavShowsNpcs => _savReady && _savShow && _savRoot != null;
    void SavNpcStandins() { bool on = !SavShowsNpcs; foreach (var n in GetTree().GetNodesInGroup("npc_standin")) if (n is Node3D s) s.Visible = on; }

    public void SavSetShown(bool on)
    {
        _savShow = on; _savDirtyView = true;
        SavNpcStandins();
        foreach (var v in _savPromoted) SavSetVisible(v, !v.E.Deleted);
        if (!on) { _selection.RemoveAll(i => SavProxySet.Contains(i)); if (SavProxySet.Contains(_selected ?? new Inst())) SetPrimaryBox(_selection.Count > 0 ? _selection[^1] : null); }
    }
}
