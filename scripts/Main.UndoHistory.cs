using Godot;
using AssetStudio;
using System.Linq;
using RustBuild.Core;
using RustBuild.MapIO;
using System.Xml.Linq;
using ASM = AssetStudio.Mesh;
using ASM2D = AssetStudio.Texture2D;
using ASMTEX = AssetStudio.Texture;
using ASMMat = AssetStudio.Material;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using GAABB = Godot.Aabb; // Godot's type is `Aabb`; AssetStudio.AABB (m_Center/m_Extent) is also in scope via `using AssetStudio;`
using GTransform = Godot.Transform3D; // `Transform` alone binds to AssetStudio.Transform (Unity component)

namespace RustBuild;

public partial class Main
{
    // ---- Undo / redo --------------------------------------------------------------------
    // Counts every change of the map: steps pushed, undone and redone, and new terrain heights. Views that rebuild after an edit
    // compare this. The undo position alone is not enough: a full history drops a step for every new one and stays the same.
    int _editRev;

    void Push(IUndoable op)
    {
        if (CoopViewOnlyPush(op)) return;   // co-op viewer: committed edits are undone at once (CoopRoles.cs)
        if (CoopZonePush(op)) return;   // co-op edit zone: edits outside it are undone at once (CoopZones.cs)
        if (_undoTop < _undoStack.Count) _undoStack.RemoveRange(_undoTop, _undoStack.Count - _undoTop);
        _undoStack.Add(op);
        _undoTop++; _editRev++;
        GD.Print($"[undo] +{op.Label} (depth={_undoTop}/{_undoStack.Count})");
        ZipMarkDirty();
        CoopMarkDirty();
        CoopBigChangesOnPush(op);   // CoopBigChanges.cs: a big step goes to the co-op players as a whole map
        UndoAfterPush();   // UndoDepth.cs
        if (_undoPanel != null && _undoPanel.Visible) RefreshUndoHistory();
    }

    // after undo / redo: prefabs the step took off the map leave the selection
    void SelectionDropGone()
    {
        if (_selection.RemoveAll(i => i?.Node == null || !IsInstanceValid(i.Node) || !i.Node.IsInsideTree()) == 0) return;
        if (_selected == null || !_selection.Contains(_selected)) { if (_selection.Count > 0) SetPrimaryBox(_selection[^1]); else Select(null); }
        else SetPrimaryBox(_selected);
    }

    void Undo()
    {
        if (_undoTop <= 0) { GD.Print("[undo] nothing to undo"); return; }
        _undoTop--;
        var op = _undoStack[_undoTop];
        _editRev++;
        WaterBatch(op.DoUndo);   // SelectionPerf.cs: one water rebuild per step, not one per trigger volume
        SelectionDropGone();
        if (_tunnelMode) { _tunPending.Clear(); TunScan(); }
        GD.Print($"[undo] -{op.Label} (depth={_undoTop}/{_undoStack.Count})");
        ZipMarkDirty();
        CoopMarkDirty();
        if (_undoPanel != null && _undoPanel.Visible) RefreshUndoHistory();
    }

    // Public wrappers so GDScript eval (duck-typed get_node) can drive undo/redo in verifiers —
    // the bare Undo/Redo names collide with GDScript Object built-ins and are unreachable via eval.
    public void UndoSelection() => Undo();
    public void RedoSelection() => Redo();

    void Redo()
    {
        if (_undoTop >= _undoStack.Count) { GD.Print("[redo] nothing to redo"); return; }
        var op = _undoStack[_undoTop];
        _editRev++;
        WaterBatch(op.DoRedo);   // SelectionPerf.cs
        SelectionDropGone();
        _undoTop++;
        if (_tunnelMode) { _tunPending.Clear(); TunScan(); }
        GD.Print($"[redo] {op.Label} (depth={_undoTop}/{_undoStack.Count})");
        ZipMarkDirty();
        CoopMarkDirty();
        if (_undoPanel != null && _undoPanel.Visible) RefreshUndoHistory();
    }

    // ---- Undo History panel: visual command stack; click an entry to revert to that depth ----
    PanelContainer _undoPanel; ItemList _undoList; Label _undoPosLabel;

    void ToggleUndoHistoryPanel()
    {
        if (_undoPanel == null) BuildUndoHistoryPanel();
        if (_undoPanel != null) { _undoPanel.Visible = !_undoPanel.Visible; if (_undoPanel.Visible) RefreshUndoHistory(); }
    }

    void BuildUndoHistoryPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _undoPanel = new PanelContainer { Name = "UndoHistory", Position = new Vector2(600, 64), CustomMinimumSize = new Vector2(320, 0), Visible = false };
        var vb = new VBoxContainer();
        _undoPanel.AddChild(vb);
        _undoList = new ItemList { CustomMinimumSize = new Vector2(300, 320), SelectMode = ItemList.SelectModeEnum.Single, AllowRmbSelect = false, AllowSearch = false };
        _undoList.ItemSelected += (long ix) => UndoSafetyRevertToDepth((int)ix, () => RevertToDepth((int)ix));
        vb.AddChild(_undoList);
        _undoPosLabel = new Label { Text = "" };
        vb.AddChild(_undoPosLabel);
        _undoWin = MakeFloating(_undoPanel, "Undo History", 320, 400);
    }

    void RefreshUndoHistory()
    {
        if (_undoList == null) return;
        _undoList.Clear();
        int ix0 = _undoList.AddItem("(initial state)");
        _undoList.SetItemCustomFgColor(ix0, new Color(0.5f, 0.5f, 0.5f));
        for (int i = 0; i < _undoStack.Count; i++)
        {
            int ix = _undoList.AddItem($"{i + 1}. {_undoStack[i].Label}");
            _undoList.SetItemCustomFgColor(ix, i < _undoTop ? new Color(0.92f, 0.92f, 0.92f) : new Color(0.45f, 0.45f, 0.45f));
        }
        if (_undoPosLabel != null) _undoPosLabel.Text = $"applied {_undoTop} / {_undoStack.Count}   (click an entry to revert)\n{UndoMemText()}";
    }

    void RevertToDepth(int target)
    {
        target = Mathf.Clamp(target, 0, _undoStack.Count);
        while (_undoTop > target) Undo();
        while (_undoTop < target) Redo();
        RefreshUndoHistory();
        GD.Print($"[undohist] revert to depth {target} (now {_undoTop}/{_undoStack.Count})");
    }


    void RebuildHeightRegion(int imin, int imax, int jmin, int jmax)
    {
        RecomputeDecimated();
        for (int cz = imin; cz <= imax; cz++)
            for (int cx = jmin; cx <= jmax; cx++)
                RebuildChunk(cx, cz);
    }

    void RebuildChunkRect(int imin, int imax, int jmin, int jmax)
    {
        for (int cz = imin; cz <= imax; cz++)
            for (int cx = jmin; cx <= jmax; cx++)
                RebuildChunk(cx, cz);
    }

    // Commit the current sculpt stroke into an undo op (captures old+new height values + dirty chunk rect).
    void CommitSculpt()
    {
        if (StkCommitSculpt()) return;   // TerrainFast.cs: stroke recorded by the snapshot
        if (_sculptTouched == null || _sculptTouched.Count == 0) { _sculptTouched = null; return; }
        int res = _heightRes;
        var idxs = new int[_sculptTouched.Count];
        var olds = new short[idxs.Length];
        var news = new short[idxs.Length];
        int mini = int.MaxValue, maxi = int.MinValue, minj = int.MaxValue, maxj = int.MinValue, n = 0;
        foreach (var kv in _sculptTouched)
        {
            int idx = kv.Key;
            idxs[n] = idx; olds[n] = kv.Value; news[n] = _heightRaw[idx]; n++;
            int i = idx / res, j = idx % res;
            if (i < mini) mini = i; if (i > maxi) maxi = i;
            if (j < minj) minj = j; if (j > maxj) maxj = j;
        }
        int sc = Step * Chunk;
        int jmin = System.Math.Clamp(minj / sc, 0, _chunksX - 1), jmax = System.Math.Clamp(maxj / sc, 0, _chunksX - 1);
        int imin = System.Math.Clamp(mini / sc, 0, _chunksX - 1), imax = System.Math.Clamp(maxi / sc, 0, _chunksX - 1);
        // Auto-adjust prefab height: prefabs whose full-res texel was sculpted ride the local height delta.
        Inst[] movedArr = null; float[] oldYs = null, newYs = null;
        if (_autoAdjustPrefab)
        {
            float mPerSample = _heightSize / (float)(res - 1);
            var mv = new List<Inst>(); var oy = new List<float>(); var ny = new List<float>();
            foreach (var ins in instances)
            {
                if (ins.Deleted || ins.Node == null) continue;
                var p = ins.Node.GlobalPosition;
                int ci = (int)System.Math.Round((p.Z + _heightSize * 0.5f) / mPerSample);
                int cj = (int)System.Math.Round((p.X + _heightSize * 0.5f) / mPerSample);
                if (ci < 0 || ci >= res || cj < 0 || cj >= res) continue;
                int idx = ci * res + cj;
                if (!_sculptTouched.TryGetValue(idx, out short orig)) continue;
                float d = (_heightRaw[idx] - orig) / 32766f * MaxH;
                if (System.Math.Abs(d) < 1e-4f) continue;
                mv.Add(ins); oy.Add(p.Y); ny.Add(p.Y + d);
                ins.Node.GlobalPosition = new Vector3(p.X, p.Y + d, p.Z);
                ins.Modified = true;
            }
            if (mv.Count > 0) { movedArr = mv.ToArray(); oldYs = oy.ToArray(); newYs = ny.ToArray(); if (_selected != null) Select(_selected); }
        }
        Push(new SculptOp(this, idxs, olds, news, imin, imax, jmin, jmax, movedArr, oldYs, newYs));
        // Live minimap refresh over the touched full-res rect (was stale until the next full reload).
        { float mpsM = _heightSize / (float)(res - 1), hh = _heightSize * 0.5f; UpdateMinimapWorldRect(-hh + minj * mpsM, -hh + maxj * mpsM, -hh + mini * mpsM, -hh + maxi * mpsM); }
        _sculptTouched = null;
    }

    // Commit the current paint stroke into an undo op (captures old+new splat bytes + dirty chunk rect).
    void CommitPaint()
    {
        _condCache = null;   // PainterExtras.cs
        switch (_paintTouchedType)
        {
            case 1: CommitPlanePaint(_paintTouched, _biomeMap, _biomeRes, "biome paint"); _paintTouched = null; break;
            case 2: CommitPlanePaint(_paintTouched, _alphaMap, _alphaRes, "alpha paint"); _paintTouched = null; break;
            case 3: CommitTopoPaint(); break;
            case 4: CommitCustomTopo(); break;
            case WaterLayer: CommitWaterPaint(); break;   // WaterMapEditor.cs
            default: if (_paintTool == CliffToolId) CommitCliffPaint(); else CommitSplatPaint(); break;
        }
    }

    // splat stroke -> PaintOp (visual: rebuild chunks + rebake albedo rect)
    void CommitSplatPaint()
    {
        if (StkCommitSplat()) return;   // TerrainFast.cs: stroke recorded by the snapshot
        if (_paintTouched == null || _paintTouched.Count == 0) { _paintTouched = null; return; }
        int sr = _splatRes, plane = sr * sr;
        var idxs = new int[_paintTouched.Count];
        var olds = new byte[idxs.Length];
        var news = new byte[idxs.Length];
        int minc = int.MaxValue, maxc = int.MinValue, minr = int.MaxValue, maxr = int.MinValue, n = 0;
        foreach (var kv in _paintTouched)
        {
            int abs = kv.Key;
            idxs[n] = abs; olds[n] = kv.Value; news[n] = _splat[abs]; n++;
            int baseIdx = abs % plane; int row = baseIdx / sr, col = baseIdx % sr;
            if (col < minc) minc = col; if (col > maxc) maxc = col;
            if (row < minr) minr = row; if (row > maxr) maxr = row;
        }
        // splat texel -> full-res height index (splatSize==heightSize): hcol = col*(heightRes-1)/sr
        int num = _heightRes - 1, sc = Step * Chunk;
        int jmin = System.Math.Clamp(minc * num / sr / sc, 0, _chunksX - 1), jmax = System.Math.Clamp(maxc * num / sr / sc, 0, _chunksX - 1);
        int imin = System.Math.Clamp(minr * num / sr / sc, 0, _chunksX - 1), imax = System.Math.Clamp(maxr * num / sr / sc, 0, _chunksX - 1);
        Push(new PaintOp(this, idxs, olds, news, imin, imax, jmin, jmax));
        if (_realTerrainTex)
        {
            float mpsS = _splatSize / (float)sr, h0 = _heightSize * 0.5f;
            RebakeAlbedoRect(-h0 + minc * mpsS, -h0 + (maxc + 1) * mpsS, -h0 + minr * mpsS, -h0 + (maxr + 1) * mpsS);
        }
        _paintTouched = null;
    }

    // biome/alpha stroke -> PlanePaintOp on the MapData blob (data-only, no visual rebuild)
    void CommitPlanePaint(Dictionary<int, byte> touched, MapData md, int res, string label)
    {
        if (StkCommitPlane(touched, md, res, label)) return;   // TerrainFast.cs: stroke recorded by the snapshot
        if (touched == null || touched.Count == 0 || md == null) { _paintTouched = null; return; }
        var idxs = new int[touched.Count];
        var olds = new byte[idxs.Length];
        var news = new byte[idxs.Length];
        int n = 0;
        int minc = int.MaxValue, maxc = int.MinValue, minr = int.MaxValue, maxr = int.MinValue;
        foreach (var kv in touched)
        {
            idxs[n] = kv.Key; olds[n] = kv.Value; news[n] = md.data[kv.Key]; n++;
            int row = kv.Key / res, col = kv.Key % res;
            if (col < minc) minc = col; if (col > maxc) maxc = col;
            if (row < minr) minr = row; if (row > maxr) maxr = row;
        }
        Push(new PlanePaintOp(this, md, label, idxs, olds, news, res));
        // Alpha map now drives terrain transparency (albedo alpha channel) — rebake the stroke rect so holes appear live.
        if (md == _alphaMap && res >= 2 && (_terrainSplatMat != null || (_realTerrainTex && _albedoTex != null)))
        {
            float amps = _heightSize / (float)res, h0 = _heightSize * 0.5f;
            RebakeAlbedoRect(-h0 + minc * amps, -h0 + (maxc + 1) * amps, -h0 + minr * amps, -h0 + (maxr + 1) * amps);
        }
    }

    // topology stroke -> TopoPaintOp (int32 bitmask restore + MapData sync)
    void CommitTopoPaint()
    {
        if (StkCommitTopo()) return;   // TerrainFast.cs: stroke recorded by the snapshot
        if (_topoTouched == null || _topoTouched.Count == 0) { _topoTouched = null; return; }
        var idxs = new int[_topoTouched.Count];
        var olds = new int[idxs.Length];
        var news = new int[idxs.Length];
        int n = 0;
        foreach (var kv in _topoTouched) { idxs[n] = kv.Key; olds[n] = kv.Value; news[n] = _topo[kv.Key]; n++; }
        Push(new TopoPaintOp(this, idxs, olds, news));
        if (TopoTouchesWater(olds, news)) BuildWaterMeshSoon();   // WaterBuild.cs
        _topoTouched = null;
    }

    sealed class TransformOp : IUndoable
    {
        readonly Main m; readonly Inst ins; readonly GTransform before, after;
        public string Label => "move/rotate";
        public TransformOp(Main m, Inst ins, GTransform b, GTransform a) { this.m = m; this.ins = ins; before = b; after = a; }
        public void DoUndo() { ins.Node.GlobalTransform = before; ins.Modified = true; if (m._selected == ins) m.SelectNoRebuild(ins); m.RebuildWaterFor(ins); }
        public void DoRedo() { ins.Node.GlobalTransform = after; ins.Modified = true; if (m._selected == ins) m.SelectNoRebuild(ins); m.RebuildWaterFor(ins); }
    }

    sealed class DeleteOp : IUndoable
    {
        readonly Main m; readonly Inst ins; readonly Node3D parent;
        public string Label => "delete";
        public DeleteOp(Main m, Inst ins, Node3D p) { this.m = m; this.ins = ins; parent = p; }
        public void DoUndo() { ins.Deleted = false; m.deletedMapIndices.Remove(ins.MapIndex); if (!ins.Node.IsInsideTree()) parent.AddChild(ins.Node); if (m._selected == ins) m.Select(ins); m.RebuildWaterFor(ins); }
        public void DoRedo() { ins.Deleted = true; m.deletedMapIndices.Add(ins.MapIndex); if (ins.Node.IsInsideTree()) parent.RemoveChild(ins.Node); if (m._selected == ins) m.Select(null); m.RebuildWaterFor(ins); }
    }

    sealed class PlaceOp : IUndoable
    {
        readonly Main m; readonly Inst ins; readonly Node3D parent;
        public string Label => "place";
        public PlaceOp(Main m, Inst ins, Node3D p) { this.m = m; this.ins = ins; parent = p; }
        public void DoUndo() { if (ins.Node.IsInsideTree()) parent.RemoveChild(ins.Node); m.PlaceUndoRemove(ins); m.RebuildWaterFor(ins); }   // selection: SelectionDropGone
        public void DoRedo() { if (!ins.Node.IsInsideTree()) parent.AddChild(ins.Node); m.instances.Add(ins); m._newPlacements.Add(ins.NewPath); m.RebuildWaterFor(ins); }
    }

    // Batched scatter stamp: one undo removes/re-adds the whole disc of placed instances.
    sealed class ScatterOp : IUndoable
    {
        readonly Main m; readonly List<Inst> es; readonly Node3D parent;
        public string Label => "scatter";
        public ScatterOp(Main m, List<Inst> es, Node3D p) { this.m = m; this.es = es; parent = p; }
        public void DoUndo() { foreach (var ins in es) { if (ins.Node.IsInsideTree()) parent.RemoveChild(ins.Node); m.instances.Remove(ins); } foreach (var ins in es) m._newPlacements.Remove(ins.NewPath); }
        public void DoRedo() { foreach (var ins in es) { if (!ins.Node.IsInsideTree()) parent.AddChild(ins.Node); m.instances.Add(ins); m._newPlacements.Add(ins.NewPath); } }
    }

    // Groups several existing single ops so one undo/redo reverts/applies the whole batch.
    // Undo runs children in reverse (LIFO), redo in forward order.
    sealed class CompositeOp : IUndoable
    {
        readonly List<IUndoable> ops; readonly string label;
        public string Label => label;
        public CompositeOp(string label, List<IUndoable> ops) { this.label = label; this.ops = ops; }
        public void DoUndo() { for (int i = ops.Count - 1; i >= 0; i--) ops[i].DoUndo(); }
        public void DoRedo() { for (int i = 0; i < ops.Count; i++) ops[i].DoRedo(); }
    }

    // One swapped instance in a replace-all op: keeps both nodes alive so undo/redo just re-parents.
    sealed class ReplaceEntry
    {
        public Inst ins; public Node3D oldNode, newNode; public GTransform oldXform;
        public uint oldId, newId; public int oldMapIndex; public bool oldIsNew, oldModified;
        public string oldNewPath, newPath; public PrefabData oldOrig;
    }

    sealed class ReplaceOp : IUndoable
    {
        readonly Main m; readonly List<ReplaceEntry> es;
        public string Label => "replace";
        public ReplaceOp(Main m, List<ReplaceEntry> es) { this.m = m; this.es = es; }
        void Apply(bool toNew)
        {
            foreach (var e in es)
            {
                if (toNew)
                {
                    if (e.oldNode.IsInsideTree()) m.world.RemoveChild(e.oldNode);
                    if (!e.newNode.IsInsideTree()) m.world.AddChild(e.newNode);
                    e.ins.Node = e.newNode; e.ins.NewPath = e.newPath; e.ins.IsNew = true; e.ins.Modified = true; e.ins.Id = e.newId; e.ins.MapIndex = -1; e.ins.Orig = null; if (e.oldMapIndex >= 0) m.deletedMapIndices.Add(e.oldMapIndex);
                }
                else
                {
                    if (e.newNode.IsInsideTree()) m.world.RemoveChild(e.newNode);
                    if (!e.oldNode.IsInsideTree()) m.world.AddChild(e.oldNode);
                    e.ins.Node = e.oldNode; e.ins.Id = e.oldId; e.ins.MapIndex = e.oldMapIndex; e.ins.IsNew = e.oldIsNew; e.ins.NewPath = e.oldNewPath; e.ins.Orig = e.oldOrig; e.ins.Modified = e.oldModified; if (e.oldMapIndex >= 0) m.deletedMapIndices.Remove(e.oldMapIndex);
                }
            }
            m.ReplaceRefresh(es);
        }
        public void DoUndo() => Apply(false);
        public void DoRedo() => Apply(true);
    }

    sealed class PathNodeOp : IUndoable
    {
        readonly Main m; readonly PathViz pv; readonly int nodeIdx;
        readonly RustBuild.MapIO.VectorData before, after;
        public string Label => "path node";
        public PathNodeOp(Main m, PathViz pv, int nodeIdx, RustBuild.MapIO.VectorData b, RustBuild.MapIO.VectorData a) { this.m = m; this.pv = pv; this.nodeIdx = nodeIdx; before = b; after = a; }
        void Apply(RustBuild.MapIO.VectorData v)
        {
            var n = pv.Data.nodes[nodeIdx]; n.x = v.x; n.y = v.y; n.z = v.z;
            m.RebuildPathViz(pv);
            if (pv.BlobKind == 1) m._oceanDirty = true; else if (pv.BlobKind == 2) m._apcDirty = true;
            if (m._selPath == pv && m._handleMM != null && nodeIdx < m._nodeWorld.Count)
            {
                var wp = m.NodeWorldPos(pv, n);
                m._nodeWorld[nodeIdx] = wp;
                m._handleMM.Multimesh.SetInstanceTransform(nodeIdx, new GTransform(Basis.Identity, wp));
            }
        }
        public void DoUndo() => Apply(before);
        public void DoRedo() => Apply(after);
    }

    // undo/redo of DELETING an existing path (normal PathData OR ocean/APC blob path). The caller
    // applies the removal first, then Pushes this; DoUndo re-inserts (at the original index for
    // normal paths), DoRedo removes again. The mesh node is detached (never freed) so redo can re-add it.
    sealed class DeletePathOp : IUndoable
    {
        readonly Main m; readonly PathViz pv; readonly int kind; readonly int insertIndex;
        public string Label => kind == 1 ? "delete ocean path" : kind == 2 ? "delete APC path" : "delete path";
        public DeletePathOp(Main m, PathViz pv, int kind, int insertIndex) { this.m = m; this.pv = pv; this.kind = kind; this.insertIndex = insertIndex; }
        void Remove()
        {
            if (m._selPath == pv) m.DeselectPath();
            m._pathVizes.Remove(pv);
            if (kind == 1) { m._oceanViz = null; m._oceanDirty = true; }
            else if (kind == 2) { m._apcVizes.Remove(pv); m._apcDirty = true; }
            else m._world.paths.Remove(pv.Data);
            if (pv.Mesh.IsInsideTree()) pv.Mesh.GetParent()?.RemoveChild(pv.Mesh); // keep alive for redo
        }
        void Restore()
        {
            if (kind == 1) { m._oceanViz = pv; m._oceanDirty = true; }
            else if (kind == 2) { if (!m._apcVizes.Contains(pv)) m._apcVizes.Add(pv); m._apcDirty = true; }
            else if (kind is not (3 or 4 or 5) && !m._world.paths.Contains(pv.Data)) m._world.paths.Insert(System.Math.Min(insertIndex, m._world.paths.Count), pv.Data);
            if (!m._pathVizes.Contains(pv)) m._pathVizes.Add(pv);
            if (!pv.Mesh.IsInsideTree()) m._pathsRoot.AddChild(pv.Mesh);
            pv.Mesh.Visible = true;
        }
        public void DoUndo() => Restore();
        public void DoRedo() => Remove();
    }

    // undo/redo of a newly-created path: detach from picking list + world.paths and hide on undo; re-add on redo
    sealed class NewPathOp : IUndoable
    {
        readonly Main m; readonly PathViz pv;
        public string Label => "new path";
        public NewPathOp(Main m, PathViz pv) { this.m = m; this.pv = pv; }
        public void DoUndo()
        {
            m._world.paths.Remove(pv.Data);
            m._pathVizes.Remove(pv);
            if (m._selPath == pv) m.DeselectPath();
            pv.Mesh.Visible = false;
        }
        public void DoRedo()
        {
            if (!m._world.paths.Contains(pv.Data)) m._world.paths.Add(pv.Data);
            if (!m._pathVizes.Contains(pv)) m._pathVizes.Add(pv);
            pv.Mesh.Visible = true;
        }
    }

    // undo/redo of a newly-created OCEAN/APC blob path: like NewPathOp but for blob-stored paths
    // (removed from _pathVizes + hidden on undo; re-added on redo; marks the blob dirty both ways)
    sealed class BlobPathOp : IUndoable
    {
        readonly Main m; readonly PathViz pv; readonly int kind;
        public string Label => kind == 1 ? "new ocean path" : "new APC path";
        public BlobPathOp(Main m, PathViz pv, int kind) { this.m = m; this.pv = pv; this.kind = kind; }
        public void DoUndo()
        {
            if (m._selPath == pv) m.DeselectPath();
            m._pathVizes.Remove(pv);
            if (kind == 1) { m._oceanViz = null; m._oceanDirty = true; }
            else { m._apcVizes.Remove(pv); m._apcDirty = true; }
            if (pv.Mesh.IsInsideTree()) pv.Mesh.GetParent()?.RemoveChild(pv.Mesh); // keep alive for redo (never Free)
        }
        public void DoRedo()
        {
            m._pathsRoot.AddChild(pv.Mesh);
            m._pathVizes.Add(pv);
            if (kind == 1) { m._oceanViz = pv; m._oceanDirty = true; }
            else { m._apcVizes.Add(pv); m._apcDirty = true; }
        }
    }

    sealed class SculptOp : IUndoable
    {
        readonly Main m; readonly int[] idx; readonly short[] olds, news; readonly int imin, imax, jmin, jmax;
        readonly Inst[] moved; readonly float[] oldY, newY;   // auto-adjust prefab height (bundled so one undo reverts terrain+prefabs together)
        public string Label => "sculpt";
        public SculptOp(Main m, int[] idx, short[] olds, short[] news, int imin, int imax, int jmin, int jmax, Inst[] moved = null, float[] oldY = null, float[] newY = null) { this.m = m; this.idx = idx; this.olds = olds; this.news = news; this.imin = imin; this.imax = imax; this.jmin = jmin; this.jmax = jmax; this.moved = moved; this.oldY = oldY; this.newY = newY; }
        void ApplyPrefabs(float[] ys) { if (moved == null) return; for (int k = 0; k < moved.Length; k++) { var n = moved[k].Node; var p = n.GlobalPosition; n.GlobalPosition = new Vector3(p.X, ys[k], p.Z); moved[k].Modified = true; } if (m._selected != null && moved != null) for (int k = 0; k < moved.Length; k++) if (moved[k] == m._selected) { m.Select(m._selected); break; } }
        public void DoUndo() { for (int k = 0; k < idx.Length; k++) m._heightRaw[idx[k]] = olds[k]; m.RebuildHeightRegion(imin, imax, jmin, jmax); m.UpdateMinimapChunks(imin, imax, jmin, jmax); ApplyPrefabs(oldY); }
        public void DoRedo() { for (int k = 0; k < idx.Length; k++) m._heightRaw[idx[k]] = news[k]; m.RebuildHeightRegion(imin, imax, jmin, jmax); m.UpdateMinimapChunks(imin, imax, jmin, jmax); ApplyPrefabs(newY); }
    }

    // full height-array replace (heightmap PNG import): one undo restores the entire prior heightmap.
    sealed class HeightmapOp : IUndoable
    {
        readonly Main m; readonly short[] olds, news;
        public string Label => "heightmap import";
        public HeightmapOp(Main m, short[] olds, short[] news) { this.m = m; this.olds = olds; this.news = news; }
        void Apply(short[] src)
        {
            System.Array.Copy(src, m._heightRaw, src.Length);
            m.RecomputeDecimated();
            m.RebuildHeightRegion(0, m._chunksX - 1, 0, m._chunksX - 1);
            m.BuildMinimap();
        }
        public void DoUndo() => Apply(olds);
        public void DoRedo() => Apply(news);
    }

    // Full terrain-layer PNG import: swaps whole byte[] planes (splat / biome / alpha) in place,
    // rebakes the terrain textures once per undo/redo (not per layer).
    sealed class LayerImportOp : IUndoable
    {
        readonly Main m; readonly List<(byte[] arr, byte[] olds, byte[] news)> layers;
        public string Label => "terrain layer import";
        public LayerImportOp(Main m, List<(byte[], byte[], byte[])> layers) { this.m = m; this.layers = layers; }
        void Apply(bool redo)
        {
            foreach (var (arr, olds, news) in layers) { var src = redo ? news : olds; System.Array.Copy(src, 0, arr, 0, arr.Length); }
            m.RebakeTerrainTextures();
        }
        public void DoUndo() => Apply(false);
        public void DoRedo() => Apply(true);
    }

    sealed class PaintOp : IUndoable
    {
        readonly Main m; readonly int[] idx; readonly byte[] olds, news; readonly int imin, imax, jmin, jmax;
        public string Label => "paint";
        public PaintOp(Main m, int[] idx, byte[] olds, byte[] news, int imin, int imax, int jmin, int jmax) { this.m = m; this.idx = idx; this.olds = olds; this.news = news; this.imin = imin; this.imax = imax; this.jmin = jmin; this.jmax = jmax; }
        public void DoUndo() { for (int k = 0; k < idx.Length; k++) m._splat[idx[k]] = olds[k]; m.PaintedChunks(imin, imax, jmin, jmax); m.RebakeSplatCells(idx); }
        public void DoRedo() { for (int k = 0; k < idx.Length; k++) m._splat[idx[k]] = news[k]; m.PaintedChunks(imin, imax, jmin, jmax); m.RebakeSplatCells(idx); }
    }

    // biome/alpha stroke: restore bytes inside a MapData blob (data-only; no visual mesh depends on them)
    sealed class PlanePaintOp : IUndoable
    {
        readonly Main m; readonly MapData md; readonly string lbl; readonly int[] idx; readonly byte[] olds, news; readonly int res;
        public string Label => lbl;
        public PlanePaintOp(Main m, MapData md, string label, int[] idx, byte[] olds, byte[] news, int res) { this.m = m; this.md = md; this.lbl = label; this.idx = idx; this.olds = olds; this.news = news; this.res = res; }
        void Apply(byte[] src)
        {
            for (int k = 0; k < idx.Length; k++) md.data[idx[k]] = src[k];
            // Alpha map drives terrain transparency (albedo alpha channel) — rebake the affected rect so holes appear/disappear live.
            if ((md == m._alphaMap || md == m._biomeMap) && res >= 2 && idx.Length > 0 && (m._terrainSplatMat != null || (m._realTerrainTex && m._albedoTex != null)))
            {
                int minc = int.MaxValue, maxc = int.MinValue, minr = int.MaxValue, maxr = int.MinValue;
                foreach (int q in idx) { int i = q % (res * res), row = i / res, col = i % res; if (col < minc) minc = col; if (col > maxc) maxc = col; if (row < minr) minr = row; if (row > maxr) maxr = row; }
                float amps = m._heightSize / (float)res, h0 = m._heightSize * 0.5f;
                m.RebakeAlbedoRect(-h0 + minc * amps, -h0 + (maxc + 1) * amps, -h0 + minr * amps, -h0 + (maxr + 1) * amps, md == m._alphaMap ? 4 : 2);
            }
        }
        public void DoUndo() => Apply(olds);
        public void DoRedo() => Apply(news);
    }

    // topology stroke: restore int32 bitmask array + sync MapData blob bytes (save source of truth)
    sealed class TopoPaintOp : IUndoable
    {
        readonly Main m; readonly int[] idx; readonly int[] olds, news;
        public string Label => "topology paint";
        public TopoPaintOp(Main m, int[] idx, int[] olds, int[] news) { this.m = m; this.idx = idx; this.olds = olds; this.news = news; }
        void Apply(int[] src)
        {
            for (int k = 0; k < idx.Length; k++)
            {
                m._topo[idx[k]] = src[k];
                System.Buffer.BlockCopy(src, k * 4, m._topoMap.data, idx[k] * 4, 4);
            }
            if (TopoTouchesWater(olds, news)) m.BuildWaterMeshSoon();   // ocean mask follows painted topology
        }
        public void DoUndo() => Apply(olds);
        public void DoRedo() => Apply(news);
    }

}
