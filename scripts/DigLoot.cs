using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Xml.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Dig loot areas (Tools ▸ Entities ▸ Dig Loot Areas…): areas painted on the terrain, each with its own loot table for what
// players dig up with a metal detector there (the RustBuildHelper plugin swaps the game's DiggableEntityLoot pick for the
// area's table, like bmgjet's CanYouDigIt). One grid of res × res cells over the map (≈ 4 m cells, at most 1024²), one
// byte mask per area; the list order is the priority (top wins where areas overlap). Per area: name, colour, on/off,
// chance of nothing (%), extra dig spots per km² (the plugin spawns the game's metal detector sources there), items
// (shortname, amount min-max, weight, skin, custom name). Brush paint / erase, rectangle and circle fills, clear.
// The window shows the areas as a coloured terrain overlay (LayerOverlay mode 5). Undo: list edits as snapshots (text and
// number edits of one field merge into one step), strokes as changed cells. Co-op item kind "dig" (one item: the XML).
// Saved in the RustBuild data blob: <digareas res size><area id name col on nothing density><item s min max w skin name/>…
// <mask>runs</mask></area></digareas> — mask rows from the south edge in Unity world space, runs of empty / painted
// cells in turn starting with empty.
public partial class Main
{
    sealed class DigItem
    {
        public string Short = ""; public int Min = 1, Max = 1, Weight = 10; public ulong Skin; public string Name = ""; public string X = "";   // X: LootItemDetails.cs item details
        public DigItem Clone() => (DigItem)MemberwiseClone();
    }
    sealed class DigArea
    {
        public int Id; public string Name = "Dig area"; public Color Col = new(1f, 0.75f, 0.2f); public bool On = true;
        public float Nothing, Density; public List<DigItem> Items = new(); public byte[] Mask;   // Mask shared between snapshots
        public DigArea Clone() { var a = (DigArea)MemberwiseClone(); a.Items = Items.Select(i => i.Clone()).ToList(); return a; }
        public string Sig() => $"{Id}|{Name}|{Col.ToHtml(false)}|{On}|{Nothing}|{Density}|" + string.Join(";", Items.Select(i => $"{i.Short},{i.Min},{i.Max},{i.Weight},{i.Skin},{i.Name},{i.X}"));
    }
    readonly List<DigArea> _digAreas = new();
    int _digRes; float _digSize; int _digNextId = 1, _digSel = -1, _digVer;
    static readonly Color[] DigPalette = { new(1f, 0.75f, 0.2f), new(0.3f, 0.75f, 1f), new(0.95f, 0.35f, 0.75f), new(0.45f, 0.95f, 0.4f), new(0.7f, 0.5f, 1f), new(1f, 0.45f, 0.3f), new(0.3f, 1f, 0.9f), new(0.95f, 0.95f, 0.4f) };

    void DigMapReset() { _digAreas.Clear(); _digRes = 0; _digSize = 0; _digNextId = 1; _digSel = -1; _digVer++; _digUiDirty = true; _digStroke = null; }

    int DigWantRes() => Math.Clamp((int)Math.Round(_heightSize / 4f), 64, 1024);

    // grid matches the map: allocate, or resample by world position after a map resize / when loaded data has another size
    void DigEnsureGrid()
    {
        if (_heightSize <= 0) return;
        if (_digRes > 0 && Mathf.IsEqualApprox(_digSize, _heightSize)) { foreach (var a in _digAreas) a.Mask ??= new byte[_digRes * _digRes]; return; }
        int nr = DigWantRes(); float ns = _heightSize;
        foreach (var a in _digAreas)
        {
            var nm = new byte[nr * nr];
            if (a.Mask != null && _digRes > 0)
            {
                float oc = _digSize / _digRes, nc = ns / nr, oh = _digSize * 0.5f, nh = ns * 0.5f;
                for (int r = 0; r < nr; r++)
                {
                    int orz = (int)Math.Floor((-nh + (r + 0.5f) * nc + oh) / oc);
                    if (orz < 0 || orz >= _digRes) continue;
                    for (int c = 0; c < nr; c++)
                    {
                        int ocx = (int)Math.Floor((-nh + (c + 0.5f) * nc + oh) / oc);
                        if (ocx >= 0 && ocx < _digRes) nm[r * nr + c] = a.Mask[orz * _digRes + ocx];
                    }
                }
            }
            a.Mask = nm;
        }
        _digRes = nr; _digSize = ns; _digVer++;
    }

    float DigCell => _digSize / Math.Max(1, _digRes);
    // Godot (x, z) → cell index (rows from the Unity south edge), -1 outside
    int DigIndex(float gx, float gz)
    {
        if (_digRes <= 0) return -1;
        float half = _digSize * 0.5f, cell = DigCell;
        int cx = (int)Math.Floor((gx + half) / cell), rz = (int)Math.Floor((-gz + half) / cell);
        return cx < 0 || rz < 0 || cx >= _digRes || rz >= _digRes ? -1 : rz * _digRes + cx;
    }
    DigArea DigAreaAt(float gx, float gz)
    {
        int i = DigIndex(gx, gz); if (i < 0) return null;
        foreach (var a in _digAreas) if (a.On && a.Mask != null && a.Mask[i] != 0) return a;
        return null;
    }
    DigArea DigById(int id) => _digAreas.FirstOrDefault(a => a.Id == id);
    DigArea DigSelArea => DigById(_digSel);
    static int DigCount(DigArea a) { int n = 0; if (a?.Mask != null) foreach (var b in a.Mask) n += b; return n; }
    double DigKm2(DigArea a) => DigCount(a) * (double)DigCell * DigCell / 1e6;

    // ---------------------------------------------------------------- undo
    sealed class DigListOp : IUndoable
    {
        readonly Main m; public List<DigArea> Before, After; readonly string label; public string Key; public ulong At;
        public string Label => label;
        public DigListOp(Main m, List<DigArea> b, List<DigArea> a, string label) { this.m = m; Before = b; After = a; this.label = label; }
        public void DoUndo() => m.DigSetAll(Before);
        public void DoRedo() => m.DigSetAll(After);
    }
    sealed class DigMaskOp : IUndoable
    {
        readonly Main m; readonly int id; readonly int[] idx; readonly byte[] before, after; readonly string label;
        public string Label => label;
        public DigMaskOp(Main m, int id, int[] idx, byte[] b, byte[] a, string label) { this.m = m; this.id = id; this.idx = idx; before = b; after = a; this.label = label; }
        public void DoUndo() => Apply(before);
        public void DoRedo() => Apply(after);
        void Apply(byte[] v)
        {
            var ar = m.DigById(id); if (ar?.Mask == null) return;
            for (int i = 0; i < idx.Length; i++) if (idx[i] < ar.Mask.Length) ar.Mask[idx[i]] = v[i];
            m._digVer++; m._digUiDirty = true;
        }
    }
    void DigSetAll(List<DigArea> l)
    {
        _digAreas.Clear(); _digAreas.AddRange(l.Select(a => a.Clone()));
        if (DigSelArea == null) _digSel = _digAreas.Count > 0 ? _digAreas[0].Id : -1;
        _digVer++; _digUiDirty = true;
    }
    // change the live list; one undo step. key: edits of the same field within 2 s merge (typing in a box)
    void DigEdit(string label, Action<List<DigArea>> change, string key = null, bool rebuildUi = true)
    {
        var before = _digAreas.Select(a => a.Clone()).ToList();
        change(_digAreas);
        var after = _digAreas.Select(a => a.Clone()).ToList();
        if (before.Count == after.Count && before.Zip(after).All(p => p.First.Sig() == p.Second.Sig() && p.First.Mask == p.Second.Mask)) return;
        _digVer++;
        if (rebuildUi) _digUiDirty = true;
        ulong now = Time.GetTicksMsec();
        if (key != null && _undoTop == _undoStack.Count && _undoTop > 0 && _undoStack[_undoTop - 1] is DigListOp last && last.Key == key && now - last.At < 2000)
        {
            last.After = after; last.At = now; CoopMarkDirty(); return;
        }
        Push(new DigListOp(this, before, after, label) { Key = key, At = now });
    }

    string DigAddArea(string name)
    {
        if (_heightSize <= 0) return "fail no map";
        DigEnsureGrid();
        var a = new DigArea { Id = _digNextId++, Name = string.IsNullOrWhiteSpace(name) ? $"Dig area {_digNextId - 1}" : name.Trim(), Col = DigPalette[(_digNextId - 2) % DigPalette.Length], Mask = new byte[_digRes * _digRes] };
        while (_digAreas.Any(x => x.Id == a.Id)) a.Id = _digNextId++;
        DigEdit("Add dig area", L => L.Insert(0, a));
        _digSel = a.Id;
        return "ok " + a.Id;
    }
    void DigDelete(int id) { DigEdit("Delete dig area", L => L.RemoveAll(a => a.Id == id)); if (_digSel == id) _digSel = _digAreas.Count > 0 ? _digAreas[0].Id : -1; }
    void DigMove(int id, int dir)
    {
        int i = _digAreas.FindIndex(a => a.Id == id), j = i + dir;
        if (i < 0 || j < 0 || j >= _digAreas.Count) return;
        DigEdit("Move dig area", L => { var t = L[i]; L[i] = L[j]; L[j] = t; });
    }
    void DigSet(string label, string key, Action<DigArea> change, bool rebuildUi = false)
    {
        int id = _digSel;
        DigEdit(label, L => { var a = L.FirstOrDefault(x => x.Id == id); if (a != null) change(a); }, key == null ? null : key + id, rebuildUi);
    }
    void DigAddItem(string shortname)
    {
        if (DigSelArea == null || string.IsNullOrEmpty(shortname)) return;
        DigSet("Add dig loot item", null, a => a.Items.Add(new DigItem { Short = shortname }), true);
    }

    // ---------------------------------------------------------------- painting
    sealed class DigStroke { public int Id; public byte Val; public Dictionary<int, byte> Old = new(); public Vector3 Last; public bool HasLast; public Vector3 Start; public int Shape; }
    DigStroke _digStroke;
    int _digTool;   // 0 off, 1 paint, 2 erase, 3 rectangle, 4 circle
    float _digRadius = 20f;

    void DigDab(DigStroke s, float gx, float gz, float r)
    {
        var a = DigById(s.Id); if (a?.Mask == null) return;
        float half = _digSize * 0.5f, cell = DigCell, r2 = r * r;
        int c0 = Math.Max(0, (int)Math.Floor((gx - r + half) / cell)), c1 = Math.Min(_digRes - 1, (int)Math.Floor((gx + r + half) / cell));
        int z0 = Math.Max(0, (int)Math.Floor((-gz - r + half) / cell)), z1 = Math.Min(_digRes - 1, (int)Math.Floor((-gz + r + half) / cell));
        for (int rz = z0; rz <= z1; rz++)
        {
            float uz = -half + (rz + 0.5f) * cell, dz = uz + gz;
            for (int cx = c0; cx <= c1; cx++)
            {
                float ux = -half + (cx + 0.5f) * cell, dx = ux - gx;
                if (dx * dx + dz * dz > r2) continue;
                int i = rz * _digRes + cx;
                if (a.Mask[i] == s.Val) continue;
                if (!s.Old.ContainsKey(i)) s.Old[i] = a.Mask[i];
                a.Mask[i] = s.Val;
            }
        }
        _digVer++;
    }
    // rectangle (corners) / circle (centre + edge point) in Godot X/Z
    void DigFillShape(DigStroke s, Vector3 p0, Vector3 p1)
    {
        var a = DigById(s.Id); if (a?.Mask == null) return;
        if (s.Shape == 4) { DigDab(s, p0.X, p0.Z, new Vector2(p1.X - p0.X, p1.Z - p0.Z).Length()); return; }
        float half = _digSize * 0.5f, cell = DigCell;
        float x0 = Math.Min(p0.X, p1.X), x1 = Math.Max(p0.X, p1.X), uz0 = Math.Min(-p0.Z, -p1.Z), uz1 = Math.Max(-p0.Z, -p1.Z);
        for (int rz = Math.Max(0, (int)Math.Floor((uz0 + half) / cell)); rz <= Math.Min(_digRes - 1, (int)Math.Floor((uz1 + half) / cell)); rz++)
            for (int cx = Math.Max(0, (int)Math.Floor((x0 + half) / cell)); cx <= Math.Min(_digRes - 1, (int)Math.Floor((x1 + half) / cell)); cx++)
            {
                int i = rz * _digRes + cx;
                if (a.Mask[i] == s.Val) continue;
                if (!s.Old.ContainsKey(i)) s.Old[i] = a.Mask[i];
                a.Mask[i] = s.Val;
            }
        _digVer++;
    }
    void DigCommit(DigStroke s, string label)
    {
        if (s == null || s.Old.Count == 0) return;
        var a = DigById(s.Id); if (a == null) return;
        var idx = s.Old.Keys.ToArray();
        var before = idx.Select(i => s.Old[i]).ToArray();
        var after = idx.Select(i => a.Mask[i]).ToArray();
        Push(new DigMaskOp(this, s.Id, idx, before, after, label));
        _digVer++; _digUiDirty = true;
    }
    DigStroke DigNewStroke(bool erase, int shape)
    {
        var a = DigSelArea; if (a == null) return null;
        DigEnsureGrid();
        return new DigStroke { Id = a.Id, Val = (byte)(erase ? 0 : 1), Shape = shape };
    }
    public string DebugDigShape(int shape, float x0, float z0, float x1, float z1, bool erase)
    {
        var s = DigNewStroke(erase, shape); if (s == null) return "fail no area selected";
        DigFillShape(s, new Vector3(x0, 0, z0), new Vector3(x1, 0, z1)); DigCommit(s, shape == 4 ? "Dig area circle" : "Dig area rectangle");
        return $"ok {s.Old.Count} cells";
    }
    void DigClearSel()
    {
        var a = DigSelArea; if (a?.Mask == null) return;
        var s = new DigStroke { Id = a.Id, Val = 0 };
        for (int i = 0; i < a.Mask.Length; i++) if (a.Mask[i] != 0) { s.Old[i] = a.Mask[i]; a.Mask[i] = 0; }
        DigCommit(s, "Clear dig area");
    }

    bool DigToolActive => _digWin?.Visible == true && _digTool != 0 && !_playMode && DigSelArea != null;

    // Hook (_UnhandledInput): LMB paints / erases / drags a shape while a tool is picked in the window
    bool DigInput(InputEvent e)
    {
        if (!DigToolActive) { if (_digStroke != null) { DigCommit(_digStroke, "Paint dig area"); _digStroke = null; DigShapeViz(false, default, default, 0); } return false; }
        if (e is InputEventKey k && k.Pressed && k.Keycode == Key.Escape && _digStroke != null)
        {
            var a = DigById(_digStroke.Id);
            if (a?.Mask != null) foreach (var kv in _digStroke.Old) a.Mask[kv.Key] = kv.Value;
            _digStroke = null; _digVer++; DigShapeViz(false, default, default, 0); return true;
        }
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && !_captured)
        {
            if (mb.Pressed)
            {
                if (!RayTerrain(_cam.ProjectRayOrigin(mb.Position), _cam.ProjectRayNormal(mb.Position), out var hit)) return true;
                bool erase = _digTool == 2 || mb.ShiftPressed;
                _digStroke = DigNewStroke(erase, _digTool >= 3 ? _digTool : 0);
                if (_digStroke == null) return true;
                _digStroke.Start = hit; _digStroke.Last = hit; _digStroke.HasLast = true;
                if (_digStroke.Shape == 0) DigDab(_digStroke, hit.X, hit.Z, _digRadius);
            }
            else if (_digStroke != null)
            {
                var s = _digStroke; _digStroke = null;
                if (s.Shape != 0)
                {
                    DigShapeViz(false, default, default, 0);
                    if (RayTerrain(_cam.ProjectRayOrigin(mb.Position), _cam.ProjectRayNormal(mb.Position), out var hit)) DigFillShape(s, s.Start, hit);
                }
                DigCommit(s, s.Shape == 4 ? "Dig area circle" : s.Shape == 3 ? "Dig area rectangle" : s.Val == 0 ? "Erase dig area" : "Paint dig area");
            }
            return true;
        }
        if (e is InputEventMouseMotion mm && _digStroke != null)
        {
            if (!RayTerrain(_cam.ProjectRayOrigin(mm.Position), _cam.ProjectRayNormal(mm.Position), out var hit)) return false;
            if (_digStroke.Shape != 0) { DigShapeViz(true, _digStroke.Start, hit, _digStroke.Shape); return false; }
            var from = _digStroke.Last; float d = new Vector2(hit.X - from.X, hit.Z - from.Z).Length(), step = Math.Max(0.5f, _digRadius * 0.25f);
            int n = Math.Max(1, (int)Math.Ceiling(d / step));
            for (int i = 1; i <= n; i++) { var p = from.Lerp(hit, (float)i / n); DigDab(_digStroke, p.X, p.Z, _digRadius); }
            _digStroke.Last = hit;
            return false;
        }
        return false;
    }

    // ---------------------------------------------------------------- overlay (LayerOverlay mode 5) + cursor
    ImageTexture _digOvTex; string _digOvSig; ulong _digOvAt; int _digOvVer = -1;
    bool _digShowOverlay = true;
    bool DigOverlayWanted() => _digWin?.Visible == true && _digShowOverlay && _digAreas.Count > 0 && _heightSize > 0;   // Hook (LayerOverlay.DesiredOverlayMode)
    string DigOverlaySig()   // Hook (LayerOverlay.UpdateLayerOverlay): a new value repaints; ≤ 10 per second while painting
    {
        ulong now = Time.GetTicksMsec();
        if (_digVer != _digOvVer && (_digStroke == null || now - _digOvAt > 100)) { _digOvVer = _digVer; _digOvAt = now; }
        return $"{_digOvVer}:{_digSel}:{_digRes}";
    }
    void DigRefreshOverlay()   // Hook (LayerOverlay.UpdateLayerOverlay)
    {
        DigEnsureGrid();
        int res = _digRes; if (res < 2 || _ovMat == null) return;
        var areas = _digAreas.Where(a => a.Mask != null).ToArray();
        var cols = areas.Select(a => new[] { (byte)(a.Col.R * 255f), (byte)(a.Col.G * 255f), (byte)(a.Col.B * 255f), (byte)(a.Id == _digSel ? 235 : a.On ? 130 : 60) }).ToArray();
        var px = new byte[res * res * 4];
        System.Threading.Tasks.Parallel.For(0, res, r =>
        {
            int rz = res - 1 - r;   // image row 0 = Godot -Z = Unity north
            for (int c = 0; c < res; c++)
            {
                int i = rz * res + c;
                for (int k = 0; k < areas.Length; k++)
                    if (areas[k].Mask[i] != 0) { System.Buffer.BlockCopy(cols[k], 0, px, (r * res + c) * 4, 4); break; }
            }
        });
        var img = Image.CreateFromData(res, res, false, Image.Format.Rgba8, px);
        if (_digOvTex != null && _digOvTex.GetWidth() == res) _digOvTex.Update(img); else _digOvTex = ImageTexture.CreateFromImage(img); img.Dispose();
        _ovMat.SetShaderParameter("ctopo_tex", _digOvTex);
        _ovCtSig = null;   // the custom topology overlay sets its own texture again when it comes back
    }

    MeshInstance3D _digCursor; StandardMaterial3D _digCursorMat; MeshInstance3D _digShape; ImmediateMesh _digShapeMesh;
    void DigCursorTick()
    {
        bool show = DigToolActive && _digTool <= 2 && _cam != null;
        Vector3 hit = default;
        if (show) { var mp = GetViewport().GetMousePosition(); show = RayTerrain(_cam.ProjectRayOrigin(mp), _cam.ProjectRayNormal(mp), out hit); }
        if (!show) { if (_digCursor != null) _digCursor.Visible = false; return; }
        if (_digCursor == null)
        {
            _digCursorMat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
            _digCursor = new MeshInstance3D { Name = "DigCursor", Mesh = MakeUnitRing(), MaterialOverride = _digCursorMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            AddChild(_digCursor);
        }
        var c = _digTool == 2 || Input.IsKeyPressed(Key.Shift) ? new Color(1f, 0.3f, 0.3f) : DigSelArea.Col;
        _digCursorMat.AlbedoColor = new Color(c.R, c.G, c.B, 0.9f);
        _digCursor.GlobalPosition = hit + Vector3.Up * 0.6f;
        _digCursor.Scale = new Vector3(_digRadius, 1f, _digRadius);
        _digCursor.Visible = true;
    }
    void DigShapeViz(bool on, Vector3 a, Vector3 b, int shape)
    {
        if (!on) { if (_digShape != null) _digShape.Visible = false; return; }
        if (_digShape == null)
        {
            _digShapeMesh = new ImmediateMesh();
            _digShape = new MeshInstance3D { Name = "DigShape", Mesh = _digShapeMesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true, VertexColorUseAsAlbedo = true } };
            AddChild(_digShape);
        }
        var pts = new List<Vector2>();
        if (shape == 4) { float r = new Vector2(b.X - a.X, b.Z - a.Z).Length(); for (int i = 0; i <= 72; i++) { float t = i / 72f * Mathf.Tau; pts.Add(new Vector2(a.X + Mathf.Cos(t) * r, a.Z + Mathf.Sin(t) * r)); } }
        else
        {
            var cs = new[] { new Vector2(a.X, a.Z), new Vector2(b.X, a.Z), new Vector2(b.X, b.Z), new Vector2(a.X, b.Z), new Vector2(a.X, a.Z) };
            for (int k = 0; k < 4; k++) for (int i = 0; i < 16; i++) pts.Add(cs[k].Lerp(cs[k + 1], i / 16f));
            pts.Add(cs[4]);
        }
        var col = (_digStroke?.Val ?? 1) == 0 ? new Color(1f, 0.3f, 0.3f) : DigSelArea?.Col ?? Colors.White;
        _digShapeMesh.ClearSurfaces();
        _digShapeMesh.SurfaceBegin(Mesh.PrimitiveType.LineStrip);
        foreach (var p in pts) { _digShapeMesh.SurfaceSetColor(col); _digShapeMesh.SurfaceAddVertex(new Vector3(p.X, SampleTerrain(p.X, p.Y) + 0.8f, p.Y)); }
        _digShapeMesh.SurfaceEnd();
        _digShape.Visible = true;
    }

    // ---------------------------------------------------------------- map data
    static string DigRuns(byte[] m)
    {
        var sb = new StringBuilder(); byte v = 0; int run = 0; bool first = true;
        foreach (var b in m)
        {
            byte x = (byte)(b != 0 ? 1 : 0);
            if (x == v) { run++; continue; }
            if (!first) sb.Append(' '); sb.Append(run); first = false;
            v = x; run = 1;
        }
        if (v == 1) { if (!first) sb.Append(' '); sb.Append(run); }
        return sb.ToString();
    }
    static byte[] DigUnruns(string s, int n)
    {
        var m = new byte[n]; int p = 0; byte v = 0;
        foreach (var t in (s ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(t, out var r)) break;
            int end = Math.Min(n, p + r);
            if (v == 1) for (int k = p; k < end; k++) m[k] = 1;
            p = end; v ^= 1;
        }
        return m;
    }
    XElement DigXml()
    {
        DigEnsureGrid();
        var root = new XElement("digareas", new XAttribute("res", _digRes), new XAttribute("size", F(_digSize)));
        foreach (var a in _digAreas)
        {
            var e = new XElement("area", new XAttribute("id", a.Id), new XAttribute("name", a.Name ?? ""), new XAttribute("col", a.Col.ToHtml(false)), new XAttribute("on", a.On ? 1 : 0),
                new XAttribute("nothing", F(a.Nothing)), new XAttribute("density", F(a.Density)));
            foreach (var i in a.Items)
                e.Add(new XElement("item", new XAttribute("s", i.Short), new XAttribute("min", i.Min), new XAttribute("max", Math.Max(i.Min, i.Max)), new XAttribute("w", i.Weight), new XAttribute("skin", i.Skin), new XAttribute("name", i.Name ?? ""), string.IsNullOrEmpty(i.X) ? null : new XAttribute("x", i.X)));   // x: LootItemDetails.cs
            e.Add(new XElement("mask", DigRuns(a.Mask ?? Array.Empty<byte>())));
            root.Add(e);
        }
        return root;
    }
    void DigFromXml(XElement d)
    {
        _digAreas.Clear(); _digRes = 0; _digSize = 0;
        if (d == null) { _digVer++; _digUiDirty = true; return; }
        int res = (int)PF(d.Attribute("res")); float size = PF(d.Attribute("size"));
        if (res < 2 || res > 8192 || size <= 0) { _digVer++; return; }
        foreach (var e in d.Elements("area"))
        {
            var a = new DigArea
            {
                Id = (int)PF(e.Attribute("id")), Name = (string)e.Attribute("name") ?? "Dig area", On = PF(e.Attribute("on"), 1) != 0,
                Nothing = Math.Clamp(PF(e.Attribute("nothing")), 0f, 100f), Density = Math.Max(0f, PF(e.Attribute("density"))),
                Mask = DigUnruns((string)e.Element("mask"), res * res),
            };
            try { a.Col = Color.FromHtml((string)e.Attribute("col") ?? "ffbf33"); } catch { }
            foreach (var i in e.Elements("item"))
                a.Items.Add(new DigItem { Short = (string)i.Attribute("s") ?? "", Min = Math.Max(1, (int)PF(i.Attribute("min"), 1)), Max = (int)PF(i.Attribute("max"), 1), Weight = (int)PF(i.Attribute("w"), 1),
                    Skin = ulong.TryParse((string)i.Attribute("skin"), out var sk) ? sk : 0, Name = (string)i.Attribute("name") ?? "", X = (string)i.Attribute("x") ?? "" });
            _digAreas.Add(a);
        }
        _digRes = res; _digSize = size;
        _digNextId = _digAreas.Count > 0 ? _digAreas.Max(a => a.Id) + 1 : 1;
        if (DigSelArea == null) _digSel = _digAreas.Count > 0 ? _digAreas[0].Id : -1;
        DigEnsureGrid();
        _digVer++; _digUiDirty = true;
    }

    // Hook (WriteMapExtBlob)
    int DigWriteXml(XElement root)
    {
        if (_digAreas.Count == 0) return 0;
        root.Add(DigXml());
        GD.Print($"[dig] wrote {_digAreas.Count} dig area(s)");
        return 1;
    }
    // Hook (LoadMapExt)
    void DigLoadXml(XElement root)
    {
        DigFromXml(root?.Element("digareas"));
        if (_digAreas.Count > 0) GD.Print($"[dig] loaded {_digAreas.Count} dig area(s), grid {_digRes}²");
    }

    // ---------------------------------------------------------------- co-op (item kind "dig", one item)
    byte[] _digCoopBytes; int _digCoopVer = -1;
    byte[] CoopDigBytes()
    {
        if (_digAreas.Count == 0) return null;
        if (_digCoopVer != _digVer || _digCoopBytes == null) { _digCoopBytes = Utf8(DigXml().ToString(SaveOptions.DisableFormatting)); _digCoopVer = _digVer; }
        return _digCoopBytes;
    }
    void CoopRebuildDig(List<CoopMerge> merged)
    {
        var m = merged.FirstOrDefault();
        int sel = _digSel;
        DigFromXml(m == null ? null : XElement.Parse(Utf8s(m.D)));
        if (DigById(sel) != null) _digSel = sel;
        _digCoopBytes = m?.D; _digCoopVer = _digVer;
    }
}
