using Godot;
using System.Linq;
using System.Collections.Generic;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Prefab Brush window (batch 11): "Add prefab…" opens a picker (library search) with the entry's settings (weight, scale range,
// yaw range, tilt, align to slope, height offset, spacing) and adds it to the brush list; rows can be edited, switched off or
// removed. Painting stamps the list along the stroke: every Stroke spacing metres, Per stamp prefabs land at random points
// inside the brush radius, each from a weighted random entry. Erase mode (or Shift) removes list prefabs under the brush.
// One undo step per stroke. Replaces the old "Add armed prefab" panel.
public partial class Main
{
    float _brushRadius = 8f;
    int _brushPerStamp = 2;
    bool _brushErase, _brushStrokeErase;
    readonly List<IUndoable> _brushEraseOps = new();
    VBoxContainer _brushRows; Label _brushHint; CheckBox _brushEraseChk; SpinBox _brushRadiusSpin, _brushPerSpin; Label _brushSpacingVal;
    MeshInstance3D _brushRing; ImmediateMesh _brushRingMesh; StandardMaterial3D _brushRingMat;

    // ---------------- painting ----------------
    BrushItem BrushPick()
    {
        float sum = 0f;
        foreach (var it in _brushItems) if (it.Enabled && it.Weight > 0f && !string.IsNullOrEmpty(it.Path)) sum += it.Weight;
        if (sum <= 0f) return null;
        float r = (float)_brushRng.NextDouble() * sum;
        BrushItem last = null;
        foreach (var it in _brushItems)
        {
            if (!it.Enabled || it.Weight <= 0f || string.IsNullOrEmpty(it.Path)) continue;
            last = it;
            if ((r -= it.Weight) < 0f) return it;
        }
        return last;
    }

    bool BrushSpacingFree(BrushItem it, float wx, float wz)
    {
        if (it.Spacing <= 0f) return true;
        float s2 = it.Spacing * it.Spacing;
        foreach (var ins in _brushStroke)
        {
            var p = ins.Node.GlobalPosition;
            if (ins.NewPath == it.Path && (p.X - wx) * (p.X - wx) + (p.Z - wz) * (p.Z - wz) < s2) return false;
        }
        foreach (var p in BrushSpacingIndex(it.Path))
            if ((p.X - wx) * (p.X - wx) + (p.Y - wz) * (p.Y - wz) < s2) return false;
        return true;
    }

    // place15: map prefabs of the brush list (XZ), read once per stroke — the per-stamp scan of every instance cost ~1 ms
    // per prefab tried on a 4000-prefab map. Prefabs of the running stroke are checked from _brushStroke above; dropped at commit.
    Dictionary<string, List<Vector2>> _brushSpaceIdx;
    List<Vector2> BrushSpacingIndex(string path)
    {
        if (_brushSpaceIdx == null)
        {
            var want = new HashSet<string>(_brushItems.Where(i => i.Spacing > 0f && !string.IsNullOrEmpty(i.Path)).Select(i => i.Path), System.StringComparer.OrdinalIgnoreCase);
            _brushSpaceIdx = new Dictionary<string, List<Vector2>>(System.StringComparer.OrdinalIgnoreCase);
            foreach (var w in want) _brushSpaceIdx[w] = new List<Vector2>();
            foreach (var ins in instances)
            {
                if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !_brushSpaceIdx.TryGetValue(InstPath(ins) ?? "", out var l)) continue;
                var p = ins.Node.GlobalPosition; l.Add(new Vector2(p.X, p.Z));
            }
        }
        return _brushSpaceIdx.TryGetValue(path, out var r) ? r : (_brushSpaceIdx[path] = new List<Vector2>());
    }

    // One prefab from a weighted random list entry at exactly (wx,wz): scale in [min,max], yaw in [YawMin,YawMax] (fixed YawMin
    // when random yaw is off), optional tilt, optional slope alignment, height offset. Terrain-snapped. Returns the instance.
    Inst BrushStampOne(float wx, float wz)
    {
        if (!BrushSpawnAllowed(wx, wz)) return null;
        var it = BrushPick();
        if (it == null || !BrushSpacingFree(it, wx, wz)) return null;
        var go = bundles.ResolveGameObject(it.Path);
        if (go == null) return null;
        float py = SampleTerrain(wx, wz) + it.OffsetY;
        var node = PlacePrefabShown(go, it.Path, new Vector3(wx, py, wz), 0f);
        if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); return null; }
        float yaw = it.RotY ? Mathf.Lerp(it.YawMin, it.YawMax, (float)_brushRng.NextDouble()) : it.YawMin;
        float rx = it.RotX ? ((float)_brushRng.NextDouble() * 2f - 1f) * it.Tilt : 0f;
        float rz = it.RotZ ? ((float)_brushRng.NextDouble() * 2f - 1f) * it.Tilt : 0f;
        var basis = Basis.FromEuler(new Vector3(Mathf.DegToRad(rx), Mathf.DegToRad(yaw), Mathf.DegToRad(rz)));
        if (it.Align)
        {
            var n = TerrainNormal(new Vector3(wx, py, wz), 4f);
            basis = new Basis(new Quaternion(Vector3.Up, n)) * basis;
        }
        float s = Mathf.Lerp(it.MinScale, it.MaxScale, (float)_brushRng.NextDouble());
        node.Transform = new GTransform(basis.ScaledLocal(new Vector3(s, s, s)), new Vector3(wx, py, wz));
        world.AddChild(node);
        var ins = new Inst { Node = node, Id = pool.TryGetId(it.Path) ?? 0u, MapIndex = -1, IsNew = true, NewPath = it.Path, Modified = true };
        instances.Add(ins); _newPlacements.Add(it.Path);
        return ins;
    }

    // One stamp at a stroke point: Per stamp prefabs at random points inside the radius (radius < 0.25 m = exactly at the point),
    // or the erase pass in erase mode.
    int BrushStampAt(float cx, float cz)
    {
        if (_brushStrokeErase) return BrushEraseAt(cx, cz);
        int n = 0, count = System.Math.Max(1, _brushPerStamp);
        for (int k = 0; k < count; k++)
        {
            float x = cx, z = cz;
            if (_brushRadius >= 0.25f)
            {
                float a = (float)_brushRng.NextDouble() * Mathf.Tau, r = _brushRadius * Mathf.Sqrt((float)_brushRng.NextDouble());
                x += Mathf.Cos(a) * r; z += Mathf.Sin(a) * r;
            }
            var ins = BrushStampOne(x, z);
            if (ins != null) { _brushStroke.Add(ins); n++; }
        }
        return n;
    }

    int BrushEraseAt(float cx, float cz)
    {
        var paths = new HashSet<string>(_brushItems.Where(i => i.Enabled && !string.IsNullOrEmpty(i.Path)).Select(i => i.Path), System.StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0) return 0;
        float r = Mathf.Max(_brushRadius, 1.5f), r2 = r * r;
        int n = 0;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || SelBlocked(ins)) continue;
            var p = ins.Node.GlobalPosition;
            if ((p.X - cx) * (p.X - cx) + (p.Z - cz) * (p.Z - cz) > r2) continue;
            if (!paths.Contains(InstPath(ins) ?? "")) continue;
            var parent = ins.Node.GetParent() as Node3D;
            if (parent == null) continue;
            ins.Deleted = true; deletedMapIndices.Add(ins.MapIndex);
            parent.RemoveChild(ins.Node);
            if (_selected == ins) Select(null);
            _brushEraseOps.Add(new DeleteOp(this, ins, parent));
            n++;
        }
        return n;
    }

    void BrushStrokeCommit()
    {
        var ops = new List<IUndoable>();
        if (_brushStroke.Count > 0) ops.Add(new ScatterOp(this, new List<Inst>(_brushStroke), world));
        ops.AddRange(_brushEraseOps);
        if (ops.Count == 1) Push(ops[0]);
        else if (ops.Count > 1) Push(new CompositeOp(_brushStrokeErase ? "brush erase" : "brush stroke", ops));
        if (ops.Count > 0) GD.Print($"[brush] stroke {(_brushStrokeErase ? $"erased {_brushEraseOps.Count}" : $"placed {_brushStroke.Count}")} prefab(s) (one undo step)");
        _brushStroke.Clear(); _brushEraseOps.Clear(); _brushHasLast = false; _brushSpaceIdx = null;
    }

    // ---------------- window ----------------
    void BrushAddItem(string path)
    {
        if (string.IsNullOrEmpty(path) || !CbeAllows(path)) return;   // CopyPasteEditor.cs: only spawnable entities in a base
        _brushItems.Add(new BrushItem { Path = path, MinScale = 0.8f, MaxScale = 1.2f, RotY = true });
        _brushEditIx = _brushItems.Count - 1;
        RefreshBrushPanel();
    }

    void RefreshBrushPanel()
    {
        if (_brushRows == null) return;
        foreach (var c in _brushRows.GetChildren()) { _brushRows.RemoveChild(c); c.QueueFree(); }
        float sum = _brushItems.Where(i => i.Enabled).Sum(i => i.Weight);
        for (int k = 0; k < _brushItems.Count; k++)
        {
            int ix = k; var it = _brushItems[k];
            var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 3);
            var on = new CheckBox { ButtonPressed = it.Enabled, FocusMode = Control.FocusModeEnum.None, TooltipText = "Use this prefab when painting" };
            on.Toggled += v => { it.Enabled = v; RefreshBrushPanel(); };
            row.AddChild(on);
            string pct = it.Enabled && sum > 0f ? $"{100f * it.Weight / sum:0}%" : "off";
            var lbl = new Label { Text = $"{System.IO.Path.GetFileNameWithoutExtension(it.Path)}", TooltipText = it.Path, ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Pass };
            row.AddChild(lbl);
            row.AddChild(new Label { Text = pct, CustomMinimumSize = new Vector2(38, 0), TooltipText = "Share of the painted prefabs (weight)" });
            var ed = new Button { Text = "Edit", FocusMode = Control.FocusModeEnum.None }; ed.Pressed += () => OpenBrushEntry(ix);
            var rm = new Button { Text = "✕", FocusMode = Control.FocusModeEnum.None, TooltipText = "Remove from the list" };
            rm.Pressed += () => { _brushItems.RemoveAt(ix); RefreshBrushPanel(); };
            row.AddChild(ed); row.AddChild(rm);
            _brushRows.AddChild(row);
        }
        if (_brushItems.Count == 0) _brushRows.AddChild(new Label { Text = "The list is empty — press Add prefab…", Modulate = new Color(1f, 1f, 1f, 0.6f) });
        if (_brushHint != null)
            _brushHint.Text = _brushItems.Count == 0 ? "Add prefabs to the list, then drag LMB on the map."
                : _brushErase ? "Erase mode: drag LMB to remove list prefabs under the brush."
                : $"{_brushItems.Count(i => i.Enabled)} prefab(s) in use — drag LMB to paint, hold Shift to erase.";
        if (_brushRadiusSpin != null) _brushRadiusSpin.SetValueNoSignal(_brushRadius);
        if (_brushPerSpin != null) _brushPerSpin.SetValueNoSignal(_brushPerStamp);
        if (_brushSpacingSlider != null) _brushSpacingSlider.SetValueNoSignal(_brushSpacing);
        if (_brushSpacingVal != null) _brushSpacingVal.Text = $"{_brushSpacing:0.#} m";
        if (_brushEraseChk != null) _brushEraseChk.SetPressedNoSignal(_brushErase);
    }

    void BuildBrushPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _brushPanel = new PanelContainer { Name = "BrushPanel", Position = new Vector2(960, 64), Size = new Vector2(360, 560), Visible = false };
        _uiLayer.AddChild(_brushPanel);
        var box = new VBoxContainer(); box.AddThemeConstantOverride("separation", 5); _brushPanel.AddChild(box);
        var top = new HBoxContainer();
        var add = new Button { Text = "Add prefab…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "Pick a prefab and its settings, then add it to the list" };
        add.Pressed += () => OpenBrushEntry(-1);
        var clr = new Button { Text = "Clear list", FocusMode = Control.FocusModeEnum.None };
        clr.Pressed += () => { _brushItems.Clear(); RefreshBrushPanel(); };
        top.AddChild(add); top.AddChild(clr); box.AddChild(top);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(0, 150), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _brushRows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(_brushRows); box.AddChild(scroll);
        _brushHint = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = new Color(0.6f, 1f, 0.6f) };
        box.AddChild(_brushHint);
        box.AddChild(new HSeparator());
        var g = new GridContainer { Columns = 2 }; g.AddThemeConstantOverride("h_separation", 8);
        g.AddChild(new Label { Text = "Brush radius (m)" });
        _brushRadiusSpin = new SpinBox { MinValue = 0, MaxValue = 500, Step = 0.5, Value = _brushRadius, TooltipText = "Prefabs land at random points inside this radius (0 = exactly under the cursor)" };
        _brushRadiusSpin.ValueChanged += v => _brushRadius = (float)v; g.AddChild(_brushRadiusSpin);
        g.AddChild(new Label { Text = "Prefabs per stamp" });
        _brushPerSpin = new SpinBox { MinValue = 1, MaxValue = 50, Step = 1, Value = _brushPerStamp, TooltipText = "Density: how many prefabs each stamp tries to place" };
        _brushPerSpin.ValueChanged += v => _brushPerStamp = (int)v; g.AddChild(_brushPerSpin);
        g.AddChild(new Label { Text = "Stroke spacing" });
        var sr = new HBoxContainer();
        var sp = new HSlider { MinValue = 0.5, MaxValue = 60, Step = 0.5, Value = _brushSpacing, CustomMinimumSize = new Vector2(140, 0), TooltipText = "Distance the cursor moves between stamps" };
        _brushSpacingVal = new Label { Text = $"{_brushSpacing:0.#} m", CustomMinimumSize = new Vector2(44, 0) };
        sp.ValueChanged += v => { _brushSpacing = (float)v; _brushSpacingVal.Text = $"{v:0.#} m"; };
        sr.AddChild(sp); sr.AddChild(_brushSpacingVal); g.AddChild(sr);
        box.AddChild(g);
        _brushEraseChk = new CheckBox { Text = "Erase mode (or hold Shift while painting)", ButtonPressed = _brushErase, FocusMode = Control.FocusModeEnum.None };
        _brushEraseChk.Toggled += v => { _brushErase = v; RefreshBrushPanel(); };
        box.AddChild(_brushEraseChk);
        BuildBrushPanelExtras(box, sp);
        RefreshBrushPanel();
        MakeFloating(_brushPanel, "Prefab Brush", 360, 560);
    }

    // ---------------- entry editor / prefab picker ----------------
    PanelContainer _beWin; LineEdit _beSearch; ItemList _beList; Label _bePath; Button _beOk;
    SpinBox _beWeight, _beSMin, _beSMax, _beYMin, _beYMax, _beTilt, _beOff, _beSpace; CheckBox _beRandYaw, _beTiltX, _beTiltZ, _beAlign;
    int _beIx = -1; string _beSel;

    void OpenBrushEntry(int ix)
    {
        if (_beWin == null) BuildBrushEntry();
        _beIx = ix;
        var it = ix >= 0 && ix < _brushItems.Count ? _brushItems[ix] : new BrushItem { MinScale = 0.8f, MaxScale = 1.2f, RotY = true };
        _beSel = ix >= 0 ? it.Path : (_placePath ?? _beSel);
        _beWeight.Value = it.Weight; _beSMin.Value = it.MinScale; _beSMax.Value = it.MaxScale;
        _beRandYaw.ButtonPressed = it.RotY; _beYMin.Value = it.YawMin; _beYMax.Value = it.YawMax;
        _beTiltX.ButtonPressed = it.RotX; _beTiltZ.ButtonPressed = it.RotZ; _beTilt.Value = it.Tilt;
        _beAlign.ButtonPressed = it.Align; _beOff.Value = it.OffsetY; _beSpace.Value = it.Spacing;
        _beOk.Text = ix >= 0 ? "Apply" : "Add to list";
        if (_beSearch.Text.Length == 0 && _beSel != null) _beSearch.Text = System.IO.Path.GetFileNameWithoutExtension(_beSel);
        BrushEntryFilter(_beSearch.Text);
        BrushEntryShowSel();
        _beWin.Visible = true;
        _beWin.MoveToFront();
        _beSearch.GrabFocus();
    }

    void BrushEntryShowSel() { if (_bePath != null) _bePath.Text = _beSel ?? "(pick a prefab from the list)"; if (_beOk != null) _beOk.Disabled = string.IsNullOrEmpty(_beSel); }

    void BrushEntryFilter(string q)
    {
        if (_beList == null) return;
        _beList.Clear();
        q = (q ?? "").Trim().ToLowerInvariant();
        var terms = q.Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
        int n = 0;
        foreach (var p in _allPaths)
        {
            string lp = p.ToLowerInvariant();
            if (terms.Length > 0 && !terms.All(t => lp.Contains(t))) continue;
            _beList.AddItem(System.IO.Path.GetFileNameWithoutExtension(p));
            _beList.SetItemMetadata(_beList.ItemCount - 1, p);
            _beList.SetItemTooltip(_beList.ItemCount - 1, p);
            if (p == _beSel) _beList.Select(_beList.ItemCount - 1);
            if (++n >= 400) break;
        }
    }

    void BuildBrushEntry()
    {
        _beWin = new PanelContainer { Name = "BrushEntry", Position = new Vector2(560, 80), Size = new Vector2(380, 600), Visible = false };
        _uiLayer.AddChild(_beWin);
        var box = new VBoxContainer(); box.AddThemeConstantOverride("separation", 4); _beWin.AddChild(box);
        _beSearch = new LineEdit { PlaceholderText = "search prefabs (e.g. rock quarry)", ClearButtonEnabled = true };
        _beSearch.TextChanged += t => BrushEntryFilter(t);
        box.AddChild(_beSearch);
        _beList = new ItemList { CustomMinimumSize = new Vector2(0, 190), SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _beList.ItemSelected += i => { _beSel = _beList.GetItemMetadata((int)i).AsString(); BrushEntryShowSel(); };
        box.AddChild(_beList);
        _bePath = new Label { ClipText = true, Modulate = new Color(0.6f, 1f, 0.7f) };
        box.AddChild(_bePath);
        var g = new GridContainer { Columns = 4 }; g.AddThemeConstantOverride("h_separation", 6);
        SpinBox Sp(double min, double max, double step, string tip) => new SpinBox { MinValue = min, MaxValue = max, Step = step, TooltipText = tip, CustomMinimumSize = new Vector2(80, 0) };
        g.AddChild(new Label { Text = "Weight" }); _beWeight = Sp(0, 100, 0.1, "Relative chance this prefab is picked"); g.AddChild(_beWeight);
        g.AddChild(new Label { Text = "Spacing m" }); _beSpace = Sp(0, 500, 0.5, "Minimum distance to other copies of this prefab (0 = none)"); g.AddChild(_beSpace);
        g.AddChild(new Label { Text = "Scale min" }); _beSMin = Sp(0.05, 20, 0.05, "Smallest random scale"); g.AddChild(_beSMin);
        g.AddChild(new Label { Text = "max" }); _beSMax = Sp(0.05, 20, 0.05, "Largest random scale"); g.AddChild(_beSMax);
        _beRandYaw = new CheckBox { Text = "Random yaw", FocusMode = Control.FocusModeEnum.None, TooltipText = "Off: every copy uses the 'from' angle" };
        g.AddChild(_beRandYaw); g.AddChild(new Control());
        g.AddChild(new Control()); g.AddChild(new Control());
        g.AddChild(new Label { Text = "Yaw from °" }); _beYMin = Sp(-360, 360, 1, "Yaw range start (degrees)"); g.AddChild(_beYMin);
        g.AddChild(new Label { Text = "to °" }); _beYMax = Sp(-360, 360, 1, "Yaw range end (degrees)"); g.AddChild(_beYMax);
        _beTiltX = new CheckBox { Text = "Tilt X", FocusMode = Control.FocusModeEnum.None }; g.AddChild(_beTiltX);
        _beTiltZ = new CheckBox { Text = "Tilt Z", FocusMode = Control.FocusModeEnum.None }; g.AddChild(_beTiltZ);
        g.AddChild(new Label { Text = "Tilt max °" }); _beTilt = Sp(0, 180, 1, "Random tilt up to this angle on the ticked axes"); g.AddChild(_beTilt);
        g.AddChild(new Label { Text = "Height offset" }); _beOff = Sp(-100, 100, 0.1, "Metres above (or below) the ground"); g.AddChild(_beOff);
        _beAlign = new CheckBox { Text = "Align to slope", FocusMode = Control.FocusModeEnum.None, TooltipText = "Tilt each copy to the ground's slope" };
        g.AddChild(_beAlign); g.AddChild(new Control());
        box.AddChild(g);
        var bar = new HBoxContainer();
        _beOk = new Button { Text = "Add to list", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _beOk.Pressed += BrushEntryCommit;
        var cancel = new Button { Text = "Cancel" }; cancel.Pressed += () => _beWin.Visible = false;
        bar.AddChild(_beOk); bar.AddChild(cancel); box.AddChild(bar);
        MakeFloating(_beWin, "Brush Prefab", 380, 600);
    }

    void BrushEntryCommit()
    {
        if (string.IsNullOrEmpty(_beSel)) return;
        var it = _beIx >= 0 && _beIx < _brushItems.Count ? _brushItems[_beIx] : new BrushItem();
        it.Path = _beSel;
        it.Weight = (float)_beWeight.Value;
        it.MinScale = (float)System.Math.Min(_beSMin.Value, _beSMax.Value); it.MaxScale = (float)System.Math.Max(_beSMin.Value, _beSMax.Value);
        it.RotY = _beRandYaw.ButtonPressed; it.YawMin = (float)_beYMin.Value; it.YawMax = (float)_beYMax.Value;
        it.RotX = _beTiltX.ButtonPressed; it.RotZ = _beTiltZ.ButtonPressed; it.Tilt = (float)_beTilt.Value;
        it.Align = _beAlign.ButtonPressed; it.OffsetY = (float)_beOff.Value; it.Spacing = (float)_beSpace.Value;
        if (_beIx < 0) { it.Enabled = true; _brushItems.Add(it); }
        _beWin.Visible = false;
        RefreshBrushPanel();
        GD.Print($"[brush] {(_beIx < 0 ? "added" : "edited")} {it.Path} w={it.Weight} scale {it.MinScale}-{it.MaxScale} yaw {(it.RotY ? $"{it.YawMin}-{it.YawMax}" : $"{it.YawMin}")} tilt={(it.RotX || it.RotZ ? it.Tilt : 0)} align={it.Align} off={it.OffsetY} spacing={it.Spacing}");
    }

    // ---------------- brush ring ----------------
    void BrushRingTick()
    {
        bool show = _brushMode && !_captured && _cam != null && _heightRaw != null;
        Vector3 hit = default;
        if (show)
        {
            var mp = GetViewport().GetMousePosition();
            show = RayTerrain(_cam.ProjectRayOrigin(mp), _cam.ProjectRayNormal(mp), out hit) && GetViewport().GuiGetHoveredControl() == null;
        }
        if (!show) { if (_brushRing != null) _brushRing.Visible = false; return; }
        if (_brushRing == null)
        {
            _brushRingMesh = new ImmediateMesh();
            _brushRingMat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha };
            _brushRing = new MeshInstance3D { Name = "PrefabBrushRing", Mesh = _brushRingMesh, MaterialOverride = _brushRingMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            AddChild(_brushRing);
        }
        bool erase = _brushErase || Input.IsKeyPressed(Key.Shift);
        float r = erase ? Mathf.Max(_brushRadius, 1.5f) : Mathf.Max(_brushRadius, 0.6f);
        var col = erase ? new Color(1f, 0.35f, 0.3f, 0.9f) : new Color(0.4f, 1f, 0.5f, 0.9f);
        _brushRingMesh.ClearSurfaces();
        _brushRingMesh.SurfaceBegin(Mesh.PrimitiveType.LineStrip);
        _brushRingMesh.SurfaceSetColor(col);
        int segs = 64;
        for (int i = 0; i <= segs; i++)
        {
            float a = i * Mathf.Tau / segs, x = hit.X + Mathf.Cos(a) * r, z = hit.Z + Mathf.Sin(a) * r;
            _brushRingMesh.SurfaceAddVertex(new Vector3(x, SampleTerrain(x, z) + 0.4f, z));
        }
        _brushRingMesh.SurfaceEnd();
        _brushRing.Visible = true;
    }
}
