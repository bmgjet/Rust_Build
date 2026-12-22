using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using PD = RustBuild.MapIO.PathData;

namespace RustBuild;

// Raise / Lower Whole Map window.
// The ocean surface stays at y = 0: the heightmap and every placed prefab / custom model / boat / building block /
// path node / NPC spawn / vehicle / IO entity move by the same metres, so land and everything on it keep their
// relative places. One undo step (Ctrl+Z); save afterwards with F5 / File ▸ Save Map.
// AI zones (their box and move / cover points) and the entity records of the map's prefab / entity data block that the
// editor keeps as read (other editors' records, children included: the server reads every record's Position as a world
// position) move too; the block is written back with the new heights on save.
public partial class Main
{
    PanelContainer _mapShiftWin;
    Label _mapShiftInfo, _mapShiftStatus;
    SpinBox _mapShiftAmount;
    Button _mapShiftRaiseBtn, _mapShiftLowerBtn;

    void OpenMapShiftWindow()
    {
        if (_mapShiftWin == null) BuildMapShiftWindow();
        _mapShiftWin.Visible = true;
        _mapShiftWin.MoveToFront();
        RefreshMapShiftWindow();
    }

    void BuildMapShiftWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _mapShiftWin = new PanelContainer { Name = "MapShiftWindow", Position = new Vector2(620, 70), CustomMinimumSize = new Vector2(440, 0), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 7);
        _mapShiftWin.AddChild(vb);

        _mapShiftInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(0.88f, 0.94f, 1f) };
        vb.AddChild(_mapShiftInfo);

        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 7);
        row.AddChild(new Label { Text = "Shift" });
        _mapShiftAmount = new SpinBox { Name = "MapShiftAmount", MinValue = 0, MaxValue = 3000, Step = 0.1, Value = 10, Suffix = " m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddChild(_mapShiftAmount);
        vb.AddChild(row);

        var act = new HBoxContainer(); act.AddThemeConstantOverride("separation", 6);
        _mapShiftRaiseBtn = new Button { Text = "Raise map", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "Move the terrain, prefabs, models and game objects up by this many metres. The ocean surface stays at 0 m." };
        _mapShiftRaiseBtn.Pressed += () => MapShiftApply(1f);
        act.AddChild(_mapShiftRaiseBtn);
        _mapShiftLowerBtn = new Button { Text = "Lower map", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "Move the terrain, prefabs, models and game objects down by this many metres. The ocean surface stays at 0 m." };
        _mapShiftLowerBtn.Pressed += () => MapShiftApply(-1f);
        act.AddChild(_mapShiftLowerBtn);
        vb.AddChild(act);

        var quick = new HBoxContainer(); quick.AddThemeConstantOverride("separation", 4);
        quick.AddChild(new Label { Text = "Set amount:" });
        foreach (int metres in new[] { 1, 10, 100 })
        {
            int m = metres;
            var b = new Button { Text = $"{m} m", FocusMode = Control.FocusModeEnum.None };
            b.Pressed += () => _mapShiftAmount.Value = m;
            quick.AddChild(b);
        }
        vb.AddChild(quick);

        _mapShiftStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(1f, 0.78f, 0.35f), Text = "Ready." };
        vb.AddChild(_mapShiftStatus);

        var help = new Label
        {
            Text = "Moves the heightmap and every placed prefab, custom model, boat, building block / skin, path node, NPC spawn, vehicle, IO entity, AI zone and entity record by the same metres, keeping them on the shifted ground. The sea surface is locked at 0 m. One undo step; save with F5 afterwards.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(420, 0),
            Modulate = new Color(1f, 1f, 1f, 0.72f),
        };
        help.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(help);

        _uiLayer.AddChild(_mapShiftWin);
        MakeFloating(_mapShiftWin, "Raise / Lower Whole Map", 440, 0);
    }

    void RefreshMapShiftWindow()
    {
        bool hasMap = _world != null && _heightRaw != null;
        _mapShiftRaiseBtn.Disabled = !hasMap;
        _mapShiftLowerBtn.Disabled = !hasMap;
        if (!hasMap)
        {
            _mapShiftInfo.Text = "No map is open. Open a Rust map first.";
            return;
        }

        float lo = 0f, hi = 0f;
        if (_terrH != null && _terrH.Length > 0)
        {
            lo = float.MaxValue; hi = float.MinValue;
            foreach (float y in _terrH) { if (y < lo) lo = y; if (y > hi) hi = y; }
        }
        int live = instances.Count(i => InstAlive(i));
        int stored = _world.prefabs?.Count ?? 0;
        int paths = _world.paths?.Count ?? 0;
        int entities = _npc.Count + _vehicle.Count + _io.Count;
        _mapShiftInfo.Text =
            $"Terrain height: {lo:0.#} m (low) to {hi:0.#} m (high); the ocean surface is fixed at 0 m.\n" +
            $"Objects moved together: {live:N0} placed prefab(s) / model(s), {stored:N0} stored prefab(s), {paths:N0} path(s),\n" +
            $"   {_npc.Count:N0} NPC spawn(s), {_vehicle.Count:N0} vehicle spawn(s), {_io.Count:N0} IO entity(ies).";
    }

    void MapShiftApply(float sign)
    {
        float amount = Mathf.Abs((float)_mapShiftAmount.Value);
        if (amount <= 0f) { _mapShiftStatus.Text = "Enter an amount greater than 0 m."; return; }
        float delta = sign * amount;
        SlowOp("Moving the whole map", () =>
        {
            string result = ShiftWholeMap(delta);
            _mapShiftStatus.Text = result;
            RefreshMapShiftWindow();
        }, MapShiftDeltaLabel(delta));
    }

    static string MapShiftDeltaLabel(float delta)
    {
        if (delta > 0f) return $"Raise whole map {Mathf.Abs(delta):0.###} m";
        if (delta < 0f) return $"Lower whole map {Mathf.Abs(delta):0.###} m";
        return "Whole map shift";
    }

    // Shift terrain heights + all placed objects up/down by delta metres. Ocean stays at 0. Returns a status line.
    public string ShiftWholeMap(float delta)
    {
        if (_world == null || _heightRaw == null) return "No map loaded.";
        if (Mathf.Abs(delta) < 1e-3f) return "Shift amount is 0 m: nothing moved.";

        // Full-res terrain heights: store before / after so undo restores exactly (clamped values stay exact).
        var heightsOld = (short[])_heightRaw.Clone();
        var heightsNew = new short[heightsOld.Length];
        for (int k = 0; k < heightsOld.Length; k++) heightsNew[k] = MapShiftHeight(heightsOld[k], delta);

        // Stored prefab records (including volumes / markers that have no live instance) keep their saved position.
        var prefabs = _world.prefabs?.Where(p => p != null && p.position != null).ToArray() ?? Array.Empty<PrefabData>();
        var prefabOldY = prefabs.Select(p => p.position.y).ToArray();
        var prefabNewY = prefabOldY.Select(y => y + delta).ToArray();

        // Live prefab / model instances. Every one is marked modified so SaveTo writes the shifted Y (not Orig).
        var instArr = instances.Where(InstAlive).ToArray();
        var instOldY = new float[instArr.Length];
        var instNewY = new float[instArr.Length];
        var instOldModified = new bool[instArr.Length];
        for (int k = 0; k < instArr.Length; k++)
        {
            var ins = instArr[k];
            var p = ins.Node.GlobalPosition;
            instOldY[k] = p.Y; instNewY[k] = p.Y + delta; instOldModified[k] = ins.Modified;
        }

        // Path nodes: normal paths, APC / CH47 / crate / patrol blob paths and their own stored nodes. Ocean lanes
        // float at sea level (y = 0) and stay put. Arrays hold exact old/new node heights for undo.
        var paths = MapShiftPaths();
        var pathOldY = new float[paths.Length][];
        var pathNewY = new float[paths.Length][];
        for (int k = 0; k < paths.Length; k++)
        {
            var nodes = paths[k]?.nodes;
            int n = nodes?.Length ?? 0;
            pathOldY[k] = new float[n]; pathNewY[k] = new float[n];
            for (int j = 0; j < n; j++)
            {
                float y = nodes[j]?.y ?? 0f;
                pathOldY[k][j] = y;
                pathNewY[k][j] = y + delta;
            }
        }

        // Entity lists: deep-copy snapshots, shifted by the same delta. EntityOp restores them by clone on undo/redo.
        var ops = new List<IUndoable>();
        if (_npc.Count > 0)
        {
            var before = _npc.Where(x => x != null).Select(x => x.Clone()).ToList();
            var after = before.Select(x => { var c = x.Clone(); c.uy += delta; return c; }).ToList();
            ops.Add(new EntityOp<NpcSpawner>("raise/lower NPC spawn points", _npc, before, after, () => { _npcDirty = true; RebuildNpcMarkers(); RefreshNpcPanel(); }));
        }
        if (_vehicle.Count > 0)
        {
            var before = _vehicle.Where(x => x != null).Select(x => x.Clone()).ToList();
            var after = before.Select(x => { var c = x.Clone(); c.uy += delta; return c; }).ToList();
            ops.Add(new EntityOp<VehicleSpawn>("raise/lower vehicle spawn points", _vehicle, before, after, () => { _vehicleDirty = true; RebuildVehicleMarkers(); RefreshVehiclePanel(); }));
        }
        if (_io.Count > 0)
        {
            var before = _io.Where(x => x != null).Select(x => x.Clone()).ToList();
            var after = before.Select(r =>
            {
                var c = r.Clone();
                c.uy += delta;
                foreach (var q in c.inputs.Concat(c.outputs)) if (q != null) q.y += delta;
                return c;
            }).ToList();
            ops.Add(new EntityOp<IOEntityRec>("raise/lower IO entities", _io, before, after, () => { _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel(); }));
        }
        if (_az.Count > 0)
        {
            var before = AzSnap();
            var after = before.Select(z =>
            {
                var c = z.Clone();
                c.Pos.Y += delta;
                foreach (var q in c.Moves.Concat(c.Covers)) q.P.Y += delta;
                return c;
            }).ToList();
            ops.Add(new EntityOp<AzZone>("raise/lower AI zones", _az, before, after, AzChanged));
        }
        int records = 0;
        if (MapShiftRecordsOp(delta, out records) is IUndoable recOp) ops.Add(recOp);

        string label = MapShiftDeltaLabel(delta);
        ops.Add(new WholeMapShiftOp(this, heightsOld, heightsNew, instArr, instOldY, instNewY, instOldModified,
            prefabs, prefabOldY, prefabNewY, paths, pathOldY, pathNewY, label));
        var op = new CompositeOp(label, ops);
        op.DoRedo();
        Push(op);

        int entityCount = _npc.Count + _vehicle.Count + _io.Count;
        GD.Print($"[shiftmap] {label}: heights={heightsOld.Length} insts={instArr.Length} stored={prefabs.Length} paths={paths.Length} npc={_npc.Count} vehicles={_vehicle.Count} io={_io.Count} aizones={_az.Count} records={records} undo={_undoTop}/{_undoStack.Count}");
        string extra = (_az.Count > 0 ? $", {_az.Count:N0} AI zone(s)" : "") + (records > 0 ? $", {records:N0} entity record(s) of the map's entity data" : "");
        return $"{label}: terrain height, {instArr.Length:N0} placed prefab(s) / model(s), {prefabs.Length:N0} stored prefab(s), {paths.Length:N0} path(s), {entityCount:N0} NPC / vehicle / IO record(s){extra} moved together. One undo step; press F5 to save.";
    }

    // The entity records of the prefab / entity data block (kept as read and written back on save): every record's Position,
    // children included, moves by delta in the block bytes; the copies the Map Data window and markers show move with them.
    IUndoable MapShiftRecordsOp(float delta, out int count)
    {
        count = 0;
        if (_pd?.Plain == null || _pd.Get(ProtectedData.Entities) is not byte[] before) return null;
        JsonArray arr; bool wrapped;
        try { arr = PdJsonArray(before, out wrapped); } catch (Exception ex) { GD.Print($"[shiftmap] entity records unreadable ({ex.Message}): not moved"); return null; }
        if (arr == null) return null;
        int n = 0;
        void Walk(JsonNode node)
        {
            if (node is not JsonObject o) return;
            if (MapShiftY(o, delta)) n++;
            if (PdProp(o, "Children") is JsonArray ch) foreach (var c in ch) Walk(c);
        }
        foreach (var node in arr) Walk(node);
        count = n;
        if (n == 0) return null;
        string json = arr.ToJsonString(PdJsonOpts);
        if (wrapped) json = JsonValue.Create(json).ToJsonString(PdJsonOpts);
        return new RecordShiftOp(this, before, System.Text.Encoding.UTF8.GetBytes(json), _pdEnts.ToList(), delta);
    }

    // Position.y += delta of one record; false when it has no Position
    static bool MapShiftY(JsonObject o, float delta)
    {
        if (PdProp(o, "Position") is not JsonObject pos) return false;
        string key = pos.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, "y", StringComparison.OrdinalIgnoreCase)) ?? "y";
        pos[key] = JsonValue.Create(PdNum(PdProp(pos, "y")) + delta);
        return true;
    }

    sealed class RecordShiftOp : IUndoable
    {
        readonly Main m; readonly byte[] before, after; readonly List<JsonObject> shown; readonly float delta;
        public RecordShiftOp(Main m, byte[] before, byte[] after, List<JsonObject> shown, float delta) { this.m = m; this.before = before; this.after = after; this.shown = shown; this.delta = delta; }
        public string Label => "raise/lower entity records";
        void Apply(bool redo)
        {
            if (m._pd?.Plain == null) return;
            PdSetBlock(m._pd.Plain, ProtectedData.Entities, redo ? after : before);
            foreach (var o in shown) MapShiftY(o, redo ? delta : -delta);
            m._pdOverlayDirty = true;
        }
        public void DoUndo() => Apply(false);
        public void DoRedo() => Apply(true);
    }

    static short MapShiftHeight(short raw, float delta)
    {
        float y = YOff + raw / 32766f * MaxH + delta;   // same world-Y conversion as RecomputeDecimated
        float v = (y - YOff) / MaxH * 32766f;
        return (short)System.Math.Clamp(v, short.MinValue, short.MaxValue);
    }

    // Every path whose nodes carry heights: world paths + every drawn path viz except ocean lanes (BlobKind 1).
    PD[] MapShiftPaths()
    {
        var set = new HashSet<PD>();
        if (_world?.paths != null)
            foreach (var pd in _world.paths)
                if (pd?.nodes != null && pd.nodes.Length > 0) set.Add(pd);
        var ocean = new HashSet<PD>();
        if (_oceanViz?.Data != null) ocean.Add(_oceanViz.Data);
        foreach (var pv in _pathVizes)
            if (pv?.Data != null && pv.BlobKind == 1) ocean.Add(pv.Data);
        set.ExceptWith(ocean);
        foreach (var pv in _pathVizes)
        {
            if (pv?.Data?.nodes == null || pv.Data.nodes.Length == 0 || pv.BlobKind == 1) continue;
            set.Add(pv.Data);
        }
        foreach (var pv in _apcVizes)
            if (pv?.Data?.nodes != null && pv.Data.nodes.Length > 0) set.Add(pv.Data);
        return set.ToArray();
    }

    // Rebuild the views that depend on shifted positions: inland water, terrain cull volumes, path ribbons / handles,
    // entity markers / IO visuals and the selected instance's inspector fields.
    void RefreshWholeMapShiftViews()
    {
        _apcDirty = true;
        SyncIOPositions();
        RebuildWaterCullVolumes();
        BuildWaterMesh();
        foreach (var pv in _pathVizes.ToList())
        {
            if (pv?.Data == null || pv.Mesh == null || !GodotObject.IsInstanceValid(pv.Mesh)) continue;
            RebuildPathViz(pv);
        }
        UpdatePt2NodeMark();
        RebuildNpcMarkers(); RefreshNpcPanel();
        RebuildVehicleMarkers(); RefreshVehiclePanel();
        RebuildIOVisuals(); RefreshIOPanel();
        if (_selected != null && InstAlive(_selected)) SelectNoRebuild(_selected);
    }

    sealed class WholeMapShiftOp : IUndoable
    {
        readonly Main m;
        readonly short[] heightsOld, heightsNew;
        readonly Inst[] insts;
        readonly float[] instOldY, instNewY;
        readonly bool[] instOldModified;
        readonly PrefabData[] prefabs;
        readonly float[] prefabOldY, prefabNewY;
        readonly PD[] paths;
        readonly float[][] pathOldY, pathNewY;
        readonly string label;

        public WholeMapShiftOp(Main m, short[] heightsOld, short[] heightsNew, Inst[] insts, float[] instOldY, float[] instNewY,
            bool[] instOldModified, PrefabData[] prefabs, float[] prefabOldY, float[] prefabNewY, PD[] paths,
            float[][] pathOldY, float[][] pathNewY, string label)
        {
            this.m = m; this.heightsOld = heightsOld; this.heightsNew = heightsNew;
            this.insts = insts; this.instOldY = instOldY; this.instNewY = instNewY; this.instOldModified = instOldModified;
            this.prefabs = prefabs; this.prefabOldY = prefabOldY; this.prefabNewY = prefabNewY;
            this.paths = paths; this.pathOldY = pathOldY; this.pathNewY = pathNewY; this.label = label;
        }

        public string Label => label;

        void Apply(bool redo)
        {
            var heights = redo ? heightsNew : heightsOld;
            if (m._heightRaw != null && heights != null) System.Array.Copy(heights, m._heightRaw, System.Math.Min(m._heightRaw.Length, heights.Length));
            m.RecomputeDecimated();
            m.RebuildHeightRegion(0, m._chunksX - 1, 0, m._chunksX - 1);
            m.BuildMinimap();

            for (int k = 0; k < prefabs.Length; k++)
                if (prefabs[k]?.position != null) prefabs[k].position.y = redo ? prefabNewY[k] : prefabOldY[k];

            for (int k = 0; k < insts.Length; k++)
            {
                var ins = insts[k];
                if (ins == null || ins.Deleted || ins.Node == null || !GodotObject.IsInstanceValid(ins.Node)) continue;
                var p = ins.Node.GlobalPosition;
                ins.Node.GlobalPosition = new Vector3(p.X, redo ? instNewY[k] : instOldY[k], p.Z);
                ins.Modified = redo ? true : instOldModified[k];
            }

            for (int k = 0; k < paths.Length; k++)
            {
                var nodes = paths[k]?.nodes;
                if (nodes == null) continue;
                var ys = redo ? pathNewY[k] : pathOldY[k];
                if (ys == null) continue;
                int n = System.Math.Min(nodes.Length, ys.Length);
                for (int j = 0; j < n; j++) if (nodes[j] != null) nodes[j].y = ys[j];
            }

            m._apcDirty = true;
            m.RefreshWholeMapShiftViews();
        }

        public void DoUndo() => Apply(false);
        public void DoRedo() => Apply(true);
    }
}
