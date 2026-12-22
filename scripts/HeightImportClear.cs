using Godot;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PathData = RustBuild.MapIO.PathData;

namespace RustBuild;

// Heightmap imports (File ▸ Import ▸ Heightmap window, Terrain Data (.redata) with layer Height, the heightmap_import_png
// tool) can clear what belonged to the old map, as a new map has it: ground textures → Grass, biome → Temperate,
// alpha → visible, topology → none with Ocean / Offshore marked again from the new heights (the sea follows them),
// prefabs (+ NPC spawners / vehicles), paths (roads, rivers, rails, power lines, ocean / APC paths).
// One shared options block in every import window, remembered in prefs [heightimport] clear; nothing is ticked by default.
// The import, the clears and the auto-texture step are one undo step; co-op sends the result like any other edit.
// World Creator import builds a new map (nothing of the old one survives) and Merge Map has its own per-layer toggles.
public partial class Main
{
    [System.Flags] enum HmClear { None = 0, Splat = 1, Biome = 2, Alpha = 4, Topology = 8, Prefabs = 16, Paths = 32 }
    HmClear _hmClear;          // the user's last choice (all import windows)
    HmClear? _hmClearOnce;     // tool / verifier: flags for the next heightmap window import only
    HmClear _hmClearLast;      // what the last import cleared (tool result)
    readonly List<(CheckBox cb, HmClear f)> _hmClearBoxes = new();
    static readonly (HmClear f, string text, string tip)[] HmClearItems =
    {
        (HmClear.Splat, "Clear splat (ground textures)", "Ground textures become Grass everywhere, as on a new map"),
        (HmClear.Biome, "Clear biome", "Biome becomes Temperate everywhere, as on a new map"),
        (HmClear.Alpha, "Clear alpha", "Fills every terrain hole (alpha visible everywhere)"),
        (HmClear.Topology, "Clear topology", "Removes all topology; Ocean and Offshore are marked again from the new heights so the sea follows them"),
        (HmClear.Prefabs, "Delete prefabs", "Deletes every prefab, NPC spawner and vehicle on the map"),
        (HmClear.Paths, "Delete paths", "Deletes every road, river, rail and power line, and the ocean / APC paths"),
    };

    void HmClearLoadPrefs(ConfigFile cf) { _hmClear = (HmClear)((int)(long)cf.GetValue("heightimport", "clear", 0L) & 63); HmClearSync(); }
    void HmClearSavePrefs(ConfigFile cf) => cf.SetValue("heightimport", "clear", (long)(int)_hmClear);

    // the shared options block (each import window gets its own copy; all copies show the same remembered choice)
    Control HmClearSection(int columns = 2)
    {
        var vb = new VBoxContainer { Name = "HmClear" };
        vb.AddThemeConstantOverride("separation", 0);
        var h = Header("CLEAR THE OLD MAP"); h.TooltipText = "Reset these to what a new map has, together with the import (one undo step)";
        vb.AddChild(h);
        var grid = new GridContainer { Columns = columns };
        grid.AddThemeConstantOverride("h_separation", 12);
        vb.AddChild(grid);
        foreach (var (f, text, tip) in HmClearItems)
        {
            var cb = new CheckBox { Text = text, TooltipText = tip, FocusMode = Control.FocusModeEnum.None, ButtonPressed = (_hmClear & f) != 0, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            var flag = f;
            cb.Toggled += on => { _hmClear = on ? _hmClear | flag : _hmClear & ~flag; HmClearSync(); SavePrefs(); };
            grid.AddChild(cb);
            _hmClearBoxes.Add((cb, f));
        }
        return vb;
    }

    void HmClearSync()
    {
        _hmClearBoxes.RemoveAll(x => !GodotObject.IsInstanceValid(x.cb));
        foreach (var (cb, f) in _hmClearBoxes) cb.SetPressedNoSignal((_hmClear & f) != 0);
    }

    static HmClear HmClearParse(string list)
    {
        var f = HmClear.None;
        foreach (var t in (list ?? "").Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries))
            f |= t.ToLowerInvariant() switch
            {
                "splat" => HmClear.Splat, "biome" => HmClear.Biome, "alpha" => HmClear.Alpha, "topology" => HmClear.Topology, "prefabs" => HmClear.Prefabs, "paths" => HmClear.Paths, "all" => (HmClear)63,
                _ => throw new McpArgException($"unknown clear item '{t}' (splat, biome, alpha, topology, prefabs, paths, all)"),
            };
        return f;
    }

    static string HmClearText(HmClear f) => string.Join(", ", HmClearItems.Where(x => (f & x.f) != 0).Select(x => x.f.ToString().ToLowerInvariant()));

    // water (ocean mask, depth, pools), overlays (follow the undo stack) and the minimap after the import or its undo
    void HmImportRefresh()
    {
        if (_waterDefer > 0) _waterPending = true; else { RebuildWaterCullVolumes(); BuildWaterMesh(); }
        BuildMinimap();
        MarkLayerOverlayDirty();
    }

    // Commits a heightmap import that was already applied to the terrain (`heightOp` restores it) together with the clears
    // `f` and whatever `after` pushes (auto-texture), as ONE undo step.
    void HmImportPush(IUndoable heightOp, string label, HmClear f, System.Action after = null)
    {
        _hmClearLast = f;
        var ops = new List<IUndoable> { new DelegateOp("refresh", HmImportRefresh, () => { }), heightOp };
        string what = "";
        WaterBatch(() => what = HmClearApply(f, ops));
        if (after != null)
        {
            var top0 = _undoTop > 0 ? _undoStack[_undoTop - 1] : null;
            after();
            if (_undoTop > 0 && !ReferenceEquals(_undoStack[_undoTop - 1], top0)) { ops.Add(_undoStack[_undoTop - 1]); _undoStack.RemoveAt(_undoTop - 1); _undoTop--; }
        }
        ops.Add(new DelegateOp("refresh", () => { }, HmImportRefresh));
        HmImportRefresh();
        Push(new CompositeOp(label, ops));
        if (what.Length > 0) GD.Print($"[heightimport] cleared: {what}");
    }

    // Applies the clears now and adds their undo ops to `ops`. Returns what was cleared.
    string HmClearApply(HmClear f, List<IUndoable> ops)
    {
        var done = new List<string>();
        var layers = new List<(byte[], byte[], byte[])>();
        if ((f & HmClear.Splat) != 0 && _splat != null && _splatRes >= 2 && _splat.Length >= 8 * _splatRes * _splatRes)
        {
            int plane = _splatRes * _splatRes; var olds = (byte[])_splat.Clone();
            System.Array.Clear(_splat); System.Array.Fill(_splat, (byte)255, 4 * plane, plane);   // Grass (layer 4), MakeEmptyWorld
            layers.Add((_splat, olds, (byte[])_splat.Clone())); done.Add("splat");
        }
        if ((f & HmClear.Biome) != 0 && _biomeMap?.data != null && _biomeRes >= 2 && _biomeMap.data.Length >= 2 * _biomeRes * _biomeRes)
        {
            var d = _biomeMap.data; int plane = _biomeRes * _biomeRes; var olds = (byte[])d.Clone();
            System.Array.Clear(d); System.Array.Fill(d, (byte)255, plane, plane);   // Temperate (layer 1)
            layers.Add((d, olds, (byte[])d.Clone())); done.Add("biome");
        }
        if ((f & HmClear.Alpha) != 0 && _alphaMap?.data != null)
        {
            var d = _alphaMap.data; var olds = (byte[])d.Clone();
            System.Array.Fill(d, (byte)255);
            layers.Add((d, olds, (byte[])d.Clone())); done.Add("alpha");
        }
        if (layers.Count > 0) { RebakeTerrainTextures(); ops.Add(new LayerImportOp(this, layers)); }
        if ((f & HmClear.Topology) != 0 && _topo != null && _topoMap?.data != null && _topoRes >= 2 && _topo.Length == _topoRes * _topoRes && _topoMap.data.Length >= _topo.Length * 4)
        {
            var oldT = (int[])_topo.Clone();
            int tr = _topoRes; float mps = _heightSize / (float)tr, half = _heightSize * 0.5f;
            const int bOcean = 1 << 7, bOffshore = 1 << 18;
            var nwT = new int[tr * tr];
            Parallel.For(0, tr, row =>
            {
                float uz = half - (row + 0.5f) * mps;   // same texel → world mapping as the ocean / beach topology tool
                for (int col = 0; col < tr; col++)
                {
                    float y = HeightBilinear(-half + (col + 0.5f) * mps, -uz);
                    nwT[row * tr + col] = y < 0f ? (y < -30f ? bOcean | bOffshore : bOcean) : 0;
                }
            });
            void SetTopo(int[] a)
            {
                if (_topo == null || _topo.Length != a.Length || _topoMap?.data == null) return;
                System.Array.Copy(a, _topo, a.Length);
                System.Buffer.BlockCopy(a, 0, _topoMap.data, 0, a.Length * 4);
                HmImportRefresh();
            }
            SetTopo(nwT);
            ops.Add(new DelegateOp("clear topology", () => SetTopo(oldT), () => SetTopo(nwT)));
            done.Add("topology");
        }
        if ((f & HmClear.Prefabs) != 0)
        {
            Select(null); _selection.Clear();
            int n = 0;
            foreach (var ins in instances.ToList())
            {
                if (!InstAlive(ins) || EntProxySet.Contains(ins) || ins.Node.GetParent() is not Node3D parent) continue;
                ins.Deleted = true;
                deletedMapIndices.Add(ins.MapIndex);
                if (ins.Node.IsInsideTree()) parent.RemoveChild(ins.Node);
                ops.Add(new DeleteOp(this, ins, parent));
                n++;
            }
            int ne = _npc.Count, nv = _vehicle.Count;
            if (ne > 0) { var b = _npc.Select(x => x.Clone()).ToList(); _npc.Clear(); _npcDirty = true; ops.Add(NpcOp("delete npc spawners", b)); EntSyncNpc(); RefreshNpcPanel(); }
            if (nv > 0) { var b = _vehicle.Select(x => x.Clone()).ToList(); _vehicle.Clear(); _vehicleDirty = true; ops.Add(VehOp("delete vehicles", b)); EntSyncVehicles(); RefreshVehiclePanel(); }
            if (ne + nv > 0) EntRefreshPanel();
            _waterPending = true;   // prefab water / trigger volumes went with them
            done.Add($"{n} prefabs" + (ne + nv > 0 ? $" + {ne + nv} spawners / vehicles" : ""));
        }
        if ((f & HmClear.Paths) != 0 && _world != null)
        {
            DeselectPath();
            var vizData = new HashSet<PathData>(_pathVizes.Select(v => v.Data));
            var loose = new List<(int ix, PathData pd)>();   // paths without a drawn ribbon (fewer than 2 nodes)
            for (int i = _world.paths.Count - 1; i >= 0; i--) if (!vizData.Contains(_world.paths[i])) { loose.Add((i, _world.paths[i])); _world.paths.RemoveAt(i); }
            if (loose.Count > 0)
            {
                loose.Reverse();
                ops.Add(new DelegateOp("delete paths", () => { foreach (var (ix, pd) in loose) _world.paths.Insert(System.Math.Min(ix, _world.paths.Count), pd); },
                    () => { foreach (var (_, pd) in loose) _world.paths.Remove(pd); }));
            }
            int n = loose.Count;
            foreach (var pv in _pathVizes.ToList())
            {
                int kind = pv.BlobKind, idx = kind == 0 ? _world.paths.IndexOf(pv.Data) : -1;
                _pathVizes.Remove(pv);
                if (kind == 1) { _oceanViz = null; _oceanDirty = true; }
                else if (kind == 2) { _apcVizes.Remove(pv); _apcDirty = true; }
                else _world.paths.Remove(pv.Data);
                if (pv.Mesh.IsInsideTree()) pv.Mesh.GetParent()?.RemoveChild(pv.Mesh);
                ops.Add(new DeletePathOp(this, pv, kind, idx));
                n++;
            }
            UpdatePathStatus();
            done.Add($"{n} paths");
        }
        return string.Join(", ", done);
    }


}
