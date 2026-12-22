extern alias wg;
using Godot;
using System.Collections.Generic;
using System.Threading.Tasks;
using RustBuild.MapIO;
using WGen = wg::RustWorldGen;
using WGData = wg::RustWorldGen.Data;
using NVec3 = System.Numerics.Vector3;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Prefab Modifiers: applies a placed prefab's own terrain stamp — the game's TerrainPlacement
// (Monument/Mountain: height, splat, biome, alpha, topology, water textures) and TerrainModifiers, plus the
// AddToHeightMap/AlphaMap/WaterMap objects its spawn queues — to the editor terrain, through RustWorldGen's
// TerrainStamper (the game's own code paths). One undo step restores every layer byte-exactly.
//   Tools ▸ Apply Prefab Terrain (selected / all prefabs) ▸ All / Height / Splat / Biome / Alpha / Topology / Water,
//   Inspector ▸ Prefab terrain buttons (same layers, selection) + "Apply to ALL prefabs" menu,
//   Tools ▸ Apply prefab terrain on placement (pref, off by default): monuments placed from the library get stamped.
// Layout: the editor holds height/splat/biome/alpha/topology row-reversed (row 0 = Godot -Z = Unity +Z, see
// BuildTerrain); the library uses the .map blob layout (row 0 = Unity -Z). The conversion is a row reversal; the
// "water" blob is kept verbatim (Unity layout) by the editor, so it is copied as is.
public partial class Main
{
    bool _pftOnPlace;   // pref prefabTerrain/onPlace
    bool _pftBusy;
    const int PftMenuApply = 32, PftMenuOnPlace = 33;
    // layers a stamp may write back (per-layer Prefab Modifier buttons)
    const int PftHeight = 1, PftSplat = 2, PftBiome = 4, PftAlpha = 8, PftTopology = 16, PftWater = 32, PftAll = 63;
    static readonly (string name, int mask)[] PftLayerButtons =
    {
        ("All", PftAll), ("Height", PftHeight), ("Splat", PftSplat), ("Biome", PftBiome), ("Alpha", PftAlpha), ("Topology", PftTopology), ("Water", PftWater),
    };
    static string PftMaskName(int mask)
    {
        if (mask == PftAll) return "all layers";
        var l = new List<string>();
        foreach (var (n, m) in PftLayerButtons) if (m != PftAll && (mask & m) != 0) l.Add(n.ToLowerInvariant());
        return string.Join("+", l);
    }

    void LoadPrefsPrefabTerrain(ConfigFile cf) { _pftOnPlace = (bool)cf.GetValue("prefabTerrain", "onPlace", false); _pftGhostOn = (bool)cf.GetValue("prefabTerrain", "ghost", true); PftSyncUi(); }
    void SavePrefsPrefabTerrain(ConfigFile cf) { cf.SetValue("prefabTerrain", "onPlace", _pftOnPlace); cf.SetValue("prefabTerrain", "ghost", _pftGhostOn); }

    CheckBox _pftOnPlaceCb, _pftGhostCb;
    void PftSyncUi()
    {
        _pftOnPlaceCb?.SetPressedNoSignal(_pftOnPlace);
        _pftGhostCb?.SetPressedNoSignal(_pftGhostOn);
    }
    void TogglePrefabTerrainOnPlace() { _pftOnPlace = !_pftOnPlace; PftSyncUi(); SavePrefs(); }

    void BuildInspectorPrefabTerrain(VBoxContainer vb)
    {
        var head = new HBoxContainer(); head.AddThemeConstantOverride("separation", 6);
        head.AddChild(new Label { Text = "Prefab terrain" });
        _pftOnPlaceCb = new CheckBox { Text = "on placement", ButtonPressed = _pftOnPlace, FocusMode = Control.FocusModeEnum.None, TooltipText = "Also stamp monuments placed from the prefab library" };
        _pftOnPlaceCb.Toggled += on => { _pftOnPlace = on; PftSyncUi(); SavePrefs(); };
        head.AddChild(_pftOnPlaceCb);
        _pftGhostCb = new CheckBox { Text = "ghost", ButtonPressed = _pftGhostOn, FocusMode = Control.FocusModeEnum.None, TooltipText = "Show a translucent preview of the height the selected / placed prefab would stamp into the terrain" };
        _pftGhostCb.Toggled += on => { _pftGhostOn = on; PftSyncUi(); SavePrefs(); if (!on) PftGhostClear(); };
        head.AddChild(_pftGhostCb);
        vb.AddChild(head);
        var grid = new GridContainer { Columns = 4 };
        grid.AddThemeConstantOverride("h_separation", 4);
        foreach (var (n, m) in PftLayerButtons)
        {
            int mask = m;
            var b = new Button { Text = n, FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                TooltipText = mask == PftAll ? "Stamp the selected prefab(s)' own terrain (height, textures, biome, alpha, topology, water) like the game does when it spawns them. One undo step."
                                             : $"Apply only the {n.ToLowerInvariant()} part of the selected prefab(s)' terrain stamp. One undo step." };
            b.Pressed += () => ApplyPrefabTerrainLayers(mask);
            grid.AddChild(b);
        }
        vb.AddChild(grid);
        var allB = new MenuButton { Text = "Apply to ALL prefabs on the map ▾", Flat = false, FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Run the terrain stamps of every prefab on the map (only prefabs that carry one), one layer or all. One undo step." };
        var allMenu = allB.GetPopup();
        for (int i = 0; i < PftLayerButtons.Length; i++) allMenu.AddItem(PftLayerButtons[i].name == "All" ? "All layers" : PftLayerButtons[i].name, i);
        allMenu.IdPressed += id => ApplyPrefabTerrainAll(PftLayerButtons[(int)id].mask);
        vb.AddChild(allB);
    }

    void PftMsg(string s) { GD.Print("[prefabterrain] " + s); if (_status != null) _status.Text = s; }

    List<Inst> PftSelectionTargets()
    {
        var l = new List<Inst>();
        foreach (var i in _selection) if (InstAlive(i) && !l.Contains(i)) l.Add(i);
        if (l.Count == 0 && InstAlive(_selected)) l.Add(_selected);
        return l;
    }

    // eval/TCP entry point + menu/inspector action
    public string ApplyPrefabTerrainSelected() => ApplyPrefabTerrainLayers(PftAll);
    public string ApplyPrefabTerrainLayers(int mask)
    {
        var t = PftSelectionTargets();
        if (t.Count == 0) { PftMsg("select a prefab first"); return "no selection"; }
        _ = ApplyPrefabTerrainAsync(t, null, mask, false);
        return "started";
    }

    // every live prefab on the map (only those whose server prefab carries a terrain stamp are run)
    List<Inst> PftAllTargets()
    {
        var t = new List<Inst>();
        foreach (var i in instances) if (InstAlive(i) && !string.IsNullOrEmpty(InstPath(i))) t.Add(i);
        return t;
    }
    public string ApplyPrefabTerrainAll(int mask)
    {
        var t = PftAllTargets();
        if (t.Count == 0) { PftMsg("prefab terrain: the map has no prefabs"); return "no prefabs"; }
        _ = ApplyPrefabTerrainAsync(t, null, mask, true);
        return "started";
    }

    // PlaceAt hook: stamp monuments placed from the library when the pref is on (merged into the place undo step)
    void PrefabTerrainAfterPlace(Inst ins)
    {
        if (!_pftOnPlace || !InstAlive(ins)) return;
        string p = InstPath(ins) ?? "";
        if (!p.Contains("/monument/", System.StringComparison.OrdinalIgnoreCase)) return;   // stamps that matter live on monuments
        var placeOp = _undoTop > 0 && _undoTop == _undoStack.Count ? _undoStack[_undoTop - 1] : null;
        _ = ApplyPrefabTerrainAsync(new List<Inst> { ins }, placeOp, PftAll, false);
    }

    // ---- prefab data (the generator's server-file source, shared with File ▸ Generate) ----
    // Folders are read on the main thread (Godot OS API); the source itself may be built on a worker.
    (string server, string client, string cache) PftSourceArgs() => (ClientRoot, ClientRoot, GenCacheDir);   // client bundles only (ProcGen.cs)
    readonly object _pftSourceLock = new();
    WGData.IPrefabSource PftSource((string server, string client, string cache) a)
    {
        lock (_pftSourceLock)
        {
            if (_genSource != null) return _genSource;
            if (string.IsNullOrEmpty(a.client)) return null;
            return GenSource(a.client, a.cache, "prefabterrain");
        }
    }

    // prefab path → has TerrainPlacements / TerrainModifiers (Describe is cheap after the first load, but the
    // "all prefabs" pass would otherwise run the full spawn for every tree and rock)
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _pftHasStamp = new(System.StringComparer.OrdinalIgnoreCase);
    bool PftHasStamp(WGData.IPrefabSource src, string path)
    {
        if (_pftHasStamp.TryGetValue(path, out bool v)) return v;
        var (pl, mo, found) = WGen.TerrainStamper.Describe(src, path);
        v = found && pl + mo > 0;
        _pftHasStamp[path] = v;
        return v;
    }

    sealed class PftItem { public Inst Ins; public string Path, Category; public NVec3 Pos, Euler, Scale; }
    sealed class PftJob
    {
        public List<PftItem> Items = new();
        public WGen.TerrainStampMaps Lib; public short[] HeightRef; public MapData Water; public int WaterRes;
        public int UndoTop, UndoCount;
        public bool FilterStamped;   // skip items whose prefab has no stamp (all-prefabs pass)
        public int Skipped;
    }

    // ---- editor <-> library layout ----
    // Row reversal by whole-row block copies (memcpy speed). The full map goes in because the game code reads
    // neighbours (slopes, bilinear taps) and the spawned AddTo*Map colliders are only known after the spawn;
    // only the stamp's affected rectangle comes back.
    static T[] PftRev<T>(T[] src, int res, int planes)
    {
        if (src == null || res < 2) return null;
        var dst = new T[src.Length];
        for (int p = 0; p < planes; p++)
            for (int z = 0; z < res; z++)
                System.Array.Copy(src, (p * res + z) * res, dst, (p * res + res - 1 - z) * res, res);
        return dst;
    }

    static int PftSide(int cells) { int r = (int)System.Math.Round(System.Math.Sqrt(cells)); return r * r == cells ? r : 0; }

    MapData PftWaterBlob() => _world?.maps?.Find(m => m.name == "water");

    WGen.TerrainStampMaps PftToLibrary(out MapData water, out int waterRes)
    {
        var m = new WGen.TerrainStampMaps { WorldSize = _heightSize, BaseY = YOff, HeightRange = MaxH, HeightRes = _heightRes, Height = PftRev(_heightRaw, _heightRes, 1) };
        if (_splat != null && _splatRes >= 2) { m.SplatRes = _splatRes; m.Splat = PftRev(_splat, _splatRes, 8); }
        if (_biomeMap?.data != null && _biomeRes >= 2) { m.BiomeRes = _biomeRes; m.BiomeChannels = _biomeChannels; m.Biome = PftRev(_biomeMap.data, _biomeRes, _biomeChannels); }
        if (_alphaMap?.data != null && _alphaRes >= 2) { m.AlphaRes = _alphaRes; m.Alpha = PftRev(_alphaMap.data, _alphaRes, 1); }
        if (_topo != null && _topoRes >= 2 && _topoMap?.data != null) { m.TopologyRes = _topoRes; m.Topology = PftRev(_topo, _topoRes, 1); }
        water = PftWaterBlob(); waterRes = water?.data != null ? PftSide(water.data.Length / 2) : 0;
        if (waterRes >= 2) { m.WaterRes = waterRes; m.Water = new short[waterRes * waterRes]; System.Buffer.BlockCopy(water.data, 0, m.Water, 0, m.Water.Length * 2); }
        else water = null;
        return m;
    }

    PftItem PftItemOf(Inst ins)
    {
        string path = InstPath(ins);
        if (string.IsNullOrEmpty(path)) return null;
        var xf = ins.Node.GlobalTransform;
        var b = xf.Basis;
        var e = GodotQuatToUnityEuler(b.Orthonormalized().GetRotationQuaternion());   // same conversion as SaveTo
        return new PftItem
        {
            Ins = ins, Path = path,
            Category = ins.MapIndex >= 0 && _world != null && ins.MapIndex < _world.prefabs.Count ? _world.prefabs[ins.MapIndex].category ?? "Decor" : "Decor",
            Pos = new NVec3(xf.Origin.X, xf.Origin.Y, -xf.Origin.Z),
            Euler = new NVec3(e.X, e.Y, e.Z),
            Scale = new NVec3(b.X.Length(), b.Y.Length(), b.Z.Length()),
        };
    }

    PftJob PftPrepare(List<Inst> targets, out string err)
    {
        err = null;
        if (_heightRaw == null) { err = "no terrain loaded"; return null; }
        if (!GenSourceValid) { err = "set the Rust client folder first (Edit ▸ Preferences ▸ Folders) — the terrain stamps live in its bundles"; return null; }
        var job = new PftJob { HeightRef = _heightRaw };
        foreach (var ins in targets) if (InstAlive(ins)) { var it = PftItemOf(ins); if (it != null) job.Items.Add(it); }
        if (job.Items.Count == 0) { err = targets.Count == 1 ? "selected prefab has no asset path" : "select a prefab first"; return null; }
        // flush held brush strokes so their undo records stay consistent with what we overwrite
        if (_sculptTouched != null) CommitSculpt();
        if (_paintTouched != null && _paintTouchedType != 3) CommitPaint();
        if (_topoTouched != null) CommitTopoPaint();
        _paintTouched = null;
        job.Lib = PftToLibrary(out job.Water, out job.WaterRes);
        job.UndoTop = _undoTop; job.UndoCount = _undoStack.Count;
        return job;
    }

    static WGen.StampRect PftUnion(WGen.StampRect a, WGen.StampRect b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;
        return new WGen.StampRect { X0 = System.Math.Min(a.X0, b.X0), Z0 = System.Math.Min(a.Z0, b.Z0), X1 = System.Math.Max(a.X1, b.X1), Z1 = System.Math.Max(a.Z1, b.Z1) };
    }

    // Stamps every item in turn into the same library maps (later prefabs see the earlier stamps, like the game's
    // spawn order); the result is the union of the affected rectangles.
    WGen.TerrainStampResult PftStamp(PftJob job, WGData.IPrefabSource src, System.Action<int, int> progress = null)
    {
        var e = WGen.StampRect.Empty;
        var sum = new WGen.TerrainStampResult { Height = e, Splat = e, Biome = e, Alpha = e, Topology = e, Water = e, MinX = float.MaxValue, MinZ = float.MaxValue, MaxX = float.MinValue, MaxZ = float.MinValue };
        string lastMsg = null; int n = 0;
        for (int k = 0; k < job.Items.Count; k++)
        {
            var it = job.Items[k];
            progress?.Invoke(k, job.Items.Count);
            if (job.FilterStamped && !PftHasStamp(src, it.Path)) { job.Skipped++; continue; }
            var r = WGen.TerrainStamper.Apply(job.Lib, src, it.Path, it.Pos, it.Euler, it.Scale, it.Category);
            lastMsg = r.Message;
            if (!r.Applied) continue;
            n++;
            sum.Applied = true;
            sum.Height = PftUnion(sum.Height, r.Height); sum.Splat = PftUnion(sum.Splat, r.Splat); sum.Biome = PftUnion(sum.Biome, r.Biome);
            sum.Alpha = PftUnion(sum.Alpha, r.Alpha); sum.Topology = PftUnion(sum.Topology, r.Topology); sum.Water = PftUnion(sum.Water, r.Water);
            sum.MinX = System.Math.Min(sum.MinX, r.MinX); sum.MinZ = System.Math.Min(sum.MinZ, r.MinZ); sum.MaxX = System.Math.Max(sum.MaxX, r.MaxX); sum.MaxZ = System.Math.Max(sum.MaxZ, r.MaxZ);
            sum.Placements += r.Placements; sum.Modifiers += r.Modifiers; sum.ProceduralObjects += r.ProceduralObjects;
        }
        sum.Message = job.Items.Count == 1 ? lastMsg : n > 0 ? $"stamped {n} prefab(s)" : (job.FilterStamped ? "no prefab on the map has a terrain stamp" : lastMsg ?? "nothing applied");
        return sum;
    }

    string PftJobName(PftJob job) => job.Items.Count == 1 ? System.IO.Path.GetFileNameWithoutExtension(job.Items[0].Path) : $"{job.Items.Count} prefabs";

    async Task ApplyPrefabTerrainAsync(List<Inst> targets, IUndoable mergeWith, int mask, bool filterStamped)
    {
        if (_pftBusy) { PftMsg("prefab terrain: still working on the previous stamp"); return; }
        if (_genRunning) { PftMsg("prefab terrain: wait for the map generation to finish"); return; }
        var job = PftPrepare(targets, out string err);
        if (job == null) { PftMsg("prefab terrain: " + err); return; }
        job.FilterStamped = filterStamped;
        _pftBusy = true;
        string name = PftJobName(job);
        PftMsg($"prefab terrain: stamping {name} ({PftMaskName(mask)})…");
        WGen.TerrainStampResult r = null; string fail = null;
        int prog = 0, progN = job.Items.Count;
        using var busyEnd = new BusyScope(this, progN > 1 && !BusyActive ? BusyBegin($"Prefab terrain: stamping {name}", cancellable: true) : null);   // SlowOps.cs
        var stopTok = busyEnd.B?.Token ?? System.Threading.CancellationToken.None;   // CancelButtons.cs
        try
        {
            // off the main thread: the first call may open the server bundles (several seconds)
            var sa = PftSourceArgs();
            var task = Task.Run(() => { var src = PftSource(sa); return src == null ? null : PftStamp(job, src, (k, n) => { prog = k; stopTok.ThrowIfCancellationRequested(); }); });
            while (!task.IsCompleted)
            {
                await ToSignal(GetTree().CreateTimer(0.25), SceneTreeTimer.SignalName.Timeout);
                if (progN > 1 && _status != null) _status.Text = $"prefab terrain: stamping {prog}/{progN} prefabs ({PftMaskName(mask)})…";
                BusyReport(busyEnd.B, prog / (float)progN, $"{prog} / {progN} prefabs");
            }
            r = await task;
            if (r == null) fail = "server prefab data unavailable";
        }
        catch (System.OperationCanceledException) { PftMsg("prefab terrain: cancelled — nothing changed"); return; }   // CancelButtons.cs: stamped on a copy, dropped
        catch (System.Exception ex) { fail = ex.Message; GD.PrintErr("[prefabterrain] " + ex); }
        finally { _pftBusy = false; }
        if (fail != null) { PftMsg("prefab terrain failed: " + fail); return; }
        // the editor terrain must still be the one we copied (no reload / edit in between)
        if (_heightRaw != job.HeightRef || _undoTop != job.UndoTop || _undoStack.Count != job.UndoCount || job.Items.Exists(i => !InstAlive(i.Ins)))
        { PftMsg("prefab terrain: the map changed while stamping — try again"); return; }
        PftMsg(PftCommit(job, r, mergeWith, mask).summary);
        PftGhostInvalidate();
    }

    // Synchronous variant (verifier / eval).
    (string summary, WGen.TerrainStampResult r) ApplyPrefabTerrainSync(Inst ins, int mask = PftAll) => ApplyPrefabTerrainSync(new List<Inst> { ins }, mask, false);
    (string summary, WGen.TerrainStampResult r) ApplyPrefabTerrainSync(List<Inst> targets, int mask, bool filterStamped)
    {
        var job = PftPrepare(targets, out string err);
        if (job == null) return ("prefab terrain: " + err, null);
        job.FilterStamped = filterStamped;
        var src = PftSource(PftSourceArgs());
        if (src == null) return ("prefab terrain: server prefab data unavailable", null);
        var r = PftStamp(job, src);
        return (PftCommit(job, r, null, mask).summary, r);
    }

    // ---- write-back (only the layers in mask) + one undo step ----
    (string summary, int changed) PftCommit(PftJob job, WGen.TerrainStampResult r, IUndoable mergeWith, int mask = PftAll)
    {
        string name = PftJobName(job);
        if (r == null || !r.Applied) return ($"prefab terrain: {name}: {r?.Message ?? "nothing applied"}", 0);
        var lib = job.Lib;
        int sc = Step * Chunk, hres = _heightRes;
        float half = _heightSize * 0.5f;
        var ops = new List<IUndoable>();
        int hN = 0, sN = 0, bN = 0, aN = 0, tN = 0, wN = 0;
        // Godot world rect of everything that changed (for texture/minimap refresh)
        float wx0 = float.MaxValue, wx1 = float.MinValue, wz0 = float.MaxValue, wz1 = float.MinValue;
        void GrowW(int row, int col, int res) { float mps = _heightSize / (float)res; wx0 = Mathf.Min(wx0, -half + col * mps); wx1 = Mathf.Max(wx1, -half + (col + 1) * mps); wz0 = Mathf.Min(wz0, -half + row * mps); wz1 = Mathf.Max(wz1, -half + (row + 1) * mps); }

        // generic diff of one library rect against the editor array (editor row = res-1-z), applying the new values
        void Diff<T>(T[] libA, T[] edA, int res, int planes, WGen.StampRect rc, List<int> idx, List<T> olds, List<T> news) where T : struct, System.IEquatable<T>
        {
            if (libA == null || edA == null || rc.IsEmpty) return;
            for (int p = 0; p < planes; p++)
                for (int z = rc.Z0; z <= rc.Z1; z++)
                {
                    int lrow = (p * res + z) * res, erow = (p * res + res - 1 - z) * res;
                    for (int x = rc.X0; x <= rc.X1; x++)
                    {
                        T nv = libA[lrow + x], ov = edA[erow + x];
                        if (nv.Equals(ov)) continue;
                        idx.Add(erow + x); olds.Add(ov); news.Add(nv);
                        edA[erow + x] = nv;
                    }
                }
        }

        // height → SculptOp (rebuilds the chunk meshes + minimap on undo/redo)
        if ((mask & PftHeight) != 0)
        {
            var idx = new List<int>(); var o = new List<short>(); var n = new List<short>();
            Diff(lib.Height, _heightRaw, hres, 1, r.Height, idx, o, n);
            hN = idx.Count;
            if (hN > 0)
            {
                int mi = int.MaxValue, ma = int.MinValue, mj = int.MaxValue, mb = int.MinValue;
                foreach (int k in idx) { int i = k / hres, j = k % hres; mi = System.Math.Min(mi, i); ma = System.Math.Max(ma, i); mj = System.Math.Min(mj, j); mb = System.Math.Max(mb, j); }
                int m = 2 * Step;   // shared chunk-edge vertices / normal stencil
                int imin = System.Math.Clamp((mi - m) / sc, 0, _chunksX - 1), imax = System.Math.Clamp((ma + m) / sc, 0, _chunksX - 1);
                int jmin = System.Math.Clamp((mj - m) / sc, 0, _chunksX - 1), jmax = System.Math.Clamp((mb + m) / sc, 0, _chunksX - 1);
                ops.Add(new SculptOp(this, idx.ToArray(), o.ToArray(), n.ToArray(), imin, imax, jmin, jmax));
                RebuildHeightRegion(imin, imax, jmin, jmax);
                float mpsH = _heightSize / (float)(hres - 1);
                UpdateMinimapWorldRect(-half + mj * mpsH, -half + mb * mpsH, -half + mi * mpsH, -half + ma * mpsH);
                GrowW(mi, mj, hres - 1); GrowW(ma, mb, hres - 1);
            }
        }
        // splat → PaintOp (chunk vertex colours + albedo rebake on undo/redo)
        if ((mask & PftSplat) != 0 && _splat != null && lib.Splat != null)
        {
            var idx = new List<int>(); var o = new List<byte>(); var n = new List<byte>();
            Diff(lib.Splat, _splat, _splatRes, 8, r.Splat, idx, o, n);
            sN = idx.Count;
            if (sN > 0)
            {
                int sr = _splatRes, plane = sr * sr, num = hres - 1;
                int minc = int.MaxValue, maxc = int.MinValue, minr = int.MaxValue, maxr = int.MinValue;
                foreach (int k in idx) { int bi = k % plane, row = bi / sr, col = bi % sr; minc = System.Math.Min(minc, col); maxc = System.Math.Max(maxc, col); minr = System.Math.Min(minr, row); maxr = System.Math.Max(maxr, row); }
                int jmin = System.Math.Clamp(minc * num / sr / sc, 0, _chunksX - 1), jmax = System.Math.Clamp(maxc * num / sr / sc, 0, _chunksX - 1);
                int imin = System.Math.Clamp(minr * num / sr / sc, 0, _chunksX - 1), imax = System.Math.Clamp(maxr * num / sr / sc, 0, _chunksX - 1);
                ops.Add(new PaintOp(this, idx.ToArray(), o.ToArray(), n.ToArray(), imin, imax, jmin, jmax));
                RebuildChunkRect(imin, imax, jmin, jmax);
                GrowW(minr, minc, sr); GrowW(maxr, maxc, sr);
            }
        }
        // biome / alpha → PlanePaintOp on the MapData blobs
        void Plane(byte[] libA, MapData md, int res, int planes, WGen.StampRect rc, string label, ref int count)
        {
            if (libA == null || md?.data == null) return;
            var idx = new List<int>(); var o = new List<byte>(); var n = new List<byte>();
            Diff(libA, md.data, res, planes, rc, idx, o, n);
            count = idx.Count;
            if (count == 0) return;
            ops.Add(new PlanePaintOp(this, md, label, idx.ToArray(), o.ToArray(), n.ToArray(), res));
            int plane = res * res;
            foreach (int k in idx) { int bi = k % plane; GrowW(bi / res, bi % res, res); }
        }
        if ((mask & PftBiome) != 0) Plane(lib.Biome, _biomeMap, _biomeRes, _biomeChannels, r.Biome, "biome paint", ref bN);
        if ((mask & PftAlpha) != 0) Plane(lib.Alpha, _alphaMap, _alphaRes, 1, r.Alpha, "alpha paint", ref aN);
        // topology → TopoPaintOp (int mask + save blob; rebuilds the water mesh on undo/redo)
        if ((mask & PftTopology) != 0 && _topo != null && lib.Topology != null && _topoMap?.data != null)
        {
            var idx = new List<int>(); var o = new List<int>(); var n = new List<int>();
            Diff(lib.Topology, _topo, _topoRes, 1, r.Topology, idx, o, n);
            tN = idx.Count;
            if (tN > 0)
            {
                var na = n.ToArray();
                for (int k = 0; k < tN; k++) System.Buffer.BlockCopy(na, k * 4, _topoMap.data, idx[k] * 4, 4);   // keep the save blob in sync
                ops.Add(new TopoPaintOp(this, idx.ToArray(), o.ToArray(), na));
                foreach (int k in idx) GrowW(k / _topoRes, k % _topoRes, _topoRes);
            }
        }
        // water blob (Unity layout, kept verbatim by the editor) → plain value op; no visual depends on it
        if ((mask & PftWater) != 0 && job.Water?.data != null && lib.Water != null && !r.Water.IsEmpty && job.Water == PftWaterBlob())
        {
            int wr = job.WaterRes; var wd = job.Water;
            var idx = new List<int>(); var o = new List<short>(); var n = new List<short>();
            var cur = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(wd.data);
            for (int z = r.Water.Z0; z <= r.Water.Z1; z++)
                for (int x = r.Water.X0; x <= r.Water.X1; x++)
                {
                    int i = z * wr + x;
                    if (lib.Water[i] == cur[i]) continue;
                    idx.Add(i); o.Add(cur[i]); n.Add(lib.Water[i]); cur[i] = lib.Water[i];
                }
            wN = idx.Count;
            if (wN > 0)
            {
                var ia = idx.ToArray(); var oa = o.ToArray(); var na = n.ToArray();
                void Put(short[] v) { var s = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(wd.data); for (int k = 0; k < ia.Length; k++) s[ia[k]] = v[k]; }
                ops.Add(new DelegateOp("water map", () => Put(oa), () => Put(na)));
            }
        }
        int total = hN + sN + bN + aN + tN + wN;
        string skipped = job.Skipped > 0 ? $", {job.Skipped} without a stamp skipped" : "";
        if (total == 0) return ($"prefab terrain: {name}: {PftMaskName(mask)} already matches the stamp{skipped}", 0);

        float rx0 = wx0, rx1 = wx1, rz0 = wz0, rz1 = wz1;
        void Refresh()
        {
            RebakeAlbedoRect(rx0, rx1, rz0, rz1);   // splat shader re-packs splat+biome+alpha; baked albedo path rebakes
            if (_layerViewOn) SetLayerView(_layerViewMode);
            if (InstAlive(_selected)) Select(_selected);
        }
        Refresh();
        if (tN > 0) BuildWaterMesh();
        // refresh after the children in both directions: CompositeOp undoes in reverse, so one at each end
        ops.Insert(0, new DelegateOp("refresh", Refresh, () => { }));
        ops.Add(new DelegateOp("refresh", () => { }, Refresh));
        string label = mask == PftAll ? $"prefab terrain: {name}" : $"prefab {PftMaskName(mask)}: {name}";
        if (mergeWith != null && _undoTop > 0 && _undoTop == _undoStack.Count && _undoStack[_undoTop - 1] == mergeWith)
        {
            _undoStack.RemoveAt(_undoTop - 1); _undoTop--;   // place + stamp = one undo step
            ops.Insert(0, mergeWith);
            label = $"place {name} + terrain";
        }
        Push(new CompositeOp(label, ops));
        string s = $"prefab terrain ({PftMaskName(mask)}): {name}: height {hN}, splat {sN}, biome {bN}, alpha {aN}, topology {tN}, water {wN} texels changed ({r.Placements} placement(s), {r.Modifiers} modifier(s), {r.ProceduralObjects} procedural object(s){skipped}) — one undo step";
        return (s, total);
    }


    static bool Eq<T>(T[] a, T[] b) where T : System.IEquatable<T> => a != null && b != null && System.MemoryExtensions.SequenceEqual(new System.ReadOnlySpan<T>(a), new System.ReadOnlySpan<T>(b));

    sealed class PftSnap
    {
        public short[] h; public byte[] s, b, a; public int[] t; public byte[] tb, w;
        public bool SameAs(PftSnap o) => Eq(h, o.h) && EqN(s, o.s) && EqN(b, o.b) && EqN(a, o.a) && EqN(t, o.t) && EqN(tb, o.tb) && EqN(w, o.w);
        static bool EqN<T>(T[] x, T[] y) where T : System.IEquatable<T> => (x == null && y == null) || Eq(x, y);
    }
    PftSnap PftSnapshot() => new PftSnap
    {
        h = (short[])_heightRaw.Clone(), s = (byte[])_splat?.Clone(), b = (byte[])_biomeMap?.data?.Clone(), a = (byte[])_alphaMap?.data?.Clone(),
        t = (int[])_topo?.Clone(), tb = (byte[])_topoMap?.data?.Clone(), w = (byte[])PftWaterBlob()?.data?.Clone(),
    };

    // (changed count, centroid in Godot XZ, farthest changed cell from p) over an editor-layout array
    (int n, Vector2 centroid, float far) PftDiffStats<T>(T[] a, T[] b, int res, int planes, Vector3 p, bool vertexGrid) where T : System.IEquatable<T>
    {
        if (a == null || b == null || res < 2) return (0, Vector2.Zero, 0f);
        float mps = _heightSize / (float)(vertexGrid ? res - 1 : res), half = _heightSize * 0.5f, off = vertexGrid ? 0f : 0.5f;
        int n = 0; double sx = 0, sz = 0; float far = 0f; int plane = res * res;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i].Equals(b[i])) continue;
            int c = i % plane; float x = -half + (c % res + off) * mps, z = -half + (c / res + off) * mps;
            n++; sx += x; sz += z;
            far = Mathf.Max(far, new Vector2(x - p.X, z - p.Z).Length());
        }
        return (n, n > 0 ? new Vector2((float)(sx / n), (float)(sz / n)) : Vector2.Zero, far);
    }
}
