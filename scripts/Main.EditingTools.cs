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
    // ---- Wire / stretch tool ----
    // Uses assets/bundled/prefabs/wire_prefab.prefab — a unit-length connector mesh spanning
    // local Z [-0.5,0.5] — and lets you drag its two endpoints; the instance is repositioned to the midpoint,
    // oriented so local +Z faces the end, and Z-scaled to the distance. We port that as a two-click place:
    // click A on terrain, click B → a wire_prefab stretched A→B is placed (undoable via PlaceOp).
    const string WirePrefabPath = "assets/bundled/prefabs/wire_prefab.prefab";
    void ToggleWireMode()
    {
        _wireMode = !_wireMode;
        if (_wireMode)
        {
            _sculptMode = false; _paintMode = false; _scatterMode = false; _fillMode = false;
            if (_brushMode) ToggleBrushMode();
            _wireASet = false;
            _wirePath = WirePrefabPath;
            _wireGo = bundles != null ? bundles.ResolveGameObject(_wirePath) : null;
            if (_wireGo == null) { GD.Print("[wire] wire_prefab NOT resolvable from bundles — tool disabled"); _wireMode = false; return; }
        }
        else { _wireASet = false; ClearWireMarker(); }
        GD.Print($"[wire] mode={_wireMode} resolved={_wireGo != null} (F19 off)");
    }
    void WireClick(Vector2 mouse)
    {
        if (_cam == null || _wireGo == null) return;
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        // on a prefab (pole, roof, wall) the wire ends where you click; on bare ground 2 m up, so it does not hang into the terrain
        bool ghostOnPrefab = _placeOnPrefab;
        bool got = PlaceSurfaceRay(o, d, out var hit), onPrefab = _placeOnPrefab; _placeOnPrefab = ghostOnPrefab;   // PlaceOnPrefabs.cs
        if (!got) { _status.Text = "no terrain under cursor"; return; }
        if (!onPrefab) hit.Y += 2f;
        if (!_wireASet) { _wireA = hit; _wireASet = true; ShowWireMarker(hit); _status.Text = "wire: click END point"; GD.Print($"[wire] A=({hit.X:F1},{hit.Y:F1},{hit.Z:F1})"); }
        else { PlaceWire(_wireA, hit); _wireASet = false; ClearWireMarker(); }
    }
    void PlaceWire(Vector3 a, Vector3 b)
    {
        var dir = b - a; float dist = dir.Length();
        if (dist < 0.1f || _wireGo == null) { GD.Print("[wire] segment too short / no wire prefab"); return; }
        var z = dir / dist;
        var up = Vector3.Up;
        var x = up.Cross(z);
        if (x.LengthSquared() < 1e-4f) x = Vector3.Right;
        x = x.Normalized();
        var y = z.Cross(x).Normalized();
        var basis = new Basis(x, y, z);   // columns = local axes → local +Z faces the segment direction
        var mid = (a + b) * 0.5f;
        var node = PlacePrefab(_wireGo, _wirePath, mid, 0f);
        if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); GD.Print("[wire] wire prefab produced no mesh"); return; }
        node.GlobalTransform = new GTransform(basis, mid);
        node.Scale = new Vector3(1f, 1f, dist);   // stretch local Z to span the segment (base length 1)
        world.AddChild(node);
        var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = _wirePath, Modified = true };
        instances.Add(ins);
        _newPlacements.Add(_wirePath);
        _status.Text = $"wire {dist:F1}m";
        GD.Print($"[wire] PLACED wire {dist:F1}m mid=({mid.X:F1},{mid.Y:F1},{mid.Z:F1}) dir=({z.X:F2},{z.Y:F2},{z.Z:F2}) totalNew={_newPlacements.Count}");
        Push(new PlaceOp(this, ins, world));
    }
    void ShowWireMarker(Vector3 p)
    {
        if (_wireMarker == null)
        {
            _wireMarker = new MeshInstance3D
            {
                Mesh = new SphereMesh { Radius = 0.5f, Height = 1f },
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(1f, 0.85f, 0.2f, 1f), VertexColorUseAsAlbedo = false },
                Name = "WireStart",
            };
            world.AddChild(_wireMarker);
        }
        _wireMarker.Visible = true;
        _wireMarker.GlobalPosition = p;
    }
    void ClearWireMarker() { if (_wireMarker != null) _wireMarker.Visible = false; }


    // ---- MAP STATISTICS (read-only overview panel) ----
    static string PathKindKey(string n)
    {
        if (string.IsNullOrEmpty(n)) return "(none)";
        int k = 0; while (k < n.Length && char.IsLetter(n[k])) k++;
        return k > 0 ? n.Substring(0, k) : n;
    }
    static string PrefabGroupKey(string path)
    {
        if (string.IsNullOrEmpty(path)) return "(unresolved)";
        var s = path.Split('/');
        if (s.Length >= 3) return s[1] + "/" + s[2];
        if (s.Length >= 2) return s[1];
        return path;
    }

    string BuildStatsText()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"MAP: {System.IO.Path.GetFileName(MapFile ?? "")}");
        sb.AppendLine($"Format: v{_mapVersion}");
        if (_heightRaw != null)
        {
            float mn = float.MaxValue, mx = float.MinValue; double sum = 0; int cnt = 0;
            if (_terrH != null) foreach (var v in _terrH) { if (v < mn) mn = v; if (v > mx) mx = v; sum += v; cnt++; }
            sb.AppendLine($"Terrain: {_heightSize}m, height res {_heightRes}, splat res {_splatRes}, chunks {_chunksX}x{_chunksX}");
            if (cnt > 0) sb.AppendLine($"Height: min {mn:F1} / max {mx:F1} / mean {sum / cnt:F1} m");
        }
        int live = 0, newc = 0, fromMap = 0;
        var groups = new Dictionary<string, int>();
        foreach (var ins in instances)
        {
            if (ins.Deleted) continue;
            live++;
            if (ins.IsNew) newc++; else fromMap++;
            string p = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            string g = PrefabGroupKey(p);
            groups[g] = groups.TryGetValue(g, out int c) ? c + 1 : 1;
        }
        sb.AppendLine($"Prefabs: {live} live ({newc} new, {fromMap} from map), {deletedMapIndices.Count} deleted");
        var top = new List<KeyValuePair<string, int>>(groups);
        top.Sort((a, b) => b.Value.CompareTo(a.Value));
        var line = new System.Text.StringBuilder("  top: ");
        for (int i = 0; i < top.Count && i < 6; i++) { if (i > 0) line.Append(", "); line.Append($"{top[i].Key}={top[i].Value}"); }
        sb.AppendLine(line.ToString());
        if (_world != null)
        {
            var pk = new Dictionary<string, int>();
            foreach (var pd in _world.paths) { string k = PathKindKey(pd.name); pk[k] = pk.TryGetValue(k, out int c) ? c + 1 : 1; }
            var pl = new System.Text.StringBuilder($"Paths: {_world.paths.Count}  ");
            var ps = new List<KeyValuePair<string, int>>(pk); ps.Sort((a, b) => b.Value.CompareTo(a.Value));
            foreach (var kv in ps) pl.Append($"{kv.Key}={kv.Value} ");
            sb.AppendLine(pl.ToString());
        }
        sb.AppendLine($"Entities: npc {_npc.Count}, vehicle {_vehicle.Count}, io {_io.Count}, loot {(_loot?.Count ?? 0)}, vending {(_vending?.Count ?? 0)}");
        sb.AppendLine($"Water-cull volumes: {_waterCullVolumes.Count}   Meshes cached: {meshCache.Count}");
        sb.AppendLine($"Undo history: {_undoTop}/{_undoStack.Count}   Time {_timeOfDay:F1}h  Weather {WeatherNames[_weather]}");
        return sb.ToString();
    }

    public void ToggleStatsPanel()
    {
        if (_statsPanel == null) BuildStatsPanel();
        _statsPanel.Visible = !_statsPanel.Visible;
        if (_statsPanel.Visible) RefreshStats();
        GD.Print($"[stats] panel={_statsPanel.Visible}");
    }

    void BuildStatsPanel()
    {
        _statsPanel = new PanelContainer { Name = "StatsPanel" };
        _statsPanel.Position = new Vector2(600, 64);
        _statsPanel.Size = new Vector2(400, 360);
        var box = new VBoxContainer();
        _statsLabel = new RichTextLabel { BbcodeEnabled = false, ScrollActive = true, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        box.AddChild(_statsLabel);
        var h = new HBoxContainer();
        var refresh = new Button { Text = "Refresh" }; refresh.Pressed += RefreshStats; h.AddChild(refresh);
        var close = new Button { Text = "Close" }; close.Pressed += () => _statsPanel.Visible = false; h.AddChild(close);
        box.AddChild(h);
        _statsPanel.AddChild(box);
        _uiLayer.AddChild(_statsPanel);
        _statsPanel.Visible = false;
    }

    void RefreshStats() { if (_statsLabel != null) _statsLabel.Text = BuildStatsText(); }


    // ---- TEXT GENERATOR ----
    // Type a string → a row of military-tunnels-signage glyph prefabs (digit→number{c}.prefab, letter→letter_{c}.prefab,
    // space advances 0.175), laid out left-to-right along -X, each advanced by its own AABB width, grouped + undoable.
    const string SignageNumber = "assets/content/structures/military_tunnels_signage/number{0}.prefab";
    const string SignageLetter = "assets/content/structures/military_tunnels_signage/letter_{0}.prefab";

    public int GenerateText(string text, Vector3 anchor)
    {
        if (string.IsNullOrEmpty(text) || bundles == null) return 0;
        text = text.ToLowerInvariant();
        float cursor = 0f;
        var placed = new List<Inst>();
        var ops = new List<IUndoable>();
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) { cursor += 0.175f; continue; }
            string fmt = char.IsDigit(c) ? SignageNumber : char.IsLetter(c) ? SignageLetter : null;
            if (fmt == null) continue;
            string path = fmt.Replace("{0}", c.ToString());
            var go = bundles.ResolveGameObject(path);
            if (go == null) continue;
            var node = PlacePrefab(go, path, anchor, 0f);
            if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); continue; }
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
            instances.Add(ins);
            if (InstanceAabb(ins, out var aabb))
            {
                float halfW = aabb.Size.X * 0.5f;
                node.GlobalPosition = anchor + Vector3.Left * (cursor + halfW);
                cursor += aabb.Size.X;
            }
            else { node.GlobalPosition = anchor + Vector3.Left * cursor; cursor += 0.5f; }
            placed.Add(ins);
            _newPlacements.Add(path);
            ops.Add(new PlaceOp(this, ins, world));
        }
        if (placed.Count == 0) return 0;
        int gid = ++_groupCounter;                 // select all glyphs → move the label as a unit
        foreach (var p in placed) p.GroupId = gid;
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("text", ops));
        GD.Print($"[text] '{text}' -> {placed.Count} glyph(s) gid={gid} width={cursor:F2}");
        return placed.Count;
    }

    void ToggleTextPanel()
    {
        if (_textPanel == null) BuildTextPanel();
        _textPanel.Visible = !_textPanel.Visible;
        GD.Print($"[text] panel={_textPanel.Visible}");
    }

    void BuildTextPanel() => BuildTextGenPanel();   // TextGen.cs (sign-letter text generator)


    // ---- REPLACE PREFABS ----
    // Replace the selected prefabs (or every instance of the same type) with the armed prefab, optionally
    // offsetting position/rotation/scale. Math (Unity space): newScale = oldScale ⊙ scaleOff;
    // newRot = oldRot * Euler(rotOff); newPos = oldPos + newRot * (posOff ⊙ oldScale). We mirror-convert the
    // offsets (posOff z→-z; rotOff via UnityEulerToGodot) and compose in Godot space with rotation/scale
    // decomposed from the instance basis. Offsets default to (0,0,0)/(0,0,0)/(1,1,1) → exact in-place replace.
    int ReplacePrefabs(List<Inst> targets, string targetPath, Vector3 posOff, Vector3 rotOffDeg, Vector3 scaleOff)
    {
        if (targets == null || targets.Count == 0 || string.IsNullOrEmpty(targetPath) || bundles == null) return 0;
        var targetGo = bundles.ResolveGameObject(targetPath);
        if (targetGo == null) { GD.Print($"[replace] cannot resolve target {targetPath}"); return 0; }
        uint targetId = pathToId.TryGetValue(targetPath, out var pid) ? pid : (pool.TryGetId(targetPath) ?? 0u);
        var entries = new List<ReplaceEntry>();
        foreach (var ins in targets)
        {
            if (ins == null || ins.Deleted || !Godot.GodotObject.IsInstanceValid(ins.Node)) continue;
            string curPath = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            if (curPath == targetPath) continue;   // already the target
            var xf = ins.Node.GlobalTransform; var b = xf.Basis;
            var oldScale = new Vector3(b.X.Length(), b.Y.Length(), b.Z.Length());
            // normalised rotation basis (guard degenerate scale)
            Vector3 Col(Vector3 v, float s) => s > 1e-5f ? v / s : v;
            var rot = new Basis(Col(b.X, oldScale.X), Col(b.Y, oldScale.Y), Col(b.Z, oldScale.Z));
            var dq = UnityEulerToGodot(rotOffDeg.X, rotOffDeg.Y, rotOffDeg.Z);
            var newRot = rot * new Basis(dq);
            var newScale = oldScale * scaleOff;
            var newBasis = new Basis(newRot.X * newScale.X, newRot.Y * newScale.Y, newRot.Z * newScale.Z);
            var posOffG = new Vector3(posOff.X, posOff.Y, -posOff.Z);
            var newPos = xf.Origin + newRot * (posOffG * oldScale);
            var oldNode = ins.Node;
            var newNode = PlacePrefabShown(targetGo, targetPath, newPos, 0f);
            if (newNode == null || CountMeshes(newNode) == 0) { newNode?.QueueFree(); continue; }
            world.AddChild(newNode);
            newNode.GlobalTransform = new GTransform(newBasis, newPos);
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
        ReplaceRefresh(entries);
        GD.Print($"[replace] replaced {entries.Count} prefab(s) → {System.IO.Path.GetFileName(targetPath)}");
        return entries.Count;
    }

    int ReplaceSelected(bool allOfType)
    {
        var live = new List<Inst>();
        foreach (var s in _selection) if (s != null && !s.Deleted) live.Add(s);
        if (live.Count == 0) { Notify("Replace Prefabs: select the prefabs to replace first.", LogWarn); return 0; }
        string targetPath = ReplaceTargetPath();
        if (string.IsNullOrEmpty(targetPath)) { Notify("Replace Prefabs: click Choose Replacement… first.", LogWarn); return 0; }
        var targets = live;
        if (allOfType)
        {
            var paths = new HashSet<string>();
            foreach (var s in live) { var p = s.IsNew ? s.NewPath : pool.TryGet(s.Id); if (!string.IsNullOrEmpty(p)) paths.Add(p); }
            targets = new List<Inst>();
            foreach (var ins in instances) { if (ins.Deleted) continue; var p = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id); if (paths.Contains(p)) targets.Add(ins); }
        }
        var posOff = ParseVec3(_repPos?.Text, Vector3.Zero);
        var rotOff = ParseVec3(_repRot?.Text, Vector3.Zero);
        var sclOff = ParseVec3(_repScl?.Text, Vector3.One);
        int n = ReplacePrefabs(targets, targetPath, posOff, rotOff, sclOff);
        string name = System.IO.Path.GetFileNameWithoutExtension(targetPath);
        if (n > 0)
            Notify($"Replaced {n} prefab(s) with {name}." + (IsTriggerVolume(targetPath) && !_volumesVisible ? " It is a volume without a model: tick View ▸ Show Volumes to see it." : ""));
        else if (targets.TrueForAll(i => (i.IsNew ? i.NewPath : pool.TryGet(i.Id)) == targetPath)) Notify($"Nothing replaced: the prefab is already {name}.", LogWarn);
        else Notify($"Nothing replaced: {name} could not be loaded from the Rust client.", LogWarn);
        return n;
    }

    // After a replace, its undo or redo: water culling follows volumes that came or went, and the selection shows the new prefabs.
    void ReplaceRefresh(List<ReplaceEntry> es)
    {
        bool vol = false, sel = false;
        foreach (var e in es)
        {
            string old = e.oldIsNew ? e.oldNewPath : pool.TryGet(e.oldId);
            vol |= IsTriggerVolume(e.newPath) || IsTriggerVolume(old);
            sel |= e.ins == _selected || _selection.Contains(e.ins);
            if (IsMonumentMarker(e.ins.IsNew ? e.ins.NewPath : pool.TryGet(e.ins.Id))) SyncMarkerViz(e.ins);
        }
        if (vol) { RebuildWaterCullVolumes(); BuildWaterMesh(); }
        if (!sel || _selected == null) return;
        var keep = new List<Inst>(_selection);
        Select(_selected);
        _selection.Clear();
        foreach (var i in keep) _selection.Add(i);
    }

    static Vector3 ParseVec3(string s, Vector3 def)
    {
        if (string.IsNullOrWhiteSpace(s)) return def;
        var parts = s.Split(',');
        float[] v = { def.X, def.Y, def.Z };
        for (int i = 0; i < 3 && i < parts.Length; i++) if (float.TryParse(parts[i].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)) v[i] = f;
        return new Vector3(v[0], v[1], v[2]);
    }

    void ToggleReplacePanel()
    {
        if (_replacePanel == null) BuildReplacePanel();
        _replacePanel.Visible = !_replacePanel.Visible;
        if (_replacePanel.Visible) { SyncReplaceTarget(); _replacePanel.MoveToFront(); }
        GD.Print($"[replace] panel={_replacePanel.Visible}");
    }

    void BuildReplacePanel()
    {
        _replacePanel = new PanelContainer { Name = "ReplacePanel" };
        var vs = GetViewport().GetVisibleRect().Size;
        _replacePanel.Position = new Vector2(600, 64);
        _replacePanel.Size = new Vector2(340, 250);
        var box = new VBoxContainer();
        _replaceTargetLabel = new Label { Text = "Replacement: <none>", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        box.AddChild(_replaceTargetLabel);
        var pick = new Button { Text = "Choose Replacement…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Pick the replacement prefab here instead of arming one in the Prefab Library" };
        pick.Pressed += OpenReplacePicker;
        box.AddChild(pick);
        box.AddChild(new Label { Text = "Replace Selected = only the selected prefabs; Replace All = every instance of the selected types.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) });
        box.AddChild(new Label { Text = "Offsets  pos x,y,z / rot x,y,z° / scale x,y,z" });
        _repPos = new LineEdit { PlaceholderText = "0, 0, 0", Text = "" }; box.AddChild(_repPos);
        _repRot = new LineEdit { PlaceholderText = "0, 0, 0", Text = "" }; box.AddChild(_repRot);
        _repScl = new LineEdit { PlaceholderText = "1, 1, 1", Text = "" }; box.AddChild(_repScl);
        var h = new HBoxContainer();
        var bSel = new Button { Text = "Replace Selected" }; bSel.Pressed += () => ReplaceSelected(false); h.AddChild(bSel);
        var bAll = new Button { Text = "Replace All" }; bAll.Pressed += () => ReplaceSelected(true); h.AddChild(bAll);
        box.AddChild(h);
        _replacePanel.AddChild(box);
        _uiLayer.AddChild(_replacePanel);
        SyncReplaceTarget();
        _replacePanel.Visible = false;
    }


    // ---- DROP TO GROUND / RANDOMIZE (selection transform helpers) ----
    // Drop: rest each selected prefab's bounding-box bottom on the terrain surface under its XZ (fixes floating/buried
    // prefabs). Randomize: spin each selected prefab a random yaw (0-360°) and jitter scale ±10%. Both undoable.
    // Bottom-Y scan accepts FLAT/degenerate meshes (a billboard or planar letter has zero volume but a real bottom Y),
    // unlike InstanceAabb which gates on Aabb.HasVolume().
    bool InstanceBottomY(Inst ins, out float bottom)
    {
        bottom = 0f; bool any = false; float minY = float.MaxValue;
        foreach (var n in ins.Node.FindChildren("*", "MeshInstance3D", true, false))
            if (n is MeshInstance3D mi && !mi.Name.ToString().Contains("Terrain") && !mi.Name.ToString().Contains("Socket") && !IsOverlayMesh(mi))
            {
                if (!mi.Visible) continue;   // hidden state meshes don't touch the ground
                float y0 = WorldAabb(mi).Position.Y;
                if (float.IsFinite(y0)) { if (!any || y0 < minY) minY = y0; any = true; }
            }
        bottom = any ? minY : 0f; return any;
    }

    int DropSelectionToGround()
    {
        var live = new List<Inst>();
        foreach (var s in _selection) if (s != null && !s.Deleted && Godot.GodotObject.IsInstanceValid(s.Node)) live.Add(s);
        if (live.Count == 0) { GD.Print("[drop] nothing selected"); if (_status != null) _status.Text = "Drop to ground: select a prefab first."; return 0; }
        var ops = new List<IUndoable>(); int n = 0; var gdrop = EditGroupTransformsGroupDrop(live);   // EditGroupTransforms.cs: groups drop as one
        foreach (var ins in live)
        {
            var xf = ins.Node.GlobalTransform;
            if (!InstanceBottomY(ins, out float bottom)) continue;
            float terrainH = SampleTerrain(xf.Origin.X, xf.Origin.Z);
            float newOriginY = gdrop.TryGetValue(ins.GroupId, out var gdy) ? xf.Origin.Y + gdy : terrainH + (xf.Origin.Y - bottom);   // keep the model's feet-on-origin offset
            if (Mathf.Abs(newOriginY - xf.Origin.Y) < 0.001f) continue;
            var after = new GTransform(xf.Basis, new Vector3(xf.Origin.X, newOriginY, xf.Origin.Z));
            ins.Node.GlobalTransform = after; ins.Modified = true;
            ops.Add(new TransformOp(this, ins, xf, after)); n++;
        }
        if (ops.Count == 0) return 0;
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("drop to ground", ops));
        if (_selected != null) SelectNoRebuild(_selected);
        GD.Print($"[drop] dropped {n} prefab(s) to terrain");
        return n;
    }

    int RandomizeSelection()
    {
        var live = new List<Inst>();
        foreach (var s in _selection) if (s != null && !s.Deleted && Godot.GodotObject.IsInstanceValid(s.Node)) live.Add(s);
        if (live.Count == 0) { GD.Print("[rand] nothing selected"); return 0; }
        var ops = new List<IUndoable>(); int n = 0;
        foreach (var ins in live)
        {
            var xf = ins.Node.GlobalTransform;
            float dyaw = (float)_selRng.NextDouble() * Mathf.Tau;                       // 0..360° world-Y spin
            float s = 1f + ((float)_selRng.NextDouble() * 2f - 1f) * 0.1f;              // ±10% scale
            var newBasis = (new Basis(Vector3.Up, dyaw) * xf.Basis).Scaled(new Vector3(s, s, s));
            var after = new GTransform(newBasis, xf.Origin);
            ins.Node.GlobalTransform = after; ins.Modified = true;
            ops.Add(new TransformOp(this, ins, xf, after)); n++;
        }
        if (ops.Count == 0) return 0;
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("randomize", ops));
        if (_selected != null) SelectNoRebuild(_selected);
        GD.Print($"[rand] randomized {n} prefab(s)");
        return n;
    }

    // Orient each selected prefab so its up-axis matches the terrain normal at its origin, preserving its
    // compass heading (yaw) and scale — makes props sit flush on slopes (companion to Drop to Ground).
    int AlignSelectionToSurface()
    {
        var live = new List<Inst>();
        foreach (var s in _selection) if (s != null && !s.Deleted && Godot.GodotObject.IsInstanceValid(s.Node)) live.Add(s);
        if (live.Count == 0) { GD.Print("[align] nothing selected"); return 0; }
        var ops = new List<IUndoable>(); int n = 0;
        foreach (var ins in live)
        {
            var xf = ins.Node.GlobalTransform;
            var b = xf.Basis;
            var scl = new Vector3(b.X.Length(), b.Y.Length(), b.Z.Length());
            float yaw = Mathf.Atan2(b.Z.X, b.X.X);
            Vector3 y = TerrainNormal(xf.Origin);
            Vector3 fwd = new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw));
            Vector3 f = fwd - y * fwd.Dot(y);
            if (f.LengthSquared() < 1e-6f) f = new Vector3(1f, 0f, 0f) - y * y.X;
            f = f.Normalized();
            Vector3 x = f.Cross(y).Normalized();
            Vector3 z = x.Cross(y).Normalized();
            var newBasis = new Basis(x, y, z).ScaledLocal(scl);
            var after = new GTransform(newBasis, xf.Origin);
            ins.Node.GlobalTransform = after; ins.Modified = true;
            ops.Add(new TransformOp(this, ins, xf, after)); n++;
        }
        if (ops.Count == 0) return 0;
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("align to surface", ops));
        if (_selected != null) SelectNoRebuild(_selected);
        GD.Print($"[align] aligned {n} prefab(s) to terrain normal");
        return n;
    }

    // Snap each selected prefab's origin X/Z to a world grid (uses the placement grid size, default 4m).
    int SnapSelectionToGrid()
    {
        float g = _gridSnapM > 0f ? _gridSnapM : 4f;
        var live = new List<Inst>();
        foreach (var s in _selection) if (s != null && !s.Deleted && Godot.GodotObject.IsInstanceValid(s.Node)) live.Add(s);
        if (live.Count == 0) { GD.Print("[snap] nothing selected"); return 0; }
        var ops = new List<IUndoable>(); int n = 0;
        foreach (var ins in live)
        {
            var xf = ins.Node.GlobalTransform;
            var np = new Vector3(Mathf.Round(xf.Origin.X / g) * g, xf.Origin.Y, Mathf.Round(xf.Origin.Z / g) * g);
            if ((np - xf.Origin).LengthSquared() < 1e-6f) continue;
            var after = new GTransform(xf.Basis, np);
            ins.Node.GlobalTransform = after; ins.Modified = true;
            ops.Add(new TransformOp(this, ins, xf, after)); n++;
        }
        if (ops.Count == 0) { GD.Print($"[snap] already on {g}m grid"); return 0; }
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("snap to grid", ops));
        if (_selected != null) SelectNoRebuild(_selected);
        GD.Print($"[snap] snapped {n} prefab(s) to {g}m grid");
        return n;
    }

    // ---- ADVANCED ALIGNMENT ----
    // Shared helper: apply a per-instance transform, record an undo op, return the count.
    int ApplyAlign(string label, Func<Inst, GTransform?, GTransform?> compute)
    {
        var live = new List<Inst>();
        foreach (var s in _selection) if (s != null && !s.Deleted && Godot.GodotObject.IsInstanceValid(s.Node)) live.Add(s);
        if (live.Count == 0) { GD.Print($"[align] nothing selected ({label})"); return 0; }
        GTransform? centroid = null;
        if (label.Contains("radial") || label.Contains("grid") || label.Contains("plane"))
        {
            var c = Vector3.Zero; foreach (var i in live) c += i.Node.GlobalPosition; c /= live.Count;
            centroid = new GTransform(Basis.Identity, c);
        }
        var ops = new List<IUndoable>(); int n = 0;
        foreach (var ins in live)
        {
            var xf = ins.Node.GlobalTransform;
            var after = compute(ins, centroid);
            if (after == null) continue;
            // No-op skip: origin + AXIS DIRECTIONS + SCALE all unchanged. The old check compared only
            // axis DIRECTIONS (Basis.X.Dot etc.) → a pure SCALE change (uniform-scale) was wrongly
            // skipped → "nothing changed (uniform scale 2.00)" (round-139 root cause).
            if ((after.Value.Origin - xf.Origin).LengthSquared() < 1e-6f && after.Value.Basis.X.Dot(xf.Basis.X) > 0.9999f && after.Value.Basis.Y.Dot(xf.Basis.Y) > 0.9999f && after.Value.Basis.Z.Dot(xf.Basis.Z) > 0.9999f
                && Mathf.Abs(after.Value.Basis.X.Length() - xf.Basis.X.Length()) < 1e-4f && Mathf.Abs(after.Value.Basis.Y.Length() - xf.Basis.Y.Length()) < 1e-4f && Mathf.Abs(after.Value.Basis.Z.Length() - xf.Basis.Z.Length()) < 1e-4f) continue;
            ins.Node.GlobalTransform = after.Value; ins.Modified = true;
            ops.Add(new TransformOp(this, ins, xf, after.Value)); n++;
        }
        if (ops.Count == 0) { GD.Print($"[align] nothing changed ({label})"); return 0; }
        Push(ops.Count == 1 ? ops[0] : new CompositeOp(label, ops));
        if (_selected != null) SelectNoRebuild(_selected);
        GD.Print($"[align] {label}: {n} prefab(s)");
        return n;
    }

    // Orient every selected prefab's up-axis to the terrain normal at its position (like align-to-surface but keeps yaw free).
    int AlignSelectionToNormal() => ApplyAlign("align to normal", (ins, _) =>
    {
        var xf = ins.Node.GlobalTransform; var b = xf.Basis;
        var scl = new Vector3(b.X.Length(), b.Y.Length(), b.Z.Length());
        Vector3 y = TerrainNormal(xf.Origin);
        Vector3 fwd = new Vector3(b.Z.X, 0f, b.Z.Z); if (fwd.LengthSquared() < 1e-6f) fwd = new Vector3(0f, 0f, 1f);
        Vector3 f = fwd - y * fwd.Dot(y); if (f.LengthSquared() < 1e-6f) f = new Vector3(1f, 0f, 0f) - y * y.X; f = f.Normalized();
        Vector3 x = f.Cross(y).Normalized(), z = x.Cross(y).Normalized();
        return new GTransform(new Basis(x, y, z).ScaledLocal(scl), xf.Origin);
    });

    // Face each selected prefab outward from the selection centroid (radial arrangement).
    int AlignSelectionRadial() => ApplyAlign("align radial", (ins, cen) =>
    {
        var xf = ins.Node.GlobalTransform; var b = xf.Basis;
        var scl = new Vector3(b.X.Length(), b.Y.Length(), b.Z.Length());
        Vector3 dir = xf.Origin - cen.Value.Origin; dir.Y = 0f;
        if (dir.LengthSquared() < 1e-4f) return null;
        dir = dir.Normalized();
        float yaw = Mathf.Atan2(dir.X, dir.Z);   // +Z forward: the prefab's +Z axis points radially outward from the centroid
        var nb = Basis.FromEuler(new Vector3(0f, yaw, 0f)).ScaledLocal(scl);
        return new GTransform(nb, xf.Origin);
    });

    // Face each selected prefab toward the camera's horizontal view direction.
    int AlignSelectionToCamera() => ApplyAlign("align to camera", (ins, _) =>
    {
        var xf = ins.Node.GlobalTransform; var b = xf.Basis;
        var scl = new Vector3(b.X.Length(), b.Y.Length(), b.Z.Length());
        Vector3 fwd = -_cam.GlobalTransform.Basis.Z; fwd.Y = 0f;
        if (fwd.LengthSquared() < 1e-6f) return null;
        float yaw = Mathf.Atan2(fwd.X, fwd.Z);
        return new GTransform(Basis.FromEuler(new Vector3(0f, yaw, 0f)).ScaledLocal(scl), xf.Origin);
    });

    // Set every selected prefab to the same uniform scale (keeps each one's own proportions).
    int AlignSelectionUniformScale(float target) => ApplyAlign($"uniform scale {target:F2}", (ins, _) =>
    {
        var xf = ins.Node.GlobalTransform; var b = xf.Basis;
        float cur = b.X.Length(); if (cur < 1e-5f) return null;
        float f = target / cur;
        return new GTransform(new Basis(b.X * f, b.Y * f, b.Z * f), xf.Origin);
    });

    // Align all selected origins to a common X (vertical plane) or Z (horizontal plane).
    int AlignSelectionPlane(bool alongX) => ApplyAlign(alongX ? "align plane X" : "align plane Z", (ins, cen) =>
    {
        var xf = ins.Node.GlobalTransform;
        Vector3 o = cen.Value.Origin;
        var np = alongX ? new Vector3(o.X, xf.Origin.Y, xf.Origin.Z) : new Vector3(xf.Origin.X, xf.Origin.Y, o.Z);
        return new GTransform(xf.Basis, np);
    });

    // Distribute selected origins evenly along a grid (rows/cols from the count) centred on the selection centroid.
    int AlignSelectionGrid(float spacing) => ApplyAlign($"align grid {spacing:F1}m", (ins, cen) =>
    {
        var live = new List<Inst>();
        foreach (var s in _selection) if (s != null && !s.Deleted && Godot.GodotObject.IsInstanceValid(s.Node)) live.Add(s);
        int idx = live.IndexOf(ins); if (idx < 0) return null;
        int cols = Mathf.Max(1, Mathf.CeilToInt(Mathf.Sqrt(live.Count)));
        int row = idx / cols, col = idx % cols;
        float cx = cen.Value.Origin.X, cz = cen.Value.Origin.Z;
        float rows = Mathf.CeilToInt(live.Count / (float)cols);
        float ox = cx + (col - (cols - 1) * 0.5f) * spacing;
        float oz = cz + (row - (rows - 1) * 0.5f) * spacing;
        return new GTransform(ins.Node.GlobalTransform.Basis, new Vector3(ox, ins.Node.GlobalPosition.Y, oz));
    });






    // ---- placement ghost (translucent prefab preview following the cursor) ----
    void BuildGhost()
    {
        ClearGhost();
        if (_placeGo == null) return;
        if (_ghostMat == null)
            _ghostMat = new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                AlbedoColor = new Color(0.3f, 0.9f, 0.4f, 0.45f),
                EmissionEnabled = true,
                Emission = new Color(0.1f, 0.4f, 0.15f),
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            };
        var node = PlacePrefab(_placeGo, _placePath, Vector3.Zero, 0f);
        if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); return; }
        void Override(Node n) { if (n is MeshInstance3D mi) mi.MaterialOverride = _ghostMat; foreach (var c in n.GetChildren()) Override(c); }
        Override(node);
        node.Name = "PlaceGhost";
        node.Visible = false;
        AddChild(node);
        _ghostNode = node;
    }

    void ClearGhost() { if (_ghostNode != null) { _ghostNode.QueueFree(); _ghostNode = null; } }

    void UpdateGhost()
    {
        if (_ghostNode == null) return;
        if (_customMode || _placePath == null || _cam == null) { _ghostNode.Visible = false; return; }   // one placement ghost at a time
        var mp = GetViewport().GetMousePosition();
        var o = _cam.ProjectRayOrigin(mp); var d = _cam.ProjectRayNormal(mp);
        if (!PlaceSurfaceRay(o, d, out var hit)) { _ghostNode.Visible = false; return; }   // PlaceOnPrefabs.cs: same surface the click will use
        var xf = new GTransform(Basis.FromEuler(Vector3.Up * (_yaw + Mathf.DegToRad(_placeYawOffset))), hit);
        ApplyPlacementSnap(ref xf, hit);   // ghost previews the same grid/rotation/normal snap the placement will use
        _ghostNode.GlobalTransform = xf;
        _ghostNode.Visible = true;
    }

    void RotatePlaceGhost(float deg)
    {
        if (_placePath == null) return;
        _placeYawOffset = Mathf.PosMod(_placeYawOffset + deg, 360f);
        if (_status != null) _status.Text = $"Placement rotation {_placeYawOffset:F0}° — R / Shift+R";
        UpdateGhost();
        GD.Print($"[place] ghost rotation {_placeYawOffset:F0}°");
    }

    string _pf2HudText;   // _Process: the HUD text assigned last
    bool _pf2CoordOk; Vector2 _pf2CoordMp; GTransform _pf2CoordXf; int _pf2CoordUndo, _pf2CoordUndoN; Inst _pf2CoordSel; string _pf2CoordTool; ulong _pf2CoordMs;   // UpdateCoord: its inputs at the last full run
    // Top-center readout of the world position under the cursor ("N (x, y, z)").
    void UpdateCoord()
    {
        if (_coordLabel == null) return;
        if (_cam == null) { _pf2CoordOk = false; SetPointerReadout("", ""); return; }
        var mp = _dbgMouse ?? GetViewport().GetMousePosition();
        // pointer, camera, undo state, tool and selection as in the last call, no mouse button held (a brush stroke changes
        // the terrain under a still pointer): the read-out is the same; it is worked out again 4 times a second anyway
        var pf2Xf = _cam.GlobalTransform; string pf2Tool = ActiveToolName(); ulong pf2Now = Time.GetTicksMsec();
        if (_pf2CoordOk && _gridLabel != null && mp == _pf2CoordMp && pf2Xf == _pf2CoordXf && _undoTop == _pf2CoordUndo && _undoStack.Count == _pf2CoordUndoN
            && ReferenceEquals(_selected, _pf2CoordSel) && pf2Tool == _pf2CoordTool && pf2Now - _pf2CoordMs < 250 && Input.GetMouseButtonMask() == 0) return;
        _pf2CoordOk = true; _pf2CoordMp = mp; _pf2CoordXf = pf2Xf; _pf2CoordUndo = _undoTop; _pf2CoordUndoN = _undoStack.Count;
        _pf2CoordSel = _selected; _pf2CoordTool = pf2Tool; _pf2CoordMs = pf2Now;
        var o = _cam.ProjectRayOrigin(mp); var d = _cam.ProjectRayNormal(mp);
        if (RayTerrain(o, d, out var hit))
            SetPointerReadout($"{pf2Tool}  ({NoNegZero(hit.X)}, {NoNegZero(hit.Y)}, {NoNegZero(-hit.Z)})", GridCell(hit.X, hit.Z));
        else if (_selected != null && _selected.Node != null && _selected.Node.IsInsideTree())
        {
            var p = _selected.Node.GlobalPosition;
            SetPointerReadout($"Selected  ({NoNegZero(p.X)}, {NoNegZero(p.Y)}, {NoNegZero(-p.Z)})", GridCell(p.X, p.Z));
        }
        else SetPointerReadout("", GridCell(_cam.GlobalPosition.X, _cam.GlobalPosition.Z));
    }

    // ---- Minimap (navigation overview + camera marker + click-to-jump) ----
    // Hypsometric tint of the heightmap: water (depth-shaded blue) below y=0, then a green→tan→brown→snow
    // ramp by elevation. Independent of the splat bake so it always reads as a nav map even mid-edit.
    static Color MinimapColor(float y)
    {
        if (y < 0f)
        {
            float d = Mathf.Clamp(-y / 60f, 0f, 1f);
            return new Color(
                Mathf.Lerp(0.30f, 0.05f, d),
                Mathf.Lerp(0.55f, 0.16f, d),
                Mathf.Lerp(0.75f, 0.36f, d));
        }
        float t = Mathf.Clamp(y / 140f, 0f, 1f);
        // piecewise: 0 low-green → .35 tan → .65 brown → 1 snow
        Color a, b; float f;
        if (t < 0.35f) { a = new Color(0.20f, 0.42f, 0.20f); b = new Color(0.46f, 0.46f, 0.30f); f = t / 0.35f; }
        else if (t < 0.65f) { a = new Color(0.46f, 0.46f, 0.30f); b = new Color(0.55f, 0.47f, 0.39f); f = (t - 0.35f) / 0.30f; }
        else { a = new Color(0.55f, 0.47f, 0.39f); b = new Color(0.92f, 0.93f, 0.95f); f = (t - 0.65f) / 0.35f; }
        return new Color(Mathf.Lerp(a.R, b.R, f), Mathf.Lerp(a.G, b.G, f), Mathf.Lerp(a.B, b.B, f));
    }



    // Diagnostic: park the fly camera straight above the map centre looking straight down, so a
    // screenshot shows the whole island top-down for orientation comparison against reference images.
    public void DebugTopDown()
    {
        if (_cam == null) { GD.Print("[topdown] no cam"); return; }
        _captured = false;
        _yaw = 0f; _pitch = -1.5f;
        _cam.GlobalPosition = new Vector3(0, _heightSize * 0.9f, 0);
        GD.Print($"[topdown] cam={_cam.GlobalPosition} pitch={_pitch} yaw={_yaw} size={_heightSize}");
    }

    // Diagnostic: render a top-down PNG straight from the data (no 3D renderer) using the SAME mapping
    // the on-screen minimap uses, with monument dots overlaid, so orientation + terrain/monument alignment
    // can be compared against reference images. Terrain = elevation ramp; yellow = a
    // prefab's node position; red tick = Unity +X edge; blue tick = Unity +Z edge.
    public int OmapFlip = 0; // diagnostic: 0=none, 1=rotate prefab dots 180°, 2=rotate terrain 180°
    public string OmapHighlight = null; // diagnostic: when set, only prefabs whose path contains this (ci) are drawn bright; others dimmed




    void BuildMinimap()
    {
        if (_heightRaw == null || _heightSize <= 0) return;
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        int mm = MinimapSize;
        var img = Image.CreateEmpty(mm, mm, false, Image.Format.Rgba8);
        _minimapImg = img;
        float half = _heightSize * 0.5f;
        for (int py = 0; py < mm; py++)
        {
            float wz = -half + (py + 0.5f) / mm * _heightSize;
            for (int px = 0; px < mm; px++)
            {
                float wx = -half + (px + 0.5f) / mm * _heightSize;
                img.SetPixel(px, py, MinimapColorAt(wx, wz));
            }
        }
        _minimapTex = ImageTexture.CreateFromImage(img);

        if (_minimapPanel == null)
        {
            _minimapPanel = new PanelContainer { Name = "MinimapPanel" };
            _uiLayer.AddChild(_minimapPanel);
            var vb = new VBoxContainer();
            vb.AddThemeConstantOverride("separation", 2);
            _minimapPanel.AddChild(vb);
            var title = new Label { Text = "MAP  (click to jump)" };
            title.AddThemeFontSizeOverride("font_size", 11);
            vb.AddChild(title);
            _minimapRect = new TextureRect
            {
                Name = "Minimap",
                CustomMinimumSize = new Vector2(mm, mm),
                StretchMode = TextureRect.StretchModeEnum.Scale,
                MouseFilter = Control.MouseFilterEnum.Stop,
                TextureFilter = CanvasItem.TextureFilterEnum.Linear,
            };
            _minimapRect.GuiInput += (InputEvent @e) =>
            {
                if (_captured) return;
                if (@e is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
                    MinimapJump(mb.Position.X, mb.Position.Y);
            };
            vb.AddChild(_minimapRect);
            // Camera marker: a north-pointing arrow (triangle) drawn on top of the texture; rotated to heading.
            _minimapMarker = new Polygon2D
            {
                Name = "MinimapMarker",
                Color = new Color(0.2f, 1f, 0.4f, 0.95f),
                Polygon = new Vector2[] { new Vector2(0, -7), new Vector2(5, 6), new Vector2(-5, 6) },
            };
            _minimapRect.AddChild(_minimapMarker);
        }
        _minimapRect.Texture = _minimapTex;
        var vs = GetViewport().GetVisibleRect().Size;
        _minimapPanel.Position = new Vector2(vs.X - mm - 20, vs.Y - mm - 44);
        MinimapAfterBuild();   // MinimapMove.cs: floating window, keeps its place
        GD.Print($"[minimap] built {_heightSize}m → {mm}px");
    }

    // Repaint the minimap over a world-space rect (used after sculpt/heightmap edits so the minimap
    // stays live instead of stale until the next full reload). Same SampleTerrain source as BuildMinimap.
    void UpdateMinimapWorldRect(float wx0, float wx1, float wz0, float wz1)
    {
        if (_minimapImg == null || _minimapTex == null || _heightSize <= 0) return;
        int mm = MinimapSize; float half = _heightSize * 0.5f;
        int px0 = (int)System.Math.Floor((System.Math.Min(wx0, wx1) + half) / _heightSize * mm) - 1;
        int px1 = (int)System.Math.Ceiling((System.Math.Max(wx0, wx1) + half) / _heightSize * mm) + 1;
        int py0 = (int)System.Math.Floor((System.Math.Min(wz0, wz1) + half) / _heightSize * mm) - 1;
        int py1 = (int)System.Math.Ceiling((System.Math.Max(wz0, wz1) + half) / _heightSize * mm) + 1;
        px0 = System.Math.Max(0, px0); py0 = System.Math.Max(0, py0);
        px1 = System.Math.Min(mm - 1, px1); py1 = System.Math.Min(mm - 1, py1);
        for (int py = py0; py <= py1; py++)
        {
            float wz = -half + (py + 0.5f) / mm * _heightSize;
            for (int px = px0; px <= px1; px++)
            {
                float wx = -half + (px + 0.5f) / mm * _heightSize;
                _minimapImg.SetPixel(px, py, MinimapColorAt(wx, wz));
            }
        }
        _minimapTex.Update(_minimapImg);
    }

    // Minimap refresh over the world rect spanned by a chunk-bounds rect (imin/imax = Z chunks, jmin/jmax = X chunks).
    void UpdateMinimapChunks(int imin, int imax, int jmin, int jmax)
    {
        if (_minimapImg == null || _heightSize <= 0) return;
        float mpsH = _heightSize / (float)(_heightRes - 1), h0 = _heightSize * 0.5f; int sc = Step * Chunk;
        UpdateMinimapWorldRect(-h0 + jmin * sc * mpsH, -h0 + (jmax + 1) * sc * mpsH, -h0 + imin * sc * mpsH, -h0 + (imax + 1) * sc * mpsH);
    }


    void UpdateMinimap()
    {
        if (_minimapMarker == null || _cam == null || _heightSize <= 0) return;
        float half = _heightSize * 0.5f;
        float mx = (_cam.GlobalPosition.X + half) / _heightSize * MinimapSize;
        float my = (_cam.GlobalPosition.Z + half) / _heightSize * MinimapSize;
        _minimapMarker.Position = new Vector2(mx, my);
        // Marker (default points up = north) rotated so it follows the view heading. World forward XZ =
        // (-sin yaw, -cos yaw); on the minimap +X=east +Z=south, so the arrow angle = -yaw.
        _minimapMarker.Rotation = -_yaw;
        bool inside = mx >= 0 && mx <= MinimapSize && my >= 0 && my <= MinimapSize;
        _minimapMarker.Visible = inside;
    }

    // Jump the fly camera to a minimap pixel (local coords within the Minimap TextureRect).
    public void MinimapJump(float mx, float my)
    {
        if (_heightSize <= 0 || _cam == null) return;
        float half = _heightSize * 0.5f;
        float wx = mx / MinimapSize * _heightSize - half;
        float wz = my / MinimapSize * _heightSize - half;
        float wy = SampleTerrain(wx, wz) + 60f;
        _cam.GlobalPosition = new Vector3(wx, wy, wz);
        GD.Print($"[minimap] jump to ({wx:F1}, {wy:F1}, {wz:F1})");
    }


    // ---- Heightmap PNG export / import (terrain sculpt round-trip with external tools) ----
    // Godot 4.7's PNG codec here downconverts 16-bit to 8-bit on save/load (verified: R16 export
    // reloads as L8, halving values), so we pack the 16-bit height LOSSLESSLY into an RGB24 PNG:
    // R = high byte, G = low byte, B = 0. Import reconstructs u = R*256+G (exact for our maps);
    // a plain grayscale PNG (R==G==B, e.g. an external 8-bit heightmap) is read as luminance/255*32766.
    public void ExportHeightmapPng(string path)
    {
        if (_heightRaw == null || _heightRes < 2) { GD.Print("[heightmap] no terrain to export"); return; }
        int res = _heightRes;
        var px = new byte[res * res * 3];
        for (int k = 0; k < res * res; k++)
        {
            ushort u = (ushort)System.Math.Clamp(_heightRaw[k], 0, 65535);
            px[k * 3] = (byte)(u >> 8);
            px[k * 3 + 1] = (byte)(u & 0xff);
            px[k * 3 + 2] = 0;
        }
        var img = Image.CreateFromData(res, res, false, Image.Format.Rgb8, px);
        if (img == null) { GD.Print("[heightmap] CreateFromData failed"); return; }
        Error err = img.SavePng(path);
        GD.Print($"[heightmap] exported res={res} (packed RGB24) → {path} (err={err})");
    }

    public void ImportHeightmapPng(string path)
    {
        if (_heightRaw == null || _heightRes < 2) { GD.Print("[heightmap] no terrain to import into"); return; }
        // HeightmapPng.cs: 16-bit PNGs, de-quantized 8-bit, packed RGB24 exact; Catmull-Rom resize (bilinear drew a crease grid)
        var src = HmLoadSource(path, out int w, out int h, out string kind);
        if (src == null) { GD.Print($"[heightmap] failed to load {path}"); return; }
        bool gray = kind != "packed 16-bit";
        int res = _heightRes;
        var olds = (short[])_heightRaw.Clone();
        var g = HmResample(src, w, h, res, false);
        for (int i = 0; i < g.Length; i++) _heightRaw[i] = (short)System.Math.Clamp(System.Math.Round(g[i] / 255f * 32766f), 0, 32766);
        RecomputeDecimated();
        RebuildHeightRegion(0, _chunksX - 1, 0, _chunksX - 1);
        BuildMinimap();
        Push(new HeightmapOp(this, olds, (short[])_heightRaw.Clone()));
        GD.Print($"[heightmap] imported {w}x{h} ({(gray ? "grayscale" : "packed RGB24")}) → res={res}");
    }

    static float SampleFloatBilinear(float[] src, int w, int h, float x, float y)
    {
        int x0 = (int)System.Math.Floor(x), y0 = (int)System.Math.Floor(y);
        float fx = x - x0, fy = y - y0;
        float v00 = SAt(src, w, h, x0, y0), v10 = SAt(src, w, h, x0 + 1, y0);
        float v01 = SAt(src, w, h, x0, y0 + 1), v11 = SAt(src, w, h, x0 + 1, y0 + 1);
        return Mathf.Lerp(Mathf.Lerp(v00, v10, fx), Mathf.Lerp(v01, v11, fx), fy);
    }
    static float SAt(float[] src, int w, int h, int x, int y)
    {
        x = System.Math.Clamp(x, 0, w - 1); y = System.Math.Clamp(y, 0, h - 1);
        return src[y * w + x];
    }

    // ---- Terrain LAYER PNG export/import (splat 8ch + biome Nch + alpha 1ch) ------------------
    // Interoperable with external image editors; byte-exact 8-bit round-trip via raw R8 data
    // (CreateFromData/GetData, no float round-trip). Topology is an int32 bitmask → NOT PNG-safe;
    // use the .redata Terrain Data IO for that. Files land in <workspace>\terrain_export\<mapname>\.
    string TerrainExportDir()
    {
        string baseName = string.IsNullOrEmpty(MapFile) ? "map" : System.IO.Path.GetFileNameWithoutExtension(MapFile);
        foreach (var ch in System.IO.Path.GetInvalidFileNameChars()) baseName = baseName.Replace(ch.ToString(), "");
        // Exported build: write next to the exe.
        string root = OS.HasFeature("editor") ? WP("terrain_export") : System.IO.Path.Combine(ExeDir, "terrain_export");
        return System.IO.Path.Combine(root, baseName);
    }
    static bool WriteGrayPng(string path, byte[] src, int offset, int res)
    {
        var plane = new byte[res * res];
        System.Array.Copy(src, offset, plane, 0, res * res);
        var img = Image.CreateFromData(res, res, false, Image.Format.L8, plane);   // grey, not red
        return img != null && img.SavePng(path) == Error.Ok;
    }
    static bool ReadGrayPng(string path, byte[] dst, int offset, int res)
    {
        if (!System.IO.File.Exists(path)) return false;
        var img = Image.LoadFromFile(path);
        if (img == null) return false;
        if (img.GetWidth() != res || img.GetHeight() != res) { GD.Print($"[texpng] {System.IO.Path.GetFileName(path)} is {img.GetWidth()}x{img.GetHeight()}, expected {res}x{res} — skipped"); return false; }
        img.Convert(Image.Format.R8);
        byte[] data = img.GetData();
        if (data == null || data.Length < res * res) return false;
        System.Array.Copy(data, 0, dst, offset, res * res);
        return true;
    }
    public void ExportTerrainLayersPng()
    {
        if (_splat == null && _alphaMap?.data == null && _biomeMap?.data == null) { GD.Print("[texpng] no terrain layers"); if (_status != null) _status.Text = "Terrain layers: this map has no splat / biome / alpha layers."; return; }
        string dir = TerrainExportDir();
        System.IO.Directory.CreateDirectory(dir);
        var pngs = new List<(string, byte[], int, int)>();   // written in parallel (PerfGen.cs)
        if (_splat != null && _splatRes >= 2)
            for (int j = 0; j < 8; j++) pngs.Add((System.IO.Path.Combine(dir, $"splat_{j}.png"), _splat, j * _splatRes * _splatRes, _splatRes));
        if (_biomeMap?.data != null && _biomeRes >= 2)
            for (int j = 0; j < _biomeChannels; j++) pngs.Add((System.IO.Path.Combine(dir, $"biome_{j}.png"), _biomeMap.data, j * _biomeRes * _biomeRes, _biomeRes));
        if (_alphaMap?.data != null && _alphaRes >= 2)
            pngs.Add((System.IO.Path.Combine(dir, "alpha_0.png"), _alphaMap.data, 0, _alphaRes));
        int n = GrayPngsParallel(pngs, true);
        var man = $"splatRes={_splatRes}\nbiomeRes={_biomeRes}\nalphaRes={_alphaRes}\nbiomeChannels={_biomeChannels}\n";
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "manifest.txt"), man);
        GD.Print($"[texpng] exported {n} layer PNGs → {dir}");
        if (_status != null) _status.Text = $"Exported {n} terrain layer PNGs to {dir}";
    }
    public void ImportTerrainLayersPng()
    {
        string dir = TerrainExportDir();
        string manPath = System.IO.Path.Combine(dir, "manifest.txt");
        if (!System.IO.File.Exists(manPath)) { GD.Print($"[texpng] no manifest at {dir} (export first)"); if (_status != null) _status.Text = $"Terrain layers: nothing to import in {dir} (File ▸ Export ▸ Terrain Layers first, then edit the PNGs)."; return; }
        int mSplatRes = 0, mBiomeRes = 0, mAlphaRes = 0, mBiomeCh = 0;
        foreach (var line in System.IO.File.ReadAllLines(manPath))
        {
            var kv = line.Split('=', 2);
            if (kv.Length != 2) continue;
            int.TryParse(kv[1].Trim(), out var v);
            switch (kv[0].Trim()) { case "splatRes": mSplatRes = v; break; case "biomeRes": mBiomeRes = v; break; case "alphaRes": mAlphaRes = v; break; case "biomeChannels": mBiomeCh = v; break; }
        }
        var layers = new List<(byte[] arr, byte[] olds, byte[] news)>();
        int n = 0;
        if (_splat != null && _splatRes >= 2 && mSplatRes == _splatRes)
        {
            var olds = (byte[])_splat.Clone();
            bool any = GrayPngsParallel(Enumerable.Range(0, 8).Select(j => (System.IO.Path.Combine(dir, $"splat_{j}.png"), _splat, j * _splatRes * _splatRes, _splatRes)).ToList(), false) > 0;
            if (any) { layers.Add((_splat, olds, (byte[])_splat.Clone())); n++; }
        }
        if (_biomeMap?.data != null && _biomeRes >= 2 && mBiomeRes == _biomeRes)
        {
            var olds = (byte[])_biomeMap.data.Clone();
            bool any = GrayPngsParallel(Enumerable.Range(0, _biomeChannels).Select(j => (System.IO.Path.Combine(dir, $"biome_{j}.png"), _biomeMap.data, j * _biomeRes * _biomeRes, _biomeRes)).ToList(), false) > 0;
            if (any) { layers.Add((_biomeMap.data, olds, (byte[])_biomeMap.data.Clone())); n++; }
        }
        if (_alphaMap?.data != null && _alphaRes >= 2 && mAlphaRes == _alphaRes)
        {
            var olds = (byte[])_alphaMap.data.Clone();
            if (ReadGrayPng(System.IO.Path.Combine(dir, "alpha_0.png"), _alphaMap.data, 0, _alphaRes)) { layers.Add((_alphaMap.data, olds, (byte[])_alphaMap.data.Clone())); n++; }
        }
        if (layers.Count == 0) { GD.Print("[texpng] nothing imported (res mismatch or no PNGs)"); if (_status != null) _status.Text = "Terrain layers: nothing imported (PNG sizes must match the map's layer resolution)."; return; }
        RebakeTerrainTextures();
        Push(new LayerImportOp(this, layers));
        GD.Print($"[texpng] imported {n} layer group(s) from {dir}");
        if (_status != null) _status.Text = $"Imported {n} terrain layer group(s) from {dir} (Ctrl+Z undoes)";
    }







    // User-facing: validate the current (edited) map by saving to a temp file and reloading it through
    // the independent mapio reader, then report the structural invariants. No edit, no perturbation —
    // the live world is untouched (aside from the same blob-name normalisation a normal save performs).
    public void VerifyMap()
    {
        if (_world == null) { GD.Print("[verify] no world loaded"); return; }
        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rustbuild_verify_{System.DateTime.Now.Ticks}.map");
        bool ok = SaveTo(tmp);
        if (!ok) { if (_status != null) _status.Text = "verify: save failed"; return; }
        try
        {
            var w2 = WorldFile.Load(tmp, out uint ver, out long ts);
            int rp = w2.prefabs.Count, rpaths = w2.paths?.Count ?? 0, rmaps = w2.maps?.Count ?? 0;
            long hlen = -1; int entityBlobs = 0;
            foreach (var m in w2.maps)
            {
                if (m.name == "height") hlen = m.data?.Length ?? -1;
                string id = RustBuild.MapIO.BlobCrypto.DecryptName(m.name, rp);
                if (id != null && (id == "npcspawnpoints" || id == "lootcontainerdata" || id == "vendingdata" || id == "vehiclespawnpoints" || id == "ioentitydata")) entityBlobs++;
            }
            long expH = _heightRaw != null ? _heightRaw.Length * 2L : -1L;
            bool good = rp == _savedFileCount && rpaths == _world.paths.Count && (expH < 0 || hlen == expH);
            string msg = $"verify {(good ? "OK" : "MISMATCH")}: v{ver} prefabs={rp} paths={rpaths} maps={rmaps} height={hlen} entityBlobs={entityBlobs}";
            GD.Print($"[verify] {msg}");
            if (_status != null) _status.Text = msg;
        }
        catch (System.Exception ex)
        {
            GD.Print($"[verify] reload FAILED: {ex.Message}");
            if (_status != null) _status.Text = $"verify: reload failed — {ex.Message}";
        }
        finally { try { System.IO.File.Delete(tmp); } catch { } }
    }


    // (wx,wz); random yaw (if enabled) + random scale in [min,max]; each terrain-snapped. Returns count placed; one ScatterOp.
    int ScatterAt(float wx, float wz)
    {
        if (_placeGo == null) { GD.Print("[scatter] no prefab armed"); return 0; }
        var placed = new List<Inst>();
        for (int i = 0; i < _scatterCount; i++)
        {
            float ang = (float)(_rng.NextDouble() * Mathf.Tau);
            float rad = _scatterRadius * Mathf.Sqrt((float)_rng.NextDouble());   // uniform disc
            float px = wx + Mathf.Cos(ang) * rad, pz = wz + Mathf.Sin(ang) * rad;
            float py = SampleTerrain(px, pz);
            float yaw = _scatterRandYaw ? (float)(_rng.NextDouble() * 360.0) : 0f;
            float s = Mathf.Lerp(_scatterMinScale, _scatterMaxScale, (float)_rng.NextDouble());
            var node = PlacePrefabShown(_placeGo, _placePath, new Vector3(px, py, pz), yaw);
            if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); continue; }
            node.Scale = new Vector3(s, s, s);
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = _placePath, Modified = true };
            instances.Add(ins); _newPlacements.Add(_placePath);
            placed.Add(ins);
        }
        if (placed.Count > 0) Push(new ScatterOp(this, placed, world));
        return placed.Count;
    }

    void ScatterAtScreen(Vector2 mouse)
    {
        if (_placeGo == null || _cam == null) { GD.Print("[scatter] no prefab armed"); return; }
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(o, d, out var hit)) { GD.Print("[scatter] no terrain under cursor"); return; }
        int n = ScatterAt(hit.X, hit.Z);
        if (_status != null) _status.Text = $"scattered {n} x " + System.IO.Path.GetFileName(_placePath);
        GD.Print($"[scatter] scattered {n} x {System.IO.Path.GetFileName(_placePath)} around ({hit.X:F0},{hit.Z:F0}) totalNew={_newPlacements.Count}");
    }

    // debug: arm the first resolvable mesh-bearing library prefab, then scatter a batch at a known land point (headless verify)
    void DebugScatter()
    {
        if (_placeGo == null)
        {
            int tries = 0;
            foreach (var p in _allPaths)
            {
                if (++tries > 60) break;
                var go = bundles.ResolveGameObject(p);
                if (go == null) continue;
                var probe = PlacePrefab(go, p, new Vector3(0f, SampleTerrain(0f, 0f), 0f), 0f);
                bool hasMesh = probe != null && CountMeshes(probe) > 0;
                probe?.QueueFree();
                if (hasMesh) { _placePath = p; _placeGo = go; break; }
            }
        }
        if (_placeGo == null) { GD.Print("[scatter] DEBUG: no resolvable prefab to scatter"); return; }
        int before = instances.Count;
        int n = ScatterAt(-1000f, -1000f);
        GD.Print($"[scatter] DEBUG '{System.IO.Path.GetFileName(_placePath)}' scattered={n} instances {before}->{instances.Count} (undo K, redo L)");
    }

}
