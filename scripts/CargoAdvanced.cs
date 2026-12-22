using Godot;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// cargo22: advanced cargo ship settings (Path Tools ▸ Cargo ▸ Advanced). The standard cargo path (oceanpathpoints) is not
// touched: everything here lives in the RustBuild data blob as <cargo on sink spawn run explode sinkSpeed rads>
// <stop x z time/>… <noleave x z r/>…</cargo> (Unity coordinates: x, z = −Godot z), read by the RustBuildHelper plugin:
//   • stop points: the ship slows to a stop when it passes a marker (closest approach within CaStopRadius) and waits `time` s;
//   • no-leave areas (circles): the ship does not start leaving (egress) while it is inside one or would sail out across one;
//   • sink mode: at the end of its run the ship blows up and sinks where it is (bmgjet's CargoSinks), spawn="path" spawns it
//     on the path instead of the map edge; run = minutes before it leaves / sinks (0 = the server's event_duration_minutes).
// A map without <cargo> (or on="0") keeps the game's behaviour.
public partial class Main
{
    sealed class CaStop { public float X, Z, Secs = 60f; }
    sealed class CaArea { public float X, Z, R = 300f; }
    sealed class CargoAdv
    {
        public bool On, Sink, SpawnPath = true, Rads = true, Markers = true;
        public float Run, Explode = 80f, SinkSpeed = 0.85f;
        public List<CaStop> Stops = new(); public List<CaArea> Areas = new();
        public bool Empty => !On && Stops.Count == 0 && Areas.Count == 0 && !Sink;
        public CargoAdv Clone()
        {
            var c = (CargoAdv)MemberwiseClone();
            c.Stops = Stops.Select(s => new CaStop { X = s.X, Z = s.Z, Secs = s.Secs }).ToList();
            c.Areas = Areas.Select(a => new CaArea { X = a.X, Z = a.Z, R = a.R }).ToList();
            return c;
        }
    }
    CargoAdv _ca = new();
    const float CaStopRadius = 100f, CaPost = 30f;
    static readonly Color CaStopCol = new(1f, 0.82f, 0.15f), CaAreaCol = new(1f, 0.25f, 0.2f), CaSelCol = new(0.3f, 1f, 0.4f);

    void CargoAdvMapReset() { _ca = new CargoAdv(); _caSelKind = 0; _caSel = -1; _caDrag = 0; _caSig = null; }

    // ---------------------------------------------------------------- map data
    static string CaXml(CargoAdv c) => CaEl(c).ToString(SaveOptions.DisableFormatting);
    static XElement CaEl(CargoAdv c)
    {
        var e = new XElement("cargo", new XAttribute("on", c.On ? 1 : 0), new XAttribute("sink", c.Sink ? 1 : 0), new XAttribute("spawn", c.SpawnPath ? "path" : "edge"),
            new XAttribute("run", F(c.Run)), new XAttribute("explode", F(c.Explode)), new XAttribute("sinkSpeed", F(c.SinkSpeed)), new XAttribute("rads", c.Rads ? 1 : 0), new XAttribute("markers", c.Markers ? 1 : 0));
        foreach (var s in c.Stops) e.Add(new XElement("stop", new XAttribute("x", F(s.X)), new XAttribute("z", F(s.Z)), new XAttribute("time", F(s.Secs))));
        foreach (var a in c.Areas) e.Add(new XElement("noleave", new XAttribute("x", F(a.X)), new XAttribute("z", F(a.Z)), new XAttribute("r", F(a.R))));
        return e;
    }
    static CargoAdv CaFrom(XElement e) => new()
    {
        On = PF(e.Attribute("on"), 1f) != 0f, Sink = PF(e.Attribute("sink")) != 0f, SpawnPath = (string)e.Attribute("spawn") != "edge", Rads = PF(e.Attribute("rads"), 1f) != 0f, Markers = PF(e.Attribute("markers"), 1f) != 0f,
        Run = PF(e.Attribute("run")), Explode = PF(e.Attribute("explode"), 80f), SinkSpeed = PF(e.Attribute("sinkSpeed"), 0.85f),
        Stops = e.Elements("stop").Select(q => new CaStop { X = PF(q.Attribute("x")), Z = PF(q.Attribute("z")), Secs = PF(q.Attribute("time"), 60f) }).ToList(),
        Areas = e.Elements("noleave").Select(q => new CaArea { X = PF(q.Attribute("x")), Z = PF(q.Attribute("z")), R = PF(q.Attribute("r"), 300f) }).ToList(),
    };

    // Hook (WriteMapExtBlob)
    int CargoAdvWriteXml(XElement root)
    {
        if (_ca.Empty) return 0;
        root.Add(CaEl(_ca));
        GD.Print($"[cargoadv] wrote advanced cargo settings: on={_ca.On} {_ca.Stops.Count} stop(s), {_ca.Areas.Count} no-leave area(s), sink={_ca.Sink}");
        return 1;
    }

    // Hook (LoadMapExt)
    void CargoAdvLoadXml(XElement root)
    {
        var e = root?.Element("cargo");
        _ca = e != null ? CaFrom(e) : new CargoAdv(); _caSig = null; _caSel = -1; _caSelKind = 0;
        if (e != null) GD.Print($"[cargoadv] loaded advanced cargo settings: on={_ca.On} {_ca.Stops.Count} stop(s), {_ca.Areas.Count} no-leave area(s), sink={_ca.Sink}");
        CargoAdvAdoptMarkers();
        CaUiRefresh(true);
    }

    // ---------------------------------------------------------------- stop markers shared with other server extensions
    // Another server extension takes cargo stops from cargomarker prefabs placed in the map (no stop time: it waits the
    // server's cargoship.dock_time). On load those prefabs become stops here (not editable prefabs), and on save every
    // stop is written back as one (Markers on), so servers with that extension stop too; RustBuildHelper reads <cargo> (per-stop
    // times) and removes the marker entities a server without the extension would spawn.
    const uint CaMarkerId = 843218194;   // assets/prefabs/tools/map/cargomarker.prefab
    const float CaDockTime = 480f;       // CargoShip.dock_time
    int _caAdopted;
    void CargoAdvAdoptMarkers()
    {
        _caAdopted = 0;
        if (_world?.prefabs == null) return;
        for (int i = 0; i < _world.prefabs.Count; i++)
        {
            var p = _world.prefabs[i];
            if (p.id != CaMarkerId || deletedMapIndices.Contains(i)) continue;
            float x = p.position.x, z = p.position.z;
            if (!_ca.Stops.Any(s => new Vector2(s.X - x, s.Z - z).Length() < 5f)) { _ca.Stops.Add(new CaStop { X = x, Z = z, Secs = CaDockTime }); _ca.On = true; }
            deletedMapIndices.Add(i);   // the stop owns it now: saved again from the stop list
            foreach (var ins in instances)
                if (ins.MapIndex == i && !ins.Deleted) { ins.Deleted = true; if (ins.Node != null && IsInstanceValid(ins.Node) && ins.Node.IsInsideTree()) ins.Node.GetParent().RemoveChild(ins.Node); }
            _caAdopted++;
        }
        if (_caAdopted > 0) { GD.Print($"[cargoadv] {_caAdopted} cargo stop marker prefab(s) in the map → {_ca.Stops.Count} stop(s)"); _caSig = null; CaUiRefresh(true); }
    }

    // Hook (SaveTo, after the prefab list is built)
    void CargoAdvSaveMarkers(List<RustBuild.MapIO.PrefabData> list)
    {
        if (!_ca.On || !_ca.Markers) return;
        foreach (var s in _ca.Stops)
            list.Add(new RustBuild.MapIO.PrefabData { category = "Decor", id = CaMarkerId, position = new RustBuild.MapIO.VectorData(s.X, 0f, s.Z), rotation = new RustBuild.MapIO.VectorData(0f, 0f, 0f), scale = new RustBuild.MapIO.VectorData(1f, 1f, 1f) });
    }

    // ---------------------------------------------------------------- co-op (item kind "cargo", one item)
    byte[] CoopCargoAdvBytes() => _ca.Empty ? null : Utf8(CaXml(_ca));
    void CoopRebuildCargoAdv(List<CoopMerge> merged)
    {
        var m = merged.FirstOrDefault();
        _ca = m == null ? new CargoAdv() : CaFrom(XElement.Parse(Utf8s(m.D)));
        if (m != null) m.O = _ca;
        if (_caSelKind == 1 && _caSel >= _ca.Stops.Count || _caSelKind == 2 && _caSel >= _ca.Areas.Count) { _caSelKind = 0; _caSel = -1; }
        _caSig = null; CaUiRefresh(true);
    }

    // ---------------------------------------------------------------- undo
    sealed class CaOp : IUndoable
    {
        readonly Main m; public CargoAdv Before, After; readonly string label;
        public string Label => label;
        public CaOp(Main m, CargoAdv b, CargoAdv a, string label) { this.m = m; Before = b.Clone(); After = a.Clone(); this.label = label; }
        public void DoUndo() => m.CaSet(Before);
        public void DoRedo() => m.CaSet(After);
    }
    void CaSet(CargoAdv c)
    {
        _ca = c.Clone();
        if (_caSelKind == 1 && _caSel >= _ca.Stops.Count || _caSelKind == 2 && _caSel >= _ca.Areas.Count) { _caSelKind = 0; _caSel = -1; }
        _caSig = null; CaUiRefresh(true); CoopMarkDirty();
    }
    CaOp _caLastOp; ulong _caLastMs; string _caLastLabel;
    string CaEdit(string label, System.Action<CargoAdv> change)
    {
        if (_caUiSync) return "sync";
        var after = _ca.Clone(); change(after);
        if (CaXml(after) == CaXml(_ca)) return "same";
        ulong now = Time.GetTicksMsec();
        if (_caLastOp != null && _caLastLabel == label && now - _caLastMs < 800 && _undoTop == _undoStack.Count && _undoTop > 0 && _undoStack[_undoTop - 1] == _caLastOp)
        { _caLastOp.After = after.Clone(); _caLastOp.DoRedo(); }   // spin ticks on one field = one undo step
        else { var op = new CaOp(this, _ca, after, label); op.DoRedo(); Push(op); _caLastOp = op; }
        _caLastMs = now; _caLastLabel = label;
        return "ok";
    }

    // ---------------------------------------------------------------- geometry (Unity x/z)
    List<Vector2> CaLoop() => _oceanViz?.Data?.nodes?.Select(n => new Vector2(n.x, n.z)).ToList() ?? new List<Vector2>();
    static Vector2 CaProject(List<Vector2> loop, Vector2 p, out float dist)
    {
        dist = float.MaxValue; var best = p;
        for (int i = 0; i < loop.Count; i++)
        {
            var a = loop[i]; var b = loop[(i + 1) % loop.Count]; var ab = b - a;
            float t = ab.LengthSquared() > 1e-6f ? Mathf.Clamp((p - a).Dot(ab) / ab.LengthSquared(), 0f, 1f) : 0f;
            var q = a + ab * t; float d = q.DistanceTo(p);
            if (d < dist) { dist = d; best = q; }
        }
        return best;
    }
    // the ship's egress line: inside a circle or the ray from the ship away from the map centre crosses it (same rule as the plugin)
    static bool CaEgressBlocked(List<CaArea> areas, float x, float z)
    {
        var p = new Vector2(x, z); var dir = p.LengthSquared() > 1f ? p.Normalized() : Vector2.Right;
        foreach (var a in areas)
        {
            var c = new Vector2(a.X, a.Z); var w = c - p;
            if (w.Length() <= a.R) return true;
            float t = w.Dot(dir); if (t <= 0f) continue;
            if ((w - dir * t).Length() <= a.R) return true;
        }
        return false;
    }
    static string CaTime(float s) => s >= 60f ? (s % 60f < 0.5f ? $"{s / 60f:0} min" : $"{Mathf.Floor(s / 60f):0} min {s % 60f:0} s") : $"{s:0} s";

    // ---------------------------------------------------------------- editing
    public string CargoAdvAddStop()
    {
        if (_oceanViz == null) return PedFail("the map has no cargo ship path — create or generate one first");
        var loop = CaLoop(); Vector2 at;
        if (_selPath == _oceanViz && _selNode >= 0 && _selNode < loop.Count) at = loop[_selNode];
        else
        {
            var vs = GetViewport().GetVisibleRect().Size;
            if (!RayPlane(_cam.ProjectRayOrigin(vs * 0.5f), _cam.ProjectRayNormal(vs * 0.5f), 0f, out var c)) return PedFail("look at the sea");
            at = CaProject(loop, new Vector2(c.X, -c.Z), out _);
        }
        CaEdit("add cargo stop", a => { a.On = true; a.Stops.Add(new CaStop { X = at.X, Z = at.Y, Secs = CaNewSecs() }); });
        _caSelKind = 1; _caSel = _ca.Stops.Count - 1;
        if (_selPath != _oceanViz) SelectPath(_oceanViz);
        PedMsg($"added cargo stop {_caSel + 1} ({CaTime(_ca.Stops[_caSel].Secs)}) — drag its yellow marker along the path");
        CaUiRefresh(true);
        return "ok";
    }

    public string CargoAdvAddArea()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        if (!RayPlane(_cam.ProjectRayOrigin(vs * 0.5f), _cam.ProjectRayNormal(vs * 0.5f), 0f, out var c)) return PedFail("look at the map");
        float r = Mathf.Clamp(_heightSize * 0.08f, 100f, 600f);
        CaEdit("add no-leave area", a => { a.On = true; a.Areas.Add(new CaArea { X = c.X, Z = -c.Z, R = r }); });
        _caSelKind = 2; _caSel = _ca.Areas.Count - 1;
        if (_oceanViz != null && _selPath != _oceanViz) SelectPath(_oceanViz);
        PedMsg($"added no-leave area {_caSel + 1} ({r:0} m) — drag its centre to move it, the handle on its edge to resize it");
        CaUiRefresh(true);
        return "ok";
    }

    public string CargoAdvDeleteSel()
    {
        if (_caSelKind == 1 && _caSel >= 0 && _caSel < _ca.Stops.Count) { int i = _caSel; CaEdit("delete cargo stop", a => a.Stops.RemoveAt(i)); }
        else if (_caSelKind == 2 && _caSel >= 0 && _caSel < _ca.Areas.Count) { int i = _caSel; CaEdit("delete no-leave area", a => a.Areas.RemoveAt(i)); }
        else return PedFail("select a stop or a no-leave area first");
        _caSelKind = 0; _caSel = -1; CaUiRefresh(true);
        return "ok";
    }

    // Stops snap onto the cargo path (re-snap after the path was edited / regenerated).
    public string CargoAdvSnapStops()
    {
        var loop = CaLoop(); if (loop.Count < 2) return PedFail("no cargo ship path");
        CaEdit("snap cargo stops", a => { foreach (var s in a.Stops) { var q = CaProject(loop, new Vector2(s.X, s.Z), out _); s.X = q.X; s.Z = q.Y; } });
        return "ok";
    }

    float CaNewSecs() => _caMin != null && IsInstanceValid(_caMin) ? (float)(_caMin.Value * 60 + _caSec.Value) : 60f;

    // ---------------------------------------------------------------- mouse (hooks in PathEdMouseDown / PathEdMoveNode / PathEdDragEnd)
    int _caSelKind, _caSel = -1, _caDrag;   // kind 1 = stop, 2 = area; drag 1 = stop, 2 = area centre, 3 = area edge
    CargoAdv _caDragBefore; Vector2 _caDragOff;

    IEnumerable<(int kind, int i, Vector3 g)> CaHandles()
    {
        for (int i = 0; i < _ca.Stops.Count; i++) yield return (1, i, new Vector3(_ca.Stops[i].X, CaPost, -_ca.Stops[i].Z));
        for (int i = 0; i < _ca.Areas.Count; i++)
        {
            var a = _ca.Areas[i];
            yield return (2, i, new Vector3(a.X, 2f, -a.Z));
            yield return (3, i, new Vector3(a.X + a.R, 2f, -a.Z));
        }
    }

    bool CargoAdvMouseDown(Vector2 mouse)
    {
        if (!_ca.On || _cam == null || !CaVisible()) return false;
        int bk = 0, bi = -1; float bd = 14f;
        foreach (var (k, i, g) in CaHandles())
        {
            if (_cam.IsPositionBehind(g)) continue;
            float d = _cam.UnprojectPosition(g).DistanceTo(mouse);
            if (d < bd || (d <= bd + 0.5f && k == 3)) { bd = d; bk = k; bi = i; }
        }
        if (bk == 0) { if (_caSelKind != 0) { _caSelKind = 0; _caSel = -1; } return false; }
        _caSelKind = bk == 1 ? 1 : 2; _caSel = bi; _caDrag = bk;
        _caDragBefore = _ca.Clone();
        _caDragOff = Vector2.Zero;
        if (bk == 2 && RayPlane(_cam.ProjectRayOrigin(mouse), _cam.ProjectRayNormal(mouse), 0f, out var h)) _caDragOff = new Vector2(_ca.Areas[bi].X - h.X, _ca.Areas[bi].Z + h.Z);
        _nodeDragging = true; _nodeBefore = null; _selNode = -1; _pedSel.Clear(); _pedInterest = -1;
        PedMsg(bk == 1 ? $"cargo stop {bi + 1} ({CaTime(_ca.Stops[bi].Secs)}) — drag along the path, Delete Stop removes it" : bk == 2 ? $"no-leave area {bi + 1} — drag to move" : $"no-leave area {bi + 1} — drag to resize ({_ca.Areas[bi].R:0} m)");
        _caSig = null; CaUiRefresh(true);
        return true;
    }

    bool CargoAdvMove(Vector2 mouse)
    {
        if (_caDrag == 0) return false;
        if (!RayPlane(_cam.ProjectRayOrigin(mouse), _cam.ProjectRayNormal(mouse), 0f, out var h)) return true;
        var p = new Vector2(h.X, -h.Z);
        if (_caDrag == 1 && _caSel < _ca.Stops.Count)
        {
            var loop = CaLoop(); var q = loop.Count >= 2 ? CaProject(loop, p, out _) : p;
            _ca.Stops[_caSel].X = q.X; _ca.Stops[_caSel].Z = q.Y;
        }
        else if (_caDrag == 2 && _caSel < _ca.Areas.Count) { _ca.Areas[_caSel].X = p.X + _caDragOff.X; _ca.Areas[_caSel].Z = p.Y + _caDragOff.Y; }
        else if (_caDrag == 3 && _caSel < _ca.Areas.Count) { var a = _ca.Areas[_caSel]; a.R = Mathf.Clamp(new Vector2(a.X, a.Z).DistanceTo(p), 20f, 20000f); }
        _caSig = null;
        return true;
    }

    bool CargoAdvDragEnd()
    {
        if (_caDrag == 0) return false;
        _caDrag = 0; _nodeBefore = null;
        if (_caDragBefore != null && CaXml(_caDragBefore) != CaXml(_ca))
        {
            var after = _ca.Clone(); _ca = _caDragBefore;
            var op = new CaOp(this, _caDragBefore, after, _caSelKind == 1 ? "move cargo stop" : "edit no-leave area"); op.DoRedo(); Push(op);
            _caLastOp = null;
        }
        _caDragBefore = null;
        CaUiRefresh(true);
        return true;
    }

    // ---------------------------------------------------------------- visuals (stops: yellow post + 100 m trigger ring + time label;
    // no-leave areas: red disc with a ring, centre + edge handles)
    MeshInstance3D _caMesh; MultiMeshInstance3D _caHandMM; Node3D _caLabels; string _caSig;
    bool CaVisible() => _pathsRoot != null && IsInstanceValid(_pathsRoot) && _pathsRoot.IsVisibleInTree() && !_playMode;

    void CargoAdvTick()
    {
        bool show = _ca.On && (_ca.Stops.Count > 0 || _ca.Areas.Count > 0) && CaVisible();
        string sig = show ? $"{CaXml(_ca)}|{_caSelKind}|{_caSel}" : "-";
        if (_caInfo != null && IsInstanceValid(_caInfo) && _caInfo.IsVisibleInTree()) CaUiRefresh(false);
        if (sig == _caSig && (_caMesh == null || IsInstanceValid(_caMesh))) return;
        _caSig = sig;
        if (_caMesh == null || !IsInstanceValid(_caMesh) || _caMesh.GetParent() != _pathsRoot)
        {
            if (!show) return;
            _caMesh = new MeshInstance3D { Name = "CargoAdv", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            _caHandMM = new MultiMeshInstance3D { Name = "CargoAdvHandles", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, RenderPriority = 2 } };
            _caLabels = new Node3D { Name = "CargoAdvLabels" };
            _pathsRoot.AddChild(_caMesh); _pathsRoot.AddChild(_caHandMM); _pathsRoot.AddChild(_caLabels);
        }
        _caMesh.Visible = _caHandMM.Visible = _caLabels.Visible = show;
        if (!show) return;
        var line = new MeshData(); var fill = new MeshData();
        var hands = new List<(Vector3 p, Color c, float s)>();
        foreach (var ch in _caLabels.GetChildren()) ch.QueueFree();
        void Lbl(Vector3 p, string t, Color c) => _caLabels.AddChild(new Label3D { Text = t, Position = p, FontSize = 30, PixelSize = 0.0016f, FixedSize = true, NoDepthTest = true, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Modulate = c, OutlineSize = 7, RenderPriority = 20, OutlineRenderPriority = 19 });
        for (int i = 0; i < _ca.Areas.Count; i++)
        {
            var a = _ca.Areas[i]; bool sel = _caSelKind == 2 && _caSel == i;
            var c = new Vector3(a.X, 0.9f, -a.Z); var col = sel ? CaSelCol : CaAreaCol;
            int seg = Mathf.Clamp(Mathf.CeilToInt(a.R / 8f), 32, 256);
            float w = Mathf.Max(2f, a.R * 0.012f);
            for (int s = 0; s < seg; s++)
            {
                float t0 = Mathf.Tau * s / seg, t1 = Mathf.Tau * (s + 1) / seg;
                var d0 = new Vector3(Mathf.Cos(t0), 0, Mathf.Sin(t0)); var d1 = new Vector3(Mathf.Cos(t1), 0, Mathf.Sin(t1));
                fill.Tri(c, c + d0 * a.R, c + d1 * a.R, new Color(col, 0.16f));
                line.Quad(c + d0 * (a.R - w), c + d0 * (a.R + w), c + d1 * (a.R + w), c + d1 * (a.R - w), col, 0.12f);
            }
            hands.Add((c + Vector3.Up, col, 4f)); hands.Add((new Vector3(a.X + a.R, 2f, -a.Z), col, 3f));
            Lbl(c + Vector3.Up * 12f, $"No leaving {i + 1} · {a.R:0} m", col);
        }
        var loop = CaLoop();
        for (int i = 0; i < _ca.Stops.Count; i++)
        {
            var s = _ca.Stops[i]; bool sel = _caSelKind == 1 && _caSel == i;
            var p = new Vector3(s.X, 0f, -s.Z); var col = sel ? CaSelCol : CaStopCol;
            if (loop.Count >= 2) { CaProject(loop, new Vector2(s.X, s.Z), out float d); if (d > CaStopRadius) col = new Color(1f, 0.45f, 0.1f); }
            line.Quad(new Vector3(p.X - 1.5f, 0f, p.Z), new Vector3(p.X + 1.5f, 0f, p.Z), new Vector3(p.X + 1.5f, CaPost, p.Z), new Vector3(p.X - 1.5f, CaPost, p.Z), col, 0f);
            line.Quad(new Vector3(p.X, 0f, p.Z - 1.5f), new Vector3(p.X, 0f, p.Z + 1.5f), new Vector3(p.X, CaPost, p.Z + 1.5f), new Vector3(p.X, CaPost, p.Z - 1.5f), col, 0f);
            for (int k = 0; k < 64; k++)
            {
                float t0 = Mathf.Tau * k / 64, t1 = Mathf.Tau * (k + 1) / 64;
                var d0 = new Vector3(Mathf.Cos(t0), 0, Mathf.Sin(t0)); var d1 = new Vector3(Mathf.Cos(t1), 0, Mathf.Sin(t1));
                var c0 = p + Vector3.Up * 1f;
                line.Quad(c0 + d0 * (CaStopRadius - 1.5f), c0 + d0 * (CaStopRadius + 1.5f), c0 + d1 * (CaStopRadius + 1.5f), c0 + d1 * (CaStopRadius - 1.5f), new Color(col, 1f).Darkened(0.25f), 0f);
            }
            hands.Add((new Vector3(p.X, CaPost, p.Z), col, 4.5f));
            Lbl(new Vector3(p.X, CaPost + 10f, p.Z), $"Stop {i + 1} · {CaTime(s.Secs)}", col);
        }
        var am = new ArrayMesh();
        line.AddTo(am); fill.AddTo(am);
        _caMesh.Mesh = am;
        _caMesh.SetSurfaceOverrideMaterial(0, new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled });
        if (am.GetSurfaceCount() > 1) _caMesh.SetSurfaceOverrideMaterial(1, new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, RenderPriority = 105 });   // after the water
        var mm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, UseColors = true, Mesh = new SphereMesh { Radius = 1f, Height = 2f, RadialSegments = 12, Rings = 6 }, InstanceCount = hands.Count };
        for (int i = 0; i < hands.Count; i++) { mm.SetInstanceTransform(i, new GTransform(Basis.Identity.Scaled(Vector3.One * hands[i].s), hands[i].p)); mm.SetInstanceColor(i, hands[i].c); }
        _caHandMM.Multimesh = mm;
        if (_caInfo != null && IsInstanceValid(_caInfo)) CaUiRefresh(true);
    }

    sealed class MeshData
    {
        public readonly List<Vector3> V = new(); public readonly List<Color> C = new(); public readonly List<int> I = new();
        public void Tri(Vector3 a, Vector3 b, Vector3 c, Color col) { int k = V.Count; V.Add(a); V.Add(b); V.Add(c); C.Add(col); C.Add(col); C.Add(col); I.Add(k); I.Add(k + 1); I.Add(k + 2); }
        public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Color col, float lift)
        {
            var up = Vector3.Up * lift; int k = V.Count; V.Add(a + up); V.Add(b + up); V.Add(c + up); V.Add(d + up);
            for (int i = 0; i < 4; i++) C.Add(col);
            I.Add(k); I.Add(k + 1); I.Add(k + 2); I.Add(k); I.Add(k + 2); I.Add(k + 3);
        }
        public void AddTo(ArrayMesh am)
        {
            if (V.Count == 0) return;
            var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
            arr[(int)Mesh.ArrayType.Vertex] = V.ToArray(); arr[(int)Mesh.ArrayType.Color] = C.ToArray(); arr[(int)Mesh.ArrayType.Index] = I.ToArray();
            am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        }
    }

    // ---------------------------------------------------------------- Path Tools ▸ Cargo ▸ Advanced
    CheckBox _caOn, _caSink, _caSpawn, _caRads, _caMarkers; VBoxContainer _caBox; Label _caInfo, _caSelInfo; bool _caUiSync; string _caUiSig;
    SpinBox _caMin, _caSec, _caR, _caRun, _caExplode, _caSinkSpeed; Button _caDel;

    void BuildPPCargoAdv(VBoxContainer v)
    {
        v.AddChild(new HSeparator());
        _caOn = PP("CargoAdvOn", new CheckBox { Text = "Advanced mode: stops, no-leave areas, sinking", TooltipText = "Extra cargo ship settings for the RustBuildHelper server plugin, saved in their own map data (the cargo path itself stays standard). Off: the ship behaves as in the game." });
        _caOn.Toggled += on => CaEdit("cargo advanced mode", a => a.On = on);
        v.AddChild(_caOn);
        _caBox = new VBoxContainer(); _caBox.AddThemeConstantOverride("separation", 4); v.AddChild(_caBox);
        var b = _caBox;
        _caInfo = PPLabel("", 12f); b.AddChild(_caInfo);
        var r1 = PPRow(b);
        PPBtn(r1, "CargoAddStop", "Add Stop", "Add a stop point at the selected node of the cargo path (else on the path nearest the screen centre). The ship slows down there and waits for the stop time.", () => CargoAdvAddStop());
        PPBtn(r1, "CargoAddArea", "Add No-Leave Area", "Add a circle at the screen centre where the ship may not start leaving the map (it also won't leave when it would sail out across it). Drag the centre to move it, the edge handle to resize it.", () => CargoAdvAddArea());
        var r2 = PPRow(b);
        _caDel = PPBtn(r2, "CargoAdvDel", "Delete Selected", "Delete the selected stop or no-leave area", () => CargoAdvDeleteSel());
        PPBtn(r2, "CargoSnapStops", "Snap Stops to Path", "Move every stop onto the cargo path (after the path was edited or generated again)", () => CargoAdvSnapStops());
        _caSelInfo = PPLabel("", 11f, new Color(0.7f, 0.9f, 1f)); b.AddChild(_caSelInfo);
        var g = new GridContainer { Columns = 2 }; g.AddThemeConstantOverride("h_separation", 6); b.AddChild(g);
        SpinBox Spin(string name, string label, double min, double max, double step, string tip, System.Action<double> set)
        {
            var l = PPSmall(label); l.TooltipText = tip; l.MouseFilter = Control.MouseFilterEnum.Pass; g.AddChild(l);
            var sb = PP(name, new SpinBox { MinValue = min, MaxValue = max, Step = step, CustomMinimumSize = new Vector2(110, 0), TooltipText = tip });
            sb.ValueChanged += val => { if (!_caUiSync) set(val); };
            g.AddChild(sb); return sb;
        }
        void SetStopTime() { if (_caSelKind == 1 && _caSel >= 0) { int i = _caSel; float s = CaNewSecs(); CaEdit("cargo stop time", a => a.Stops[i].Secs = Mathf.Max(1f, s)); } }
        _caMin = Spin("CargoStopMin", "Stop time (min)", 0, 240, 1, "Minutes the ship waits at the selected stop (new stops get this time too)", _ => SetStopTime());
        _caSec = Spin("CargoStopSec", "+ seconds", 0, 59, 1, "Seconds added to the stop time", _ => SetStopTime());
        _caR = Spin("CargoAreaR", "Area radius (m)", 20, 20000, 10, "Radius of the selected no-leave area", val => { if (_caSelKind == 2 && _caSel >= 0) { int i = _caSel; CaEdit("no-leave area radius", a => a.Areas[i].R = (float)val); } });
        b.AddChild(new HSeparator());
        _caSink = PP("CargoSink", new CheckBox { Text = "Sink instead of leaving", TooltipText = "At the end of its run the ship does not sail off the map: explosions go off along the deck, the scientists die and it sinks where it is (with radiation), then it is removed once no player is near." });
        _caSink.Toggled += on => CaEdit("cargo sink mode", a => a.Sink = on); b.AddChild(_caSink);
        _caSpawn = PP("CargoSpawnPath", new CheckBox { Text = "Spawn on the path", TooltipText = "The ship appears at a random point of the cargo path, facing along it, instead of out at the map edge." });
        _caSpawn.Toggled += on => CaEdit("cargo spawn on the path", a => a.SpawnPath = on); b.AddChild(_caSpawn);
        var g2 = new GridContainer { Columns = 2 }; g2.AddThemeConstantOverride("h_separation", 6); b.AddChild(g2);
        g = g2;
        _caRun = Spin("CargoRun", "Run time (min)", 0, 1440, 1, "Minutes from spawning until the ship leaves (or sinks). 0 = the server's setting (cargoship.event_duration_minutes, 50 by default). Stops count towards it.", val => CaEdit("cargo run time", a => a.Run = (float)val));
        _caExplode = Spin("CargoExplode", "Explosions after (s)", 0, 600, 5, "Sink mode: seconds from the first blast at the bow until the explosions along the deck start (default 80)", val => CaEdit("cargo explosion delay", a => a.Explode = (float)val));
        _caSinkSpeed = Spin("CargoSinkSpeed", "Sink speed (m/s)", 0.1, 10, 0.05, "Sink mode: how fast the ship goes down (default 0.85 m/s; it is gone at 45 m below sea level)", val => CaEdit("cargo sink speed", a => a.SinkSpeed = (float)val));
        _caRads = PP("CargoRads", new CheckBox { Text = "Radiation while sinking", TooltipText = "Sink mode: the ship's radiation keeps rising near the wreck once it is down" });
        _caRads.Toggled += on => CaEdit("cargo sink radiation", a => a.Rads = on); b.AddChild(_caRads);
        _caMarkers = PP("CargoMarkers", new CheckBox { Text = "Also save stops as cargo stop markers", TooltipText = "Writes a cargo stop marker prefab at every stop, the way other cargo-stop server extensions read stops (they wait the server's dock time, not the stop time). RustBuildHelper uses the times set here and removes the markers' map icons. Off: only RustBuildHelper knows the stops." });
        _caMarkers.Toggled += on => CaEdit("cargo stop markers", a => a.Markers = on); b.AddChild(_caMarkers);
        b.AddChild(PPLabel("Select the cargo path, then drag the markers: yellow posts = stops (the ship stops when it passes within 100 m), red circles = no-leave areas (centre: move, edge handle: resize). The ship sails the path from the last node towards node 0. Needs the RustBuildHelper plugin on the server.", 11f, new Color(0.7f, 0.75f, 0.82f)));
        CaUiRefresh(true);
    }

    void CaUiRefresh(bool force)
    {
        if (_caInfo == null || !IsInstanceValid(_caInfo)) return;
        var loop = CaLoop();
        int off = loop.Count >= 2 ? _ca.Stops.Count(s => { CaProject(loop, new Vector2(s.X, s.Z), out float d); return d > CaStopRadius; }) : _ca.Stops.Count;
        string sig = $"{CaXml(_ca)}|{_caSelKind}|{_caSel}|{loop.Count}|{off}";
        if (!force && sig == _caUiSig) return;
        _caUiSig = sig;
        _caUiSync = true;
        _caOn.ButtonPressed = _ca.On; _caBox.Visible = _ca.On;
        _caSink.ButtonPressed = _ca.Sink; _caSpawn.ButtonPressed = _ca.SpawnPath; _caRads.ButtonPressed = _ca.Rads; _caMarkers.ButtonPressed = _ca.Markers;
        _caRun.Value = _ca.Run; _caExplode.Value = _ca.Explode; _caSinkSpeed.Value = _ca.SinkSpeed;
        _caExplode.Editable = _caSinkSpeed.Editable = _ca.Sink; _caRads.Disabled = !_ca.Sink;
        bool stop = _caSelKind == 1 && _caSel >= 0 && _caSel < _ca.Stops.Count, area = _caSelKind == 2 && _caSel >= 0 && _caSel < _ca.Areas.Count;
        if (stop) { float s = _ca.Stops[_caSel].Secs; _caMin.Value = Mathf.Floor(s / 60f); _caSec.Value = Mathf.Round(s % 60f); }
        if (area) _caR.Value = _ca.Areas[_caSel].R;
        _caR.Editable = area;
        _caUiSync = false;
        _caDel.Disabled = !stop && !area;
        var warn = new List<string>();
        if (_oceanViz == null) warn.Add("no cargo ship path in this map: the server makes its own and the stops may not be on it");
        else if (off > 0) warn.Add($"{off} stop(s) more than {CaStopRadius:0} m from the path (orange) — Snap Stops to Path");
        if (_ca.Stops.Count > 0 && _ca.Run > 0f && _ca.Stops.Sum(s => s.Secs) > _ca.Run * 60f) warn.Add("the stops are longer than the run time");
        float total = _ca.Stops.Sum(s => s.Secs);
        _caInfo.Text = $"{_ca.Stops.Count} stop(s){(total > 0 ? $" ({CaTime(total)} per lap)" : "")}, {_ca.Areas.Count} no-leave area(s), {(_ca.Sink ? "sinks" : "leaves")} after {(_ca.Run > 0 ? $"{_ca.Run:0} min" : "the server's run time")}{(_ca.SpawnPath ? ", spawns on the path" : "")}" + (warn.Count > 0 ? "\n⚠ " + string.Join("\n⚠ ", warn) : "");
        _caInfo.Modulate = warn.Count > 0 ? new Color(1f, 0.6f, 0.45f) : new Color(0.85f, 1f, 0.85f);
        _caSelInfo.Text = stop ? $"Stop {_caSel + 1} selected: waits {CaTime(_ca.Stops[_caSel].Secs)}" : area ? $"No-leave area {_caSel + 1} selected: {_ca.Areas[_caSel].R:0} m radius" : "Nothing selected — click a yellow stop post or a red area handle (cargo path selected).";
    }
}
