using Godot;
using AssetStudio;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using RustBuild.MapIO;
using Node = Godot.Node;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Monuments and monument markers for navigation: the list the minimap overlay draws (MinimapMarkers.cs), clickable
// monument labels in the 3D view (View ▸ Overlays ▸ Monument Labels / minimap "Labels"), and monument_marker.prefab as a
// bright blue selectable pin whose name is the PrefabData category — what the game shows on its map for a marker
// (LandmarkInfo.GetFallbackName = the World.SpawnedPrefabs category). The name is edited in the inspector.
public partial class Main
{
    const string MonumentMarkerPath = "assets/bundled/prefabs/modding/volumes_and_triggers/monument_marker.prefab";
    static bool IsMonumentMarker(string p) => p != null && p.EndsWith("/monument_marker.prefab", System.StringComparison.OrdinalIgnoreCase);

    sealed class MonEntry { public Inst Ins; public string PathSeen; public bool Marker; public Godot.Texture2D Icon; public float LabelY; }
    List<MonEntry> _monEntries = new();
    readonly Dictionary<Inst, MonEntry> _monByInst = new();
    readonly Dictionary<string, Godot.Texture2D> _monIcons = new();
    double _monNextScan; int _monSig;
    bool _monLabelsOn; Button _monLabelBtn;
    CanvasLayer _monLabelLayer; Control _monLabelRoot;
    readonly List<Button> _monLabelPool = new();
    bool _monTickHooked;

    bool MonEntryLive(MonEntry e) => InstAlive(e.Ins) && e.Ins.Node.IsInsideTree();

    string MarkerName(Inst ins)
    {
        string c = ins.MapIndex >= 0 && _world != null && ins.MapIndex < _world.prefabs.Count ? _world.prefabs[ins.MapIndex].category : ins.Orig?.category;
        return string.IsNullOrWhiteSpace(c) ? "(unnamed marker)" : c;
    }
    string MonEntryName(Inst ins)
    {
        if (ins == null) return "?";
        string p = InstPath(ins);
        return IsMonumentMarker(p) ? RtStrip(MarkerName(ins)) : (MonumentMapName(p) ?? PrettyPrefabName(p ?? "?"));   // RichTextNames.cs: tags off for plain text
    }

    // ---- per-frame tick (connected to SceneTree.ProcessFrame from the inspector build, no _Process hook) --------------
    void MonumentMapTick()
    {
        if (_cam == null || !IsInstanceValid(this)) return;
        EnsureMinimapOverlay();
        double now = Time.GetTicksMsec() / 1000.0;
        int sig = instances.Count ^ (_undoTop << 16);
        if (now >= _monNextScan || sig != _monSig) { _monSig = sig; _monNextScan = now + 1.0; ScanMonuments(); }
        foreach (var en in _monEntries) if (en.Marker && MonEntryLive(en)) SyncMarkerViz(en.Ins);
        LayoutMonumentLabels();
        MarkerRowTick();
        if (_mmOverlay != null && _minimapPanel != null && _minimapPanel.Visible && MmOverlayChanged()) _mmOverlay.QueueRedraw();   // Vram.cs
    }

    void ScanMonuments()
    {
        var list = new List<MonEntry>(_monEntries.Count);
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            string p = InstPath(ins);
            int kind = IkMonKind(p);   // InstKinds.cs: marker / monument is kept per path, so the node is asked only for those
            if (kind == 0) continue;   // (the entry of a prefab that was swapped for a non-monument is dropped below)
            if (!ins.Node.IsInsideTree()) continue;
            if (_monByInst.TryGetValue(ins, out var en) && p == en.PathSeen) { list.Add(en); continue; }
            bool marker = kind == 1;
            en = new MonEntry { Ins = ins, Marker = marker, PathSeen = p, Icon = marker ? null : MonumentIcon(p), LabelY = marker ? 10f : MonLabelHeight(ins) };
            _monByInst[ins] = en;
            list.Add(en);
        }
        // entries to forget: dead instances, and (as the loop above did before) listed, in-tree instances that are no monument any more
        List<Inst> drop = null;
        foreach (var k in _monByInst.Keys)
            if (!InstAlive(k) || (IkMonKind(InstPath(k)) == 0 && k.Node.IsInsideTree() && instances.Contains(k))) (drop ??= new List<Inst>()).Add(k);
        if (drop != null) foreach (var k in drop) _monByInst.Remove(k);
        _monEntries = list;
    }

    float MonLabelHeight(Inst ins)
    {
        if (!InstanceAabb(ins, out var bb)) return 20f;
        return Mathf.Clamp(bb.End.Y - ins.Node.GlobalPosition.Y, 12f, 60f);
    }

    // In-game map icon: LandmarkInfo.mapIcon (Sprite, often packed in a SpriteAtlas). Null when the monument has none —
    // the game then shows its name instead.
    Godot.Texture2D MonumentIcon(string path)
    {
        if (path == null) return null;
        if (_monIcons.TryGetValue(path, out var t)) return t;
        t = null;
        try
        {
            var go = ResolveDataGo(path);
            var r = go == null ? null : FindMB(go, "MonumentInfo", 0) ?? FindMB(go, "LandmarkInfo", 0);
            if (r != null && FerriteReady && FShimRefImage(r.Value.fields["mapIcon"] as IDictionary, 128) is Image fimg) t = ImageTexture.CreateFromImage(fimg);   // FerriteShim.cs: the icon texture
            else if (r != null && FxRef(r.Value.mb, r.Value.fields["mapIcon"] as IDictionary) is Sprite sp)
            {
                var img = SpriteImage(sp);
                if (img != null) t = ImageTexture.CreateFromImage(img);
            }
        }
        catch (System.Exception e) { GD.Print($"[monmap] icon {path}: {e.Message}"); }
        return _monIcons[path] = t;
    }

    static Image SpriteImage(Sprite sp)
    {
        var texPtr = sp.m_RD?.texture; var rect = sp.m_RD?.textureRect;
        if (sp.m_SpriteAtlas != null && sp.m_SpriteAtlas.TryGet(out var atlas) && atlas.m_RenderDataMap != null && atlas.m_RenderDataMap.TryGetValue(sp.m_RenderDataKey, out var ad))
        { texPtr = ad.texture; rect = ad.textureRect; }
        if (texPtr == null || rect == null || !texPtr.TryGet(out var t2)) return null;
        var full = SmallMip(t2, t2.m_Width);
        if (full == null) return null;
        int x = Mathf.Clamp(Mathf.FloorToInt(rect.x), 0, full.GetWidth() - 1), y = Mathf.Clamp(Mathf.FloorToInt(rect.y), 0, full.GetHeight() - 1);
        int w = Mathf.Clamp(Mathf.CeilToInt(rect.width), 1, full.GetWidth() - x), h = Mathf.Clamp(Mathf.CeilToInt(rect.height), 1, full.GetHeight() - y);
        var img = full.GetRegion(new Rect2I(x, y, w, h));   // decoded rows are Unity's bottom-up order
        img.FlipY();
        return img;
    }

    // ---- 3D monument labels ------------------------------------------------------------------------------------------
    public void SetMonumentLabels(bool on)
    {
        bool changed = _monLabelsOn != on;
        _monLabelsOn = on;
        if (changed) SavePrefs();
        if (_monLabelBtn != null && _monLabelBtn.ButtonPressed != on) _monLabelBtn.SetPressedNoSignal(on);
        if (!on) foreach (var b in _monLabelPool) b.Visible = false;
        GD.Print($"[monmap] labels {(on ? "ON" : "OFF")} ({_monEntries.Count} monuments/markers)");
    }

    Button MonLabelButton(int i)
    {
        while (_monLabelPool.Count <= i)
        {
            var b = new Button { FocusMode = Control.FocusModeEnum.None, Visible = false, MouseDefaultCursorShape = Control.CursorShape.PointingHand };
            foreach (var (st, a) in new[] { ("normal", 0.62f), ("hover", 0.85f), ("pressed", 0.95f) })
                b.AddThemeStyleboxOverride(st, new StyleBoxFlat { BgColor = new Color(0.05f, 0.06f, 0.07f, a), CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4, CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4, ContentMarginLeft = 6, ContentMarginRight = 6, ContentMarginTop = 1, ContentMarginBottom = 1 });
            b.AddThemeFontSizeOverride("font_size", 13);
            b.AddThemeConstantOverride("outline_size", 3);
            b.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.8f));
            int idx = _monLabelPool.Count;
            b.ButtonDown += () => MonLabelPressed(idx);
            b.GuiInput += e =>
            {   // wheel / RMB over a label still drive the camera
                if (e is InputEventMouseButton mb && mb.ButtonIndex != MouseButton.Left)
                {
                    var ev = (InputEventMouseButton)mb.Duplicate();
                    ev.Position = GetViewport().GetMousePosition(); ev.GlobalPosition = ev.Position;
                    b.AcceptEvent();
                    _UnhandledInput(ev);
                }
            };
            _monLabelRoot.AddChild(b);
            _monLabelPool.Add(b); _monLabelOf.Add(null);
        }
        return _monLabelPool[i];
    }

    readonly List<Inst> _monLabelTargets = new(), _monLabelOf = new();   // the monument of each label shown / each button was last made up for
    void MonLabelPressed(int idx)
    {
        if (idx < _monLabelTargets.Count) SelectAndFocus(_monLabelTargets[idx]);
    }

    void LayoutMonumentLabels()
    {
        if (_monLabelLayer == null)
        {
            _monLabelLayer = new CanvasLayer { Name = "MonumentLabels", Layer = 2 };
            AddChild(_monLabelLayer);
            _monLabelRoot = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
            _monLabelRoot.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _monLabelLayer.AddChild(_monLabelRoot);
        }
        bool show = _monLabelsOn && !_playMode && !StartMenuVisible && _cam.Current;
        _monLabelLayer.Visible = show;
        if (!show) return;
        var vs = GetViewport().GetVisibleRect().Size;
        var camPos = _cam.GlobalPosition;
        var cand = new List<(MonEntry en, Vector2 sp, float d)>();
        foreach (var en in _monEntries)
        {
            if (!MonEntryLive(en) || _selection.Contains(en.Ins)) continue;   // a selected monument keeps its gizmo free
            var wp = en.Ins.Node.GlobalPosition + Vector3.Up * en.LabelY;
            if (_cam.IsPositionBehind(wp)) continue;
            float d = camPos.DistanceTo(wp);
            if (d < (en.Marker ? 25f : 60f)) continue;   // close by: the monument itself is in view
            var sp = _cam.UnprojectPosition(wp);
            if (sp.X < -50 || sp.Y < -20 || sp.X > vs.X + 50 || sp.Y > vs.Y + 20) continue;
            cand.Add((en, sp, d));
        }
        cand.Sort((a, b) => a.d.CompareTo(b.d));
        var placed = new List<Rect2>();
        bool bar = _menuBar != null && _menuBar.Visible;
        bool interact = !_captured && !Input.IsMouseButtonPressed(MouseButton.Left) && !Input.IsMouseButtonPressed(MouseButton.Right);
        _monLabelTargets.Clear();
        int n = 0;
        foreach (var (en, sp, d) in cand)
        {
            string dist = d >= 1000f ? $"{d / 1000f:F1} km" : $"{Mathf.RoundToInt(d / 10f) * 10} m";
            string txt = (en.Marker ? "◆ " : "") + MonEntryName(en.Ins) + "  ·  " + dist;
            var b = MonLabelButton(n);
            string rawMk = en.Marker ? MarkerName(en.Ins) : null;
            if (rawMk != null && RtHasMarkup(rawMk)) RtButton(b, "◆ ", rawMk, "  ·  " + dist, 13);   // RichTextNames.cs
            else { RtButton(b, null, null, null, 13); if (b.Text != txt) b.Text = txt; }
            var sz = b.GetCombinedMinimumSize();
            var r = new Rect2(sp.X - sz.X * 0.5f, sp.Y - sz.Y, sz.X, sz.Y);
            bool clash = false;
            if (bar && r.Position.Y < TopBarH) continue;   // not over the menu bar
            foreach (var q in placed) if (q.Grow(2f).Intersects(r)) { clash = true; break; }
            if (clash) continue;   // nearer labels win; far ones that overlap wait until there is room
            placed.Add(r);
            b.Position = r.Position; b.Size = sz;
            float fade = Mathf.Clamp((d - (en.Marker ? 25f : 60f)) / 40f, 0f, 1f);
            b.Modulate = new Color(1, 1, 1, fade);
            if (_monLabelOf[n] != en.Ins)   // (a theme colour set again makes the button work its style out again: only when it changes hands)
            {
                _monLabelOf[n] = en.Ins;
                b.AddThemeColorOverride("font_color", en.Marker ? new Color(0.55f, 0.8f, 1f) : new Color(0.96f, 0.94f, 0.86f));
                b.AddThemeColorOverride("font_hover_color", Colors.White);
                b.TooltipText = $"{MonEntryName(en.Ins)} — click to select and focus";
            }
            b.MouseFilter = interact ? Control.MouseFilterEnum.Stop : Control.MouseFilterEnum.Ignore;
            b.Visible = true;
            _monLabelTargets.Add(en.Ins);
            n++;
        }
        for (int i = n; i < _monLabelPool.Count; i++) _monLabelPool[i].Visible = false;
    }

    // ---- monument_marker visual --------------------------------------------------------------------------------------
    StandardMaterial3D _markerMat;
    void SyncMarkerViz(Inst ins)
    {
        var viz = ins.Node.GetNodeOrNull<Node3D>("MonumentMarkerViz");
        if (viz == null)
        {
            _markerMat ??= new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(0.1f, 0.5f, 1f),
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            };
            viz = new Node3D { Name = "MonumentMarkerViz" };
            viz.AddChild(new MeshInstance3D { Name = "MarkerPole", Mesh = new CylinderMesh { TopRadius = 0.15f, BottomRadius = 0.15f, Height = 7f, RadialSegments = 8, Rings = 1 }, MaterialOverride = _markerMat, Position = new Vector3(0, 3.5f, 0), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            viz.AddChild(new MeshInstance3D { Name = "MarkerHead", Mesh = new SphereMesh { Radius = 1.4f, Height = 3.2f, RadialSegments = 4, Rings = 2 }, MaterialOverride = _markerMat, Position = new Vector3(0, 8f, 0), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            viz.AddChild(new Label3D
            {
                Name = "MarkerName", FontSize = 40, OutlineSize = 10, PixelSize = 0.0005f, FixedSize = true, NoDepthTest = true,
                Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Modulate = new Color(0.6f, 0.85f, 1f), OutlineModulate = new Color(0, 0.05f, 0.15f, 0.9f),
                Position = new Vector3(0, 10.5f, 0), VisibilityRangeEnd = 2500f, RenderPriority = 10,
            });
            ins.Node.AddChild(viz);
        }
        var p = ins.Node.GlobalPosition;
        var want = new Transform3D(Basis.Identity, p);   // upright, unscaled whatever the prefab's scale/rotation
        if (!viz.GlobalTransform.IsEqualApprox(want)) viz.GlobalTransform = want;
        viz.Visible = !_playMode && _gizmosShown;
        var lbl = viz.GetNode<Label3D>("MarkerName");
        bool rich = RtSync3D(lbl, MarkerName(ins));   // RichTextNames.cs: one Label3D per styled run
        bool nameVis = (!_monLabelsOn || _selection.Contains(ins)) && _ovMarkerNames;   // the clickable 2D label replaces it while monument labels are on; TextOverlays.cs
        lbl.Visible = nameVis && !rich;
        if (rich && viz.GetNodeOrNull<Node3D>("MarkerNameRich") is Node3D rn) rn.Visible = nameVis;
    }

    // Placing from the library: a scale-1 root with the marker pin (not a 20 m trigger box), default name "Marker".
    void PlaceMonumentMarker(Transform3D xf, string path)
    {
        var node = new Node3D { Name = "monument_marker" };
        node.Transform = new Transform3D(xf.Basis.Orthonormalized(), xf.Origin);
        world.AddChild(node);
        uint id = pathToId.TryGetValue(path, out var pid) ? pid : (pool.TryGetId(path) ?? 0u);
        var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = path, Modified = true, Orig = new PrefabData { category = "Marker", id = id } };
        instances.Add(ins); _newPlacements.Add(path);
        SyncMarkerViz(ins);
        Push(new PlaceOp(this, ins, world));
        if (_status != null) _status.Text = $"placed monument marker at ({xf.Origin.X:F0},{xf.Origin.Y:F0},{-xf.Origin.Z:F0}) — name it in the inspector";
        GD.Print($"[monmap] placed marker at {xf.Origin}");
    }

    // ---- inspector: marker name (= PrefabData.category) ---------------------------------------------------------------
    HBoxContainer _markerRow; LineEdit _markerEdit; Inst _markerRowFor; string _markerRowName;

    void BuildMarkerRow(VBoxContainer vb)
    {
        _markerRow = new HBoxContainer { Visible = false };
        _markerRow.AddChild(new Label { Text = "Marker name", TooltipText = "Name shown on the in-game map (stored in the prefab's category field)" });
        _markerEdit = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, PlaceholderText = "name on the map" };
        _markerEdit.TextSubmitted += t => SetMarkerName(_selected, t);
        _markerRow.AddChild(_markerEdit);
        var set = new Button { Text = "Set", TooltipText = "Rename the marker (Ctrl+Z to undo)" };
        set.Pressed += () => SetMarkerName(_selected, _markerEdit.Text);
        _markerRow.AddChild(set);
        vb.AddChild(_markerRow);
        foreach (var c in vb.GetChildren()) if (c is ScrollContainer sc) { vb.MoveChild(_markerRow, sc.GetIndex() + 1); break; }   // right under the selection text
        if (!_monTickHooked) { _monTickHooked = true; GetTree().ProcessFrame += MonumentMapTick; }
    }

    void MarkerRowTick()
    {
        if (_markerRow == null) return;
        var ins = InstAlive(_selected) && _selection.Count <= 1 && IsMonumentMarker(InstPath(_selected)) ? _selected : null;
        _markerRow.Visible = ins != null;
        if (ins == null) { _markerRowFor = null; return; }
        string nm = MarkerRawName(ins);
        if ((ins != _markerRowFor || nm != _markerRowName) && !_markerEdit.HasFocus()) _markerEdit.Text = nm;
        _markerRowFor = ins; _markerRowName = nm;
    }

    string MarkerRawName(Inst ins) => (ins.MapIndex >= 0 && _world != null && ins.MapIndex < _world.prefabs.Count ? _world.prefabs[ins.MapIndex].category : ins.Orig?.category) ?? "";

    void WriteMarkerName(Inst ins, string name)
    {
        if (ins.MapIndex >= 0 && _world != null && ins.MapIndex < _world.prefabs.Count) _world.prefabs[ins.MapIndex].category = name;
        if (ins.Orig == null) ins.Orig = new PrefabData { id = ins.Id != 0 ? ins.Id : (pool.TryGetId(InstPath(ins)) ?? 0u) };
        ins.Orig.category = name;
        _mmOverlay?.QueueRedraw();
    }

    void SetMarkerName(Inst ins, string name)
    {
        if (!InstAlive(ins) || !IsMonumentMarker(InstPath(ins))) return;
        name = (name ?? "").Trim();
        string old = MarkerRawName(ins);
        if (name == old || name.Length == 0) { if (_markerEdit != null) _markerEdit.Text = old; return; }
        WriteMarkerName(ins, name);
        Push(new MarkerNameOp(this, ins, old, name));
        _markerEdit?.ReleaseFocus();
        GD.Print($"[monmap] marker '{old}' -> '{name}'");
    }

    sealed class MarkerNameOp : IUndoable
    {
        readonly Main m; readonly Inst ins; readonly string a, b;
        public MarkerNameOp(Main m, Inst ins, string a, string b) { this.m = m; this.ins = ins; this.a = a; this.b = b; }
        public void DoUndo() => m.WriteMarkerName(ins, a);
        public void DoRedo() => m.WriteMarkerName(ins, b);
        public string Label => "rename marker";
    }
}
