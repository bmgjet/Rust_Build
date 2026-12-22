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
    // ---- Selection / picking / editing ---------------------------------------------------

    static Vector3 VMin(Vector3 a, Vector3 b) => new(System.Math.Min(a.X, b.X), System.Math.Min(a.Y, b.Y), System.Math.Min(a.Z, b.Z));
    static Vector3 VMax(Vector3 a, Vector3 b) => new(System.Math.Max(a.X, b.X), System.Math.Max(a.Y, b.Y), System.Math.Max(a.Z, b.Z));

    // MeshInstance3D.GetAabb() is local-space; transform its 8 corners to world.
    static GAABB WorldAabb(MeshInstance3D mi)
    {
        var a = mi.GetAabb();
        var x = mi.GlobalTransform;
        Vector3 p = a.Position, s = a.Size;
        Vector3 lo = x * p, hi = lo;
        for (int i = 0; i < 8; i++)
        {
            var c = new Vector3((i & 1) == 0 ? p.X : p.X + s.X,
                                (i & 2) == 0 ? p.Y : p.Y + s.Y,
                                (i & 4) == 0 ? p.Z : p.Z + s.Z);
            var w = x * c;
            lo = VMin(lo, w); hi = VMax(hi, w);
        }
        return new GAABB(lo, hi - lo);
    }

    bool InstanceAabb(Inst ins, out GAABB aabb) => InstanceAabbFast(ins, out aabb);   // PickCache.cs: cached mesh list + boxes

    static bool RayAabb(Vector3 o, Vector3 d, GAABB b, out float tmin)
    {
        tmin = 0f;
        Vector3 inv = new(1f / d.X, 1f / d.Y, 1f / d.Z);
        Vector3 t0 = (b.Position - o) * inv;
        Vector3 t1 = (b.Position + b.Size - o) * inv;
        Vector3 tsm = VMin(t0, t1), tbg = VMax(t0, t1);
        tmin = System.Math.Max(tsm.X, System.Math.Max(tsm.Y, tsm.Z));
        float tmax = System.Math.Min(tbg.X, System.Math.Min(tbg.Y, tbg.Z));
        return tmin <= tmax && tmax >= 0f;
    }

    static bool RayPlane(Vector3 o, Vector3 d, float y, out Vector3 hit)
    {
        hit = default;
        if (System.Math.Abs(d.Y) < 1e-6f) return false;
        float t = (y - o.Y) / d.Y;
        if (t < 0f) return false;
        hit = o + d * t;
        return true;
    }

    void RotateSelected(float deg)
    {
        var targets = ActiveSelection();
        if (targets.Count == 0) return;
        var ops = new List<IUndoable>(); var pastePivot = CpePivotOr(EditGroupTransformsPivot(targets)); bool pastePivotOn = CpePivotOn;   // CpePivot.cs
        foreach (var ins in targets)
        {
            var before = ins.Node.GlobalTransform;
            if (targets.Count > 1 || pastePivotOn) EditGroupTransformsOrbit(ins, pastePivot, deg, RotKeyAxisVec); else ins.Node.RotateObjectLocal(RotKeyAxisVec, Mathf.DegToRad(deg));   // EditGroupTransforms.cs: a group / multi-selection turns as one
            ins.Modified = true;
            ops.Add(new TransformOp(this, ins, before, ins.Node.GlobalTransform));
        }
        if (_selected != null) SetPrimaryBox(_selected);
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("rotate", ops));
    }

    // Start dragging the selection by `hit`, the prefab under the press.
    void BeginPrefabDrag(Inst hit, Vector2 mouse)
    {
        var from = _cam.ProjectRayOrigin(mouse);
        var dir = _cam.ProjectRayNormal(mouse);
        _dragPlaneY = hit.Node.GlobalPosition.Y;
        _dragOffset = RayPlane(from, dir, _dragPlaneY, out var p0) ? hit.Node.GlobalPosition - p0 : Vector3.Zero;
        _dragStartXform = hit.Node.GlobalTransform;
        _dragBefore.Clear();
        foreach (var s in _selection)
            if (s != null && !s.Deleted && s.Node != null && s.Node.IsInsideTree()) _dragBefore[s] = s.Node.GlobalTransform;
        _dragging = true;
    }

    void MoveSelectedTo(Vector2 mouse)
    {
        if (_selected == null || _selected.Deleted || _cam == null) return;
        if (!DragPastThreshold(mouse)) return;   // a click (<5 px jitter) must not move / re-ground the prefab
        var from = _cam.ProjectRayOrigin(mouse);
        var dir = _cam.ProjectRayNormal(mouse);
        if (!RayPlane(from, dir, _dragPlaneY, out var p)) return;
        var np = p + _dragOffset;
        np.Y = _selected.Node.GlobalPosition.Y;   // keeps its height: only Drop to Ground snaps to the terrain
        if (_gridSnapM > 0f)             // grid snap: primary lands on the grid, whole group follows by the same delta
            np = new Vector3(Mathf.Round(np.X / _gridSnapM) * _gridSnapM, np.Y, Mathf.Round(np.Z / _gridSnapM) * _gridSnapM);
        var delta = np - _selected.Node.GlobalPosition;   // primary follows cursor; whole selection moves by the same delta
        foreach (var ins in _selection)
            if (ins != null && !ins.Deleted && ins.Node != null && ins.Node.IsInsideTree())
            { ins.Node.GlobalPosition += delta; ins.Modified = true; }
        if (GroundFollowHeld) GroundFollowApply(_selection);   // gizmo.ground held mid-drag: stay on the terrain (SnapButtons.cs)
        SetPrimaryBox(_selected);
    }

    // ---- Prefab Visibility Filter: declutter/perf — hide prefabs by path substring (view-only; still saved) ----
    PanelContainer _visPanel; LineEdit _visFilterEdit; Label _visCountLabel;
    readonly HashSet<Inst> _hiddenByFilter = new();

    void ToggleVisFilterPanel()
    {
        if (_visPanel == null) BuildVisFilterPanel();
        if (_visPanel != null) _visPanel.Visible = !_visPanel.Visible;
    }

    void BuildVisFilterPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _visPanel = new PanelContainer { Name = "VisFilter", Position = new Vector2(600, 64), CustomMinimumSize = new Vector2(360, 0), Visible = false };
        var vb = new VBoxContainer();
        _visPanel.AddChild(vb);
        vb.AddChild(new Label { Text = "PREFAB VISIBILITY FILTER" });
        vb.AddChild(new Label { Text = "Hide prefabs whose path contains the text.\nView-only — hidden prefabs are still saved." });
        var hb = new HBoxContainer();
        _visFilterEdit = new LineEdit { PlaceholderText = "e.g. mountain / decor / tools", CustomMinimumSize = new Vector2(210, 0) };
        _visFilterEdit.TextSubmitted += (string t) => ApplyVisFilter(t);
        hb.AddChild(_visFilterEdit);
        var bApply = new Button { Text = "Hide" }; bApply.Pressed += () => ApplyVisFilter(_visFilterEdit?.Text ?? "");
        hb.AddChild(bApply);
        var bShow = new Button { Text = "Show all" }; bShow.Pressed += () => ShowAllFiltered();
        hb.AddChild(bShow);
        vb.AddChild(hb);
        var qb = new GridContainer { Columns = 3 };
        foreach (var q in new[] { "mountain", "rock", "decor", "tools", "monument", "rubble" })
        {
            string s = q;
            var b = new Button { Text = s }; b.Pressed += () => { if (_visFilterEdit != null) _visFilterEdit.Text = s; ApplyVisFilter(s); };
            qb.AddChild(b);
        }
        vb.AddChild(qb);
        _visCountLabel = new Label { Text = "no filter applied" };
        vb.AddChild(_visCountLabel);
        _visWin = MakeFloating(_visPanel, "Visibility Filter", 360, 300);
    }

    public void ApplyVisFilter(string sub)
    {
        if (string.IsNullOrWhiteSpace(sub)) { ShowAllFiltered(); return; }
        string s = sub.Trim().ToLowerInvariant();
        int hidden = 0, total = 0;
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !ins.Node.IsInsideTree()) continue;
            total++;
            var p = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            bool match = p != null && p.ToLowerInvariant().Contains(s);
            if (match) _hiddenByFilter.Add(ins); else _hiddenByFilter.Remove(ins);
            ins.Node.Visible = _prefabsVisible && !match;
            if (match) hidden++;
        }
        if (_selected != null && _hiddenByFilter.Contains(_selected)) Select(null);
        if (_visCountLabel != null) _visCountLabel.Text = $"hidden {hidden} / {total} live  (\"{s}\")";
        GD.Print($"[visfilter] hide \"{s}\" -> {hidden}/{total} hidden");
    }

    void ShowAllFiltered()
    {
        foreach (var ins in _hiddenByFilter)
            if (ins.Node != null) ins.Node.Visible = _prefabsVisible;
        _hiddenByFilter.Clear();
        if (_visCountLabel != null) _visCountLabel.Text = _prefabsVisible ? "all visible" : "all visible (prefabs globally hidden)";
        GD.Print("[visfilter] show all");
    }

    // ---- Custom Topology Layers panel ----
    PanelContainer _customTopoPanel; OptionButton _customTopoSel; LineEdit _customTopoName; Label _customTopoInfo;
    GridContainer _customTopoBitGrid; bool _loadingCustomBits;

    void ToggleCustomTopoPanel()
    {
        if (_customTopoPanel == null) BuildCustomTopoPanel();
        if (_customTopoPanel != null) { _customTopoPanel.Visible = !_customTopoPanel.Visible; if (_customTopoPanel.Visible) RefreshCustomTopoPanel(); }
    }

    void BuildCustomTopoPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _customTopoPanel = new PanelContainer { Name = "CustomTopo", Position = new Vector2(600, 64), CustomMinimumSize = new Vector2(360, 0), Visible = false };
        var vb = new VBoxContainer();
        _customTopoPanel.AddChild(vb);
        vb.AddChild(new Label { Text = "CUSTOM TOPOLOGY LAYERS" });
        vb.AddChild(new Label { Text = "User-defined bitmask layers saved as\ncustom_topology_* blobs. Pick Paint ▸\nCustom Topology (G), choose a bit, paint." });
        _customTopoSel = new OptionButton { CustomMinimumSize = new Vector2(340, 0) };
        _customTopoSel.ItemSelected += (long ix) => { _activeCustomTopo = (int)ix; RefreshCustomTopoPanel(); };
        vb.AddChild(_customTopoSel);
        var hb = new HBoxContainer();
        _customTopoName = new LineEdit { PlaceholderText = "new layer name", CustomMinimumSize = new Vector2(210, 0) };
        _customTopoName.TextSubmitted += (string t) => CreateCustomTopo(t);
        hb.AddChild(_customTopoName);
        var bAdd = new Button { Text = "+ Add" }; bAdd.Pressed += () => { CreateCustomTopo(_customTopoName?.Text ?? ""); if (_customTopoName != null) _customTopoName.Text = ""; };
        hb.AddChild(bAdd);
        var bDel = new Button { Text = "- Delete" }; bDel.Pressed += () => { if (_activeCustomTopo >= 0 && _activeCustomTopo < _customTopo.Count) DeleteCustomTopo(_customTopo[_activeCustomTopo].name); };
        hb.AddChild(bDel);
        vb.AddChild(hb);
        _customTopoInfo = new Label { Text = "no custom layers" };
        vb.AddChild(_customTopoInfo);
        vb.AddChild(new Label { Text = "Bit names (stored in topology_layer_lookup):" });
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(340, 220) };
        _customTopoBitGrid = new GridContainer { Columns = 2, CustomMinimumSize = new Vector2(320, 0) };
        scroll.AddChild(_customTopoBitGrid);
        vb.AddChild(scroll);
        _customTopoWin = MakeFloating(_customTopoPanel, "Custom Topology Layers", 360, 520);
    }

    // Rebuild the 31 per-bit name editors for the active layer. Editing a name updates the layer's
    // layers[] (saved into topology_layer_lookup) and refreshes the paint dropdown when it is showing
    // Custom Topology. Guarded by _loadingCustomBits so programmatic Text= does not fire TextChanged.
    void RebuildCustomTopoBits()
    {
        if (_customTopoBitGrid == null) return;
        _loadingCustomBits = true;
        foreach (var ch in _customTopoBitGrid.GetChildren()) { _customTopoBitGrid.RemoveChild(ch); ch.QueueFree(); }
        var L = _activeCustomTopo >= 0 && _activeCustomTopo < _customTopo.Count ? _customTopo[_activeCustomTopo] : null;
        for (int i = 0; i < 31; i++)
        {
            _customTopoBitGrid.AddChild(new Label { Text = $"bit {i}" });
            var ed = new LineEdit { CustomMinimumSize = new Vector2(250, 0), Editable = L != null, Text = L?.layers != null && i < L.layers.Length ? L.layers[i] : "" };
            if (L != null)
            {
                int bitIx = i; var layer = L;
                ed.TextChanged += (string t) =>
                {
                    if (_loadingCustomBits) return;
                    if (layer.layers == null || bitIx >= layer.layers.Length) return;
                    layer.layers[bitIx] = t; _customTopoDirty = true;
                    if (_paintLayerType == 4 && _layerOpt != null)
                    {
                        int sel = _layerOpt.Selected; _layerOpt.Clear();
                        foreach (var nm in PaintChannelNames(4)) _layerOpt.AddItem(nm);
                        _layerOpt.Selected = sel;
                    }
                };
            }
            _customTopoBitGrid.AddChild(ed);
        }
        _loadingCustomBits = false;
    }

    void RefreshCustomTopoPanel()
    {
        if (_customTopoSel == null) return;
        _customTopoSel.Clear();
        for (int i = 0; i < _customTopo.Count; i++) _customTopoSel.AddItem($"{_customTopo[i].name}  (res {_customTopo[i].res})");
        if (_activeCustomTopo >= 0 && _activeCustomTopo < _customTopo.Count) _customTopoSel.Selected = _activeCustomTopo;
        if (_customTopoInfo != null)
        {
            if (_activeCustomTopo >= 0 && _activeCustomTopo < _customTopo.Count)
            {
                var L = _customTopo[_activeCustomTopo];
                int set = 0; foreach (int v in L.grid) if (v != 0) set++;
                _customTopoInfo.Text = $"active '{L.name}': {set} texel(s) set, dirty={_customTopoDirty}";
            }
            else _customTopoInfo.Text = _customTopo.Count == 0 ? "no custom layers" : $"{_customTopo.Count} layer(s), none active";
        }
        RebuildCustomTopoBits();
    }




    Inst Pick(Vector2 mouse)
    {
        if (_cam == null) return null;
        var from = _cam.ProjectRayOrigin(mouse);
        var dir = _cam.ProjectRayNormal(mouse);
        Inst best = null; float bestT = float.MaxValue;
        foreach (var ins in instances)
        {
            if (ins.Deleted) continue;
            if (_hiddenByFilter.Contains(ins) || SelBlocked(ins)) continue;
            if (!InstanceAabb(ins, out var aabb)) continue;
            if (RayAabb(from, dir, aabb, out float t) && t > 0f && t < bestT) { bestT = t; best = ins; }
        }
        return best;
    }

    // Pick list: every instance whose AABB the ray hits, nearest first.
    List<(Inst ins, float t)> PickAll(Vector2 mouse) => PickAllFast(mouse, false);   // PickCache.cs (+ NPC spawner / vehicle proxies)

    PanelContainer _pickList; VBoxContainer _pickBox; Label _pickTitle;
    readonly List<(Inst ins, float t)> _pickHits = new();
    int _pickIx;

    void ShowPickList(Vector2 at)
    {
        if (_pickList == null)
        {
            if (_uiLayer == null) _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 };
            _uiLayer.AddChild(_pickList = new PanelContainer { Name = "PickList", Visible = false });
            _pickBox = new VBoxContainer();
            _pickList.AddChild(_pickBox);
            _pickBox.AddChild(_pickTitle = new Label());
        }
        for (int i = _pickBox.GetChildCount() - 1; i > 0; i--) { var c = _pickBox.GetChild(i); _pickBox.RemoveChild(c); c.QueueFree(); }
        for (int i = 0; i < _pickHits.Count; i++)
        {
            var (ins, t) = _pickHits[i];
            string path = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            string file = path != null ? System.IO.Path.GetFileName(path) : "?";
            int ix = i;
            var b = new Button { Text = $"{file}  #{ins.MapIndex}  {t:F0} m", Alignment = HorizontalAlignment.Left };
            b.Pressed += () => { if (!ins.Deleted && ins.Node != null && ins.Node.IsInsideTree()) { Select(ins); _pickIx = ix; GD.Print($"[picklist] selected #{ins.MapIndex} {file}"); } HidePickList(); };
            _pickBox.AddChild(b);
        }
        _pickTitle.Text = $"SELECT PREFAB ({_pickHits.Count})  [click picks, MMB cycles]";
        var vs = GetViewport().GetVisibleRect().Size;
        _pickList.Position = new Vector2(Mathf.Min(at.X + 14, vs.X - 260), Mathf.Min(at.Y + 14, vs.Y - 60 - 26 * _pickHits.Count));
        _pickList.Visible = true;
        GD.Print($"[picklist] {_pickHits.Count} prefabs under cursor (nearest selected)");
    }

    void HidePickList() { if (_pickList != null) _pickList.Visible = false; }

    void CyclePick()
    {
        if (_pickList == null || !_pickList.Visible || _pickHits.Count < 2) return;
        for (int step = 1; step <= _pickHits.Count; step++)
        {
            int ix = (_pickIx + step) % _pickHits.Count;
            var ins = _pickHits[ix].ins;
            if (!ins.Deleted && ins.Node != null && ins.Node.IsInsideTree())
            {
                _pickIx = ix; Select(ins);
                string path = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
                GD.Print($"[picklist] cycle -> #{ins.MapIndex} {(path != null ? System.IO.Path.GetFileName(path) : "?")} ({_pickHits[ix].t:F0} m) [{ix + 1}/{_pickHits.Count}]");
                return;
            }
        }
    }

    void Select(Inst ins)
    {
        _selection.Clear();
        if (ins != null) { _selection.Add(ins); ExpandGroup(ins); }
        SetPrimaryBox(ins);
    }

    // Selection-change variant for undo/redo of a transform: refreshes the selection box WITHOUT
    // rebuilding _selection. Select() clears it, which collapses a multi-selection to 1 whenever
    // TransformOp.DoUndo/DoRedo re-selects the moved instance → later align ops then saw only 1
    // prefab (round-139: uniform=0 after the first undo). The selection set is already correct here.
    void SelectNoRebuild(Inst ins) { _selected = ins; SetPrimaryBox(ins); }

    // Grouping: a session-only tag that makes clicking any
    // member select the whole group so it moves/deletes as a unit. ExpandGroup adds every live
    // instance sharing ins.GroupId (no-op when GroupId==0, so default single-select is unchanged).
    void ExpandGroup(Inst ins)
    {
        if (ins == null || ins.GroupId == 0) return;
        if (FzExpandGroup(ins)) return;   // BigSelections.cs: one set lookup per member (List.Contains was O(n²))
        foreach (var i in instances)
        {
            if (i == ins || i.Deleted || i.Node == null || !i.Node.IsInsideTree()) continue;
            if (i.GroupId == ins.GroupId && !_selection.Contains(i)) _selection.Add(i);
        }
    }

    void GroupSelection()
    {
        var targets = ActiveSelection();
        if (targets.Count < 2) { GD.Print("[group] need 2+ selected to group"); return; }
        int id = ++_groupCounter;
        var before = new List<(Inst ins, int old)>();
        foreach (var i in targets) { before.Add((i, i.GroupId)); i.GroupId = id; }
        GD.Print($"[group] grouped {targets.Count} prefab(s) -> #{id}");
        Push(new GroupOp(this, before, id));
    }

    void UngroupSelection() => UngroupSelectionAs(null);
    void UngroupSelectionAs(string undoLabel)
    {
        var targets = ActiveSelection();
        if (targets.Count == 0) { GD.Print("[group] nothing selected to ungroup"); return; }
        var before = new List<(Inst ins, int old)>();
        foreach (var i in targets) { if (i.GroupId != 0) before.Add((i, i.GroupId)); i.GroupId = 0; }
        if (before.Count == 0) { GD.Print("[group] selection has no groups to break"); return; }
        GD.Print($"[group] ungrouped {before.Count} prefab(s)");
        Push(new GroupOp(this, before, 0, undoLabel));
    }

    // Undoable group/ungroup: stores each member's prior GroupId and the new value to restore.
    sealed class GroupOp : IUndoable
    {
        readonly Main m; readonly List<(Inst ins, int old)> before; readonly int neu; readonly string label;
        public GroupOp(Main m, List<(Inst ins, int old)> before, int neu, string label = null) { this.m = m; this.before = before; this.neu = neu; this.label = label; }
        void Set(int v) { foreach (var (ins, _) in before) if (Godot.GodotObject.IsInstanceValid(ins.Node)) ins.GroupId = v; }
        public void DoUndo() { foreach (var (ins, old) in before) if (Godot.GodotObject.IsInstanceValid(ins.Node)) ins.GroupId = old; if (m._selected != null) m.Select(m._selected); }
        public void DoRedo() { Set(neu); if (m._selected != null) m.Select(m._selected); }
        public string Label => label ?? (neu == 0 ? "ungroup" : "group");
    }



    // Set the primary selection (box/inspector/sockets) WITHOUT touching the multi-select set.
    void SetPrimaryBox(Inst ins)
    {
        _selected = ins;
        IOOnPrimarySelect(ins);
        EntOnPrimarySelect(ins);
        if (ins == null) { if (_selBox != null) _selBox.Visible = false; _inspComponents = ""; RefreshSockets(); return; }
        if (!SelOutlineAabb(ins, out var aabb)) { if (_selBox != null) _selBox.Visible = false; _inspComponents = ""; RefreshSockets(); return; }
        var box = (BoxMesh)_selBox.Mesh;
        box.Size = aabb.Size;
        _selBox.GlobalPosition = aabb.Position + aabb.Size * 0.5f;
        _selBox.Visible = _selOutlines;
        SelBoxOrient(ins);   // SelectionBoxRotation.cs: box in the prefab's own space
        _inspComponents = CompSummaryCached(ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id));   // SelectionPerf.cs
        RefreshSockets();
    }

    // View > Show Volumes: collider placeholder overlay (Unity layer-21 meshes
    // culled by MainCamera.SetCameraMask bit 0x200000). Specs collected in Recurse; nodes materialized on first show.
    void ToggleVolumes(bool v)
    {
        _volumesVisible = v;
        if (v) BuildVolumeNodes();
        int live = 0;
        foreach (var n in _volumeNodes) if (Godot.GodotObject.IsInstanceValid(n) && IsVolumeOverlay(n)) { n.Visible = v; live++; }   // DoorsVisible.cs: overlays only
        GD.Print($"[view] volumes={(v ? "ON" : "OFF")} nodes={live} specs={_volSpecs.Count}");
    }
    void BuildVolumeNodes()
    {
        if (_volBuilt) return;
        _volBuilt = true;
        if (_volSpecs.Count == 0 && (_world == null || _world.prefabs.Count == 0)) { GD.Print("[view] no collider specs to show"); return; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _volMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(0.2f, 1f, 0.35f, 0.28f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            RenderPriority = 100,
        };
        var box = new BoxMesh { Size = Vector3.One };
        int built = 0;
        foreach (var s in _volSpecs)
        {
            if (!Godot.GodotObject.IsInstanceValid(s.Host)) continue;
            var mi = new MeshInstance3D
            {
                Mesh = s.Mesh ?? box,
                Position = s.Center,
                Scale = s.Mesh != null ? Vector3.One : s.Size,
                MaterialOverride = _volMat,
                Visible = _volumesVisible,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            s.Host.AddChild(mi);
            _volumeNodes.Add(mi);
            built++;
        }
        // Map-loaded trigger/volume prefabs are live instances now (AddPrefabGizmo gives them a unit-cube
        // gizmo registered in _volumeNodes), so no separate copies are built here.
        int volBuilt = 0;
        GD.Print($"[view] volume nodes built: {built} colliders + {volBuilt} trigger-volumes in {sw.ElapsedMilliseconds} ms");
    }
    // Collider components on `go` -> translucent placeholder specs parented to the already-built node.
    // Collider data of one GameObject, decoded once and shared by every instance of the prefab (Host unset;
    // mesh colliders without their own mesh use the instance render mesh).
    List<VolSpec> ReadColliderTemplates(GameObject go)
    {
        var list = new List<VolSpec>();
        foreach (var cp in go.m_Components)
        {
            // Colliders have no typed class in the BundleIO factory → instantiated as generic Object → `is Component` cast fails; resolve as Object.
            if (!cp.TryGet<AssetStudio.Object>(out var c)) continue;
            var t = c.type;
            if (t != ClassIDType.MeshCollider && t != ClassIDType.BoxCollider && t != ClassIDType.CapsuleCollider && t != ClassIDType.SphereCollider) continue;
            System.Collections.Specialized.OrderedDictionary d;
            try { d = c.ToType() as System.Collections.Specialized.OrderedDictionary; } catch { continue; }
            if (d == null) continue;
            bool trigger = VolF(d, "m_IsTrigger") > 0.5f;
            bool enabled = !d.Contains("m_Enabled") || VolF(d, "m_Enabled") > 0.5f;
            if (t == ClassIDType.MeshCollider)
            {
                // The collider's own mesh (often a simplified *_COL mesh); falls back to the render mesh.
                // Resolved lazily (play mode) so map loads do not decode every collision mesh.
                PPtr<ASM> colRef = null;
                if (d["m_Mesh"] is System.Collections.Specialized.OrderedDictionary mp)
                {
                    long pid = Convert.ToInt64(mp["m_PathID"]); int fid = Convert.ToInt32(mp["m_FileID"]);
                    if (pid != 0) colRef = new PPtr<ASM>(fid, pid, c.assetsFile);
                }
                list.Add(new VolSpec { ColMesh = colRef, Center = Vector3.Zero, Size = Vector3.One, Kind = 3, Trigger = trigger, Enabled = enabled, Layer = go.m_Layer });
                continue;
            }
            var ctr = VolVec3(d.Contains("m_Center") ? d["m_Center"] : null);
            ctr.Z = -ctr.Z;   // Unity local -> Godot local
            Vector3 size; int kind; float radius = 0f, height = 0f; int dir = 1;
            if (t == ClassIDType.BoxCollider) { size = VolVec3(d.Contains("m_Size") ? d["m_Size"] : null); kind = 0; }
            else if (t == ClassIDType.SphereCollider) { radius = VolF(d, "m_Radius"); size = new Vector3(2 * radius, 2 * radius, 2 * radius); kind = 1; }
            else
            {
                radius = VolF(d, "m_Radius"); height = VolF(d, "m_Height");
                dir = (int)VolF(d, "m_Direction"); // 0=X 1=Y 2=Z capsule axis
                size = dir == 0 ? new Vector3(height, 2 * radius, 2 * radius) : dir == 2 ? new Vector3(2 * radius, 2 * radius, height) : new Vector3(2 * radius, height, 2 * radius);
                kind = 2;
            }
            if (size.X <= 0f || size.Y <= 0f || size.Z <= 0f) size = Vector3.One;
            list.Add(new VolSpec { Center = ctr, Size = size, Kind = kind, Radius = radius, Height = height, Dir = dir, Trigger = trigger, Enabled = enabled, Layer = go.m_Layer });
        }
        return list;
    }

    readonly Dictionary<(SerializedFile, long), List<VolSpec>> _colTemplates = new();
    void CollectColliders(GameObject go, Node3D host, ArrayMesh goMesh)
    {
        if (host == null) return;
        var key = (go.assetsFile, go.m_PathID);
        if (!_colTemplates.TryGetValue(key, out var list)) _colTemplates[key] = list = ReadColliderTemplates(go);
        if (list.Count > 0 && list.Exists(t => t.Trigger)) NoteSafeZoneHost(go, host);   // VolumeViews.cs
        foreach (var t in list)
        {
            var s = t.Clone();
            s.Host = host;
            if (s.Kind == 3 && s.ColMesh == null) { if (goMesh == null) continue; s.Mesh = goMesh; }
            else if (s.Kind == 3) s.Mesh = goMesh;   // display uses the render mesh until play mode resolves ColMesh
            _volSpecs.Add(s);
        }
    }
    static Vector3 VolVec3(object o) => o is System.Collections.Specialized.OrderedDictionary od
        ? new Vector3(VolF(od, "x"), VolF(od, "y"), VolF(od, "z")) : Vector3.Zero;
    static float VolF(System.Collections.Specialized.OrderedDictionary od, string k)
        => od != null && od.Contains(k) ? Convert.ToSingle(od[k]) : 0f;
    void DebugVolumes()
    {
        var hist = string.Join(" ", _layerHist.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}:{kv.Value}"));
        int valid = _volumeNodes.Count(n => Godot.GodotObject.IsInstanceValid(n));
        GD.Print($"[view] layers {hist}");
        GD.Print($"[view] colliderSpecs={_volSpecs.Count} volumeNodes={_volumeNodes.Count} valid={valid} visibleNow={_volumesVisible}");
        ToggleVolumes(!_volumesVisible);
        // Frame the camera on the LARGEST above-water collider so the overlay is visually verifiable.
        if (_volSpecs.Count > 0 && _cam != null)
        {
            VolSpec best = null; float bestScore = -1f;
            foreach (var s in _volSpecs)
            {
                if (!Godot.GodotObject.IsInstanceValid(s.Host)) continue;
                if (s.Host.GlobalPosition.Y <= 2f) continue;
                float score = s.Mesh != null ? s.Mesh.GetAabb().Size.Length() : s.Size.Length();
                if (score > bestScore) { bestScore = score; best = s; }
            }
            if (best != null)
            {
                var wc = best.Host.GlobalTransform * best.Center;
                float d = Mathf.Max(bestScore * 1.6f, 14f);
                var eye = wc + new Vector3(d * 0.7f, d * 0.55f, d * 0.7f);
                _cam.GlobalPosition = eye;
                var fwd = (wc - eye).Normalized();
                _yaw = Mathf.Atan2(-fwd.X, -fwd.Z);
                _pitch = Mathf.Asin(Mathf.Clamp(fwd.Y, -1f, 1f));
                GD.Print($"[view] framed volume score={bestScore:F1} center={wc}");
            }
        }
    }

    string PathOf(Inst ins) => ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);

    // Live, still-in-tree instances to act on: the multi-select set, or the primary if the set is empty.
    List<Inst> ActiveSelection()
    {
        var list = new List<Inst>();
        foreach (var i in _selection)
            if (i != null && !i.Deleted && i.Node != null && i.Node.IsInsideTree() && !SelBlocked(i) && !EntProxySet.Contains(i)) list.Add(i);
        if (list.Count == 0 && _selected != null && !_selected.Deleted && _selected.Node != null && _selected.Node.IsInsideTree() && !SelBlocked(_selected) && !EntProxySet.Contains(_selected))
            list.Add(_selected);
        return list;
    }

    // Multi-select: every live instance sharing the primary's prefab path.
    void SelectAllOfType()
    {
        if (_selected == null) { GD.Print("[select] nothing selected"); return; }
        string path = PathOf(_selected);
        if (string.IsNullOrEmpty(path)) return;
        _selection.Clear();
        foreach (var i in instances)
            if (!i.Deleted && i.Node != null && i.Node.IsInsideTree() && PathOf(i) == path) _selection.Add(i);
        GD.Print($"[select] {_selection.Count} instance(s) of '{System.IO.Path.GetFileName(path)}'");
    }

    // ---- selection tools: pattern select / invert / all / none ----
    // SelectMatching: comma/semicolon-separated path substrings (case-insensitive); every live instance
    // whose resolved path contains ANY of them joins the selection. Composes with the bulk tools
    // (delete / replace / group / drop / randomize) for map cleanup, e.g. "sewer, rock_quarry".
    int SelectMatching(string pattern)
    {
        _selection.Clear();
        if (string.IsNullOrWhiteSpace(pattern)) { SetPrimaryBox(null); return 0; }
        var subs = pattern.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                          .Select(s => s.ToLowerInvariant()).Where(s => s.Length > 0).ToArray();
        if (subs.Length == 0) { SetPrimaryBox(null); return 0; }
        foreach (var i in instances)
        {
            if (i.Deleted || i.Node == null || !i.Node.IsInsideTree()) continue;
            string p = PathOf(i); if (string.IsNullOrEmpty(p)) continue;
            string pl = p.ToLowerInvariant();
            foreach (var s in subs) if (pl.Contains(s)) { _selection.Add(i); break; }
        }
        SetPrimaryBox(_selection.Count > 0 ? _selection[0] : null);
        GD.Print($"[select] matching '{pattern}' = {_selection.Count} instance(s)");
        return _selection.Count;
    }

    int InvertSelection()
    {
        var cur = new HashSet<Inst>(_selection);
        _selection.Clear();
        foreach (var i in instances)
            if (!i.Deleted && i.Node != null && i.Node.IsInsideTree() && !cur.Contains(i)) _selection.Add(i);
        SetPrimaryBox(_selection.Count > 0 ? _selection[0] : null);
        GD.Print($"[select] inverted -> {_selection.Count} instance(s)");
        return _selection.Count;
    }

    int SelectAllInstances()
    {
        _selection.Clear();
        foreach (var i in instances)
            if (!i.Deleted && i.Node != null && i.Node.IsInsideTree()) _selection.Add(i);
        SetPrimaryBox(_selection.Count > 0 ? _selection[0] : null);
        GD.Print($"[select] all -> {_selection.Count} instance(s)");
        return _selection.Count;
    }

    // ---- spatial / terrain-context selection ----
    // Unity-space position of a live instance (reads the live node so moved prefabs track).
    static Vector2 UnityXZ(Inst i) { var p = i.Node.GlobalPosition; return new Vector2(p.X, -p.Z); }   // negate-Z inverse
    // SelectNearPoint: every live instance within radius (m) of a Unity-space point (ux,uz).
    // SelectInTerrain: every live instance whose ground sits in a chosen terrain context —
    //   0=Ocean (OceanMask), 1=Inland water (River|Lake|Swamp), 2=Underwater (terrain height < 0),
    //   3=Snowline (height >= snowLine), 4=Slope >= slopeDeg. Height/slope read from the heightmap;
    //   topology from _topo. Composes with Delete / Replace / Group / Drop / Randomize bulk tools.
    int SelectNearPoint(float ux, float uz, float radius, bool additive)
    {
        if (!additive) _selection.Clear();
        HashSet<Inst> have = null;
        if (additive) { have = new HashSet<Inst>(); foreach (var s in _selection) have.Add(s); }
        float r2 = radius * radius; int added = 0;
        foreach (var i in instances)
        {
            if (i.Deleted || i.Node == null || !i.Node.IsInsideTree()) continue;
            float dx = UnityXZ(i).X - ux, dz = UnityXZ(i).Y - uz;
            if (dx * dx + dz * dz > r2) continue;
            if (additive && have.Contains(i)) continue;
            _selection.Add(i); if (have != null) have.Add(i); added++;
        }
        SetPrimaryBox(_selection.Count > 0 ? _selection[0] : null);
        GD.Print($"[select] near ({ux:F0},{uz:F0}) r={radius:F0}m -> {_selection.Count} instance(s) (+{added})");
        return _selection.Count;
    }

    int SelectInTerrain(int mode, float snowLine, float slopeDeg, bool additive)
    {
        if (!additive) _selection.Clear();
        HashSet<Inst> have = null;
        if (additive) { have = new HashSet<Inst>(); foreach (var s in _selection) have.Add(s); }
        bool haveTopo = _topo != null && _topoRes >= 2;
        float eps = 2f; int added = 0;
        foreach (var i in instances)
        {
            if (i.Deleted || i.Node == null || !i.Node.IsInsideTree()) continue;
            var up = UnityXZ(i); float wx = up.X, wz = up.Y;
            bool match;
            if (mode == 0) match = haveTopo && (TopoAtWorld(wx, wz) & OceanMask) != 0;
            else if (mode == 1) match = haveTopo && (TopoAtWorld(wx, wz) & InlandMask) != 0;
            else if (mode == 2) match = SampleTerrain(wx, wz) < 0f;
            else if (mode == 3) match = SampleTerrain(wx, wz) >= snowLine;
            else
            {
                float hl = SampleTerrain(wx - eps, wz), hr = SampleTerrain(wx + eps, wz);
                float hd = SampleTerrain(wx, wz - eps), hu = SampleTerrain(wx, wz + eps);
                float slope = Mathf.RadToDeg(Mathf.Atan(Mathf.Sqrt((hr - hl) * (hr - hl) + (hu - hd) * (hu - hd)) / (2f * eps)));
                match = slope >= slopeDeg;
            }
            if (!match) continue;
            if (additive && have.Contains(i)) continue;
            _selection.Add(i); if (have != null) have.Add(i); added++;
        }
        SetPrimaryBox(_selection.Count > 0 ? _selection[0] : null);
        string[] names = { "Ocean", "Inland water", "Underwater", $"Snowline>={snowLine:F0}m", $"Slope>={slopeDeg:F0}deg" };
        GD.Print($"[select] terrain '{names[mode]}' -> {_selection.Count} instance(s) (+{added})");
        return _selection.Count;
    }

    void RefreshSelCount()
    {
        if (_selCountLabel != null) _selCountLabel.Text = $"selected: {_selection.Count}";
    }

    public void ToggleSelToolsPanel()
    {
        if (_selToolsPanel == null) BuildSelToolsPanel();
        _selToolsPanel.Visible = !_selToolsPanel.Visible;
        if (_selToolsPanel.Visible) RefreshSelCount();
    }

    void BuildSelToolsPanel()
    {
        _selToolsPanel = new PanelContainer { Name = "SelToolsPanel", Position = new Vector2(600, 64), CustomMinimumSize = new Vector2(360, 330), Visible = false };
        _selToolsWin = MakeFloating(_selToolsPanel, "Selection Tools", 360, 430);
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6); _selToolsPanel.AddChild(vb);
        vb.AddChild(new Label { Text = "SELECTION TOOLS" });
        vb.AddChild(new Label { Text = "path substrings, comma-separated (e.g. sewer, rock_quarry)" });
        var row1 = new HBoxContainer(); vb.AddChild(row1);
        _selPattern = new LineEdit { PlaceholderText = "path contains…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _selPattern.TextSubmitted += t => { SelectMatching(t); RefreshSelCount(); };
        row1.AddChild(_selPattern);
        var bSel = new Button { Text = "Select" }; bSel.Pressed += () => { SelectMatching(_selPattern.Text); RefreshSelCount(); }; row1.AddChild(bSel);
        var row2 = new HBoxContainer(); vb.AddChild(row2);
        var bInv = new Button { Text = "Invert (Ctrl+I)" }; bInv.Pressed += () => { InvertSelection(); RefreshSelCount(); }; row2.AddChild(bInv);
        var bAll = new Button { Text = "All (Ctrl+A)" }; bAll.Pressed += () => { SelectAllInstances(); RefreshSelCount(); }; row2.AddChild(bAll);
        var bNone = new Button { Text = "None" }; bNone.Pressed += () => { ClearSelection(); RefreshSelCount(); }; row2.AddChild(bNone);
        _selCountLabel = new Label { Text = "selected: 0" }; vb.AddChild(_selCountLabel);
        // spatial / terrain-context selection
        vb.AddChild(new Label { Text = "near Unity point (x,z) radius m:" });
        var rowN = new HBoxContainer(); vb.AddChild(rowN);
        _selNearX = new SpinBox { MinValue = -100000, MaxValue = 100000, Step = 10, Value = 0, CustomMinimumSize = new Vector2(110, 0) }; rowN.AddChild(_selNearX);
        _selNearZ = new SpinBox { MinValue = -100000, MaxValue = 100000, Step = 10, Value = 0, CustomMinimumSize = new Vector2(110, 0) }; rowN.AddChild(_selNearZ);
        _selNearR = new SpinBox { MinValue = 1, MaxValue = 8192, Step = 10, Value = 200, CustomMinimumSize = new Vector2(90, 0) }; rowN.AddChild(_selNearR);
        var bNear = new Button { Text = "Select near" }; bNear.Pressed += () => { SelectNearPoint((float)_selNearX.Value, (float)_selNearZ.Value, (float)_selNearR.Value, false); RefreshSelCount(); }; rowN.AddChild(bNear);
        var rowT = new HBoxContainer(); vb.AddChild(rowT);
        _selTerrainMode = new OptionButton();
        foreach (var t in new[] { "Ocean", "Inland water", "Underwater", "Snowline", "Slope" }) _selTerrainMode.AddItem(t);
        _selTerrainMode.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; rowT.AddChild(_selTerrainMode);
        var bTerr = new Button { Text = "Select in terrain" }; bTerr.Pressed += () => { SelectInTerrain(_selTerrainMode.Selected, (float)_selSnowLine.Value, (float)_selSlopeDeg.Value, false); RefreshSelCount(); }; rowT.AddChild(bTerr);
        var rowP = new HBoxContainer(); vb.AddChild(rowP);
        rowP.AddChild(new Label { Text = "snow m" });
        _selSnowLine = new SpinBox { MinValue = -100, MaxValue = 800, Step = 5, Value = 110, CustomMinimumSize = new Vector2(90, 0) }; rowP.AddChild(_selSnowLine);
        rowP.AddChild(new Label { Text = "slope°" });
        _selSlopeDeg = new SpinBox { MinValue = 0, MaxValue = 89, Step = 1, Value = 30, CustomMinimumSize = new Vector2(80, 0) }; rowP.AddChild(_selSlopeDeg);
        vb.AddChild(new Label { Text = "then use Delete / Replace / Group / Drop / Randomize" });
        vb.AddChild(new Label { Text = "align / distribute:" });
        var rowA1 = new HBoxContainer(); vb.AddChild(rowA1);
        var bNorm = new Button { Text = "To normal" }; bNorm.Pressed += () => { AlignSelectionToNormal(); RefreshSelCount(); }; rowA1.AddChild(bNorm);
        var bRad = new Button { Text = "Radial" }; bRad.Pressed += () => { AlignSelectionRadial(); RefreshSelCount(); }; rowA1.AddChild(bRad);
        var bCam = new Button { Text = "To camera" }; bCam.Pressed += () => { AlignSelectionToCamera(); RefreshSelCount(); }; rowA1.AddChild(bCam);
        var rowA2 = new HBoxContainer(); vb.AddChild(rowA2);
        var bPX = new Button { Text = "Plane X" }; bPX.Pressed += () => { AlignSelectionPlane(true); RefreshSelCount(); }; rowA2.AddChild(bPX);
        var bPZ = new Button { Text = "Plane Z" }; bPZ.Pressed += () => { AlignSelectionPlane(false); RefreshSelCount(); }; rowA2.AddChild(bPZ);
        var bSurf = new Button { Text = "To surface" }; bSurf.Pressed += () => { AlignSelectionToSurface(); RefreshSelCount(); }; rowA2.AddChild(bSurf);
        var rowA3 = new HBoxContainer(); vb.AddChild(rowA3);
        rowA3.AddChild(new Label { Text = "scale" });
        _alignScale = new SpinBox { MinValue = 0.05, MaxValue = 20, Step = 0.05, Value = 1, CustomMinimumSize = new Vector2(80, 0) }; rowA3.AddChild(_alignScale);
        var bUS = new Button { Text = "Uniform" }; bUS.Pressed += () => { AlignSelectionUniformScale((float)_alignScale.Value); RefreshSelCount(); }; rowA3.AddChild(bUS);
        rowA3.AddChild(new Label { Text = "grid m" });
        _alignGrid = new SpinBox { MinValue = 1, MaxValue = 200, Step = 1, Value = 8, CustomMinimumSize = new Vector2(80, 0) }; rowA3.AddChild(_alignGrid);
        var bGr = new Button { Text = "Grid" }; bGr.Pressed += () => { AlignSelectionGrid((float)_alignGrid.Value); RefreshSelCount(); }; rowA3.AddChild(bGr);
    }

    // ---- marquee (rectangle) selection ----
    void EnsureMarqueeRect()
    {
        if (_marqueeRect != null) return;
        _marqueeRect = new Polygon2D { Color = new Color(0.4f, 0.7f, 1f, 0.14f), Visible = false, ZIndex = 200 };
        _marqueeLine = new Line2D { Width = 1.5f, DefaultColor = new Color(0.55f, 0.82f, 1f, 0.95f), Closed = true, Visible = false, ZIndex = 201 };
        _uiLayer.AddChild(_marqueeRect);
        _uiLayer.AddChild(_marqueeLine);
    }

    void UpdateMarqueeRect()
    {
        if (_marqueeRect == null) return;
        var poly = new Vector2[]
        {
            new Vector2(_marqueeA.X, _marqueeA.Y), new Vector2(_marqueeB.X, _marqueeA.Y),
            new Vector2(_marqueeB.X, _marqueeB.Y), new Vector2(_marqueeA.X, _marqueeB.Y),
        };
        _marqueeRect.Polygon = poly;
        _marqueeLine.Points = poly;
    }

    // Select every live prefab whose world position projects (Camera3D.UnprojectPosition = world→
    // screen in this GodotSharp build) inside the screen-space rect [a,b]. Points behind the camera
    // are skipped (Godot's projection does not clip them). additive=true keeps the current set.
    void SelectInScreenRect(Vector2 a, Vector2 b, bool additive)
    {
        if (_cam == null) return;
        var lo = new Vector2(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y));
        var hi = new Vector2(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        var vs = GetViewport().GetVisibleRect().Size;
        if (!additive) _selection.Clear();
        // additive mode must not re-add instances already selected (a marquee can overlap the
        // existing set); track membership so totalSel stays a clean set, not a multiset.
        HashSet<Inst> have = null;
        if (additive) { have = new HashSet<Inst>(); foreach (var s in _selection) have.Add(s); }
        var camPos = _cam.GlobalPosition;
        var camZ = _cam.GlobalTransform.Basis.Z;   // camera looks down -Z; in front ⇒ (wp-camPos)·Z < 0
        int added = 0, onscreen = 0;
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !ins.Node.IsInsideTree()) continue;
            var wp = ins.Node.GlobalPosition;
            if ((wp - camPos).Dot(camZ) > 0f) continue;   // behind camera
            var sp = _cam.UnprojectPosition(wp);
            if (sp.X >= 0 && sp.Y >= 0 && sp.X <= vs.X && sp.Y <= vs.Y) onscreen++;
            if (sp.X >= lo.X && sp.X <= hi.X && sp.Y >= lo.Y && sp.Y <= hi.Y)
            {
                if (have != null && have.Contains(ins)) continue;
                _selection.Add(ins); if (have != null) have.Add(ins); added++;
            }
        }
        SetPrimaryBox(_selection.Count > 0 ? _selection[_selection.Count - 1] : null);
        GD.Print($"[marquee] rect=({lo.X:F0},{lo.Y:F0})-({hi.X:F0},{hi.Y:F0}) added={added} totalSel={_selection.Count} onscreen={onscreen}");
    }



    // ---- socket visualization ----
    // Building prefabs (foundation/wall/roof/stairs...) carry ConstructionSocket / Socket_* / NeighbourSocket /
    // StabilitySocket / CornerSocket / DungeonBaseSocket / DecorSocket* MonoBehaviours on child GameObjects under a
    // "sockets" node. Their fields (male/female/selectSize/selectCenter/socketName) are fully readable via ToType
    // (keystone). Markers are added as CHILDREN of the instance node so they follow move/rotate for free.
    static bool IsSocketClass(string cls) =>
        !string.IsNullOrEmpty(cls) && cls.Contains("Socket") && !cls.StartsWith("SocketMod") && cls != "SocketHandle";

    void RefreshSockets()
    {
        if (!_socketsVisible || _selected == _socketedInst) return;
        ShowSockets(_selected);
    }

    void ShowSockets(Inst ins)
    {
        ClearSocketMarkers();
        _socketedInst = ins;
        if (!_socketsVisible || ins == null || ins.Deleted || !Godot.GodotObject.IsInstanceValid(ins.Node)) return;
        var path = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
        if (string.IsNullOrEmpty(path)) return;
        var go = ResolveDataGo(path);
        if (go == null) return;
        int budget = 512;
        var visited = new HashSet<long>();
        WalkSockets(go, ins.Node, GTransform.Identity, ref budget, visited);
        GD.Print($"[sockets] {System.IO.Path.GetFileNameWithoutExtension(path)} markers={_socketMarkers.Count}");
    }

    void WalkSockets(GameObject go, Node parent, GTransform local, ref int budget, HashSet<long> visited)
    {
        if (budget-- <= 0 || go == null) return;
        go.EnsureLinks();
        var ut = go.m_Transform;
        if (ut == null || !visited.Add(ut.m_PathID)) return;
        foreach (var cp in go.m_Components)
        {
            if (!cp.TryGet(out var comp) || comp is not MonoBehaviour mb) continue;
            if (!mb.m_Script.TryGet(out var ms)) continue;
            if (!IsSocketClass(ms.m_ClassName)) continue;
            AddSocketMarker(mb, local, parent);
            break;
        }
        foreach (var childRef in ut.m_Children)
            if (childRef.TryGet(out Transform ct))
            {
                ct.m_GameObject.TryGet<GameObject>(out var cgo);
                WalkSockets(cgo, parent, local * LocalTransform(ct), ref budget, visited);
            }
    }

    void AddSocketMarker(MonoBehaviour mb, GTransform local, Node parent)
    {
        var t = mb.ToType() as System.Collections.IDictionary;
        if (t == null) return;
        float male = GetF(t, "male", 0f), female = GetF(t, "female", 0f);
        var size = GetVec3(t, "selectSize", new Vector3(0.5f, 0.5f, 0.5f));
        var center = GetVec3(t, "selectCenter", Vector3.Zero);
        var mxf = local;
        mxf.Origin += mxf.Basis * center;
        bool isMale = male > 0.5f && female <= 0.5f;
        var box = new BoxMesh { Size = new Vector3(System.Math.Max(size.X, 0.15f), System.Math.Max(size.Y, 0.15f), System.Math.Max(size.Z, 0.15f)) };
        var mi = new MeshInstance3D
        {
            Name = "SocketMarker",
            Mesh = box,
            MaterialOverride = isMale ? _sockMaleMat : _sockFemaleMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Transform = mxf,
        };
        parent.AddChild(mi);
        _socketMarkers.Add(mi);
    }

    void ClearSocketMarkers()
    {
        foreach (var m in _socketMarkers) if (Godot.GodotObject.IsInstanceValid(m)) m.QueueFree();
        _socketMarkers.Clear();
    }

    // ---- socket snap placement (faithful subset of Rust building construction) ----
    // Source prefab's MALE socket (e.g. wall-male) is matched to a nearby live instance's FEMALE socket with the
    // same stem (wall-female): root position + yaw are corrected so the two socket frames coincide. Socket frames
    // come from the prefab's socket MonoBehaviours (ToType keystone), accumulated through the Transform tree.
    sealed class PrefabSocket
    {
        public GTransform Local;
        public bool Male, Female;
        public string Stem;
        public string Name;
    }

    readonly Dictionary<string, List<PrefabSocket>> _socketCache = new();

    List<PrefabSocket> GetSockets(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_socketCache.TryGetValue(path, out var cached)) return cached;
        List<PrefabSocket> list = null;
        var go = ResolveDataGo(path);
        if (go != null)
        {
            list = new List<PrefabSocket>();
            int budget = 512;
            var visited = new HashSet<long>();
            CollectSockets(go, GTransform.Identity, ref budget, visited, list);
            if (list.Count == 0) list = null;
        }
        _socketCache[path] = list;
        return list;
    }

    void CollectSockets(GameObject g, GTransform local, ref int budget, HashSet<long> visited, List<PrefabSocket> list)
    {
        if (budget-- <= 0 || g == null) return;
        g.EnsureLinks();
        var ut = g.m_Transform;
        if (ut == null || !visited.Add(ut.m_PathID)) return;
        foreach (var cp in g.m_Components)
        {
            if (!cp.TryGet(out var comp) || comp is not MonoBehaviour mb) continue;
            if (!mb.m_Script.TryGet(out var ms) || !IsSocketClass(ms.m_ClassName)) continue;
            var t = mb.ToType() as System.Collections.IDictionary;
            if (t == null) break;
            string nm = (t.Contains("socketName") ? t["socketName"] as string : null) ?? g.m_Name;
            bool male = GetF(t, "male", 0f) > 0.5f, female = GetF(t, "female", 0f) > 0.5f;
            list.Add(new PrefabSocket { Local = local, Male = male, Female = female, Stem = SocketStem(nm), Name = nm });
            break;
        }
        foreach (var ch in ut.m_Children)
            if (ch.TryGet(out Transform ct))
            {
                ct.m_GameObject.TryGet<GameObject>(out var cgo);
                CollectSockets(cgo, local * LocalTransform(ct), ref budget, visited, list);
            }
    }

    // "wall.window/sockets/wall-male" and ".../wall-female" -> shared stem "wall.window/sockets/wall";
    // trailing numeric index segment (".../floor-female/1") is dropped first.
    static string SocketStem(string socketName)
    {
        var parts = socketName.Split('/');
        int last = parts.Length - 1;
        if (last > 0 && int.TryParse(parts[last], out _)) last--;
        var tail = parts[last];
        if (tail.EndsWith("-male")) tail = tail.Substring(0, tail.Length - 5);
        else if (tail.EndsWith("-female")) tail = tail.Substring(0, tail.Length - 7);
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < last; i++) sb.Append(parts[i]).Append('/');
        sb.Append(tail);
        return sb.ToString();
    }

    const float SocketSnapDist = 4f;   // wall-male(base) <-> wall-female(top) sit 3 m apart on the target, so allow 4

    GTransform SnapToSocket(GTransform cand, string path, Vector3 near)
    {
        var src = GetSockets(path);
        if (src == null) return cand;
        PrefabSocket bestM = null, bestF = null; GTransform bestFw = default; float bestD = float.MaxValue;
        foreach (var ins in instances)
        {
            if (ins.Deleted || !Godot.GodotObject.IsInstanceValid(ins.Node)) continue;
            if (ins.Node.GlobalPosition.DistanceTo(near) > SocketSnapDist * 2f) continue;
            var tgt = GetSockets(PathOf(ins));
            if (tgt == null) continue;
            var gtf = ins.Node.GlobalTransform;
            foreach (var m in src)
                if (m.Male && !m.Female)
                    foreach (var f in tgt)
                        if (f.Female && m.Stem == f.Stem)
                        {
                            var mw = cand * m.Local;
                            var fw = gtf * f.Local;
                            float dd = mw.Origin.DistanceTo(fw.Origin);
                            if (dd < bestD) { bestD = dd; bestM = m; bestF = f; bestFw = fw; }
                        }
        }
        if (bestM == null || bestD > SocketSnapDist) return cand;
        var mWorld = cand * bestM.Local;
        var qErr = bestFw.Basis * mWorld.Basis.Inverse();
        float dyaw = Mathf.RadToDeg(Mathf.Atan2(qErr.Z.X, qErr.X.X));
        float yaw0 = Mathf.RadToDeg(Mathf.Atan2(cand.Basis.Z.X, cand.Basis.X.X));
        var R = Basis.FromEuler(Vector3.Up * Mathf.DegToRad(yaw0 + dyaw));
        var origin = bestFw.Origin - R * bestM.Local.Origin;
        var res = new GTransform(R, origin);
        float residual = (res * bestM.Local).Origin.DistanceTo(bestFw.Origin);
        GD.Print($"[snap] '{bestM.Stem}' -> dist {bestD:F2}m  yaw {yaw0:F1}->{yaw0 + dyaw:F1}  residual={residual:F4}m");
        return res;
    }

    void DebugSocketSnap()
    {
        string path = null;
        foreach (var p in _allPaths)
            if (p.Replace('\\', '/').Contains("wall.window/wall.window.prefab")) { path = p; break; }
        if (path == null) { GD.Print("[snap] wall.window not in library"); return; }
        var go = ResolveDataGo(path);
        var src = GetSockets(path);
        GD.Print($"[snap] '{System.IO.Path.GetFileNameWithoutExtension(path)}' resolved={go != null} sockets={src?.Count ?? 0}");
        if (go == null) return;
        float bx = -1500f, bz = -1500f, gy = SampleTerrain(bx, bz);
        var n1 = PlacePrefab(go, path, new Vector3(bx, gy, bz), 0f);
        if (n1 == null || CountMeshes(n1) == 0) { n1?.QueueFree(); GD.Print("[snap] first wall produced no mesh"); return; }
        world.AddChild(n1);
        var i1 = new Inst { Node = n1, Id = 0, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
        instances.Add(i1); _newPlacements.Add(path); Push(new PlaceOp(this, i1, world));
        var cand = new GTransform(Basis.FromEuler(Vector3.Up * Mathf.DegToRad(45f)), new Vector3(bx + 1f, SampleTerrain(bx + 1f, bz + 1f), bz + 1f));
        GD.Print($"[snap] candidate pos=({cand.Origin.X:F1},{cand.Origin.Y:F1},{cand.Origin.Z:F1}) yaw=45");
        var sn = SnapToSocket(cand, path, cand.Origin);
        var n2 = PlacePrefab(go, path, sn.Origin, Mathf.RadToDeg(Mathf.Atan2(sn.Basis.Z.X, sn.Basis.X.X)));
        if (n2 == null || CountMeshes(n2) == 0) { n2?.QueueFree(); GD.Print("[snap] second wall produced no mesh"); return; }
        world.AddChild(n2);
        var i2 = new Inst { Node = n2, Id = 0, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
        instances.Add(i2); _newPlacements.Add(path); Push(new PlaceOp(this, i2, world));
        GD.Print($"[snap] snapped pos=({sn.Origin.X:F1},{sn.Origin.Y:F1},{sn.Origin.Z:F1}) expect=({bx:F1},{gy + 3f:F1},{bz:F1})");
    }

    static float GetF(System.Collections.IDictionary d, string k, float def)
    {
        if (d != null && d.Contains(k) && d[k] != null) { try { return System.Convert.ToSingle(d[k]); } catch { } }
        return def;
    }
    static Vector3 GetVec3(System.Collections.IDictionary d, string k, Vector3 def)
    {
        if (d?.Contains(k) == true && d[k] is System.Collections.IDictionary v)
            return new Vector3(GetF(v, "x", def.X), GetF(v, "y", def.Y), GetF(v, "z", def.Z));
        return def;
    }

    // Walk the prefab's GameObject tree and list each node's components. MonoBehaviour components
    // resolve their MonoScript class name; the root's MonoBehaviours additionally dump a few
    // scalar fields via TypeTreeHelper (proves generic MonoBehaviour field deserialization).
    string BuildComponentSummary(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return "";
        var go = ResolveDataGo(path);
        if (go == null) return "(prefab not resolvable)";
        CompPagingBegin(path);
        var sb = new System.Text.StringBuilder();
        sb.Append("\n-- components --\n");
        int used = 0;
        void Walk(GameObject g, int depth)
        {
            if (g == null) return;
            if (used > _compGoCap) { _compGoCapHit = true; return; }
            used++;
            g.EnsureLinks();
            var names = new List<string>();
            foreach (var pc in g.m_Components)
            {
                if (!pc.TryGet(out var c)) { names.Add("?"); continue; }
                if (c is MonoBehaviour mb)
                {
                    string cn = "MB";
                    if (mb.m_Script.TryGet(out var ms)) cn = ms.m_ClassName;
                    names.Add(cn);
                }
                else names.Add(c.type.ToString());
            }
            sb.Append(new string(' ', depth)).Append(string.IsNullOrEmpty(g.m_Name) ? "(node)" : g.m_Name)
              .Append(": ").AppendLine(names.Count > 0 ? string.Join(", ", names) : "(none)");
            // root MonoBehaviours: dump a few scalar fields (generic TypeTree read)
            if (depth == 0)
                foreach (var pc in g.m_Components)
                    if (pc.TryGet(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms))
                    {
                        var scal = FirstScalars(mb);
                        if (scal != null) sb.Append("    ").Append(ms.m_ClassName).AppendLine(scal);
                    }
            if (g.m_Transform != null)
                foreach (var ch in g.m_Transform.m_Children)
                    if (ch.TryGet(out var ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo))
                        Walk(cgo, depth + 1);
        }
        Walk(go, 0);
        // cap the panel display so the inspector stays on-screen; full tree is still in stdout via debug key X
        return CapComponentLines(sb.ToString());
    }

    // Read a MonoBehaviour's serialized fields via TypeTreeHelper and return up to 4 scalar
    // (primitive/string) fields as " key=val" text, or null if none / on error.
    string FirstScalars(MonoBehaviour mb)
    {
        try
        {
            var d = mb.ToType();
            if (d == null) return null;
            var parts = new List<string>();
            foreach (System.Collections.DictionaryEntry e in d)
            {
                string k = (string)e.Key;
                if (k == "m_GameObject" || k == "m_Script" || k == "m_Enabled" || k == "m_Name") continue;
                object v = e.Value;
                if (v is System.Collections.IDictionary || v is System.Collections.IList) continue; // skip PPtr/nested/array
                if (v is byte b) { if (b == 0 || b == 1) parts.Add($"{k}={b != 0}"); else continue; }
                else parts.Add($"{k}={v}");
                if (parts.Count >= 4) break;
            }
            return parts.Count > 0 ? "  " + string.Join(" ", parts) : null;
        }
        catch { return null; }
    }

    void FocusSelected()
    {
        if (_selected == null || _selected.Deleted || _cam == null) return;
        if (!InstanceAabb(_selected, out var aabb)) return;
        var center = aabb.Position + aabb.Size * 0.5f;
        float radius = Mathf.Max(aabb.Size.Length() * 0.5f, 8f);
        float dist = Mathf.Max(radius * 3f, 45f);
        var eye = center + new Vector3(dist * 0.55f, dist * 0.6f, dist * 0.55f);
        eye.Y = Mathf.Max(eye.Y, SampleTerrain(eye.X, eye.Z) + 10f);
        var fwd = (center - eye).Normalized();
        _yaw = Mathf.Atan2(-fwd.X, -fwd.Z);
        _pitch = Mathf.Asin(Mathf.Clamp(fwd.Y, -1f, 1f));
        _cam.GlobalPosition = eye;
        _moveSpeed = Mathf.Clamp(dist * 0.5f, 15f, 400f);
        GD.Print($"[focus] {System.IO.Path.GetFileName((_selected.IsNew ? _selected.NewPath : pool.TryGet(_selected.Id)) ?? "?")} center=({center.X:F0},{center.Y:F0},{center.Z:F0}) r={radius:F0} eye=({eye.X:F0},{eye.Y:F0},{eye.Z:F0})");
    }

    void DeleteSelected()
    {
        SavDeleteSelected();   // server save entities (SaveEdit.cs)
        EntDeleteSelected();   // NPC spawners / vehicles leave their record lists (EntityProxies.cs)
        var targets = ActiveSelection();
        int pinned = targets.RemoveAll(InstPinned);   // InspectorModern.cs: locked in place
        if (pinned > 0) GD.Print($"[lock] {pinned} locked prefab(s) not deleted (Inspector ▸ 🔒 to unlock)");
        if (targets.Count == 0) return;
        var ops = new List<IUndoable>();
        foreach (var ins in targets)
        {
            var parent = ins.Node.GetParent() as Node3D;
            ins.Deleted = true;
            deletedMapIndices.Add(ins.MapIndex);
            if (parent != null && ins.Node.IsInsideTree()) parent.RemoveChild(ins.Node);
            if (parent != null) ops.Add(new DeleteOp(this, ins, parent));
        }
        GD.Print($"deleted {ops.Count} prefab(s)");
        Select(null);
        if (ops.Count > 0) Push(ops.Count == 1 ? ops[0] : new CompositeOp("delete", ops));
    }

    // find prefabs that are EXACT duplicates
    // (same full path + same position + same rotation + same scale) and delete all but the first.
    // A pairwise scan would be O(n²) (exact compare); we do it O(n) with a per-path
    // hash of the quantized global transform (3-decimal rounding, robust to float round-trip noise).
    // preview=true only counts; preview=false deletes (undoable via a batched CompositeOp of DeleteOps).
    int RemoveDuplicates(bool preview)
    {
        var seen = new Dictionary<string, HashSet<string>>();
        var dupes = new List<Inst>();
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !Godot.GodotObject.IsInstanceValid(ins.Node)) continue;
            string p = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            if (string.IsNullOrEmpty(p)) continue;
            string key = DupKey(ins.Node.GlobalTransform);
            if (!seen.TryGetValue(p, out var set)) { set = new HashSet<string>(); seen[p] = set; }
            if (set.Contains(key)) dupes.Add(ins); else set.Add(key);
        }
        if (preview) { GD.Print($"[dupes] scan: {dupes.Count} duplicate prefab(s) across {seen.Count} path(s)"); return dupes.Count; }
        if (dupes.Count == 0) { GD.Print("[dupes] no duplicates found"); if (_dupLabel != null) _dupLabel.Text = "no duplicates found"; return 0; }
        var ops = new List<IUndoable>();
        foreach (var ins in dupes)
        {
            var parent = ins.Node.GetParent() as Node3D;
            if (parent == null) continue;
            ins.Deleted = true;
            deletedMapIndices.Add(ins.MapIndex);
            if (ins.Node.IsInsideTree()) parent.RemoveChild(ins.Node);
            ops.Add(new DeleteOp(this, ins, parent));
        }
        if (_selected != null && _selected.Deleted) Select(null);
        if (_dupLabel != null) _dupLabel.Text = $"removed {ops.Count} duplicate(s) — undo to restore";
        GD.Print($"[dupes] removed {ops.Count} duplicate prefab(s) (undo to restore)");
        if (ops.Count > 0) Push(ops.Count == 1 ? ops[0] : new CompositeOp("remove duplicates", ops));
        return ops.Count;
    }

    // Quantized global-transform key (origin + full basis, which already encodes rotation+scale).
    static string DupKey(GTransform xf)
    {
        var b = xf.Basis; var o = xf.Origin;
        long R(float v) => (long)MathF.Round(v * 1000f);
        return $"{R(o.X)},{R(o.Y)},{R(o.Z)}|{R(b.X.X)},{R(b.X.Y)},{R(b.X.Z)},{R(b.Y.X)},{R(b.Y.Y)},{R(b.Y.Z)},{R(b.Z.X)},{R(b.Z.Y)},{R(b.Z.Z)}";
    }

    void ToggleDupPanel()
    {
        if (_dupPanel == null) BuildDupPanel();
        if (_dupPanel != null) { _dupPanel.Visible = !_dupPanel.Visible; if (_dupPanel.Visible && _dupLabel != null) _dupLabel.Text = "Scan to count exact duplicates."; }
    }

    void BuildDupPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _dupPanel = new PanelContainer { Name = "DupPanel", Position = new Vector2(600, 64), Size = new Vector2(330, 190), Visible = false };
        _dupWin = MakeFloating(_dupPanel, "Duplicates", 330, 230);
        var box = new VBoxContainer(); box.AddThemeConstantOverride("separation", 6); _dupPanel.AddChild(box);
        box.AddChild(new Label { Text = "DUPLICATE REMOVER" });
        var hint = new Label { Text = "Deletes prefabs that exactly overlap another\n(same path + position + rotation + scale),\nkeeping the first. Undoable." };
        hint.AddThemeFontSizeOverride("font_size", 12); box.AddChild(hint);
        _dupLabel = new Label { Text = "Scan to count exact duplicates." }; _dupLabel.AddThemeColorOverride("font_color", new Color(0.7f, 0.9f, 0.7f)); box.AddChild(_dupLabel);
        var hb = new HBoxContainer();
        var scan = new Button { Text = "Scan" }; scan.Pressed += () => { int n = RemoveDuplicates(true); if (_dupLabel != null) _dupLabel.Text = $"found {n} duplicate(s) — press Remove to delete"; };
        var rem = new Button { Text = "Remove" }; rem.Pressed += () => RemoveDuplicates(false);
        hb.AddChild(scan); hb.AddChild(rem); box.AddChild(hb);
    }

    // Duplicate the selected prefab: fresh independent copy offset +5m on XZ, terrain-snapped,
    // same yaw as the source. Tracked as a new placement (undoable via PlaceOp, saved via NewPath).
    void DuplicateSelected()
    {
        SavDuplicateSelected();   // server save entities (SaveEdit.cs)
        EntDuplicateSelected();
        var targets = ActiveSelection();
        if (targets.Count == 0 || _cam == null) return;
        var ops = new List<IUndoable>();
        Inst last = null;
        var ioDup = new Dictionary<object, Inst>();   // IO wiring inside the copied set (IOEdit.cs)
        foreach (var src0 in targets)
        {
            string path = src0.IsNew ? src0.NewPath : pool.TryGet(src0.Id);
            if (string.IsNullOrEmpty(path)) continue;
            var go = bundles != null ? ResolveDataGo(path) : null;
            if (go == null) continue;
            var xf = src0.Node.GlobalTransform;
            float yaw = Mathf.RadToDeg(Mathf.Atan2(xf.Basis.Z.X, xf.Basis.X.X));
            Vector3 np = xf.Origin + new Vector3(5f, 0f, 5f);
            // same height, rotation and scale as the source (Drop to Ground snaps)
            var node = PlacePrefab(go, path, np, yaw); if (node != null) node.Transform = new GTransform(xf.Basis, np);
            if (node != null && CountMeshes(node) == 0) AddPrefabGizmo(node, path);   // vol25: mesh-less prefabs duplicate too
            if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); continue; }
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = src0.Id, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
            instances.Add(ins);
            _newPlacements.Add(path);
            ops.Add(new PlaceOp(this, ins, world));
            last = ins;
            ioDup[src0] = ins;
        }
        if (ops.Count == 0) { GD.Print("[dup] nothing duplicated"); return; }
        IODupWires(ioDup, ops);
        BuildingSkinsCopyDup(ioDup);   // BuildingSkinsCopy.cs: block grade + skin + wallpaper
        // Entity settings (code, sign images, respawn, deployable skin) were not copied, so a duplicated coded door had no code
        // and a duplicated sign was blank. DuplicateCarry.cs explains the fix.
        ExtCarryApply(ioDup, k => k is Inst s && _ext.TryGetValue(s, out var r) ? r : null, ops);
        if (last != null)   // all copies stay selected, as after a paste
        {
            Select(last);
            _selection.Clear();
            foreach (var c in ioDup.Values) _selection.Add(c);
        }
        GD.Print($"[dup] duplicated {ops.Count} prefab(s) totalNew={_newPlacements.Count}");
        // Copied building blocks kept a lone block's trims and corner caps; re-join them as the planner does (DuplicateCarry.cs).
        Push(BpRejoinCopies(ops.Count == 1 ? ops[0] : new CompositeOp("duplicate", ops), ioDup.Values));
    }

    // Replace every non-deleted instance of sourcePath with targetPath, preserving each transform exactly.
    // Replace selected / all-of-type with a target prefab, undoable).
    int ReplaceAllInstances(string sourcePath, string targetPath)
    {
        if (string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(targetPath) || sourcePath == targetPath) return 0;
        var targetGo = bundles != null ? ResolveDataGo(targetPath) : null;
        if (targetGo == null) { GD.Print($"[replace] cannot resolve target {targetPath}"); return 0; }
        uint targetId = pathToId.TryGetValue(targetPath, out var pid) ? pid : (pool.TryGetId(targetPath) ?? 0u);
        var entries = new List<ReplaceEntry>();
        foreach (var ins in instances)
        {
            if (ins.Deleted) continue;
            string p = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            if (p != sourcePath) continue;
            var oldNode = ins.Node;
            var xf = oldNode.GlobalTransform;
            float yaw = Mathf.RadToDeg(Mathf.Atan2(xf.Basis.Z.X, xf.Basis.X.X));
            var newNode = PlacePrefab(targetGo, targetPath, xf.Origin, yaw);
            if (newNode == null || CountMeshes(newNode) == 0) { newNode?.QueueFree(); continue; }
            world.AddChild(newNode);
            newNode.GlobalTransform = xf;   // exact rotation + scale (PlacePrefab only set yaw+pos)
            entries.Add(new ReplaceEntry
            {
                ins = ins, oldNode = oldNode, newNode = newNode, oldXform = xf,
                oldId = ins.Id, oldMapIndex = ins.MapIndex, oldIsNew = ins.IsNew, oldNewPath = ins.NewPath,
                oldOrig = ins.Orig, oldModified = ins.Modified, newPath = targetPath, newId = targetId,
            });
            world.RemoveChild(oldNode);   // keep alive for undo (do NOT QueueFree)
            ins.Node = newNode; ins.NewPath = targetPath; ins.IsNew = true; ins.Modified = true; ins.Id = targetId; ins.MapIndex = -1; ins.Orig = null;
            if (entries[^1].oldMapIndex >= 0) deletedMapIndices.Add(entries[^1].oldMapIndex);   // the map's original entry is replaced, not kept beside it on save
        }
        if (entries.Count == 0) return 0;
        Push(new ReplaceOp(this, entries));
        return entries.Count;
    }

    // Copy the selected prefab onto the clipboard (path + resolved GameObject + yaw + scale).
    // Ctrl+C. Pasting (Ctrl+V) stamps independent copies at the cursor, so you can copy one
    // prefab here and paste many copies elsewhere — more flexible than Duplicate (beside source).
    void CopySelected()
    {
        var targets = ActiveSelection();
        if (targets.Count == 0) { GD.Print("[copy] nothing selected"); return; }
        _clipGroup.Clear();
        IOClipCopy(null, null);
        ExtClipCopy(null, null);   // DuplicateCarry.cs: the clipboard now carries entity settings too
        Vector3 centroid = Vector3.Zero;
        foreach (var ins in targets)
        {
            string path = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            if (string.IsNullOrEmpty(path)) continue;
            var go = bundles != null ? ResolveDataGo(path) : null;
            if (go == null) continue;
            var xf = ins.Node.GlobalTransform;
            _clipGroup.Add(new ClipMember
            {
                Path = path,
                Go = go,
                Offset = xf.Origin, Basis = xf.Basis,
                Yaw = Mathf.RadToDeg(Mathf.Atan2(xf.Basis.Z.X, xf.Basis.X.X)),
                Scale = new Vector3(xf.Basis.X.Length(), xf.Basis.Y.Length(), xf.Basis.Z.Length()),
            });
            IOClipCopy(_clipGroup[^1], ins);
            BuildingSkinsCopyClipCopy(_clipGroup[^1], ins);   // BuildingSkinsCopy.cs
            ExtClipCopy(_clipGroup[^1], ins);   // code, sign images, respawn and deployable skin were left behind (DuplicateCarry.cs)
            centroid += xf.Origin;
        }
        IOClipCopyDone();
        if (_clipGroup.Count == 0) { GD.Print("[copy] no resolvable prefabs in selection"); return; }
        centroid /= _clipGroup.Count; _clipCentroidY = centroid.Y;   // NoAutoSnap.cs: paste keeps the copied height
        foreach (var m in _clipGroup) m.Offset -= centroid;
        // back-compat single-prefab fields = first member (ReplaceAll / Cut log / editdbg read these)
        var f = _clipGroup[0];
        _clipPath = f.Path; _clipGo = f.Go; _clipYaw = f.Yaw; _clipScale = f.Scale;
        GD.Print($"[copy] copied {_clipGroup.Count} prefab(s) yaw={f.Yaw:F0} scale=({f.Scale.X:F2},{f.Scale.Y:F2},{f.Scale.Z:F2})");
    }

    // Paste the clipboard group at the terrain point under the cursor (or screen center when driven
    // headlessly), preserving each member's offset-from-centroid, yaw and scale. One undoable step.
    // Ctrl+V.
    void PasteClipboard(Vector2? mouse = null)
    {
        if (_clipGroup.Count == 0 || _cam == null) { GD.Print("[paste] clipboard empty"); return; }
        var pos = mouse ?? GetViewport().GetVisibleRect().Size * 0.5f;
        var o = _cam.ProjectRayOrigin(pos);
        var d = _cam.ProjectRayNormal(pos);
        if (!RayTerrain(o, d, out var hit)) { GD.Print("[paste] no terrain under cursor"); return; }
        var ops = new List<IUndoable>();
        var pasted = new List<Inst>();
        var ioPlaced = new Dictionary<object, Inst>();
        PlaceWarmPaths(_clipGroup.Select(m => m.Path));   // PlaceWarm.cs: first builds on all cores
        foreach (var m in _clipGroup)
        {
            var node = PlacePrefab(m.Go, m.Path, PasteAnchor(hit) + m.Offset, m.Yaw);
            if (node != null && CountMeshes(node) == 0) AddPrefabGizmo(node, m.Path);   // vol25: mesh-less prefabs paste too
            if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); continue; }
            node.Transform = new Transform3D(m.Basis, PasteAnchor(hit) + m.Offset);   // pitch, roll and mirroring too
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = m.Path, Modified = true };
            instances.Add(ins);
            _newPlacements.Add(m.Path);
            ops.Add(new PlaceOp(this, ins, world));
            pasted.Add(ins);
            ioPlaced[m] = ins;
        }
        if (ops.Count == 0) { GD.Print("[paste] prefab produced no mesh"); return; }
        IOClipPaste(ioPlaced, ops);
        BuildingSkinsCopyClipPaste(ioPlaced);   // BuildingSkinsCopy.cs
        // Pasted prefabs lost their entity settings, as Duplicate did (DuplicateCarry.cs).
        ExtCarryApply(ioPlaced, k => _extClip.TryGetValue(k, out var r) ? r : null, ops);
        Select(pasted[0]);
        _selection.Clear();
        foreach (var p in pasted) _selection.Add(p);
        GD.Print($"[paste] pasted {ops.Count} prefab(s) at ({hit.X:F1},{hit.Y:F1},{hit.Z:F1}) totalNew={_newPlacements.Count}");
        // Pasted building blocks kept a lone block's trims and corner caps; re-join them as the planner does (DuplicateCarry.cs).
        Push(BpRejoinCopies(ops.Count == 1 ? ops[0] : new CompositeOp("paste group", ops), pasted));
    }

    // Cut = copy the primary selection to the clipboard, then delete the active selection.
    // (Clipboard is single-prefab, matching CopySelected/PasteClipboard.) Ctrl+X / Edit ▸ Cut.
    void CutSelected()
    {
        if (ActiveSelection().Count == 0) { GD.Print("[cut] nothing selected"); return; }
        CopySelected();
        if (_clipGo == null) return; // copy failed (no resolvable path) — leave selection intact
        DeleteSelected();
        GD.Print($"[cut] cut {_clipGroup.Count} prefab(s) to clipboard");
    }

    // ---- Prefab GROUP files ----
    // Stored in Unity space (the canonical .map coordinate frame) so groups are portable across maps.
    static string GroupDir => WP("groups");
    static string SanitizeName(string n)
    {
        if (string.IsNullOrEmpty(n)) return "group";
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) n = n.Replace(c.ToString(), "");
        n = n.Trim();
        return n.Length == 0 ? "group" : n;
    }
    static string JsonEsc(string s) => s == null ? "" : s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    void SaveSelectionGroup(string name)
    {
        var targets = ActiveSelection();
        if (targets.Count == 0) { GD.Print("[group] nothing selected to save"); return; }
        var parts = new List<string>();
        foreach (var ins in targets)
        {
            string path = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            if (string.IsNullOrEmpty(path)) continue;
            var xf = ins.Node.GlobalTransform;
            var rb = xf.Basis; bool mir = rb.Determinant() < 0f; if (mir) rb = new Basis(-rb.X, rb.Y, rb.Z);   // mirrored: a negative X scale
            var u = GodotQuatToUnityEuler(rb.GetRotationQuaternion());
            float ux = xf.Origin.X, uy = xf.Origin.Y, uz = -xf.Origin.Z;   // negate-Z inverse
            float sx = (mir ? -1f : 1f) * xf.Basis.X.Length(), sy = xf.Basis.Y.Length(), sz = xf.Basis.Z.Length();
            parts.Add($"{{\"path\":\"{JsonEsc(path)}\",\"pos\":[{ux:R},{uy:R},{uz:R}],\"rot\":[{u.X:R},{u.Y:R},{u.Z:R}],\"scale\":[{sx:R},{sy:R},{sz:R}]}}");
        }
        if (parts.Count == 0) { GD.Print("[group] no resolvable prefabs to save"); return; }
        try
        {
            System.IO.Directory.CreateDirectory(GroupDir);
            string file = System.IO.Path.Combine(GroupDir, SanitizeName(name) + ".json");
            System.IO.File.WriteAllText(file, "{\"members\":[" + string.Join(",", parts) + "]}");
            GD.Print($"[group] saved {parts.Count} prefab(s) to {file}");
        }
        catch (System.Exception e) { GD.Print("[group] save failed: " + e.Message); }
    }

    void LoadGroup(string name)
    {
        string file = System.IO.Path.Combine(GroupDir, SanitizeName(name) + ".json");
        if (!System.IO.File.Exists(file)) { GD.Print($"[group] no group file {file}"); return; }
        string text = System.IO.File.ReadAllText(file);
        Variant val = Godot.Json.ParseString(text);
        Godot.Collections.Dictionary dict;
        try { dict = val.AsGodotDictionary(); } catch { dict = null; }
        if (dict == null || !dict.ContainsKey("members")) { GD.Print("[group] parse failed"); return; }
        var arr = dict["members"].AsGodotArray();
        var ops = new List<IUndoable>();
        var placed = new List<Inst>();
        foreach (var v in arr)
        {
            var m = v.AsGodotDictionary();
            string path = m["path"].AsString();
            var go = bundles != null ? ResolveDataGo(path) : null;
            if (go == null) continue;
            var pos = m["pos"].AsGodotArray(); var rot = m["rot"].AsGodotArray(); var scl = m["scale"].AsGodotArray();
            float ux = (float)pos[0].AsDouble(), uy = (float)pos[1].AsDouble(), uz = (float)pos[2].AsDouble();
            float rx = (float)rot[0].AsDouble(), ry = (float)rot[1].AsDouble(), rz = (float)rot[2].AsDouble();
            float sx = (float)scl[0].AsDouble(), sy = (float)scl[1].AsDouble(), sz = (float)scl[2].AsDouble();
            var gp = new Vector3(ux, uy, -uz);   // Unity → Godot (negate-Z)
            var node = PlacePrefab(go, path, gp, 0f);
            if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); continue; }
            var b = new Basis(UnityEulerToGodot(rx, ry, rz));
            b = new Basis(b.X * sx, b.Y * sy, b.Z * sz);
            world.AddChild(node);
            node.GlobalTransform = new Transform3D(b, gp);
            var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
            instances.Add(ins);
            _newPlacements.Add(path);
            ops.Add(new PlaceOp(this, ins, world));
            placed.Add(ins);
        }
        if (ops.Count == 0) { GD.Print("[group] loaded 0 (none resolved)"); return; }
        Select(placed[0]);
        _selection.Clear();
        foreach (var p in placed) _selection.Add(p);
        GD.Print($"[group] loaded {ops.Count} prefab(s) from {file}");
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("load group", ops));
    }

    // Clear the selection (primary + multi-select). Esc already does this as its final fallback;
    // this is the explicit Edit ▸ Clear Selection entry.
    void ClearSelection()
    {
        if (_selected == null && _selection.Count == 0) return;
        Select(null);
        GD.Print("[select] cleared");
    }

    // Nudge the selected prefab by a world-space delta (arrow keys / PageUp-Down). Each nudge is
    // one undoable TransformOp. Shift multiplies the step by 10.
    void NudgeSelected(Vector3 delta)
    {
        var targets = ActiveSelection();
        if (targets.Count == 0) return;
        var ops = new List<IUndoable>();
        foreach (var ins in targets)
        {
            if (!ins.Node.IsInsideTree()) continue;
            var before = ins.Node.GlobalTransform;
            ins.Node.GlobalPosition += delta;
            ins.Modified = true;
            ops.Add(new TransformOp(this, ins, before, ins.Node.GlobalTransform));
        }
        if (ops.Count == 0) return;
        if (_selected != null) SetPrimaryBox(_selected);
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("move", ops));
    }

    // Apply a numeric delta to the whole selection: world-space Δposition, additional world yaw about
    // each origin, and a uniform scale factor about each origin. One composite undo.
    void ApplyBulkTransform(Vector3 dPos, float dYawDeg, float scale)
    {
        var targets = ActiveSelection();
        if (targets.Count == 0) { GD.Print("[bulk] no selection"); return; }
        bool doRot = !Mathf.IsEqualApprox(dYawDeg, 0f);
        bool doScl = scale > 0f && !Mathf.IsEqualApprox(scale, 1f);
        bool doPos = dPos != Vector3.Zero;
        if (!doRot && !doScl && !doPos) { GD.Print("[bulk] no-op delta"); return; }
        var qy = new Godot.Quaternion(Vector3.Up, Mathf.DegToRad(dYawDeg));
        var rotB = new Basis(qy);
        var ops = new List<IUndoable>();
        foreach (var ins in targets)
        {
            if (ins.Node == null || !ins.Node.IsInsideTree()) continue;
            var b = ins.Node.GlobalTransform;
            var xf = b;
            var nb = b.Basis;
            if (doScl) nb = new Basis(nb.X * scale, nb.Y * scale, nb.Z * scale);
            if (doRot) nb = rotB * nb;
            xf.Basis = nb;
            xf.Origin = b.Origin + dPos;
            ins.Node.GlobalTransform = xf;
            ins.Modified = true;
            ops.Add(new TransformOp(this, ins, b, xf));
        }
        if (ops.Count == 0) return;
        if (_selected != null) SetPrimaryBox(_selected);
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("bulk transform", ops));
        GD.Print($"[bulk] applied to {ops.Count} | dPos=({dPos.X:F1},{dPos.Y:F1},{dPos.Z:F1}) dYaw={dYawDeg:F0} scale={scale:F2}");
    }

    public void ToggleBulkPanel()
    {
        if (_bulkPanel == null) BuildBulkPanel();
        _bulkPanel.Visible = !_bulkPanel.Visible;
        GD.Print($"[bulk] panel={_bulkPanel.Visible}");
    }

    void BuildBulkPanel()
    {
        _bulkPanel = new PanelContainer { Name = "BulkPanel" };
        _bulkPanel.Position = new Vector2(600, 64);
        _bulkPanel.Size = new Vector2(340, 240);
        var box = new VBoxContainer();
        box.AddChild(new Label { Text = "TRANSFORM SELECTION  [Edit ▸ Transform ▸ Transform Selection…]" });
        box.AddChild(new Label { Text = "Δ Position (X / Y / Z)" });
        var hp = new HBoxContainer();
        _bulkDX = new LineEdit { Text = "0", CustomMinimumSize = new Vector2(90, 0) }; hp.AddChild(_bulkDX);
        _bulkDY = new LineEdit { Text = "0", CustomMinimumSize = new Vector2(90, 0) }; hp.AddChild(_bulkDY);
        _bulkDZ = new LineEdit { Text = "0", CustomMinimumSize = new Vector2(90, 0) }; hp.AddChild(_bulkDZ);
        box.AddChild(hp);
        var hr = new HBoxContainer();
        hr.AddChild(new Label { Text = "Δ Yaw °" });
        _bulkYaw = new LineEdit { Text = "0", CustomMinimumSize = new Vector2(90, 0) }; hr.AddChild(_bulkYaw);
        box.AddChild(hr);
        var hs = new HBoxContainer();
        hs.AddChild(new Label { Text = "Scale ×" });
        _bulkScale = new LineEdit { Text = "1", CustomMinimumSize = new Vector2(90, 0) }; hs.AddChild(_bulkScale);
        box.AddChild(hs);
        var hb = new HBoxContainer();
        var apply = new Button { Text = "Apply" };
        apply.Pressed += () =>
        {
            float F(LineEdit e, float d) => float.TryParse(e.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;
            ApplyBulkTransform(new Vector3(F(_bulkDX, 0), F(_bulkDY, 0), -F(_bulkDZ, 0)), -F(_bulkYaw, 0), F(_bulkScale, 1));
        };
        hb.AddChild(apply);
        var close = new Button { Text = "Close" }; close.Pressed += () => _bulkPanel.Visible = false; hb.AddChild(close);
        box.AddChild(hb);
        _bulkPanel.AddChild(box);
        _bulkWin = MakeFloating(_bulkPanel, "Transform Selection", 340, 300);
        _bulkPanel.Visible = false;
    }

    public void ToggleGroupPanel()
    {
        if (_groupPanel == null) BuildGroupPanel();
        _groupPanel.Visible = !_groupPanel.Visible;
        GD.Print($"[group] panel={_groupPanel.Visible}");
    }

    void BuildGroupPanel()
    {
        _groupPanel = new PanelContainer { Name = "GroupPanel" };
        _groupPanel.Position = new Vector2(600, 64);
        _groupPanel.Size = new Vector2(360, 190);
        var box = new VBoxContainer();
        box.AddChild(new Label { Text = "PREFAB GROUPS  [Edit ▸ Group ▸ Prefab Groups…]" });
        box.AddChild(new Label { Text = "Save the current selection to disk (Unity-space), or load a saved group.\nFolder: " + GroupDir });
        var hn = new HBoxContainer();
        hn.AddChild(new Label { Text = "Name" });
        _groupName = new LineEdit { Text = "mygroup", CustomMinimumSize = new Vector2(180, 0) }; hn.AddChild(_groupName);
        box.AddChild(hn);
        var hb = new HBoxContainer();
        var save = new Button { Text = "Save Selection" }; save.Pressed += () => SaveSelectionGroup(_groupName.Text); hb.AddChild(save);
        var load = new Button { Text = "Load" }; load.Pressed += () => LoadGroup(_groupName.Text); hb.AddChild(load);
        var close = new Button { Text = "Close" }; close.Pressed += () => _groupPanel.Visible = false; hb.AddChild(close);
        box.AddChild(hb);
        GroupPanelRow(box);   // CustomPrefabCopies.cs: Group / Ungroup + how groups behave
        _groupPanel.AddChild(box);
        _groupWin = MakeFloating(_groupPanel, "Prefab Groups", 360, 230);
        _groupPanel.Visible = false;
    }




}
